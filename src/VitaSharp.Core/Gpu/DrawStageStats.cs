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

/// <summary>What <see cref="DrawStage.State"/> is made of, in the order it runs; the rest of the stage is the checks
/// before the command.</summary>
internal enum DrawStatePart
{
    /// <summary>The context's state that guest code wrote.</summary>
    Context,
    /// <summary>The programs of the two states and of the draw, found by handle. Precomputed draws only: sceGxmDraw's
    /// programs are the context's, resolved with its state.</summary>
    Programs,
    /// <summary>The states' uniform buffer and texture tables (and a precomputed draw's streams), read from guest
    /// memory.</summary>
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
        if (_last != 0)
        {
            DrawStageStats.AddPart(part, Lap(), _precomputed);
        }
    }

    /// <summary>A part of the uniforms stage.</summary>
    public void EndPart(DrawUniformPart part)
    {
        if (_last != 0)
        {
            DrawStageStats.AddPart(part, Lap(), _precomputed);
        }
    }

    /// <summary>A part of the command stage.</summary>
    public void EndPart(DrawCommandPart part)
    {
        if (_last != 0)
        {
            DrawStageStats.AddPart(part, Lap(), _precomputed);
        }
    }

    /// <summary>The ticks since the previous part, or since the start of the stage.</summary>
    private long Lap()
    {
        long now = Stopwatch.GetTimestamp();
        long ticks = now - _lastPart;
        _lastPart = now;
        return ticks;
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
        _lastPart = now;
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

    /// <summary>The parts of a kind of draw, one after the other: state, uniforms, command.</summary>
    private const int StateParts = (int)DrawStatePart.Tables + 1, UniformParts = (int)DrawUniformPart.Default + 1,
        CommandParts = (int)DrawCommandPart.Held + 1, FirstUniformPart = StateParts,
        FirstCommandPart = FirstUniformPart + UniformParts, PartRow = FirstCommandPart + CommandParts;

    /// <summary>Per kind (immediate, precomputed): the calls, the timed calls, then the ticks of every stage.</summary>
    private const int Row = 2 + Stages;

    /// <summary>Not readonly: tests switch it.</summary>
    internal static bool Enabled { get; set; } = Environment.GetEnvironmentVariable(EnvVars.DrawStages) != "0";

    private static readonly long[] s_counters = new long[2 * Row];
    private static readonly object s_windowLock = new();
    private static long[] s_last = new long[2 * Row];
    private static long s_lastFrames;
    private static long s_lastArenaLocks, s_lastDrawPoolTakes;

    /// <summary>Per kind: the ticks of every part of the stages in the timed draws.</summary>
    private static readonly long[] s_parts = new long[2 * PartRow];
    private static long[] s_lastParts = new long[2 * PartRow];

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

    internal static void AddPart(DrawStatePart part, long ticks, bool precomputed = true) => AddPartAt((int)part, ticks, precomputed);

    internal static void AddPart(DrawUniformPart part, long ticks, bool precomputed) =>
        AddPartAt(FirstUniformPart + (int)part, ticks, precomputed);

    internal static void AddPart(DrawCommandPart part, long ticks, bool precomputed) =>
        AddPartAt(FirstCommandPart + (int)part, ticks, precomputed);

    private static void AddPartAt(int slot, long ticks, bool precomputed) =>
        Interlocked.Add(ref s_parts[(precomputed ? PartRow : 0) + slot], ticks);

    /// <summary>The report's line for the frames since the previous call (<paramref name="frames"/>: presented so far).
    /// <paramref name="withBatches"/>: with the uniform arena locks and draw pool takes a frame (the session report; the
    /// counters are the process's, so the tests of the timed stages leave them out).</summary>
    public static string Line(long frames, bool withBatches = false)
    {
        lock (s_windowLock)
        {
            long[] now = [.. s_counters];
            long[] parts = [.. s_parts];
            long arenaLocks = UniformArena.RentLocks, drawPoolTakes = GpuQueue.DrawPoolTakesTotal;
            string line = Format(now, s_last, frames - s_lastFrames, Enabled, parts, s_lastParts,
                withBatches ? arenaLocks - s_lastArenaLocks : -1, withBatches ? drawPoolTakes - s_lastDrawPoolTakes : -1);
            s_lastArenaLocks = arenaLocks;
            s_lastDrawPoolTakes = drawPoolTakes;
            s_last = now;
            s_lastParts = parts;
            s_lastFrames = frames;
            return line;
        }
    }

    /// <param name="arenaLocks">Uniform arena locks the renting threads took in the window (-1: not shown).</param>
    /// <param name="drawPoolTakes">Takes from the GPU queue's returned draws in the window (-1: not shown).</param>
    internal static string Format(long[] now, long[] last, long frames, bool enabled, long[]? parts = null, long[]? lastParts = null,
        long arenaLocks = -1, long drawPoolTakes = -1)
    {
        if (!enabled)
        {
            return $"PERF draw body: not timed ({EnvVars.DrawStages}=0)";
        }

        return $"PERF draw body (game threads, last {frames} frames, timed 1 in {Sample}): "
            + $"{Kind("sceGxmDraw", 0)}; {Kind("sceGxmDrawPrecomputed", Row)}{Batches()}";

        // the per-draw costs the batches remove: uniform arena locks and takes from the queue of returned draws
        string Batches()
        {
            if (arenaLocks < 0 || drawPoolTakes < 0)
            {
                return "";
            }

            double perFrame = 1.0 / Math.Max(frames, 1);
            return string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"; arena locks {arenaLocks * perFrame:F1}/frame, draw pool takes {drawPoolTakes * perFrame:F1}/frame");
        }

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
                stages.Append(Parts((DrawStage)stage, microseconds, toMicroseconds, precomputed: row == Row));
            }

            return $"{name} {perFrame:F0} calls/frame, {total:F2} us each = {total * perFrame / 1000:F3} ms/frame (us: {stages})";
        }

        // what a stage is made of, when its parts were timed
        string Parts(DrawStage stage, double total, double toMicroseconds, bool precomputed)
        {
            int first, count;
            switch (stage)
            {
                case DrawStage.State:
                    (first, count) = (0, StateParts);
                    break;
                case DrawStage.Uniforms:
                    (first, count) = (FirstUniformPart, UniformParts);
                    break;
                case DrawStage.Command:
                    (first, count) = (FirstCommandPart, CommandParts);
                    break;
                default:
                    return "";
            }

            first += precomputed ? PartRow : 0;
            if (parts == null || lastParts == null || parts.AsSpan(first, count).SequenceEqual(lastParts.AsSpan(first, count)))
            {
                return "";
            }

            var text = new System.Text.StringBuilder(" [");
            double sum = 0;
            for (int part = 0; part < count; part++)
            {
                // sceGxmDraw has no programs part: they are resolved with the context's state
                if (stage == DrawStage.State && part == (int)DrawStatePart.Programs && !precomputed)
                {
                    continue;
                }

                double microseconds = (parts[first + part] - lastParts[first + part]) * toMicroseconds;
                sum += microseconds;
                string name = stage switch
                {
                    DrawStage.State => ((DrawStatePart)part).ToString().ToLowerInvariant(),
                    DrawStage.Uniforms => ((DrawUniformPart)part).ToString().ToLowerInvariant(),
                    _ => (DrawCommandPart)part == DrawCommandPart.State ? "drawstate" : ((DrawCommandPart)part).ToString().ToLowerInvariant(),
                };
                text.Append(text.Length == 2 ? "" : ", ").Append(name).Append($" {microseconds:F2}");
            }

            if (stage == DrawStage.State)
            {
                text.Append($", checks {Math.Max(total - sum, 0):F2}");
            }

            return text.Append(']').ToString();
        }
    }
}
