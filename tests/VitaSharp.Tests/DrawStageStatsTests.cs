using System.Diagnostics;
using VitaSharp.Core.Gpu;

namespace VitaSharp.Tests;

/// <summary>"PERF draw body" (<see cref="DrawStageStats"/>). In the collection of every test that draws: the counters are
/// the process's. No time is asserted: the ticks are the test's.</summary>
[Collection("guest")]
public sealed class DrawStageStatsTests : IDisposable
{
    private const int Calls = 0;
    private const int Timed = 1;
    private const int FirstStage = 2;
    private const int Row = FirstStage + DrawStageStats.Stages;

    private readonly bool _enabled = DrawStageStats.Enabled;

    public DrawStageStatsTests()
    {
        DrawStageStats.Enabled = true;
        DrawStageStats.Line(0); // a window of this test's own
    }

    public void Dispose()
    {
        DrawStageStats.Enabled = _enabled;
        DrawStageStats.Line(0);
    }

    private static long Milliseconds(long count) => Stopwatch.Frequency / 1000 * count;

    private static string Kind(string name, int perFrame, double state, double queue)
    {
        double total = state + queue;
        return $"{name} {perFrame} calls/frame, {total:F2} us each = {total * perFrame / 1000:F3} ms/frame "
            + $"(us: state {state:F2}, uniforms {0.0:F2}, command {0.0:F2}, prefetch {0.0:F2}, queue {queue:F2})";
    }

    private static void Draws(bool precomputed, int count)
    {
        for (int i = 0; i < count; i++)
        {
            DrawStageStats.Begin(precomputed);
        }
    }

    /// <summary>Neighbour: the time of the timed calls stands for all of them, each kind with its own.</summary>
    [Fact]
    public void TheTimedCallsStandForAllOfTheirKind()
    {
        Draws(precomputed: false, 2 * DrawStageStats.Sample);
        Draws(precomputed: true, 4 * DrawStageStats.Sample);
        DrawStageStats.Add(false, DrawStage.State, Milliseconds(2));
        DrawStageStats.Add(true, DrawStage.Queue, Milliseconds(8));

        string line = DrawStageStats.Line(2);

        Assert.Equal($"PERF draw body (game threads, last 2 frames, timed 1 in {DrawStageStats.Sample}): "
            + $"{Kind("sceGxmDraw", DrawStageStats.Sample, 1000, 0)}; {Kind("sceGxmDrawPrecomputed", 2 * DrawStageStats.Sample, 0, 2000)}", line);
    }

    /// <summary>Neighbour: a window holds only what came after the one before, and an empty one divides by nothing.</summary>
    [Fact]
    public void EachLineStartsANewWindow()
    {
        Draws(precomputed: false, DrawStageStats.Sample);
        DrawStageStats.Add(false, DrawStage.State, Milliseconds(1));
        DrawStageStats.Line(10);

        string empty = DrawStageStats.Line(10);

        Assert.Equal($"PERF draw body (game threads, last 0 frames, timed 1 in {DrawStageStats.Sample}): "
            + $"{Kind("sceGxmDraw", 0, 0, 0)}; {Kind("sceGxmDrawPrecomputed", 0, 0, 0)}", empty);
        Draws(precomputed: false, DrawStageStats.Sample);
        DrawStageStats.Add(false, DrawStage.State, Milliseconds(3));
        Assert.Contains(Kind("sceGxmDraw", DrawStageStats.Sample, 3000, 0), DrawStageStats.Line(11));
    }

    /// <summary>Fails without the change: the line said the time of a draw call by stage only, not what the state, the
    /// uniforms and the command stages are made of, for each kind of draw.</summary>
    [Fact]
    public void EveryStageSaysItsPartsForEachKindOfDraw()
    {
        Draws(precomputed: false, DrawStageStats.Sample);
        Draws(precomputed: true, DrawStageStats.Sample);
        foreach (bool precomputed in new[] { false, true })
        {
            long unit = Milliseconds(precomputed ? 2 : 1);
            DrawStageStats.Add(precomputed, DrawStage.State, 10 * unit);
            DrawStageStats.Add(precomputed, DrawStage.Uniforms, 6 * unit);
            DrawStageStats.Add(precomputed, DrawStage.Command, 21 * unit);
            DrawStageStats.AddPart(DrawStatePart.Context, 1 * unit, precomputed);
            if (precomputed)
            {
                DrawStageStats.AddPart(DrawStatePart.Programs, 2 * unit, precomputed);
            }

            DrawStageStats.AddPart(DrawStatePart.Tables, 3 * unit, precomputed);
            DrawStageStats.AddPart(DrawUniformPart.Arena, 1 * unit, precomputed);
            DrawStageStats.AddPart(DrawUniformPart.Copy, 2 * unit, precomputed);
            DrawStageStats.AddPart(DrawUniformPart.Default, 3 * unit, precomputed);
            DrawStageStats.AddPart(DrawCommandPart.Rent, 1 * unit, precomputed);
            DrawStageStats.AddPart(DrawCommandPart.State, 2 * unit, precomputed);
            DrawStageStats.AddPart(DrawCommandPart.Addresses, 3 * unit, precomputed);
            DrawStageStats.AddPart(DrawCommandPart.Textures, 4 * unit, precomputed);
            DrawStageStats.AddPart(DrawCommandPart.Streams, 5 * unit, precomputed);
            DrawStageStats.AddPart(DrawCommandPart.Held, 6 * unit, precomputed);
        }

        string line = DrawStageStats.Line(1);

        int calls = DrawStageStats.Sample;
        Assert.Equal($"PERF draw body (game threads, last 1 frames, timed 1 in {calls}): "
            + $"sceGxmDraw {calls} calls/frame, {37000.0:F2} us each = {37000.0 * calls / 1000:F3} ms/frame "
            + $"(us: state {10000.0:F2} [context {1000.0:F2}, tables {3000.0:F2}, checks {6000.0:F2}], "
            + $"uniforms {6000.0:F2} [arena {1000.0:F2}, copy {2000.0:F2}, default {3000.0:F2}], "
            + $"command {21000.0:F2} [rent {1000.0:F2}, drawstate {2000.0:F2}, addresses {3000.0:F2}, textures {4000.0:F2}, streams {5000.0:F2}, held {6000.0:F2}], "
            + $"prefetch {0.0:F2}, queue {0.0:F2}); "
            + $"sceGxmDrawPrecomputed {calls} calls/frame, {74000.0:F2} us each = {74000.0 * calls / 1000:F3} ms/frame "
            + $"(us: state {20000.0:F2} [context {2000.0:F2}, programs {4000.0:F2}, tables {6000.0:F2}, checks {8000.0:F2}], "
            + $"uniforms {12000.0:F2} [arena {2000.0:F2}, copy {4000.0:F2}, default {6000.0:F2}], "
            + $"command {42000.0:F2} [rent {2000.0:F2}, drawstate {4000.0:F2}, addresses {6000.0:F2}, textures {8000.0:F2}, streams {10000.0:F2}, held {12000.0:F2}], "
            + $"prefetch {0.0:F2}, queue {0.0:F2})", line);
    }

    /// <summary>Fails without the fix: calls of which none was timed (fewer than one sample) were said to cost 0.00 us.</summary>
    [Fact]
    public void CallsThatWereNotTimedAreNotSaidToBeFree()
    {
        long[] last = new long[2 * Row];
        long[] now = new long[2 * Row];
        now[Calls] = 5;

        string line = DrawStageStats.Format(now, last, 1, enabled: true);

        Assert.Contains("sceGxmDraw 5 calls/frame, none timed;", line);
        Assert.Contains(Kind("sceGxmDrawPrecomputed", 0, 0, 0), line); // no calls: zero is the truth
        now[Timed] = 1;
        now[FirstStage] = Milliseconds(1);
        Assert.Contains(Kind("sceGxmDraw", 5, 1000, 0), DrawStageStats.Format(now, last, 1, enabled: true));
    }

    /// <summary>Neighbour: one call in <see cref="DrawStageStats.Sample"/> is timed, the others add no time, and none of
    /// them makes garbage.</summary>
    [Fact]
    public void AnUntimedCallAddsNoTimeAndNoCallAllocates()
    {
        DrawStageTimer untimed = default;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100 * DrawStageStats.Sample; i++)
        {
            untimed.End(DrawStage.State);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Contains(Kind("sceGxmDraw", 0, 0, 0), DrawStageStats.Line(1));

        before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100 * DrawStageStats.Sample; i++)
        {
            DrawStageTimer timer = DrawStageStats.Begin(precomputed: true);
            timer.End(DrawStage.State);
            timer.End(DrawStage.Queue);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Contains($"sceGxmDrawPrecomputed {100 * DrawStageStats.Sample} calls/frame", DrawStageStats.Line(2));
    }

    /// <summary>The state stage of the precomputed draws says what it is made of, for the calls of its own window; the total
    /// does not count the parts again, and what no part timed is the checks.</summary>
    [Fact]
    public void TheStateOfAPrecomputedDrawIsSplit()
    {
        Draws(precomputed: true, 2 * DrawStageStats.Sample);
        DrawStageStats.Add(true, DrawStage.State, Milliseconds(20));
        DrawStageStats.AddPart(DrawStatePart.Context, Milliseconds(2));
        DrawStageStats.AddPart(DrawStatePart.Programs, Milliseconds(4));
        DrawStageStats.AddPart(DrawStatePart.Tables, Milliseconds(6));

        string line = DrawStageStats.Line(1);

        double total = 10000;
        string split = $"state {total:F2} [context {1000.0:F2}, programs {2000.0:F2}, tables {3000.0:F2}, checks {4000.0:F2}], uniforms";
        Assert.Contains($"sceGxmDrawPrecomputed {2 * DrawStageStats.Sample} calls/frame, {total:F2} us each", line);
        Assert.Contains(split, line);
        Assert.Contains(Kind("sceGxmDraw", 0, 0, 0) + ";", line); // the other kind has no parts
        Assert.DoesNotContain("[context", DrawStageStats.Line(2));
    }

    /// <summary>The parts are timed only in the timed calls, leave the stage whole and make no garbage.</summary>
    [Fact]
    public void OnlyATimedCallTimesTheParts()
    {
        DrawStageTimer untimed = default;
        var timed = new DrawStageTimer(Stopwatch.GetTimestamp() - Milliseconds(5), precomputed: true);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            untimed.EndPart(DrawStatePart.Tables);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Draws(precomputed: true, DrawStageStats.Sample);
        Assert.DoesNotContain("[context", DrawStageStats.Line(1));

        Draws(precomputed: true, DrawStageStats.Sample);
        timed.EndPart(DrawStatePart.Context);
        timed.End(DrawStage.State);
        string line = DrawStageStats.Line(2);
        string number = System.Text.RegularExpressions.Regex.Match(line, @"sceGxmDrawPrecomputed .* state (\d+)").Groups[1].Value;
        Assert.True(int.Parse(number, System.Globalization.CultureInfo.InvariantCulture) >= 5000, line); // the part did not shorten the stage
        Assert.Contains("[context", line);
    }

    /// <summary>Neighbour: switched off, a call is neither counted nor timed.</summary>
    [Fact]
    public void SwitchedOffNothingIsCounted()
    {
        DrawStageStats.Enabled = false;
        Draws(precomputed: false, 10 * DrawStageStats.Sample);
        Assert.Contains("not timed (VITASHARP_DRAW_STAGES=0)", DrawStageStats.Line(1));

        DrawStageStats.Enabled = true;
        Assert.Contains(Kind("sceGxmDraw", 0, 0, 0), DrawStageStats.Line(2));
    }

    /// <summary>Neighbour: two threads that draw by turns are one count, and the times they add at once are all there.
    /// (The count of two that draw at the very same moment may miss calls: said in Begin, and not asserted.)</summary>
    [Fact]
    public void TwoThreadsShareTheWindow()
    {
        Draws(precomputed: false, DrawStageStats.Sample);
        var other = new Thread(() => Draws(precomputed: false, DrawStageStats.Sample));
        other.Start();
        other.Join();

        const int Adds = 10_000;
        long ticks = Milliseconds(1) / 1000; // 1 us
        using var start = new Barrier(2);
        void AddTimes()
        {
            start.SignalAndWait();
            for (int i = 0; i < Adds; i++)
            {
                DrawStageStats.Add(false, DrawStage.State, ticks);
            }
        }

        var first = new Thread(AddTimes);
        var second = new Thread(AddTimes);
        first.Start();
        second.Start();
        first.Join();
        second.Join();

        double state = 2.0 * Adds * ticks * (1e6 / Stopwatch.Frequency) / 2;
        Assert.Contains(Kind("sceGxmDraw", 2 * DrawStageStats.Sample, state, 0), DrawStageStats.Line(1));
    }

    /// <summary>The line says how many uniform arena locks and takes from the GPU queue's returned draws the game
    /// threads paid a frame: the per-draw cost the draw batches remove (FIFA 13 on the phone).</summary>
    [Fact]
    public void TheLineSaysTheArenaLocksAndDrawPoolTakesAFrame()
    {
        long[] last = new long[2 * Row];
        long[] now = new long[2 * Row];
        now[Calls] = 840;

        string line = DrawStageStats.Format(now, last, 10, enabled: true, arenaLocks: 25, drawPoolTakes: 3);

        Assert.Contains("arena locks 2.5/frame", line);
        Assert.Contains("draw pool takes 0.3/frame", line);
    }
}
