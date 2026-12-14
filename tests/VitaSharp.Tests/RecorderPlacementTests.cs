using System.Diagnostics;
using VitaSharp.Core.Util;
using VitaSharp.Mobile.Core.Performance;

namespace VitaSharp.Tests;

/// <summary>
/// The host cores of the thread that records the GXM scenes (Mobile.Core Performance/RecorderPlacement.cs,
/// VITASHARP_ANDROID_GXM_THREAD=big) against the placement step that runs beside it, with the system call and the clock
/// in the test's hands. In the "guest" collection: the recorder is process-wide.
/// </summary>
[Collection("guest")]
public sealed class RecorderPlacementTests : IDisposable
{
    private const int Main = 900_000_301, JobA = 900_000_302, JobB = 900_000_303, JobC = 900_000_304, Gpu = 900_000_310;

    /// <summary>What the system has for each thread, and every call made.</summary>
    private readonly Dictionary<int, ulong> _cores = [];
    private readonly List<(int Tid, ulong Mask)> _calls = [];
    private readonly HashSet<int> _ended = [];
    private ThreadPlacementPlanner _planner = null!;
    private RecorderPlacement _placement = null!;
    private long _now = Stopwatch.Frequency;

    public RecorderPlacementTests()
    {
        GpuSubmitterThread.Changed = null;
        GpuSubmitterThread.Reset();
    }

    public void Dispose()
    {
        GpuSubmitterThread.Changed = null;
        GpuSubmitterThread.Reset();
    }

    /// <summary>Six slow cores and two fast ones, or seven and one.</summary>
    private static CpuTopology Phone(int fastCores) =>
        CpuTopology.Build(Enumerable.Range(0, 8).Select(i => i < 8 - fastCores ? (i, 2_000_000L, 382) : (i, 2_200_000L, 1024)));

    private void Use(int fastCores = 2, PlacementPolicy policy = PlacementPolicy.System, bool key = true)
    {
        _planner = new ThreadPlacementPlanner(Phone(fastCores), gpuSubmitterOnFastCores: key, policy: policy);
        _placement = new RecorderPlacement(_planner, SetAffinity);
        if (key)
        {
            GpuSubmitterThread.Changed = (tid, previous) => _placement.RecorderChanged(tid, previous, _now);
        }
    }

    private bool SetAffinity(int tid, ulong mask)
    {
        _calls.Add((tid, mask));
        if (_ended.Contains(tid))
        {
            return false;
        }

        _cores[tid] = mask;
        return true;
    }

    private void Advance(double milliseconds)
    {
        _now += (long)(milliseconds * Stopwatch.Frequency / 1000);
    }

    /// <summary>What a step works out before it gives the cores. Main and the GPU worker are always busy.</summary>
    private PlacementPlan Plan(double jobLoad = 0.5, params int[] jobs)
    {
        List<ThreadSample> samples =
        [
            new(Main, ThreadKind.Guest, "main", 0.9, 1),
            new(Gpu, ThreadKind.Gpu, "GPU worker", 0.6, 2),
        ];
        foreach (int job in jobs.Length > 0 ? jobs : [JobA, JobB, JobC])
        {
            samples.Add(new ThreadSample(job, ThreadKind.Guest, "job", jobLoad, job));
        }

        return _planner.Plan(samples, GpuSubmitterThread.Current);
    }

    private void Step(double jobLoad = 0.5, params int[] jobs)
    {
        _placement.Apply(Plan(jobLoad, jobs), _now);
    }

    private ulong Fast(int tid) => _planner.MaskOf(_planner.GpuSubmitterPlacement(tid));

    private ulong Slow => _planner.MaskOf(Placement.NotBig);

    private ulong Every => _planner.MaskOf(Placement.All);

    /// <summary>The recorder changes between the plan and the masks: the plan's cores for the new recorder are the ones of
    /// a thread that does not record, and it kept them until the next step, a second later.</summary>
    [Theory]
    [InlineData(1, PlacementPolicy.System)]
    [InlineData(1, PlacementPolicy.Fit)]
    [InlineData(2, PlacementPolicy.System)]
    [InlineData(2, PlacementPolicy.Fit)]
    [InlineData(2, PlacementPolicy.Share)]
    public void ARecorderThatChangesDuringAStepKeepsTheFastCores(int fastCores, PlacementPolicy policy)
    {
        Use(fastCores, policy);
        GpuSubmitterThread.SceneBegan(JobA);
        Step(0.1);
        PlacementPlan plan = Plan(0.1);
        GpuSubmitterThread.SceneBegan(JobB);
        _placement.Apply(plan, _now);
        Assert.Equal(Fast(JobB), _cores[JobB]);
        Assert.Equal(Fast(JobB), _placement.AppliedMask(JobB, 0));
    }

    /// <summary>A busy job thread under the phone's default policy may run on every core; having recorded a scene does not
    /// send it to the slow ones.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void AFormerRecorderGoesWhereThePlanHasIt(int fastCores)
    {
        Use(fastCores);
        Step();
        Assert.Equal(Every, _cores[JobA]);
        GpuSubmitterThread.SceneBegan(JobA);
        Step(); // the plan now has it as the recorder
        GpuSubmitterThread.SceneBegan(JobB);
        Advance(200);
        GpuSubmitterThread.SceneBegan(JobC);
        Assert.Equal(Every, _cores[JobA]);
        Step();
        Assert.Equal(Every, _cores[JobA]);
        Assert.DoesNotContain((JobA, Slow), _calls);
        Assert.Equal(Fast(JobC), _cores[JobC]);
    }

    /// <summary>The main thread records a scene, then a job thread does: main never leaves for the slow cores.</summary>
    [Theory]
    [InlineData(PlacementPolicy.System)]
    [InlineData(PlacementPolicy.Fit)]
    public void TheMainThreadThatRecordedIsNotSentToTheSlowCores(PlacementPolicy policy)
    {
        Use(policy: policy);
        GpuSubmitterThread.SceneBegan(Main);
        Step();
        GpuSubmitterThread.SceneBegan(JobA);
        Advance(200);
        GpuSubmitterThread.SceneBegan(JobB);
        Step();
        Assert.DoesNotContain((Main, Slow), _calls);
        Assert.Equal(policy == PlacementPolicy.Fit ? Fast(Main) : Every, _cores[Main]);
    }

    /// <summary>Three job threads take the scenes in turns, three a frame at 30 fps: after each has the fast cores no
    /// scene costs a system call, and the recorder is always on them.</summary>
    [Theory]
    [InlineData(1, PlacementPolicy.System)]
    [InlineData(2, PlacementPolicy.System)]
    [InlineData(2, PlacementPolicy.Fit)]
    public void ARecorderThatChangesAtEverySceneCostsNoCallPerScene(int fastCores, PlacementPolicy policy)
    {
        Use(fastCores, policy);
        Step(0.1);
        _calls.Clear();
        int[] jobs = [JobA, JobB, JobC];
        for (int scene = 0; scene < 900; scene++) // ten seconds
        {
            if (scene % 90 == 89)
            {
                Step(0.1);
            }

            int recorder = jobs[scene % jobs.Length];
            GpuSubmitterThread.SceneBegan(recorder);
            Assert.Equal(Fast(recorder), _cores[recorder]);
            Advance(11.1);
        }

        Assert.True(_calls.Count <= jobs.Length, $"{_calls.Count} calls for 900 scenes");
    }

    /// <summary>One change of recorder per frame between two threads (a job system that alternates): the same.</summary>
    [Fact]
    public void ARecorderThatChangesAtEveryFrameCostsNoCallPerFrame()
    {
        Use();
        Step(0.1);
        _calls.Clear();
        for (int frame = 0; frame < 300; frame++)
        {
            GpuSubmitterThread.SceneBegan((frame & 1) == 0 ? JobA : JobB);
            Advance(33.3);
        }

        Assert.True(_calls.Count <= 2, $"{_calls.Count} calls for 300 frames");
    }

    /// <summary>The recorder settles on one thread: the step takes the fast cores back from the other one.</summary>
    [Fact]
    public void AFormerRecorderLeavesTheFastCoresAtTheNextStep()
    {
        Use();
        GpuSubmitterThread.SceneBegan(JobA);
        Step(0.1);
        GpuSubmitterThread.SceneBegan(JobB);
        Advance(1000);
        Step(0.1);
        Assert.Equal(Slow, _cores[JobA]);
        Assert.Equal(Fast(JobB), _cores[JobB]);
    }

    /// <summary>More recorders than are remembered: all but the last one leave the fast cores in the end.</summary>
    [Fact]
    public void ManyRecordersAllLeaveTheFastCores()
    {
        Use();
        int[] jobs = [.. Enumerable.Range(900_000_400, 20)];
        Step(0.1, jobs);
        foreach (int job in jobs)
        {
            GpuSubmitterThread.SceneBegan(job);
            Advance(1);
        }

        Advance(200);
        Step(0.1, jobs);
        Assert.All(jobs[..^1], job => Assert.Equal(Slow, _cores[job]));
        Assert.Equal(Fast(jobs[^1]), _cores[jobs[^1]]);
    }

    /// <summary>Without the key nobody listens: each thread gets the plan's cores once, whoever records.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void WithoutTheKeyOnlyThePlanCounts(int fastCores)
    {
        Use(fastCores, key: false);
        PlacementPlan plan = Plan();
        GpuSubmitterThread.SceneBegan(JobA);
        _placement.Apply(plan, _now);
        GpuSubmitterThread.SceneBegan(JobB);
        Step();
        Assert.Equal(plan.Placements.Select(p => (p.Key, _planner.MaskOf(p.Value))), _calls);
    }

    /// <summary>A recorder that ended is not asked for again when the next one takes its place.</summary>
    [Fact]
    public void ARecorderThatEndedIsLeftAlone()
    {
        Use();
        GpuSubmitterThread.SceneBegan(JobA);
        Step(0.1);
        _ended.Add(JobA);
        _placement.Forget(JobA); // the step found no such thread
        _calls.Clear();
        for (int scene = 0; scene < 10; scene++)
        {
            GpuSubmitterThread.SceneBegan((scene & 1) == 0 ? JobB : JobC);
            Advance(150);
            Step(0.1, JobB, JobC);
        }

        Assert.DoesNotContain(_calls, call => call.Tid == JobA);
    }

    /// <summary>A new thread with an ended one's id starts with the cores of the thread that made it: it is placed.</summary>
    [Fact]
    public void ANewThreadWithAnEndedOnesIdIsPlacedAgain()
    {
        Use();
        Step(0.1);
        Assert.Equal(Slow, _cores[JobA]);
        _cores[JobA] = Every; // the new thread, as the system made it
        _placement.Forget(JobA);
        Step(0.1);
        Assert.Equal(Slow, _cores[JobA]);
    }

    /// <summary>A save state was loaded: every guest thread is a new host thread, and the recorder is an ended one until
    /// the first scene.</summary>
    [Fact]
    public void AfterASaveStateTheFirstSceneGivesTheNewRecorderTheFastCores()
    {
        const int NewJob = 900_000_500, OtherJob = 900_000_501;
        Use();
        GpuSubmitterThread.SceneBegan(JobA);
        Step(0.1);
        foreach (int old in new[] { Main, JobA, JobB, JobC })
        {
            _ended.Add(old);
            _placement.Forget(old);
        }

        _calls.Clear();
        ThreadSample[] restored =
        [
            new(NewJob, ThreadKind.Guest, "job", 0.1, 1),
            new(OtherJob, ThreadKind.Guest, "job", 0.1, 2),
        ];
        _placement.Apply(_planner.Plan(restored, GpuSubmitterThread.Current), _now);
        Assert.DoesNotContain(_calls, call => _ended.Contains(call.Tid));
        GpuSubmitterThread.SceneBegan(OtherJob);
        Assert.Equal(Fast(OtherJob), _cores[OtherJob]);
        Advance(200);
        GpuSubmitterThread.SceneBegan(NewJob);
        Assert.Equal(Fast(NewJob), _cores[NewJob]);
    }

    /// <summary>The app was in the background during a pause and the system undid the masks: one step after the game goes
    /// on every thread has its cores again.</summary>
    [Fact]
    public void AfterAPauseEveryThreadIsPlacedAgain()
    {
        Use();
        GpuSubmitterThread.SceneBegan(JobA);
        Step(0.1);
        Dictionary<int, ulong> before = new(_cores);
        foreach (int tid in before.Keys)
        {
            _cores[tid] = Every;
        }

        Advance(60_000);
        _placement.ForgetAll();
        Step(0.1);
        Assert.Equal(before, _cores);
        GpuSubmitterThread.SceneBegan(JobB);
        Assert.Equal(Fast(JobB), _cores[JobB]);
    }

    /// <summary>A change runs on the game's thread, up to several times a frame: no managed memory, also when a former
    /// recorder leaves the fast cores.</summary>
    [Fact]
    public void AChangeAllocatesNothing()
    {
        Use();
        var placement = new RecorderPlacement(_planner, static (_, _) => true);
        GpuSubmitterThread.Changed = (tid, previous) => placement.RecorderChanged(tid, previous, _now);
        placement.Apply(Plan(0.1), _now);
        TakeTurns(50);
        long before = GC.GetAllocatedBytesForCurrentThread();
        TakeTurns(1000);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    private void TakeTurns(int rounds)
    {
        for (int i = 0; i < rounds; i++)
        {
            GpuSubmitterThread.SceneBegan(JobA);
            Advance(120);
            GpuSubmitterThread.SceneBegan(JobB);
            Advance(10);
            GpuSubmitterThread.SceneBegan(JobC);
            Advance(120);
        }
    }

    /// <summary>The log and the capture say what the changes cost and how many plans came late.</summary>
    [Fact]
    public void TheReportSaysWhatTheChangesCost()
    {
        Use();
        GpuSubmitterThread.SceneBegan(JobA);
        Step(0.1);
        PlacementPlan plan = Plan(0.1);
        GpuSubmitterThread.SceneBegan(JobB);
        _placement.Apply(plan, _now);
        GpuSubmitterThread.SceneBegan(JobA);
        string line = new GpuSubmitterThread.ReportWindow().Line(Stopwatch.GetTimestamp())!;
        Assert.Matches(@": 3 changes of thread .*; cores set by 2 calls in the session \(\d+\.\d us each\), 1 plans came late", line);
    }
}
