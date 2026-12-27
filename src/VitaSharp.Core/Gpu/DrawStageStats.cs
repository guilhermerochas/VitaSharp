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

/// <summary>What <see cref="DrawStage.State"/> of sceGxmDrawPrecomputed is made of, in the order it runs; the rest of the
/// stage is the checks before the command.</summary>
internal enum DrawStatePart
{
    /// <summary>The context's state that guest code wrote.</summary>
    Context,
    /// <summary>The programs of the two states and of the draw, found by handle.</summary>
    Programs,
    /// <summary>The states' uniform buffer and texture tables and the draw's streams, read from guest memory.</summary>
    Tables,
}

/// <summary>What <see cref="DrawStage.Uniforms"/> is made of, in the order it runs.</summary>
internal enum DrawUniformPart
{
    /// <summary>The slice of the uniform arena, with entering its access scope.</summary>
    Arena,
    /// <summary>The uniform bytes read at the draw call (CopyUniforms of both stages).</summary>
    Copy,
    /// <summary>The id of the default uniform buffers' bytes (the uniform reuse), with leaving the arena's scope.</summary>
    Default,
}

/// <summary>What <see cref="DrawStage.Command"/> is made of, in the order it runs.</summary>
internal enum DrawCommandPart
{
    /// <summary>The pooled command.</summary>
    Rent,
    /// <summary>The programs and the copy of the context's state (DrawState).</summary>
    State,
    /// <summary>The uniform buffer addresses, the indices and the visibility test.</summary>
    Addresses,
    /// <summary>The vertex and fragment textures.</summary>
    Textures,
    /// <summary>The vertex streams.</summary>
    Streams,
    /// <summary>A draw of a scene held behind a display release is kept for its kick.</summary>
    Held,
}

/// <summary>
/// Times the steps of one draw call; made by <see cref="DrawStageStats.Begin"/> and passed down by reference. The
/// default value times nothing.
/// </summary>
internal struct DrawStageTimer
{
    private long _last;
    private long _lastPart;
    private readonly bool _precomputed;

    internal DrawStageTimer(long start, bool precomputed)
    {
        _last = start;
        _lastPart = start;
        _precomputed = precomputed;
    }

    /// <summary>The time since the previous part (or the start) was <paramref name="part"/> of the state stage, which still
    /// ends at its own <see cref="End"/> with all of it.</summary>
    public void EndPart(DrawStatePart part)
    {
        if (_last == 0)
        {
            return;
        }

        long now = Stopwatch.GetTimestamp();
        DrawStageStats.AddPart(part, now - _lastPart);
        _lastPart = now;
    }

    /// <summary>A part of the uniforms stage.</summary>
    public void EndPart(DrawUniformPart part)
    {
    }

    /// <summary>A part of the command stage.</summary>
    public void EndPart(DrawCommandPart part)
    {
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
    internal const int Sample = 17, Stages = (int)DrawStage.Queue + 1, StateParts = (int)DrawStatePart.Tables + 1;

    /// <summary>Per kind (immediate, precomputed): the calls, the timed calls, then the ticks of every stage.</summary>
    private const int Row = 2 + Stages;

    /// <summary>Not readonly: tests switch it.</summary>
    internal static bool Enabled { get; set; } = Environment.GetEnvironmentVariable(EnvVars.DrawStages) != "0";

    private static readonly long[] s_counters = new long[2 * Row];
    private static readonly object s_windowLock = new();
    private static long[] s_last = new long[2 * Row];
    private static long s_lastFrames;

    /// <summary>Ticks of each <see cref="DrawStatePart"/> in the timed precomputed draws.</summary>
    private static readonly long[] s_parts = new long[StateParts];
    private static long[] s_lastParts = new long[StateParts];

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

    internal static void AddPart(DrawStatePart part, long ticks, bool precomputed = true) => Interlocked.Add(ref s_parts[(int)part], ticks);

    internal static void AddPart(DrawUniformPart part, long ticks, bool precomputed)
    {
    }

    internal static void AddPart(DrawCommandPart part, long ticks, bool precomputed)
    {
    }

    /// <summary>The report's line for the frames since the previous call (<paramref name="frames"/>: presented so far).</summary>
    public static string Line(long frames)
    {
        lock (s_windowLock)
        {
            long[] now = [.. s_counters];
            long[] parts = [.. s_parts];
            string line = Format(now, s_last, frames - s_lastFrames, Enabled, parts, s_lastParts);
            s_last = now;
            s_lastParts = parts;
            s_lastFrames = frames;
            return line;
        }
    }

    internal static string Format(long[] now, long[] last, long frames, bool enabled, long[]? parts = null, long[]? lastParts = null)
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
                if (stage == (int)DrawStage.State && row == Row)
                {
                    stages.Append(Parts(microseconds, toMicroseconds));
                }
            }

            return $"{name} {perFrame:F0} calls/frame, {total:F2} us each = {total * perFrame / 1000:F3} ms/frame (us: {stages})";
        }

        // the state stage of the precomputed draws, when its parts were timed
        string Parts(double state, double toMicroseconds)
        {
            if (parts == null || lastParts == null || parts.AsSpan().SequenceEqual(lastParts))
            {
                return "";
            }

            double context = Part(DrawStatePart.Context), programs = Part(DrawStatePart.Programs), tables = Part(DrawStatePart.Tables);
            double checks = Math.Max(state - context - programs - tables, 0);
            return $" [context {context:F2}, programs {programs:F2}, tables {tables:F2}, checks {checks:F2}]";

            double Part(DrawStatePart part) => (parts[(int)part] - lastParts[(int)part]) * toMicroseconds;
        }
    }
}
