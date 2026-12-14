using System.Diagnostics;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Gpu;

/// <summary>A step of a GXM draw call's body, in the order it runs (<see cref="DrawStageStats"/>).</summary>
internal enum DrawStage
{
    /// <summary>The context's state, the precomputed states' arrays, the programs, the checks.</summary>
    State,
    /// <summary>The arena slice and the uniform bytes read at the draw call (the bound buffers are the GPU worker's).</summary>
    Uniforms,
    /// <summary>The pooled command: renting and filling it.</summary>
    Command,
    /// <summary>The backend's prefetch, or handing it to the GPU worker.</summary>
    Prefetch,
    /// <summary>The GPU queue, with waking its worker.</summary>
    Queue,
}

/// <summary>
/// Times the steps of one draw call; made by <see cref="DrawStageStats.Begin"/> and passed down by reference. The
/// default value times nothing.
/// </summary>
internal struct DrawStageTimer
{
    private long _last;
    private readonly bool _precomputed;

    internal DrawStageTimer(long start, bool precomputed)
    {
        _last = start;
        _precomputed = precomputed;
    }

    /// <summary>The time since the previous call (or the start) was <paramref name="stage"/>.</summary>
    public void End(DrawStage stage)
    {
        if (_last == 0)
        {
            return;
        }

        long now = Stopwatch.GetTimestamp();
        DrawStageStats.Add(_precomputed, stage, now - _last);
        _last = now;
    }
}

/// <summary>
/// PERF draw body: what the body of sceGxmDraw / sceGxmDrawInstanced and of sceGxmDrawPrecomputed costs the game's
/// thread, by step. One draw in <see cref="Sample"/> is timed (a prime, so a frame's repeating pattern of draws does not
/// always hit the same ones); the others only count. VITASHARP_DRAW_STAGES=0 times none.
/// </summary>
internal static class DrawStageStats
{
    internal const int Sample = 17, Stages = (int)DrawStage.Queue + 1;

    /// <summary>Per kind (immediate, precomputed): the calls, the timed calls, then the ticks of every stage.</summary>
    private const int Row = 2 + Stages;

    /// <summary>Not readonly: tests switch it.</summary>
    internal static bool Enabled { get; set; } = Environment.GetEnvironmentVariable(EnvVars.DrawStages) != "0";

    private static readonly long[] s_counters = new long[2 * Row];
    private static readonly object s_windowLock = new();
    private static long[] s_last = new long[2 * Row];
    private static long s_lastFrames;

    /// <summary>The start of a draw call (the count may miss calls two threads make at once).</summary>
    public static DrawStageTimer Begin(bool precomputed)
    {
        if (!Enabled)
        {
            return default;
        }

        int row = precomputed ? Row : 0;
        if (++s_counters[row] % Sample != 0)
        {
            return default;
        }

        Interlocked.Increment(ref s_counters[row + 1]);
        return new DrawStageTimer(Stopwatch.GetTimestamp(), precomputed);
    }

    internal static void Add(bool precomputed, DrawStage stage, long ticks) =>
        Interlocked.Add(ref s_counters[(precomputed ? Row : 0) + 2 + (int)stage], ticks);

    /// <summary>The report's line for the frames since the previous call (<paramref name="frames"/>: presented so far).</summary>
    public static string Line(long frames)
    {
        lock (s_windowLock)
        {
            long[] now = [.. s_counters];
            string line = Format(now, s_last, frames - s_lastFrames, Enabled);
            s_last = now;
            s_lastFrames = frames;
            return line;
        }
    }

    internal static string Format(long[] now, long[] last, long frames, bool enabled)
    {
        if (!enabled)
        {
            return $"PERF draw body: not timed ({EnvVars.DrawStages}=0)";
        }

        return $"PERF draw body (game threads, last {frames} frames, timed 1 in {Sample}): "
            + $"{Kind("sceGxmDraw", 0)}; {Kind("sceGxmDrawPrecomputed", Row)}";

        string Kind(string name, int row)
        {
            long calls = now[row] - last[row], timed = now[row + 1] - last[row + 1];
            double perFrame = calls / (double)Math.Max(frames, 1);
            if (calls > 0 && timed <= 0)
            {
                return $"{name} {perFrame:F0} calls/frame, none timed";
            }

            double toMicroseconds = 1e6 / Stopwatch.Frequency / Math.Max(timed, 1);
            double total = 0;
            var stages = new System.Text.StringBuilder();
            for (int stage = 0; stage < Stages; stage++)
            {
                double microseconds = (now[row + 2 + stage] - last[row + 2 + stage]) * toMicroseconds;
                total += microseconds;
                stages.Append(stage == 0 ? "" : ", ").Append(((DrawStage)stage).ToString().ToLowerInvariant()).Append($" {microseconds:F2}");
            }

            return $"{name} {perFrame:F0} calls/frame, {total:F2} us each = {total * perFrame / 1000:F3} ms/frame (us: {stages})";
        }
    }
}
