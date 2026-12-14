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

    // Redmi Note 14 (MT6789) as its F8 reports it (11/12 capture): 0-5 @2.0GHz cap 348, 6-7 @2.2GHz cap 1024
    private static CpuTopology RedmiNote14() => CpuTopology.Build(Enumerable.Range(0, 8).Select(i => i < 6 ? (i, 2_000_000L, 348) : (i, 2_200_000L, 1024)));

    private static ThreadSample[] MatchThreads(double mainLoad, double renderLoad, double gpuLoad) =>
    [
        new(Main, ThreadKind.Guest, "main", mainLoad, Main),
        new(Render, ThreadKind.Guest, "Render", renderLoad, Render),
        new(12, ThreadKind.Guest, "audio", 0.05, 12),
        new(Gpu, ThreadKind.Gpu, "GPU worker", gpuLoad, Gpu),
    ];

    [Fact]
    public void SystemFreesABusyGuestStuckOnTheSlowCores()
    {
        // FIFA 13 (07/12): Render fell on the slow cores on a light screen; in the match it uses 0.27 of a fast core's
        // work, 72% of an A55. Weighed at the A55's speed it never reached HotLoad (it would need 88% of an A55), so the
        // system policy's "busy beyond the fast cores: every core" never applied: 45.6 fps, CPU bound
        var planner = new ThreadPlacementPlanner(HelioG99(), policy: PlacementPolicy.System, promoteMisfits: true);
        PlacementPlan light = planner.Plan(MatchThreads(0.8, 0.05, 0.6));
        Assert.Equal(Placement.NotBig, light.Placements[Render]);
        for (int step = 0; step < 5; step++)
        {
            PlacementPlan match = planner.Plan(MatchThreads(0.8, Measured(0.27, planner.PlacementOf(Render)), 0.6));
            Assert.Equal(Placement.All, match.Placements[Render]);
            Assert.Equal(Placement.NotBig, match.Placements[12]);
            Assert.Equal([Main, Gpu], match.HotTids);
        }

        Assert.Equal(1, planner.MovesOf(Render));
    }

    [Fact]
    public void TheCapturedFifaMatchFreesTheThreadOnTheSlowCores()
    {
        // the 11/12 capture (release 0bd51ec67, window 10:14:36-10:15:01, 43 fps): RenderThread the main guest thread on
        // 0-7 at 71%, 'main' on 0-5 at 65% of an A55 (moved 5 times), GPU worker 52%
        var planner = new ThreadPlacementPlanner(RedmiNote14(), policy: PlacementPolicy.System, promoteMisfits: true);
        ThreadSample[] light =
        [
            new(Render, ThreadKind.Guest, "RenderThread", 0.30, 1),
            new(Main, ThreadKind.Guest, "main", 0.05, 2),
            new(Gpu, ThreadKind.Gpu, "GPU worker", 0.2, Gpu),
        ];
        Assert.Equal(Placement.NotBig, planner.Plan(light).Placements[Main]);
        ThreadSample[] match =
        [
            new(Render, ThreadKind.Guest, "RenderThread", 0.71, 1),
            new(Main, ThreadKind.Guest, "main", 0.65, 2),
            new(Gpu, ThreadKind.Gpu, "GPU worker", 0.52, Gpu),
        ];
        PlacementPlan plan = planner.Plan(match);
        Assert.Equal(Render, plan.MainTid);
        Assert.Equal(Placement.All, plan.Placements[Main]);
        PlacementStepRecord record = planner.History[^1].Single(r => r.Tid == Main);
        Assert.True(record.Misfit);
        Assert.Equal(Placement.NotBig, record.Before);
        Assert.Equal(Placement.All, record.After);
        Assert.Equal(0.65, record.Load, 6);
    }

    [Fact]
    public void WithoutTheMisfitRuleTheThreadStaysOnTheSlowCoresAsBefore()
    {
        // the rule is off (VITASHARP_ANDROID_PLACEMENT_MISFIT=0): the placement is the one before it
        Assert.False(new ThreadPlacementPlanner(RedmiNote14(), policy: PlacementPolicy.System).PromoteMisfits);
        var planner = new ThreadPlacementPlanner(HelioG99(), policy: PlacementPolicy.System);
        planner.Plan(MatchThreads(0.8, 0.05, 0.6));
        for (int step = 0; step < 5; step++)
        {
            PlacementPlan match = planner.Plan(MatchThreads(0.8, Measured(0.27, planner.PlacementOf(Render)), 0.6));
            Assert.Equal(Placement.NotBig, match.Placements[Render]);
        }

        Assert.DoesNotContain(planner.History.SelectMany(step => step), r => r.Misfit);
    }

    [Theory]
    [InlineData(0.05)]
    [InlineData(0.15)]
    [InlineData(0.2)]
    public void TheMisfitRuleLeavesAThreadThatDoesNotFillASlowCore(double work)
    {
        // 0.2 of a fast core is 54% of an A55: below MisfitLoad, the thread stays on the slow cores
        var planner = new ThreadPlacementPlanner(HelioG99(), policy: PlacementPolicy.System, promoteMisfits: true);
        (_, Dictionary<int, int> moves) = Simulate(planner, 40, _ => (0.8, work));
        Assert.Equal(Placement.NotBig, planner.PlacementOf(Render));
        Assert.Equal(0, moves.GetValueOrDefault(Render));
    }

    [Fact]
    public void TheMisfitRuleDoesNotFlap()
    {
        // promoted to every core, the thread shows a fast core's CPU time (0.27): it stays while that work would still
        // fill MisfitLoad of a slow core, and goes back once when the work really drops
        var planner = new ThreadPlacementPlanner(HelioG99(), policy: PlacementPolicy.System, promoteMisfits: true);
        (List<int> mains, Dictionary<int, int> moves) = Simulate(planner, 100, step => step < 60 ? (0.8, 0.27) : (0.8, 0.05));
        Assert.Equal(0, Changes(mains));
        Assert.Equal(2, moves.GetValueOrDefault(Render)); // slow cores -> every core at step 1, back once at step 60
        Assert.Equal(0, moves.GetValueOrDefault(Main));
        Assert.Equal(Placement.NotBig, planner.PlacementOf(Render));
        Assert.Equal(ThreadPlacementPlanner.HistorySteps, planner.History.Count);
    }

    [Theory]
    [InlineData(PlacementPolicy.Fit, 0.3)]
    [InlineData(PlacementPolicy.Fit, 0.5)]
    [InlineData(PlacementPolicy.Fit, 0.8)]
    [InlineData(PlacementPolicy.System, 0.3)]
    [InlineData(PlacementPolicy.System, 0.8)]
    public void TwoEqualThreadsDoNotSwapTheFastCoreWithTheMisfitRule(PlacementPolicy policy, double work)
    {
        var planner = new ThreadPlacementPlanner(HelioG99(), policy: policy, promoteMisfits: true);
        (List<int> mains, Dictionary<int, int> moves) = Simulate(planner, 100, _ => (work, work));
        Assert.Equal(0, Changes(mains));
        Assert.Equal(Main, mains[^1]);
        Assert.Equal(0, moves.GetValueOrDefault(Main));
        Assert.Equal(0, moves.GetValueOrDefault(Gpu));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("0", false)]
    [InlineData(" OFF ", false)]
    [InlineData("no", false)]
    [InlineData("1", true)]
    [InlineData("whatever", true)]
    public void MisfitSwitchIsOnUnlessTurnedOff(string? value, bool expected) => Assert.Equal(expected, ThreadPlacementPlanner.ParseMisfit(value));

    [Fact]
    public void TheCaptureReportShowsThePlacementHistory()
    {
        // F8: the steps before the stop, per thread its CPU time, cores before -> cores given and the misfit rule
        List<string> stop =
        [
            CpuPlacementReport.PlanLine("0-5 @2.0GHz cap 348, 6-7 @2.2GHz cap 1024", "system", 2),
            CpuPlacementReport.ThreadLine(Main, "main", "guest", "0-7", 6, false, 0.22),
            CpuPlacementReport.StepLine(40, Render, "RenderThread", "guest", 0.71, "0-7", "0-7", false),
            CpuPlacementReport.StepLine(40, Main, "main", "guest", 0.65, "0-5", "0-7", true),
            CpuPlacementReport.StepLine(41, Render, "RenderThread", "guest", 0.70, "0-7", "0-7", false),
            CpuPlacementReport.StepLine(41, Main, "ma|in", "guest", 0.25, "0-7", "0-7", true),
        ];
        List<string> lines = CpuPlacementReport.Section([], stop);
        Assert.Contains(lines, l => l.Contains("history: 2 step(s) before the stop") && l.Contains("misfit rule made it busy (2 time(s))"));
        Assert.Contains(lines, l => l.Contains("step 40: 'RenderThread' 0.71 0-7 -> 0-7, 'main' 0.65 0-5 -> 0-7*"));
        Assert.Contains(lines, l => l.Contains("step 41: 'RenderThread' 0.70 0-7 -> 0-7, 'ma/in' 0.25 0-7 -> 0-7*"));
    }

    // ---------------------------------------------------------------- the GC pacer's thread (fila-android 0big-gc-f1)

    private const int GcTid = 50;

    /// <summary>A match on the phone: main and GPU worker hot, a busy job thread, the audio thread, a JIT worker, a shader
    /// worker and a texture transcoder; with <paramref name="gcLoad"/> &gt;= 0 the GC pacer's thread too.</summary>
    private static ThreadSample[] MatchWithHelpers(double gcLoad)
    {
        var threads = new List<ThreadSample>
        {
            new(Main, ThreadKind.Guest, "main", 0.8, Main),
            new(Render, ThreadKind.Guest, "Job Thread", 0.5, Render),
            new(12, ThreadKind.Guest, "audio", 0.05, 12),
            new(Gpu, ThreadKind.Gpu, "GPU worker", 0.6, Gpu),
            new(30, ThreadKind.JitWorker, "JIT worker", 0.2, 30),
            new(40, ThreadKind.ShaderWorker, "Shader worker", 0.1, 40),
            new(41, ThreadKind.Background, "Texture transcoder", 0.1, 41),
        };
        if (gcLoad >= 0)
        {
            threads.Add(new(GcTid, ThreadKind.Gc, "GC pacer", gcLoad, GcTid));
        }

        return threads.ToArray();
    }

    [Theory]
    [InlineData(PlacementPolicy.System)]
    [InlineData(PlacementPolicy.Fit)]
    [InlineData(PlacementPolicy.Share)]
    [InlineData(PlacementPolicy.Raw)]
    public void TheIdleGcPacerRunsOnTheFastCoresAndInTheAdpfSession(PlacementPolicy policy)
    {
        // a workstation young GC runs on the thread that starts it: the phone's match GCs ran on the A55s at 33 ms (p50)
        // for ~10 ms of work. The pacer's thread sleeps between collections (0 CPU over the window), and still has to
        // be on the A76s when it wakes; before, the planner left it wherever the system put it
        var planner = new ThreadPlacementPlanner(RedmiNote14(), policy: policy);
        for (int step = 0; step < 3; step++)
        {
            PlacementPlan plan = planner.Plan(MatchWithHelpers(gcLoad: 0));
            Assert.True(plan.Placements.TryGetValue(GcTid, out Placement gc), "the GC pacer's thread was not placed");
            Assert.Equal(Placement.Big, gc);
            Assert.Equal(0xC0UL, planner.MaskOf(gc));
            Assert.Contains(GcTid, plan.HotTids);
        }
    }

    [Theory]
    [InlineData(PlacementPolicy.System)]
    [InlineData(PlacementPolicy.Fit)]
    [InlineData(PlacementPolicy.Share)]
    [InlineData(PlacementPolicy.Raw)]
    public void TheGcPacerChangesNoOtherThreadsPlacement(PlacementPolicy policy)
    {
        // the same steps with and without the pacer: main, GPU worker, guest threads, JIT, shader and background
        // workers get the same cores, the same main thread and the same hot threads (the pacer takes no hot slot)
        var with = new ThreadPlacementPlanner(RedmiNote14(), policy: policy, promoteMisfits: true);
        var without = new ThreadPlacementPlanner(RedmiNote14(), policy: policy, promoteMisfits: true);
        foreach (double gcLoad in new[] { 0.0, 0.4, 0.0, 1.0, 0.0 })
        {
            PlacementPlan a = with.Plan(MatchWithHelpers(gcLoad));
            PlacementPlan b = without.Plan(MatchWithHelpers(-1));
            Assert.Equal(b.MainTid, a.MainTid);
            Assert.Equal(b.GpuTid, a.GpuTid);
            Assert.Equal(b.ShadersOnBig, a.ShadersOnBig);
            Assert.Equal(b.HotTids, a.HotTids.Where(t => t != GcTid).ToArray());
            foreach ((int tid, Placement placement) in b.Placements)
            {
                Assert.Equal(placement, a.Placements[tid]);
            }
        }
    }

    /// <summary>A phone with a single fast core: the collections run there too, and the threads that already had it, the
    /// main thread and the GPU worker, are placed as without the pacer.</summary>
    [Fact]
    public void WithASingleFastCoreTheGcPacerTakesItWithoutMovingTheOthers()
    {
        CpuTopology topology = CpuTopology.Build(Enumerable.Range(0, 8).Select(i => i < 7 ? (i, 2_000_000L, 400) : (i, 2_800_000L, 1024)));
        var with = new ThreadPlacementPlanner(topology);
        var without = new ThreadPlacementPlanner(topology);
        for (int step = 0; step < 3; step++)
        {
            PlacementPlan a = with.Plan(MatchWithHelpers(gcLoad: 0));
            PlacementPlan b = without.Plan(MatchWithHelpers(gcLoad: -1));
            Assert.Equal(0x80UL, with.MaskOf(a.Placements[GcTid]));
            Assert.Equal(b.MainTid, a.MainTid);
            Assert.Equal(b.HotTids, a.HotTids.Where(t => t != GcTid).ToArray());
            foreach ((int tid, Placement placement) in b.Placements)
            {
                Assert.Equal(placement, a.Placements[tid]);
            }
        }
    }

    [Fact]
    public void WithOneKindOfCoreTheGcPacerIsLeftAlone()
    {
        // every core the same (no fast cluster): nothing is pinned, the pacer included
        var planner = new ThreadPlacementPlanner(CpuTopology.Build(Enumerable.Range(0, 8).Select(i => (i, 2_000_000L, 1024))));
        PlacementPlan plan = planner.Plan(MatchWithHelpers(gcLoad: 0));
        Assert.False(planner.CanPlace);
        Assert.Empty(plan.Placements);
        Assert.Empty(plan.HotTids);
    }
}
