using System.Diagnostics;

namespace VitaSharp.Core.Kernel;

/// <summary>
/// The thread's gaps between two HLE calls: a game
/// thread calls the HLE many times a second, so a long stretch without a call is either guest code spinning, the CPU
/// pacing putting the thread to sleep, or the host not running the thread (preempted, or a host too slow). Each gap
/// keeps its host time, the pacing sleep inside it and the guest cycles run in it; what the pacing does not explain
/// is the host's: the guest time those cycles take at the emulated clock against the host time that passed. The
/// watchdog's STALL and the thread descriptions show the gap open now and the longest one. Cost per HLE call: a
/// millisecond tick count at the return and at the next entry and a few field writes; the record is only kept when a
/// gap beats it. The runtime's counters (JIT time, GC pauses) are read on the diagnostic samples only (about one call
/// in <see cref="HleDiagnosticPeriod"/>; every call with VITASHARP_HLE_SPLIT=full) and when a gap beats the record, so
/// by default a record's JIT and GC share counts from the sample before it. A gap that spans a pause of the emulation is left out. Each gap also keeps the two host costs that
/// fall on the thread without being guest work (Util/HostCosts.cs): the .NET JIT time on the thread (a path run for the
/// first time compiles the emulator's methods for it on the desktop's JIT builds: Dead Space's mixer worker, 12-14 ms
/// for 17 methods of the VFP vector-mode interpreter in its first job) and the runtime's stop-the-world pauses; the JIT
/// time also adds up per thread for the PERF cycles line (<see cref="Cpu.CpuCore.HostJitTicks"/>).
/// </summary>
public sealed unsafe partial class GuestThread
{
    /// <summary>A gap between two HLE calls of the thread: its host time (ms), the pacing sleep in it (ms), the guest
    /// cycles run in it, when it ended (Environment.TickCount64), and the host's own costs in it: the JIT time on the
    /// thread and the runtime's pauses (microseconds; the JIT time is only known at the gap's end, an open gap shows 0),
    /// and the guest cycles of the gap the interpreter ran (cold blocks, VFP short-vector mode) and, of those, the ones
    /// in VFP short-vector mode.</summary>
    public readonly record struct HleGap(long Milliseconds, long PacingMilliseconds, long GuestCycles, long EndedAt,
        long JitMicroseconds = 0, long GcPauseMicroseconds = 0, long InterpretedCycles = 0, long VectorInterpretedCycles = 0)
    {
        /// <summary>Host time the pacing and the guest cycles at the emulated clock do not explain: the host did not
        /// run the thread (preempted) or ran it slower than the emulated CPU; -1 when the CPU runs unpaced.</summary>
        public long HostLateMilliseconds
        {
            get
            {
                long rate = Cpu.CpuCore.InstructionsPerSecond;
                return rate <= 0 ? -1 : Math.Max(0, Milliseconds - PacingMilliseconds - GuestCycles * 1000 / rate);
            }
        }

        public override string ToString()
        {
            long late = HostLateMilliseconds;
            string host = late < 0 ? "" : $", host late {late} ms";
            string jit = JitMicroseconds > 0 ? $", host JIT {JitMicroseconds / 1000.0:F1} ms" : "";
            string gc = GcPauseMicroseconds > 0 ? $", runtime pauses {GcPauseMicroseconds / 1000.0:F1} ms" : "";
            string interpreted = InterpretedCycles > 0 ? $", {InterpretedCycles / 1000} K interpreted ({VectorInterpretedCycles / 1000} K in VFP short-vector mode)" : "";
            return $"{Milliseconds} ms (pacing {PacingMilliseconds} ms, {GuestCycles / 1000} K guest cycles{interpreted}{host}{jit}{gc})";
        }
    }

    private long _hleReturnedAt = -1;
    private long _hleReturnedCycles;
    private long _hleReturnedPacing;
    private int _hleReturnedPause;
    private long _hleReturnedJit;
    private long _hleReturnedGcPause;
    private long _hleReturnedInterp;
    private long _hleReturnedVectorInterp;
    private HleGap _longestHleGap;

    /// <summary>The longest gap between two HLE calls since the thread started (none: zero).</summary>
    public HleGap LongestHleGap => _longestHleGap;

    /// <summary>The gap open now (since the thread's last HLE return), or null when it is inside a call, has made none
    /// yet or the emulation paused since.</summary>
    public HleGap? OpenHleGap(long now)
    {
        long returned = Volatile.Read(ref _hleReturnedAt);
        if (returned < 0 || (_hleSeq & 1) == 1 || EmulationPause.Pauses != _hleReturnedPause)
        {
            return null;
        }

        return GapUntil(now, returned);
    }

    /// <summary>At an HLE call's entry (<paramref name="now"/>: Environment.TickCount64): the gap that ends here becomes the
    /// longest when it is.</summary>
    internal void NoteHleEntry(long now)
    {
        NoteHleEntry(now, true, true);
    }

    /// <summary>At an HLE call's entry. The runtime's counters (JIT time, GC pauses) are read on a diagnostic sample
    /// (<paramref name="sample"/>) or when the gap beats the longest. With every call sampled (<paramref name="full"/>)
    /// the JIT time adds up over the gaps only, as before; sampled, the JIT time since the previous sample is added
    /// (the calls in between included) and the gap's JIT and GC share come from that sample on.</summary>
    internal void NoteHleEntry(long now, bool sample, bool full)
    {
        long returned = _hleReturnedAt;
        if (returned < 0)
        {
            return;
        }

        long jitTicks = 0;
        if (sample)
        {
            long jitNow = Util.HostCosts.ThreadJitTicks();
            jitTicks = jitNow - _hleReturnedJit;
            if (jitTicks > 0)
            {
                Core.HostJitTicks += jitTicks;
            }

            if (!full)
            {
                _hleReturnedJit = jitNow; // the next sample adds from here: no JIT time is counted twice
            }
        }

        if (now - returned <= _longestHleGap.Milliseconds || EmulationPause.Pauses != _hleReturnedPause)
        {
            return;
        }

        if (!sample)
        {
            jitTicks = Util.HostCosts.ThreadJitTicks() - _hleReturnedJit;
        }

        HleGap gap = GapUntil(now, returned);
        // the counters may have been read many calls ago (the previous sample): the gap has no more of either than its
        // own length (a millisecond clock: one more)
        long most = (gap.Milliseconds + 1) * 1000;
        _longestHleGap = gap with
        {
            JitMicroseconds = Math.Min(most, Util.GuestClock.ToMicroseconds(jitTicks)),
            GcPauseMicroseconds = Math.Min(most, (long)(GC.GetTotalPauseDuration() - TimeSpan.FromTicks(_hleReturnedGcPause)).TotalMicroseconds),
        };
    }

    /// <summary>At an HLE call's return: a new gap starts.</summary>
    internal void NoteHleReturn(long now)
    {
        NoteHleReturn(now, true, true);
    }

    /// <summary>At an HLE call's return: a new gap starts. The runtime's counters are read on a diagnostic sample
    /// (<paramref name="sample"/>, the GC pause total) and, for the JIT time, with every call sampled
    /// (<paramref name="full"/>) or on the thread's first return (sampled, the JIT time is taken at the samples'
    /// entries: <see cref="NoteHleEntry(long, bool, bool)"/>).</summary>
    internal void NoteHleReturn(long now, bool sample, bool full)
    {
        _hleReturnedCycles = OwnCycles;
        _hleReturnedPacing = Volatile.Read(ref Core.PacingTicks);
        _hleReturnedPause = EmulationPause.Pauses;
        if (full || _hleReturnedAt < 0)
        {
            _hleReturnedJit = Util.HostCosts.ThreadJitTicks();
        }

        if (sample || _hleReturnedAt < 0)
        {
            _hleReturnedGcPause = GC.GetTotalPauseDuration().Ticks;
        }

        _hleReturnedInterp = Core.InterpCycles;
        _hleReturnedVectorInterp = Core.VectorInterpCycles;
        Volatile.Write(ref _hleReturnedAt, now);
    }

    private HleGap GapUntil(long now, long returned)
    {
        long pacingMs = (Volatile.Read(ref Core.PacingTicks) - _hleReturnedPacing) * 1000 / Stopwatch.Frequency;
        return new HleGap(now - returned, pacingMs, OwnCycles - _hleReturnedCycles, now,
            InterpretedCycles: Core.InterpCycles - _hleReturnedInterp, VectorInterpretedCycles: Core.VectorInterpCycles - _hleReturnedVectorInterp);
    }

    /// <summary>The gaps for a thread description: the open one and the longest.</summary>
    private string DescribeHleGaps()
    {
        string open = OpenHleGap(Environment.TickCount64) is { } gap ? $" since-hle={gap}" : "";
        string longest = _longestHleGap.Milliseconds > 0 ? $" longest-hle-gap={_longestHleGap}" : "";
        return open + longest;
    }
}
