using System.Diagnostics;
using VitaSharp.Core;
using VitaSharp.Core.Capture;
using VitaSharp.Core.Util;
using VitaSharp.Mobile.Core.Performance;

namespace VitaSharp.Tests;

/// <summary>
/// The threads' masks after the game goes on from a pause (Mobile.Core Performance/PlacementAfterResume.cs): Android
/// moves the process to the background cpuset and back while another app is in front, and the kernel's cpuset attach
/// gives every thread the cpuset's cores, undoing sched_setaffinity. The next placement step has to give the main guest
/// thread and the GPU worker their cores again, whatever the GXM recorder key says, and no step without a resume calls
/// the system. The system call is the test's; in the "guest" collection: the pause is process-wide.
/// </summary>
[Collection("guest")]
public sealed class PlacementAfterResumeTests : IDisposable
{
    private const int Main = 900_000_401, Job = 900_000_402, Gpu = 900_000_410;

    private readonly List<(int Tid, ulong Mask)> _calls = [];
    private ThreadPlacementPlanner _planner = null!;
    private RecorderPlacement _placement = null!;
    private PlacementAfterResume? _watch;

    public PlacementAfterResumeTests()
    {
        GpuSubmitterThread.Changed = null;
        GpuSubmitterThread.Reset();
    }

    public void Dispose()
    {
        _watch?.Dispose();
        if (EmulationPause.IsPaused)
        {
            EmulationPause.Resume("placement after resume test");
        }

        GpuSubmitterThread.Changed = null;
        GpuSubmitterThread.Reset();
    }

    /// <summary>Six slow cores and two fast ones (the Redmi Note 14's 6x A55 + 2x A76), or one kind of core.</summary>
    private static CpuTopology Phone(bool twoKinds) =>
        CpuTopology.Build(Enumerable.Range(0, 8).Select(i => !twoKinds || i < 6 ? (i, 2_000_000L, 382) : (i, 2_200_000L, 1024)));

    private void Use(bool gxmBig, bool twoKinds = true)
    {
        _planner = new ThreadPlacementPlanner(Phone(twoKinds), gpuSubmitterOnFastCores: gxmBig);
        _placement = new RecorderPlacement(_planner, SetAffinity);
        _watch = PlacementAfterResume.Watch(_planner, _placement);
    }

    private bool SetAffinity(int tid, ulong mask)
    {
        _calls.Add((tid, mask));
        return true;
    }

    private void Step()
    {
        List<ThreadSample> samples =
        [
            new(Main, ThreadKind.Guest, "main", 0.9, 1),
            new(Gpu, ThreadKind.Gpu, "GPU worker", 0.6, 2),
            new(Job, ThreadKind.Guest, "job", 0.05, 3),
        ];
        _placement.Apply(_planner.Plan(samples, GpuSubmitterThread.Current), Stopwatch.GetTimestamp());
    }

    private static void PauseAndResume()
    {
        Assert.True(EmulationPause.Pause("placement after resume test"));
        Assert.True(EmulationPause.Resume("placement after resume test"));
    }

    /// <summary>The user's case (GXM recorder key off, the default): back from another app, the main guest thread and the
    /// GPU worker are given their cores again by the next step; with the key on it is the same.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheNextStepAfterAResumeGivesTheMainThreadAndTheGpuWorkerTheirCoresAgain(bool gxmBig)
    {
        Use(gxmBig);
        Step();
        Assert.Contains(_calls, c => c.Tid == Main);
        Assert.Contains(_calls, c => c.Tid == Gpu);
        ulong mainMask = _placement.AppliedMask(Main, 0);
        ulong gpuMask = _placement.AppliedMask(Gpu, 0);
        _calls.Clear();

        PauseAndResume();
        Step();

        Assert.Contains((Main, mainMask), _calls);
        Assert.Contains((Gpu, gpuMask), _calls);
    }

    /// <summary>Without a resume no step calls the system again (no system call per step), key on or off.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StepsWithoutAResumeDoNotCallTheSystemAgain(bool gxmBig)
    {
        Use(gxmBig);
        Step();
        _calls.Clear();
        Step();
        Step();
        Assert.Empty(_calls);
        Assert.False(_placement.TakeRefresh(out _));
        Assert.Equal(0, _placement.Refreshes);
    }

    /// <summary>After the resume's step, the masks are the placement's again: the step after it calls nothing.</summary>
    [Fact]
    public void OnlyTheFirstStepAfterAResumeCallsTheSystem()
    {
        Use(gxmBig: false);
        Step();
        PauseAndResume();
        Step();
        _calls.Clear();
        Step();
        Assert.Empty(_calls);
    }

    /// <summary>The log line and the capture: how many threads the step after the resume gave their cores to, once.</summary>
    [Fact]
    public void TheRefreshIsCountedForTheLogAndTheCapture()
    {
        Use(gxmBig: false);
        Step();
        int placed = _calls.Count;
        Assert.True(placed >= 2);
        PauseAndResume();
        Step();

        Assert.True(_placement.TakeRefresh(out int threads));
        Assert.Equal(placed, threads);
        Assert.False(_placement.TakeRefresh(out _)); // one log line per resume
        Assert.Equal(1, _placement.Refreshes);
        Assert.Equal(placed, _placement.LastRefreshThreads);
    }

    private PlacementPlan _lastPlan = PlacementPlan.None;

    /// <summary>The phone's planner: every-core policy for the busy threads, with the misfit rule (the defaults).</summary>
    private void UsePhoneDefaults()
    {
        _planner = new ThreadPlacementPlanner(Phone(twoKinds: true), policy: PlacementPolicy.System, promoteMisfits: true);
        _placement = new RecorderPlacement(_planner, SetAffinity);
        _watch = PlacementAfterResume.Watch(_planner, _placement);
    }

    /// <summary>One placement step as GamePerformance runs it: what <see cref="PlacementAfterResume.Next"/> says, with
    /// the window's loads (a paused window has none: the guest threads wait).</summary>
    private void GatedStep(double jobLoad)
    {
        bool paused = EmulationPause.IsPaused;
        PlacementStep step = _watch!.Next(paused);
        if (step == PlacementStep.Hold)
        {
            return;
        }

        if (step == PlacementStep.GiveAgain)
        {
            _placement.Apply(_lastPlan, Stopwatch.GetTimestamp());
            return;
        }

        double scale = paused ? 0 : 1;
        List<ThreadSample> samples =
        [
            new(Main, ThreadKind.Guest, "main", 0.9 * scale, 1),
            new(Gpu, ThreadKind.Gpu, "GPU worker", 0.6 * scale, 2),
            new(Job, ThreadKind.Guest, "Job Manager - Job Thread", jobLoad * scale, 3),
        ];
        _lastPlan = _planner.Plan(samples, GpuSubmitterThread.Current);
        _placement.Apply(_lastPlan, Stopwatch.GetTimestamp());
    }

    /// <summary>
    /// FIFA 13 on the phone (01/01/2027, last.log of the background test): the job thread had every core by the misfit
    /// rule (a slow core's worth of work), and after the app came back from another app it stayed on the six slow cores
    /// for ~30 s while the main thread and the GPU worker had theirs back in ~1 s. The placement steps went on during the
    /// pause with no load, took the thread off the rule, and the rule gives the fast cores back only at 60% of a slow
    /// core (a thread on every core keeps them down to 30% of a fast one). The steps of a pause hold the plan; the first
    /// step after the resume gives the last plan again; the planning goes on from the next window.
    /// </summary>
    [Fact]
    public void AThreadTheMisfitRulePromotedKeepsEveryCoreThroughAPause()
    {
        UsePhoneDefaults();
        const ulong EveryCore = 0xFF;
        GatedStep(jobLoad: 0.7); // a slow core's worth: the misfit rule
        Assert.Equal(EveryCore, _placement.AppliedMask(Job, 0));
        GatedStep(jobLoad: 0.42);
        Assert.Equal(EveryCore, _placement.AppliedMask(Job, 0));

        Assert.True(EmulationPause.Pause("placement after resume test"));
        _calls.Clear();
        for (int i = 0; i < 30; i++)
        {
            GatedStep(jobLoad: 0.42);
        }

        Assert.Empty(_calls); // the pause's steps change no mask
        Assert.True(EmulationPause.Resume("placement after resume test"));
        GatedStep(jobLoad: 0.42);
        Assert.Equal(EveryCore, _placement.AppliedMask(Job, 0));
        Assert.Contains((Job, EveryCore), _calls); // given again after the resume, with the main thread and the GPU worker
        GatedStep(jobLoad: 0.42);
        Assert.Equal(EveryCore, _placement.AppliedMask(Job, 0));
    }

    /// <summary>The planning goes on after the resume: a thread whose work fell is placed by its new load at the step
    /// after the one that gave the masks again; a pause and a resume between two steps give the masks again too.</summary>
    [Fact]
    public void AfterTheResumeTheLoadsDecideAgain()
    {
        UsePhoneDefaults();
        GatedStep(jobLoad: 0.7);
        PauseAndResume(); // both between two steps
        _calls.Clear();
        GatedStep(jobLoad: 0.0);
        Assert.Contains(_calls, c => c.Tid == Main);
        Assert.Equal(0xFFul, _placement.AppliedMask(Job, 0));
        GatedStep(jobLoad: 0.0);
        Assert.Equal(0x3Ful, _placement.AppliedMask(Job, 0)); // idle: the slow cores
    }

    /// <summary>Without a pause every step plans, as before.</summary>
    [Fact]
    public void WithoutAPauseEveryStepPlans()
    {
        UsePhoneDefaults();
        Assert.Equal(PlacementStep.Plan, _watch!.Next(paused: false));
        Assert.Equal(PlacementStep.Plan, _watch.Next(paused: false));
    }

    /// <summary>A phone with one kind of core pins nothing: nothing to watch.</summary>
    [Fact]
    public void OneKindOfCoreWatchesNothing()
    {
        Use(gxmBig: false, twoKinds: false);
        Assert.Null(_watch);
    }

    /// <summary>After the session (Dispose), a resume does not touch the placement any more.</summary>
    [Fact]
    public void ADisposedWatchIgnoresTheResumes()
    {
        Use(gxmBig: true);
        Step();
        _watch!.Dispose();
        _calls.Clear();
        PauseAndResume();
        Step();
        Assert.Empty(_calls);
    }

    /// <summary>report.txt's "CPU placement" says how many times the masks were given again, during the recording and in
    /// the session, and to how many threads; an old capture without the line shows nothing new.</summary>
    [Fact]
    public void TheCaptureReportShowsTheMasksGivenAgain()
    {
        List<string> start =
        [
            CpuPlacementReport.PlanLine("0-5 @2.0GHz cap 382, 6-7 @2.2GHz cap 1024", "system", 1),
            CpuPlacementReport.ResumeLine(1, 3),
        ];
        List<string> stop =
        [
            CpuPlacementReport.PlanLine("0-5 @2.0GHz cap 382, 6-7 @2.2GHz cap 1024", "system", 1),
            CpuPlacementReport.ResumeLine(3, 4),
        ];
        List<string> lines = CpuPlacementReport.Section(start, stop);
        Assert.Contains(lines, l => l.Contains("masks given again after a resume", StringComparison.Ordinal)
            && l.Contains("2 time(s) during the recording (3 in the session), the last one to 4 thread(s)", StringComparison.Ordinal));

        List<string> none = CpuPlacementReport.Section([], [CpuPlacementReport.PlanLine("0-5, 6-7", "system", 0), CpuPlacementReport.ResumeLine(0, 0)]);
        Assert.Contains(none, l => l.Contains("none in the session", StringComparison.Ordinal));

        List<string> old = CpuPlacementReport.Section([], [CpuPlacementReport.PlanLine("0-5, 6-7", "system", 0)]);
        Assert.DoesNotContain(old, l => l.Contains("masks given again", StringComparison.Ordinal));
    }
}
