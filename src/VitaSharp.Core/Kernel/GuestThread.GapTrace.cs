using System.Diagnostics;
using VitaSharp.Core.Hle;

namespace VitaSharp.Core.Kernel;

/// <summary>
/// VITASHARP_GAP_TRACE=&lt;uid&gt;[-&lt;last uid&gt;] (hex): for those threads, a GAPTRACE log line for every stretch of
/// guest code between two HLE calls longer than 300 µs of host time and every HLE call other than a wait longer than
/// 1.5 ms, with what the stretch cost: host and guest time, guest cycles (interpreted ones apart), pacing sleep, the
/// thread's own CPU time on the host, host time in native code, the runtime's pauses and collections, the lag clock's
/// share, the JIT time on the thread, the process page faults, the native exits that found no code and the cycles run
/// in VFP short-vector mode (interpreted and compiled), and why the interpreted cycles were interpreted
/// (<see cref="Cpu.CpuCore.InterpColdCycles"/>: below the JIT threshold, outside the code cache, queued, short-vector
/// expansion not compiled yet). It names a slow
/// stretch's host cost (Dead Space's first mixer job: 13 ms, 12 of them JIT). Off: one static read per HLE call.
/// </summary>
public sealed partial class GuestThread
{
    // not readonly: the tests turn the trace on for their own thread (SetGapTraceRange); one static read per call
    private static int s_gapTraceFirst = ParseGapTraceUid(0);
    private static int s_gapTraceLast = ParseGapTraceUid(1);
    private static readonly double s_microsecondsPerTick = 1_000_000.0 / Stopwatch.Frequency;
    private const double GapTraceCodeMicroseconds = 300;
    private const double GapTraceCallMicroseconds = 1500;
    private const int GapTraceMaxLines = 4000;

    private struct GapProbe
    {
        public long Ticks;
        public long GuestMicroseconds;
        public long Cycles;
        public long InterpretedCycles;
        public long PacingTicks;
        public long ThreadCpu;
        public long NativeTicks;
        public long GcPauseTicks;
        public long Collections;
        public long LagTicks;
        public long JitTicks;
        public long PageFaults;
        public long ExitsWithoutCode;
        public long VectorInterpCycles;
        public long VectorCodeCycles;
        public long InterpColdCycles;
        public long InterpOutsideCycles;
        public long InterpQueuedCycles;
        public long CoreWaitTicks;
        public long CoreBusyWaitTicks;
        public long CachedBlocks;
        public long AheadBlocks;
    }

    private GapProbe _gapAtReturn;
    private GapProbe _gapAtEntry;
    private bool _gapArmed;
    private int _gapLines;

    /// <summary>Tests: traces the threads <paramref name="first"/>..<paramref name="last"/> (0, 0: off), as
    /// VITASHARP_GAP_TRACE does.</summary>
    internal static void SetGapTraceRange(int first, int last)
    {
        s_gapTraceFirst = first;
        s_gapTraceLast = last;
    }

    /// <summary>Tests: no more GAPTRACE lines from this thread (the probes still run: their cost is what is tested).</summary>
    internal void SilenceGapTraceLines() => _gapLines = GapTraceMaxLines;

    private static int ParseGapTraceUid(int index)
    {
        string? value = Environment.GetEnvironmentVariable(Util.EnvVars.GapTrace);
        if (string.IsNullOrEmpty(value))
        {
            return 0;
        }

        string[] parts = value.Split('-');
        string part = parts[Math.Min(index, parts.Length - 1)].Replace("0x", "", StringComparison.OrdinalIgnoreCase);
        return int.TryParse(part, System.Globalization.NumberStyles.HexNumber, null, out int uid) ? uid : 0;
    }

    private bool GapTraced => Uid >= s_gapTraceFirst && Uid <= s_gapTraceLast;

    private GapProbe TakeGapProbe()
    {
        GapProbe probe = default;
        probe.Ticks = Stopwatch.GetTimestamp();
        probe.GuestMicroseconds = Util.GuestClock.Microseconds;
        probe.Cycles = OwnCycles;
        probe.InterpretedCycles = Core.InterpCycles;
        probe.PacingTicks = Volatile.Read(ref Core.PacingTicks);
        probe.ThreadCpu = Util.HostCosts.ThreadCpu(out _);
        probe.NativeTicks = Core.NativeTicks;
        probe.GcPauseTicks = GC.GetTotalPauseDuration().Ticks;
        probe.Collections = GC.CollectionCount(0);
        probe.LagTicks = Util.GuestClock.LagTotalTicks;
        probe.JitTicks = Util.HostCosts.ThreadJitTicks();
        probe.PageFaults = Util.HostCosts.ProcessPageFaults();
        probe.ExitsWithoutCode = Core.NativeReturns[(int)Cpu.CpuCore.NativeReturn.StaticNoCode] + Core.NativeReturns[(int)Cpu.CpuCore.NativeReturn.IndirectNoCode];
        probe.VectorInterpCycles = Core.VectorInterpCycles;
        probe.VectorCodeCycles = Core.VectorCodeCycles;
        probe.InterpColdCycles = Core.InterpColdCycles;
        probe.InterpOutsideCycles = Core.InterpOutsideCycles;
        probe.InterpQueuedCycles = Core.InterpQueuedCycles;
        probe.CoreWaitTicks = CoreWaitTicks;
        probe.CoreBusyWaitTicks = CoreBusyWaitTicks;
        probe.CachedBlocks = Core.CachedBlocksActivated;
        probe.AheadBlocks = Core.AheadBlocksActivated;
        return probe;
    }

    internal void GapTraceEntry(string function)
    {
        if (!GapTraced)
        {
            return;
        }

        GapProbe now = TakeGapProbe();
        if (_gapArmed && (now.Ticks - _gapAtReturn.Ticks) * s_microsecondsPerTick >= GapTraceCodeMicroseconds)
        {
            LogGap("code", function, _gapAtReturn, now);
        }

        _gapAtEntry = now;
    }

    internal void GapTraceReturn(HleFunction function)
    {
        if (!GapTraced)
        {
            return;
        }

        GapProbe now = TakeGapProbe();
        bool wait = function.CostClass is HleCost.SchedulerWait or HleCost.ObjectWait;
        if (!wait && _gapAtEntry.Ticks != 0 && (now.Ticks - _gapAtEntry.Ticks) * s_microsecondsPerTick >= GapTraceCallMicroseconds)
        {
            LogGap("hle", function.Name, _gapAtEntry, now);
        }

        _gapAtReturn = now;
        _gapArmed = true;
    }

    private void LogGap(string kind, string function, in GapProbe from, in GapProbe to)
    {
        if (_gapLines >= GapTraceMaxLines)
        {
            return;
        }

        _gapLines++;
        Util.HostCosts.ThreadCpu(out string cpuUnit);
        double hostMicroseconds = (to.Ticks - from.Ticks) * s_microsecondsPerTick;
        Util.Log.Info($"GAPTRACE 0x{Uid:X} {kind} {function} t={from.GuestMicroseconds} host={hostMicroseconds:F0}us guest={to.GuestMicroseconds - from.GuestMicroseconds}us cycles={to.Cycles - from.Cycles} interpreted={to.InterpretedCycles - from.InterpretedCycles} compiled={to.Cycles - from.Cycles - (to.InterpretedCycles - from.InterpretedCycles)} blocks-from-code-cache={to.CachedBlocks - from.CachedBlocks} other-ahead={to.AheadBlocks - from.AheadBlocks} pacing={(to.PacingTicks - from.PacingTicks) * s_microsecondsPerTick:F0}us thread-cpu={to.ThreadCpu - from.ThreadCpu}{cpuUnit} native={(to.NativeTicks - from.NativeTicks) * s_microsecondsPerTick:F0}us gc-pause={(to.GcPauseTicks - from.GcPauseTicks) / 10}us gc0={to.Collections - from.Collections} lag={(to.LagTicks - from.LagTicks) * s_microsecondsPerTick:F0}us jit={(to.JitTicks - from.JitTicks) * s_microsecondsPerTick:F0}us page-faults={to.PageFaults - from.PageFaults} exits-without-code={to.ExitsWithoutCode - from.ExitsWithoutCode} vector-interpreted={to.VectorInterpCycles - from.VectorInterpCycles} interpreted-why=[below-threshold {to.InterpColdCycles - from.InterpColdCycles}, outside-code-cache {to.InterpOutsideCycles - from.InterpOutsideCycles}, queued {to.InterpQueuedCycles - from.InterpQueuedCycles}, vector-pending {to.VectorInterpCycles - from.VectorInterpCycles}] vector-compiled={to.VectorCodeCycles - from.VectorCodeCycles} ready-no-core={(to.CoreWaitTicks - from.CoreWaitTicks) * s_microsecondsPerTick:F0}us (cores-taken={(to.CoreBusyWaitTicks - from.CoreBusyWaitTicks) * s_microsecondsPerTick:F0}us) since-last-line=[{TimeSplitSinceLastGapLine()}]");
    }
}
