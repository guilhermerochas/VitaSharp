using System.Diagnostics;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;

namespace VitaSharp.Core.Gpu;

/// <summary>
/// PERF draw copies: what the copies behind a scene's draws cost, by the thread that makes them. A game's thread makes
/// them when it ends a scene whose draws the GPU worker could not run yet (held behind a display release,
/// Gxm.SnapshotHeldDraws): the bound uniform buffers and the geometry, under the hold's lock. For every other scene
/// the GPU worker copies the uniform buffers right before each draw. Counters only: nothing is allocated, and the
/// worker's time is sampled (one draw in <see cref="WorkerSample"/>).
/// </summary>
public static class DrawCopyStats
{
    /// <summary>The uniform copies' paths: <see cref="Copied"/> and the others are indexed by them. HeldWorker: the
    /// chunks of a held scene's kick the GPU worker copied while it waited (<see cref="HeldKickShare"/>).</summary>
    public const int HeldKick = 0, Worker = 1, HeldWorker = 2;

    internal const int WorkerSample = 8;

    /// <summary>Uniform bytes by path: copied from guest memory, zeroed after a shorter copy, read from the block of an
    /// earlier draw instead.</summary>
    public static readonly long[] Copied = new long[3], Zeroed = new long[3], Reused = new long[3], UniformTicks = new long[3];

    /// <summary>Held scenes' kicks: Stopwatch ticks from the hold's lock taken to the copies done (the kick's wall time,
    /// both paths), and of the shared kicks (<see cref="HeldKickShare"/>) the chunks and the ones the worker copied.</summary>
    public static long HeldKickTicks, HeldChunks, HeldWorkerChunks;

    /// <summary>Shared kicks: Stopwatch ticks the game's thread waited for chunks the worker was still copying.</summary>
    public static long HeldGuestWaitTicks;

    /// <summary>Game threads, at a scene's end: scenes, kicks of held scenes, and Stopwatch ticks of the whole scene end,
    /// of waiting for the hold's lock, of finding the geometry ranges (index scan) and copying them, and of the
    /// dirty-page sweep.</summary>
    public static long SceneEnds, HeldKicks, SceneEndTicks, LockTicks, RangeTicks, GeometryTicks, GeometryBytes, SweepTicks;

    /// <summary>Stages whose program reads a split slot that was left without data after the draw's copies: always 0; the
    /// renderer binds zeros there, so a model drawn like that is missing from the picture. Total, not per window: one is
    /// a bug.</summary>
    public static long MissingSplits;

    private static int s_workerDraws;

    /// <summary>GPU worker: the start of a draw's uniform copy when this draw is one of the timed ones, else 0.</summary>
    internal static long BeginWorker() => ++s_workerDraws % WorkerSample == 0 ? Stopwatch.GetTimestamp() : 0;

    internal static void EndWorker(long start)
    {
        if (start != 0)
        {
            UniformTicks[Worker] += (Stopwatch.GetTimestamp() - start) * WorkerSample;
        }
    }

    /// <summary>After a draw's uniform copies, on the thread that made them: counts its stages with an empty split slot.</summary>
    internal static void CountMissingSplits(DrawCommand draw)
    {
        CountMissingSplits(draw, draw.VertexProgram.Info, 0);
        if (draw.FragmentProgram.Info is { } fragmentInfo)
        {
            CountMissingSplits(draw, fragmentInfo, 2);
        }
    }

    private static void CountMissingSplits(DrawCommand draw, GxmProgramInfo info, int stage)
    {
        foreach (UniformBufferSlot slot in info.UniformSlots)
        {
            if (slot.IsSplit && draw.SplitChunks[stage + slot.Split] == null)
            {
                Interlocked.Increment(ref MissingSplits);
                return;
            }
        }
    }

    private static readonly object s_windowLock = new();
    private static long[] s_last = new long[16];
    private static long s_lastFrames;
    private static long[] s_lastHeld = new long[5];

    private static long[] Read() =>
    [
        SceneEnds, HeldKicks, SceneEndTicks, LockTicks, RangeTicks, GeometryTicks, GeometryBytes, SweepTicks,
        UniformTicks[HeldKick], Copied[HeldKick], Zeroed[HeldKick], Reused[HeldKick],
        UniformTicks[Worker], Copied[Worker], Zeroed[Worker], Reused[Worker],
    ];

    /// <summary>The report's line for the frames since the previous call (<paramref name="frames"/>: presented so far).</summary>
    public static string Line(long frames)
    {
        lock (s_windowLock)
        {
            long[] now = Read();
            long window = frames - s_lastFrames;
            long[] held = [HeldKickTicks, HeldChunks, HeldWorkerChunks, Copied[HeldWorker], HeldGuestWaitTicks];
            string line = Format(now, s_last, window) + HeldKickText(held, s_lastHeld, window) + MissingSplitsText(Interlocked.Read(ref MissingSplits));
            s_last = now;
            s_lastHeld = held;
            s_lastFrames = frames;
            return line;
        }
    }

    /// <summary>The held kicks' part: <paramref name="now"/> and <paramref name="last"/> hold the kick ticks, the shared
    /// kicks' chunks, the worker's chunks, the worker's uniform bytes and the ticks the game's thread waited for the
    /// worker's chunks (on the phone the worker may run on a little core).</summary>
    internal static string HeldKickText(long[] now, long[] last, long frames)
    {
        double n = Math.Max(frames, 1);
        double wallMs = (now[0] - last[0]) * 1000.0 / Stopwatch.Frequency / n;
        double workerKb = (now[3] - last[3]) / 1024.0 / n;
        double waitMs = (now[4] - last[4]) * 1000.0 / Stopwatch.Frequency / n;
        return $"; held kick: {now[2] - last[2]} of {now[1] - last[1]} chunks by the worker ({workerKb:F0} KB a frame), kick wall {wallMs:F3} ms, game thread waited for the worker {waitMs:F3} ms";
    }

    internal static string MissingSplitsText(long stages) => $"; large uniform buffers left without data since the start: {stages} (0 expected)";

    internal static string Format(long[] now, long[] last, long frames)
    {
        double n = Math.Max(frames, 1);
        double Ms(int index) => (now[index] - last[index]) * 1000.0 / Stopwatch.Frequency / n;
        double Kb(int index) => (now[index] - last[index]) / 1024.0 / n;
        double Count(int index) => (now[index] - last[index]) / n;
        return $"PERF draw copies (last {frames} frames, per frame): game thread at scene ends {Count(0):F2} scenes {Ms(2):F3} ms: "
            + $"{Count(1):F2} held kicks, waited for the hold's lock {Ms(3):F3} ms, uniforms {Ms(8):F3} ms (copied {Kb(9):F0} KB, zeroed {Kb(10):F0} KB, reused {Kb(11):F0} KB), "
            + $"geometry ranges {Ms(4):F3} ms, geometry copy {Ms(5):F3} ms ({Kb(6):F0} KB), memory sweep {Ms(7):F3} ms; "
            + $"GPU worker: uniforms {Ms(12):F3} ms (copied {Kb(13):F0} KB, zeroed {Kb(14):F0} KB, reused {Kb(15):F0} KB)";
    }
}
