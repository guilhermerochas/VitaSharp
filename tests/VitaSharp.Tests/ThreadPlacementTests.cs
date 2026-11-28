using VitaSharp.Core.Capture;
using VitaSharp.Mobile.Core.Performance;

namespace VitaSharp.Tests;

/// <summary>
/// The Android thread placement over many steps (Mobile.Core Performance/ThreadPlacement.cs): the planner sees the CPU
/// time each thread used under the previous step's placement, so a simulated phone runs every thread's work (in
/// fast-core units) on the cores it was given. A slow core shows the same work as more CPU time (Helio G99: an A55 has
/// 382/1024 of an A76's capacity), which made two equal threads swap the fast core every second (God of War 2, 28/11:
/// 111 swaps in 115 s).
/// </summary>
public sealed class ThreadPlacementTests
{
    private const int Main = 10;
    private const int Render = 11;
    private const int Gpu = 20;

    // Helio G99 (MT6789): 6 x Cortex-A55 at 2.0 GHz (capacity 382) + 2 x Cortex-A76 at 2.2 GHz (capacity 1024)
    private static CpuTopology HelioG99() => CpuTopology.Build(Enumerable.Range(0, 8).Select(i => i < 6 ? (i, 2_000_000L, 382) : (i, 2_200_000L, 1024)));

    private const double SlowSpeed = 382.0 / 1024.0;

    /// <summary>The CPU time a thread shows for <paramref name="work"/> fast-core time on a placement's cores (a thread
    /// the planner has not placed yet runs where the system put it: counted as a fast core).</summary>
    private static double Measured(double work, Placement placement) =>
        Math.Min(1.0, placement is Placement.NotBig or Placement.Mid ? work / SlowSpeed : work);

    /// <summary>Runs <paramref name="steps"/> planning steps of guest threads with the given work; returns the main
    /// thread of every step and how often each thread's placement changed.</summary>
    private static (List<int> Mains, Dictionary<int, int> Moves) Simulate(ThreadPlacementPlanner planner, int steps, Func<int, (double Main, double Render)> work)
    {
        var placement = new Dictionary<int, Placement>();
        var moves = new Dictionary<int, int>();
        var mains = new List<int>();
        for (int step = 0; step < steps; step++)
        {
            (double mainWork, double renderWork) = work(step);
            ThreadSample[] samples =
            [
                new(Main, ThreadKind.Guest, "main", Measured(mainWork, placement.GetValueOrDefault(Main)), Main),
                new(Render, ThreadKind.Guest, "Render", Measured(renderWork, placement.GetValueOrDefault(Render)), Render),
                new(Gpu, ThreadKind.Gpu, "GPU worker", Measured(0.6, placement.GetValueOrDefault(Gpu)), Gpu),
            ];
            PlacementPlan plan = planner.Plan(samples);
            foreach ((int tid, Placement p) in plan.Placements)
            {
                if (placement.TryGetValue(tid, out Placement before) && before != p)
                {
                    moves[tid] = moves.GetValueOrDefault(tid) + 1;
                }

                placement[tid] = p;
            }

            mains.Add(plan.MainTid);
        }

        return (mains, moves);
    }

    private static int Changes(List<int> mains) => mains.Zip(mains.Skip(1)).Count(pair => pair.First != pair.Second);

    [Theory]
    [InlineData(0.3)]
    [InlineData(0.4)]
    [InlineData(0.5)]
    [InlineData(0.8)]
    public void TwoEqualThreadsDoNotSwapTheFastCore(double work)
    {
        // main and Render do the same work; the one on the slow cores shows 2-2.7x its CPU time. Before the fix the
        // planner swapped them at every step (100 steps: 99 changes)
        var planner = new ThreadPlacementPlanner(HelioG99());
        (List<int> mains, Dictionary<int, int> moves) = Simulate(planner, 100, _ => (work, work));
        Assert.Equal(0, Changes(mains));
        Assert.Equal(Main, mains[^1]);
        Assert.Equal(0, moves.GetValueOrDefault(Main));
        Assert.Equal(0, moves.GetValueOrDefault(Render));
        Assert.Equal(0, moves.GetValueOrDefault(Gpu));
    }

    [Fact]
    public void TheRawRuleStillSwapsEqualThreads()
    {
        // VITASHARP_ANDROID_PLACEMENT=raw keeps the old rule for an A/B on the phone: it is what flapped
        var planner = new ThreadPlacementPlanner(HelioG99(), policy: PlacementPolicy.Raw);
        (List<int> mains, _) = Simulate(planner, 20, _ => (0.5, 0.5));
        Assert.True(Changes(mains) >= 10, $"{Changes(mains)} changes");
    }

    [Fact]
    public void AThreadReallyBusierTakesTheFastCoreOnce()
    {
        // after 5 steps the game's main work moves to Render (saturating its slow core) while 'main' only waits: Render
        // takes over once, after the confirmation and the minimum dwell since the first choice, and keeps it
        var planner = new ThreadPlacementPlanner(HelioG99());
        (List<int> mains, Dictionary<int, int> moves) = Simulate(planner, 100, step => step < 5 ? (0.6, 0.2) : (0.1, 0.9));
        Assert.Equal(1, Changes(mains));
        Assert.Equal(Render, mains[^1]);
        int changedAt = mains.IndexOf(Render);
        Assert.InRange(changedAt, 5 + ThreadPlacementPlanner.ConfirmSteps - 1, 5 + ThreadPlacementPlanner.MinDwellSteps + ThreadPlacementPlanner.ConfirmSteps);
        Assert.Equal(1, moves[Main]);
        Assert.Equal(1, moves[Render]);
        Assert.Equal(1, planner.MainChanges);
        Assert.Equal(1, planner.MovesOf(Render));
    }

    [Fact]
    public void ALoadThatChangesForRealMovesTheMainThreadOnce()
    {
        // 40 steps with the work on 'main', then 60 with it on Render (a game that hands its frame to another thread)
        var planner = new ThreadPlacementPlanner(HelioG99());
        (List<int> mains, _) = Simulate(planner, 100, step => step < 40 ? (0.8, 0.1) : (0.1, 0.9));
        Assert.Equal(1, Changes(mains));
        Assert.All(mains.Take(40), m => Assert.Equal(Main, m));
        int changedAt = mains.IndexOf(Render);
        Assert.InRange(changedAt, 40 + ThreadPlacementPlanner.ConfirmSteps - 1, 40 + ThreadPlacementPlanner.ConfirmSteps + 1);
        Assert.All(mains.Skip(changedAt), m => Assert.Equal(Render, m));
    }

    [Fact]
    public void AShortSpikeDoesNotMoveTheMainThread()
    {
        // Render saturates its slow core for fewer steps than the confirmation (a loading burst): no change
        var planner = new ThreadPlacementPlanner(HelioG99());
        int spikeSteps = ThreadPlacementPlanner.ConfirmSteps - 1;
        (List<int> mains, _) = Simulate(planner, 60, step => step >= 20 && step < 20 + spikeSteps ? (0.1, 0.9) : (0.6, 0.2));
        Assert.Equal(0, Changes(mains));
    }

    [Fact]
    public void TheMainThreadKeepsItsPlaceForTheMinimumDwell()
    {
        // the work moves to Render, then back to 'main' soon after Render took over: the second change waits for the dwell
        var planner = new ThreadPlacementPlanner(HelioG99());
        (List<int> mains, _) = Simulate(planner, 60, step => step < 5 ? (0.6, 0.2) : step < 12 ? (0.1, 0.9) : (0.9, 0.1));
        int first = mains.IndexOf(Render);
        int back = mains.FindIndex(first, m => m == Main);
        Assert.True(first >= 0 && back > first, string.Join(",", mains));
        Assert.True(back - first >= ThreadPlacementPlanner.MinDwellSteps, $"{first} -> {back}");
        Assert.Equal(2, Changes(mains));
    }

    [Fact]
    public void TheMainThreadEndingChoosesAnotherAtOnce()
    {
        var planner = new ThreadPlacementPlanner(HelioG99());
        Assert.Equal(Main, planner.Plan([new(Main, ThreadKind.Guest, "main", 0.8, Main), new(Render, ThreadKind.Guest, "Render", 0.3, Render)]).MainTid);
        Assert.Equal(Render, planner.Plan([new(Render, ThreadKind.Guest, "Render", 0.3, Render)]).MainTid);
        Assert.Equal(0, planner.MainChanges); // not a swap between two living threads
        Assert.Equal(0, planner.MovesOf(Main)); // forgotten
    }

    [Fact]
    public void SpeedComesFromTheCapacityOrTheFrequency()
    {
        var planner = new ThreadPlacementPlanner(HelioG99());
        Assert.Equal(382.0 / 1024.0, planner.SpeedOf(planner.Topology.Clusters[0]), 6);
        Assert.Equal(1.0, planner.SpeedOf(planner.Topology.Big!), 6);
        // no cpu_capacity: the maximum frequencies (A53 1.8 GHz, A73 2.4 GHz)
        var byFrequency = new ThreadPlacementPlanner(CpuTopology.Build(Enumerable.Range(0, 8).Select(i => i < 4 ? (i, 1_800_000L, 0) : (i, 2_400_000L, 0))));
        Assert.Equal(0.75, byFrequency.SpeedOf(byFrequency.Topology.Clusters[0]), 6);
    }

    [Fact]
    public void ShareLetsBusyGuestsBeyondTheFastCoresUseEveryCore()
    {
        // main + GPU worker fill both A76; Render is busy too: on every core (EAS may give it idle A76 time) with share,
        // on the slow cores with fit
        ThreadSample[] threads = [new(Main, ThreadKind.Guest, "main", 0.8, Main), new(Render, ThreadKind.Guest, "Render", 0.7, Render),
            new(12, ThreadKind.Guest, "audio", 0.05, 12), new(Gpu, ThreadKind.Gpu, "GPU worker", 0.6, Gpu)];
        PlacementPlan share = new ThreadPlacementPlanner(HelioG99(), policy: PlacementPolicy.Share).Plan(threads);
        Assert.Equal(Placement.Big, share.Placements[Main]);
        Assert.Equal(Placement.Big, share.Placements[Gpu]);
        Assert.Equal(Placement.All, share.Placements[Render]);
        Assert.Equal(Placement.NotBig, share.Placements[12]);
        Assert.DoesNotContain(Render, share.HotTids);
        PlacementPlan fit = new ThreadPlacementPlanner(HelioG99()).Plan(threads);
        Assert.Equal(Placement.NotBig, fit.Placements[Render]);
    }

    [Fact]
    public void SystemLeavesTheHotThreadsToTheScheduler()
    {
        ThreadSample[] threads = [new(Main, ThreadKind.Guest, "main", 0.8, Main), new(Render, ThreadKind.Guest, "Render", 0.7, Render),
            new(12, ThreadKind.Guest, "audio", 0.05, 12), new(Gpu, ThreadKind.Gpu, "GPU worker", 0.6, Gpu),
            new(30, ThreadKind.JitWorker, "JIT worker", 0.2, 30), new(40, ThreadKind.ShaderWorker, "Shader worker", 0.1, 40)];
        PlacementPlan plan = new ThreadPlacementPlanner(HelioG99(), policy: PlacementPolicy.System).Plan(threads);
        Assert.Equal(Placement.All, plan.Placements[Main]);
        Assert.Equal(Placement.All, plan.Placements[Gpu]);
        Assert.Equal(Placement.All, plan.Placements[Render]);
        Assert.Equal([Main, Gpu], plan.HotTids); // still the ADPF session's threads
        Assert.Equal(Placement.NotBig, plan.Placements[12]);
        Assert.Equal(Placement.NotBig, plan.Placements[30]);
        Assert.Equal(Placement.All, plan.Placements[40]); // the hot threads use 1.4 fast cores of 2: idle enough
    }

    [Theory]
    [InlineData(null, PlacementPolicy.System)]
    [InlineData("", PlacementPolicy.System)]
    [InlineData("fit", PlacementPolicy.Fit)]
    [InlineData(" Share ", PlacementPolicy.Share)]
    [InlineData("system", PlacementPolicy.System)]
    [InlineData("raw", PlacementPolicy.Raw)]
    [InlineData("whatever", PlacementPolicy.System)]
    public void PolicyIsParsed(string? value, PlacementPolicy expected) => Assert.Equal(expected, ThreadPlacementPlanner.ParsePolicy(value));

    [Fact]
    public void TheCaptureReportShowsCoresAndMovesDuringTheRecording()
    {
        // F8: context.txt at the start and the stop; report.txt shows each thread's cores and the moves in between
        List<string> start =
        [
            CpuPlacementReport.PlanLine("0-5 @2.0GHz cap 382, 6-7 @2.2GHz cap 1024", "raw", 4),
            CpuPlacementReport.ThreadLine(Main, "main", "guest", "6-7", 3, true, 0.5),
            CpuPlacementReport.ThreadLine(Render, "Ren|der", "guest", "0-5", 3, false, 0.4),
        ];
        List<string> stop =
        [
            "where: game in front",
            CpuPlacementReport.PlanLine("0-5 @2.0GHz cap 382, 6-7 @2.2GHz cap 1024", "raw", 14),
            CpuPlacementReport.ThreadLine(Main, "main", "guest", "0-5", 13, false, 0.37),
            CpuPlacementReport.ThreadLine(Render, "Ren|der", "guest", "6-7", 13, true, 0.5),
            CpuPlacementReport.ThreadLine(Gpu, "GPU worker", "gpu", "6-7", 0, false, 0.6),
        ];
        List<string> lines = CpuPlacementReport.Section(start, stop);
        Assert.StartsWith("CPU placement", lines[0]);
        Assert.Contains("policy raw; main guest thread changes 10 during the recording (14 in the session)", lines[1]);
        Assert.Contains(lines, l => l.Contains("'Ren/der' (tid 11, guest, the main guest thread): cores 6-7, load 0.50 of a fast core; moved 10 time(s) during the recording (13 in the session)"));
        Assert.Contains(lines, l => l.Contains("'main' (tid 10, guest): cores 0-5") && l.Contains("moved 10 time(s)"));
        Assert.Contains(lines, l => l.Contains("'GPU worker' (tid 20, gpu): cores 6-7") && l.Contains("moved 0 time(s)"));
        Assert.Empty(CpuPlacementReport.Section(start, ["where: game in front"])); // no placement (desktop)
    }
}
