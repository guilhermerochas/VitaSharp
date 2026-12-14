using System.Diagnostics;
using VitaSharp.Core.Hle;

namespace VitaSharp.Core.Kernel;

/// <summary>
/// Where a guest thread's time went, all of it: every stretch of guest code between two HLE calls, every HLE call that
/// is not a wait and every wait, however short (the GAPTRACE lines only show stretches over 300 µs, and Dead Space's
/// mixer round on the phone spent most of its ~11.5 ms of guest time in shorter ones). Per kind it adds up how many
/// there were, their host time, the guest time the clock moved meanwhile and the time the lag clock left out
/// meanwhile (process-wide, as the GAPTRACE lag field), plus how many times the thread gave its core away. Cost per HLE
/// call: a few adds; the times are read (two host timestamps, the clock's, a test seam, and two clock readings) at the
/// split points of the diagnostic samples, about one call in <see cref="HleDiagnosticPeriod"/> plus every wait, and at
/// every point with VITASHARP_HLE_SPLIT=full; the counts are exact either way, the times scaled from the sample. No
/// allocation. The F8 report and the thread
/// descriptions show the totals; every GAPTRACE line shows what changed since the thread's previous line.
/// </summary>
public sealed partial class GuestThread
{
    /// <summary>One kind of stretch: how many, their host time, the guest time and the time the clock left out over
    /// them (Stopwatch ticks).</summary>
    public struct TimeSplitPart
    {
        public long Count;
        public long HostTicks;
        public long GuestTicks;
        public long LagTicks;

        /// <summary>The stretches that are always timed (a wait, the code between two waits) and their times, which are
        /// in the totals too: they stand for themselves only.</summary>
        public long Certain;
        public long CertainHostTicks;
        public long CertainGuestTicks;
        public long CertainLagTicks;

        /// <summary>Of the others, the stretches whose times were measured: all of them with VITASHARP_HLE_SPLIT=full,
        /// about one HLE call in <see cref="HleDiagnosticPeriod"/> by default (<see cref="Format"/> scales their times to
        /// the stretches they stand for).</summary>
        public long Sampled;

        internal void Add(long hostTicks, long guestTicks, long lagTicks, bool certain)
        {
            Count++;
            HostTicks += hostTicks;
            GuestTicks += guestTicks;
            LagTicks += lagTicks;
            if (certain)
            {
                Certain++;
                CertainHostTicks += hostTicks;
                CertainGuestTicks += guestTicks;
                CertainLagTicks += lagTicks;
            }
            else
            {
                Sampled++;
            }
        }

        public readonly TimeSplitPart Minus(in TimeSplitPart earlier)
        {
            return new TimeSplitPart
            {
                Count = Count - earlier.Count,
                HostTicks = HostTicks - earlier.HostTicks,
                GuestTicks = GuestTicks - earlier.GuestTicks,
                LagTicks = LagTicks - earlier.LagTicks,
                Sampled = Sampled - earlier.Sampled,
                Certain = Certain - earlier.Certain,
                CertainHostTicks = CertainHostTicks - earlier.CertainHostTicks,
                CertainGuestTicks = CertainGuestTicks - earlier.CertainGuestTicks,
                CertainLagTicks = CertainLagTicks - earlier.CertainLagTicks,
            };
        }

        /// <summary>"n host/guest/lag ms" (sampled times scaled to the stretches they stand for).</summary>
        public readonly string Format()
        {
            return $"{Count} {Milliseconds(HostTicks, CertainHostTicks):F1}/{Milliseconds(GuestTicks, CertainGuestTicks):F1}/{Milliseconds(LagTicks, CertainLagTicks):F1}";
        }

        private readonly double Milliseconds(long ticks, long certainTicks)
        {
            double scale = Sampled > 0 ? (double)(Count - Certain) / Sampled : 1;
            return (certainTicks + ((ticks - certainTicks) * scale)) * 1000.0 / Stopwatch.Frequency;
        }
    }

    /// <summary>The thread's time by kind of stretch, since it started.</summary>
    public struct TimeSplit
    {
        /// <summary>Guest code between an HLE call's return and the next call's entry.</summary>
        public TimeSplitPart Code;

        /// <summary>HLE calls that do not wait in the scheduler (their declared cost is not <see cref="HleCost.SchedulerWait"/>
        /// or <see cref="HleCost.ServiceCall"/>).</summary>
        public TimeSplitPart Calls;

        /// <summary>HLE calls that wait or reschedule in the scheduler.</summary>
        public TimeSplitPart Waits;

        /// <summary>Of <see cref="Waits"/>: the IPC requests to a system service (<see cref="HleCost.ServiceCall"/>: NP,
        /// libshellsvc, liblocation, screenshot and media export), so a report tells a service's round trips from
        /// the thread's own waits.</summary>
        public long ServiceCalls;

        /// <summary>Times the thread gave its emulated core away.</summary>
        public long CoreReleases;

        public readonly TimeSplit Minus(in TimeSplit earlier)
        {
            return new TimeSplit
            {
                Code = Code.Minus(earlier.Code),
                Calls = Calls.Minus(earlier.Calls),
                Waits = Waits.Minus(earlier.Waits),
                ServiceCalls = ServiceCalls - earlier.ServiceCalls,
                CoreReleases = CoreReleases - earlier.CoreReleases,
            };
        }

        /// <summary>"code n h/g/lag ms, calls ..., waits ... (service calls n), core releases n".</summary>
        public readonly string Format()
        {
            return $"code {Code.Format()}, calls {Calls.Format()}, waits {Waits.Format()} (n host/guest/lag ms; service calls {ServiceCalls}), core releases {CoreReleases}";
        }
    }

    private TimeSplit _timeSplit;
    private long _splitMarkHost;
    private long _splitMarkGuest;
    private long _splitMarkLag;
    private TimeSplit _splitAtLastGapLine;

    /// <summary>The thread's time split so far (read by other threads for reports: racy, statistics).</summary>
    public TimeSplit TimeSplitSoFar
    {
        get
        {
            TimeSplit split = _timeSplit;
            split.CoreReleases = CoreReleases;
            return split;
        }
    }

    /// <summary>A split point has passed (the first one starts the split without a stretch).</summary>
    private bool _splitStarted;

    /// <summary>The last HLE call was a wait: its return was timed, sample or not.</summary>
    private bool _splitAfterWait;

    /// <summary>Ends the open stretch at "now" into <paramref name="part"/> and starts the next one
    /// (<paramref name="certain"/>: a stretch of this kind is always timed).</summary>
    private void SplitAt(ref TimeSplitPart part, bool certain)
    {
        long host = Util.GuestClock.HostNow();
        long guest = Util.GuestClock.Ticks;
        long lag = Util.GuestClock.LagTotalTicks;
        if (_splitMarkHost != 0)
        {
            part.Add(host - _splitMarkHost, guest - _splitMarkGuest, lag - _splitMarkLag, certain);
        }
        else if (_splitStarted)
        {
            part.Count++; // the stretch started at a point that did not read the clock: counted, not timed
        }

        _splitStarted = true;
        _splitMarkHost = host;
        _splitMarkGuest = guest;
        _splitMarkLag = lag;
    }

    /// <summary>Ends the open stretch without reading the clock (a call that is not a diagnostic sample): it is
    /// counted, and the next stretch is not timed either.</summary>
    private void SplitSkip(ref TimeSplitPart part)
    {
        if (_splitStarted)
        {
            part.Count++;
        }

        _splitStarted = true;
        _splitMarkHost = 0;
    }

    /// <summary>At an HLE call's entry: the guest code stretch since the last return ends.</summary>
    internal void SplitAtHleEntry()
    {
        SplitAtHleEntry(true, false);
    }

    /// <summary>At an HLE call's entry: the guest code stretch since the last return ends. It is timed when the call is a
    /// diagnostic sample (<paramref name="sample"/>), and always between two waits. Before another wait
    /// (<paramref name="waits"/>) the clock is read for the wait alone: timed whenever the call before happened to be a
    /// sample, that stretch would count as one more sample of the code.</summary>
    internal void SplitAtHleEntry(bool sample, bool waits)
    {
        bool betweenWaits = waits && _splitAfterWait;
        if (sample || betweenWaits)
        {
            SplitAt(ref _timeSplit.Code, betweenWaits);
        }
        else if (waits)
        {
            SplitSkip(ref _timeSplit.Code);
            _splitMarkHost = Util.GuestClock.HostNow();
            _splitMarkGuest = Util.GuestClock.Ticks;
            _splitMarkLag = Util.GuestClock.LagTotalTicks;
        }
        else
        {
            SplitSkip(ref _timeSplit.Code);
        }
    }

    /// <summary>At an HLE call's return: the call ends, as a wait or a call by its declared cost.</summary>
    internal void SplitAtHleReturn(HleFunction function)
    {
        SplitAtHleReturn(function, true);
    }

    /// <summary>At an HLE call's return: the call ends, as a wait or a call by its declared cost; timed only when
    /// <paramref name="timed"/>. The counts (and with them the busy-loop count of the hang report) are the same either
    /// way.</summary>
    internal void SplitAtHleReturn(HleFunction function, bool timed)
    {
        if (function.CostClass is HleCost.SchedulerWait or HleCost.ObjectWait or HleCost.ServiceCall)
        {
            if (timed)
            {
                long waitedFrom = _splitMarkHost;
                SplitAt(ref _timeSplit.Waits, true);
                if (waitedFrom != 0)
                {
                    NoteHitchWait(function, waitedFrom, _splitMarkHost);
                }
            }
            else
            {
                SplitSkip(ref _timeSplit.Waits);
            }

            if (function.CostClass == HleCost.ServiceCall)
            {
                _timeSplit.ServiceCalls++;
            }

            _splitAfterWait = true;
            _callsAtLastBlock = _timeSplit.Calls.Count;
        }
        else
        {
            _splitAfterWait = false;
            if (timed)
            {
                SplitAt(ref _timeSplit.Calls, false);
            }
            else
            {
                SplitSkip(ref _timeSplit.Calls);
            }

            int releases = WaitReleases;
            if (releases != _releasesAtLastBlock)
            {
                // the call blocked (a contended lock, a host wait): the thread gave its core away to wait. A preemption
                // or the end of a slice (Scheduler.Yield) does not count: the loop goes on when the core comes back
                _releasesAtLastBlock = releases;
                _callsAtLastBlock = _timeSplit.Calls.Count;
            }
        }
    }

    // ---- busy loop (HangCause): HLE calls since the thread last waited (a preemption does not end the loop) ----

    private long _callsAtLastBlock;
    private int _releasesAtLastBlock;
    private HleFunction? _loopLastCall;
    private uint _loopLastArg0;
    private uint _loopLastLr;
    private HleFunction? _loopOtherCall;
    private uint _loopOtherArg0;
    private uint _loopOtherLr;

    /// <summary>HLE calls (not waits) the thread made since it last waited (a wait call, or a call that blocked and gave
    /// its core away to wait): a thread that polls a word under a lock (lock, read, unlock, again) makes millions of them
    /// while no other thread runs its part. Preemptions and slice ends (<see cref="Scheduler.Yield"/>) do not start the
    /// count again: a poller preempted every 100,000 calls is still in its busy loop (racy read by the hang
    /// report).</summary>
    public long CallsSinceLastBlock => _timeSplit.Calls.Count - _callsAtLastBlock;

    /// <summary>The guest words the thread read most in its current busy loop (<see cref="Cpu.LoopReads"/>), null until
    /// a sample of this loop ended (set by <see cref="FramesWithoutProgress"/>).</summary>
    public volatile Cpu.LoopReads.Word[]? LoopReadSample;

    /// <summary>Of the reads in <see cref="LoopReadSample"/>'s sample, the percent that fell in this thread's own stack
    /// (-1 before a sample ended or when it read nothing).</summary>
    public volatile int LoopOwnReadPercent = -1;

    /// <summary>The words outside its own stack the loop read most in that sample
    /// (<see cref="Cpu.LoopReads.Sample.Outside"/>): what another thread should write, when most of the loop is a timed
    /// wait on the stack.</summary>
    public volatile Cpu.LoopReads.Word[]? LoopReadOutside;

    /// <summary>Draws this thread handed to libgxm (sceGxmDraw, sceGxmDrawInstanced, sceGxmDrawPrecomputed): a thread
    /// that makes thousands of HLE calls a frame because it draws is working, not spinning
    /// (<see cref="FramesWithoutProgress"/>). Written by this thread only, read racily by the watchdog.</summary>
    public long GpuDraws;

    /// <summary>A draw call of this thread (<see cref="GpuDraws"/>).</summary>
    public static void NoteGpuDraw()
    {
        if (Current is { } thread)
        {
            thread.GpuDraws++;
        }
    }

    /// <summary>At an HLE call's entry: the function, its first argument and the caller's lr, kept for the last call
    /// and for the last call of another function (a busy loop's two calls, e.g. lock and unlock). Field writes only.</summary>
    internal void NoteHleCallForLoop(HleFunction function, uint arg0, uint lr)
    {
        if (!ReferenceEquals(function, _loopLastCall))
        {
            _loopOtherCall = _loopLastCall;
            _loopOtherArg0 = _loopLastArg0;
            _loopOtherLr = _loopLastLr;
        }

        _loopLastCall = function;
        _loopLastArg0 = arg0;
        _loopLastLr = lr;
    }

    /// <summary>"sceA(0x..) lr=0x.. and sceB(0x..) lr=0x..": the busy loop's last calls (racy, for the hang report).</summary>
    public string DescribeLoopCalls()
    {
        HleFunction? last = _loopLastCall;
        if (last == null)
        {
            return "";
        }

        string text = $"{last.Name}(0x{_loopLastArg0:X8}) lr=0x{_loopLastLr:X8}";
        if (_loopOtherCall is { } other)
        {
            text += $" and {other.Name}(0x{_loopOtherArg0:X8}) lr=0x{_loopOtherLr:X8}";
        }

        return text;
    }

    /// <summary>The first argument of the loop's last call (the polled object: a lightweight mutex's work area).</summary>
    public uint LoopLastArg0 => _loopLastArg0;

    /// <summary>The split since this thread's previous GAPTRACE line (for the next one), and starts the next interval.</summary>
    private string TimeSplitSinceLastGapLine()
    {
        TimeSplit now = TimeSplitSoFar;
        TimeSplit since = now.Minus(_splitAtLastGapLine);
        _splitAtLastGapLine = now;
        return since.Format();
    }

    /// <summary>For a thread description: the split since the thread started.</summary>
    private string DescribeTimeSplit()
    {
        return _timeSplit.Code.Count + _timeSplit.Calls.Count + _timeSplit.Waits.Count == 0 ? "" : $" time-split=[{TimeSplitSoFar.Format()}] interpreted={Core.InterpCycles} {Core.DescribeInterpretedReasons()}";
    }
}
