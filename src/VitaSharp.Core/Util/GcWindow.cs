using System.Diagnostics;
using System.Globalization;

namespace VitaSharp.Core.Util;

/// <summary>
/// "PERF gc window": allocations and GC pauses since the previous report, and the longest pause inside one presented
/// frame. The PERF allocated line counts from the start of the process, so its first phone reports are the boot's (Dead
/// Space: "1076 KB/frame, pause 10.9%, 30 ms per GC" after 644 frames, while gameplay allocated 25-75 KB per frame and
/// paused ~1.5% of the time); a stutter or an audio drop is one long pause, which a total hides.
/// </summary>
public static class GcWindow
{
    /// <summary>One sample of the process's GC counters.</summary>
    /// <remarks><paramref name="PacedGcs"/> and <paramref name="PacedPauseMs"/>: the frame-boundary collections of
    /// <see cref="GcPacer"/> (VITASHARP_GC_PACE) and their pause, part of the totals.</remarks>
    internal readonly record struct Mark(long Frame, long Timestamp, long Bytes, int Gen0, int Gen1, int Gen2, double PauseMs, int PacedGcs = 0, double PacedPauseMs = 0);

    private static Mark? s_previous;
    /// <summary>The counters at the first presented frame: the first report's window starts there (a short headless run
    /// reports once, at its end, and had no window line).</summary>
    private static Mark? s_first;
    private static long s_lastPauseTicks = -1;
    private static long s_longestFramePauseTicks;
    private static int s_lastGen0 = -1;
    private static int s_lastGen2 = -1;
    private static long s_longestYoungTicks;
    private static long s_longestGen2FrameTicks;

    /// <summary>Once per presented frame (Display): the GC pause time inside the frame (a read of the runtime's pause
    /// total and collection counts, no allocation), split by what ran in it: a frame with only young GCs gives the
    /// pause per young GC, a frame in which a gen2 GC started gives the frame's whole pause (a long young pause with
    /// little promoted points at card marking, a long gen2 one at the size of the live graph: 14-dotnet-gc §2.3-2.4).</summary>
    /// <param name="frame">The frame being presented (Display.FramesPresented before it counts this one).</param>
    public static void OnPresent(long frame = -1)
    {
        long pause = GC.GetTotalPauseDuration().Ticks;
        int gen0 = GC.CollectionCount(0);
        int gen2 = GC.CollectionCount(2);
        long last = s_lastPauseTicks;
        int lastGen0 = s_lastGen0;
        int lastGen2 = s_lastGen2;
        s_lastPauseTicks = pause;
        s_lastGen0 = gen0;
        s_lastGen2 = gen2;
        if (last < 0)
        {
            s_first ??= Take(Math.Max(0, frame));
            return;
        }

        long inFrame = pause - last;
        if (inFrame > Volatile.Read(ref s_longestFramePauseTicks))
        {
            Volatile.Write(ref s_longestFramePauseTicks, inFrame);
        }

        int collections = gen0 - lastGen0;
        if (collections <= 0 || inFrame <= 0)
        {
            return;
        }

        if (gen2 != lastGen2)
        {
            if (inFrame > Volatile.Read(ref s_longestGen2FrameTicks))
            {
                Volatile.Write(ref s_longestGen2FrameTicks, inFrame);
            }
        }
        else if (inFrame / collections > Volatile.Read(ref s_longestYoungTicks))
        {
            Volatile.Write(ref s_longestYoungTicks, inFrame / collections);
        }
    }

    /// <summary>Forgets every mark (tests: the window is process-wide).</summary>
    internal static void ResetForTests()
    {
        s_previous = null;
        s_first = null;
        s_lastPauseTicks = -1;
        s_lastGen0 = -1;
        s_lastGen2 = -1;
        Interlocked.Exchange(ref s_longestFramePauseTicks, 0);
        Interlocked.Exchange(ref s_longestYoungTicks, 0);
        Interlocked.Exchange(ref s_longestGen2FrameTicks, 0);
    }

    private static Mark Take(long frame)
    {
        (int pacedGcs, double pacedPauseMs) = GcPacer.Sample();
        return new(frame, Stopwatch.GetTimestamp(), GC.GetTotalAllocatedBytes(), GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2), GC.GetTotalPauseDuration().TotalMilliseconds, pacedGcs, pacedPauseMs);
    }

    /// <summary>The line since the previous call, or since the first presented frame for the first one (null when no
    /// frame was presented in between).</summary>
    public static string? Line(long frame)
    {
        Mark now = Take(frame);
        double longestMs = TimeSpan.FromTicks(Interlocked.Exchange(ref s_longestFramePauseTicks, 0)).TotalMilliseconds;
        double youngMs = TimeSpan.FromTicks(Interlocked.Exchange(ref s_longestYoungTicks, 0)).TotalMilliseconds;
        double gen2FrameMs = TimeSpan.FromTicks(Interlocked.Exchange(ref s_longestGen2FrameTicks, 0)).TotalMilliseconds;
        string paced = GcPacer.TakeDetail();
        // the young GCs' card scan and time after the marking, from the runtime's GC events (GcPhaseTrace), whether
        // VITASHARP_GC_TRACE is set or not: the two parts of the phone's young GC pauses
        string phases = GcPhaseTrace.WindowPhases();
        string? line = (s_previous ?? s_first) is { } before && now.Frame > before.Frame
            ? Format(before, now, longestMs) + paced + Kinds(youngMs, gen2FrameMs, LastGen2(GCKind.FullBlocking), LastGen2(GCKind.Background)) + phases
            : null;
        s_previous = now;
        return line;
    }

    /// <summary>The last gen2 GC of a kind: its number and its pauses (a background GC has two short ones).</summary>
    internal readonly record struct Gen2Gc(long Index, double PauseMs);

    private static Gen2Gc LastGen2(GCKind kind)
    {
        GCMemoryInfo info = GC.GetGCMemoryInfo(kind);
        double pauseMs = 0;
        foreach (TimeSpan pause in info.PauseDurations)
        {
            pauseMs += pause.TotalMilliseconds;
        }

        return new Gen2Gc(info.Index, pauseMs);
    }

    /// <summary>The split of the window's pauses by kind (pure, unit-tested): the longest young GC (pause per GC of a
    /// frame without a gen2 GC), the longest frame pause with a gen2 GC, and the last blocking and background gen2.</summary>
    internal static string Kinds(double longestYoungMs, double longestGen2FrameMs, Gen2Gc lastBlocking, Gen2Gc lastBackground)
    {
        CultureInfo inv = CultureInfo.InvariantCulture;
        return string.Format(inv,
            "; longest young GC {0:F1} ms, longest frame with a gen2 GC {1:F1} ms; last blocking gen2 {2}, last background gen2 {3}",
            longestYoungMs, longestGen2FrameMs,
            lastBlocking.Index > 0 ? string.Format(inv, "#{0} paused {1:F1} ms", lastBlocking.Index, lastBlocking.PauseMs) : "none",
            lastBackground.Index > 0 ? string.Format(inv, "#{0} paused {1:F1} ms", lastBackground.Index, lastBackground.PauseMs) : "none");
    }

    /// <summary>The line from two samples (pure, unit-tested).</summary>
    internal static string Format(Mark before, Mark now, double longestFramePauseMs)
    {
        long frames = Math.Max(1, now.Frame - before.Frame);
        double seconds = Math.Max(1e-9, (now.Timestamp - before.Timestamp) / (double)Stopwatch.Frequency);
        int collections = now.Gen0 - before.Gen0;
        double pauseMs = now.PauseMs - before.PauseMs;
        CultureInfo inv = CultureInfo.InvariantCulture;
        string line = string.Format(inv,
            "PERF gc window (frames {0}-{1}, {2:F1} s): {3:F1} KB/frame, GC gen0 +{4} gen1 +{5} gen2 +{6}, pause {7:F0} ms ({8:F1}% of the time, {9:F1} ms per GC), longest pause in one frame {10:F1} ms",
            before.Frame, now.Frame, seconds, (now.Bytes - before.Bytes) / 1024.0 / frames, collections, now.Gen1 - before.Gen1, now.Gen2 - before.Gen2,
            pauseMs, 100.0 * pauseMs / (seconds * 1000.0), collections > 0 ? pauseMs / collections : 0, longestFramePauseMs);
        int paced = now.PacedGcs - before.PacedGcs;
        if (paced <= 0)
        {
            return line;
        }

        // which thread runs a collection decides its length on the phone (GcPacer): the frame-boundary ones on the
        // pacer's thread against those run by the thread that crossed the gen0 budget
        double pacedMs = now.PacedPauseMs - before.PacedPauseMs;
        int others = Math.Max(0, collections - paced);
        double othersMs = Math.Max(0, pauseMs - pacedMs);
        return line + string.Format(inv, "; at the frame boundary (VITASHARP_GC_PACE) {0} GCs, {1:F1} ms per GC; on the thread that crossed the gen0 budget {2} GCs, {3:F1} ms per GC",
            paced, pacedMs / paced, others, others > 0 ? othersMs / others : 0);
    }
}
