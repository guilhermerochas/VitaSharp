using System.Collections.Concurrent;
using System.Diagnostics;
using VitaSharp.Core.Kernel;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The least turn of a low-priority thread (Scheduler.MinHold.cs, VITASHARP_SCHED_MIN_HOLD=1): a loader that may run on
/// any core is not preempted in its first 0.5 ms of guest time, nor for more than 2 ms of host time; every other thread
/// is, and so is the loader with the key off, as on the console. The guest time a thread has run and the moment it got its
/// core are set by the tests, never left to the host.
/// </summary>
[Collection("guest")]
public sealed class SchedulerMinHoldTests : IDisposable
{
    private const int Core0 = 0x10000, Core1 = 0x20000, Core2 = 0x40000, AnyCore = 0x70000;

    private readonly HleHarness _h;
    private readonly List<ManualResetEventSlim> _gates = [];
    private readonly ConcurrentQueue<string> _order = new();
    private readonly bool _minHold = Scheduler.MinHold;
    private readonly bool _starvedPick = Scheduler.StarvedPick;
    private readonly bool _affinity = Scheduler.CoreAffinity;

    public SchedulerMinHoldTests(GuestMemoryFixture fx)
    {
        Scheduler.MinHold = true;
        Scheduler.StarvedPick = false;
        Scheduler.CoreAffinity = false;
        _h = new HleHarness(fx, "minhold");
    }

    public void Dispose()
    {
        foreach (ManualResetEventSlim gate in _gates)
        {
            gate.Set();
        }

        _h.Dispose();
        Scheduler.MinHold = _minHold;
        Scheduler.StarvedPick = _starvedPick;
        Scheduler.CoreAffinity = _affinity;
        foreach (ManualResetEventSlim gate in _gates)
        {
            gate.Dispose();
        }
    }

    private ManualResetEventSlim Gate()
    {
        var gate = new ManualResetEventSlim();
        _gates.Add(gate);
        return gate;
    }

    /// <summary>A thread that keeps its core until its check gate opens, checks once, then waits for its end.</summary>
    private GuestRun Runner(string name, int priority, int affinity, ManualResetEventSlim check, ManualResetEventSlim end)
    {
        bool running = false;
        GuestRun run = _h.Start(
            th =>
            {
                Volatile.Write(ref running, true);
                check.Wait();
                Scheduler.Yield(th);
                _order.Enqueue(name);
                end.Wait();
            },
            name,
            priority,
            affinity);
        Until(() => Volatile.Read(ref running), $"{name} to take a core");
        return run;
    }

    /// <summary>A thread in line for a core, every core being taken.</summary>
    private GuestRun InLine(string name, int priority, int affinity, ManualResetEventSlim end)
    {
        GuestRun run = _h.Start(
            _ =>
            {
                _order.Enqueue(name);
                end.Wait();
            },
            name,
            priority,
            affinity);
        Until(() => Scheduler.IsWaitingForCore(run.Thread), $"{name} in line for a core");
        return run;
    }

    /// <summary>The thread got its core now, whatever the host does meanwhile, and has run <paramref name="cycles"/>.</summary>
    private static void JustGotItsCore(GuestRun run, long cycles)
    {
        run.Thread.TurnSince = Stopwatch.GetTimestamp() + (Stopwatch.Frequency * 3600);
        run.Thread.TurnStartCycles = run.Thread.OwnCycles - cycles;
    }

    private void JoinAll(params GuestRun[] runs)
    {
        foreach (GuestRun run in runs)
        {
            _h.Join(run);
        }
    }

    /// <summary>The file thread got its core a moment ago and three threads that outrank it arrive: it stays until it has
    /// run 0.5 ms, then the third one has its core. The other two runners are asked nothing meanwhile.</summary>
    [Fact]
    public void ALoaderThatJustGotItsCoreKeepsItForHalfAMillisecondOfGuestTime()
    {
        ManualResetEventSlim check = Gate(), end = Gate();
        GuestRun render = Runner("render", 94, Core0, end, end);
        GuestRun main = Runner("main", 96, Core1, end, end);
        GuestRun file = Runner("file", 158, AnyCore, check, end);
        JustGotItsCore(file, 0);
        long asked = Scheduler.PreemptRequests;
        long heldBack = Scheduler.HeldBack;
        GuestRun job = InLine("job", 98, Core2, end);

        Assert.False(Scheduler.ShouldYield(file.Thread));
        Assert.Equal(asked, Scheduler.PreemptRequests);
        JustGotItsCore(file, Scheduler.HoldCycles - 1);
        Assert.False(Scheduler.ShouldYield(file.Thread));
        Assert.False(Scheduler.ShouldYield(render.Thread));
        Assert.False(Scheduler.ShouldYield(main.Thread));
        Assert.Equal(heldBack + 1, Scheduler.HeldBack); // one wait, however many checks

        JustGotItsCore(file, Scheduler.HoldCycles);
        Assert.True(Scheduler.ShouldYield(file.Thread));
        check.Set();
        Until(() => _order.Contains("job"), "the job thread to run");
        Assert.True(Scheduler.IsWaitingForCore(file.Thread));
        Assert.True(Scheduler.LongestHeldBackMicroseconds > 0);
        end.Set();
        JoinAll(render, main, file, job);
    }

    /// <summary>Half the guest time is not half the host time: a host that runs the loader slowly ends the hold.</summary>
    [Fact]
    public void AHoldEndsAfterTwoMillisecondsOfHostTime()
    {
        ManualResetEventSlim end = Gate();
        GuestRun render = Runner("render", 94, Core0, end, end);
        GuestRun main = Runner("main", 96, Core1, end, end);
        GuestRun file = Runner("file", 158, AnyCore, end, end);
        GuestRun job = InLine("job", 98, Core2, end);
        JustGotItsCore(file, 0);
        Assert.False(Scheduler.ShouldYield(file.Thread));
        file.Thread.TurnSince = Stopwatch.GetTimestamp() - (Stopwatch.Frequency * Scheduler.HoldMilliseconds / 1000);
        Assert.True(Scheduler.ShouldYield(file.Thread));
        end.Set();
        JoinAll(render, main, file, job);
    }

    /// <summary>A loader pinned to one core, and a thread above 0x80, leave at once as without the key; with the key off
    /// so does every thread. Priority 0x80 itself is a loader's.</summary>
    [Theory]
    [InlineData(158, Core2, true, true)]
    [InlineData(0x7F, AnyCore, true, true)]
    [InlineData(158, AnyCore, false, true)]
    [InlineData(0x80, AnyCore, true, false)]
    [InlineData(158, Core0 | Core2, true, false)]
    [InlineData(158, 0, true, false)]
    public void OnlyALowPriorityThreadOfSeveralCoresIsHeld(int priority, int mask, bool key, bool leaves)
    {
        Scheduler.MinHold = key;
        ManualResetEventSlim end = Gate();
        GuestRun render = Runner("render", 94, Core0, end, end);
        GuestRun main = Runner("main", 96, Core1, end, end);
        GuestRun runner = Runner("runner", priority, mask, end, end);
        JustGotItsCore(runner, 0);
        long asked = Scheduler.PreemptRequests;
        long heldBack = Scheduler.HeldBack;
        GuestRun job = InLine("job", 98, Core2, end);
        Assert.Equal(leaves, Scheduler.ShouldYield(runner.Thread));
        Assert.Equal(leaves ? asked + 1 : asked, Scheduler.PreemptRequests);
        Assert.Equal(leaves ? heldBack : heldBack + 1, Scheduler.HeldBack);
        end.Set();
        JoinAll(render, main, runner, job);
    }

    /// <summary>The thread kept in line is not sent to another core, whose runner it outranks: it waits for the loader's.
    /// A second thread that arrives takes the next lowest runner's place, as if the first ran already.</summary>
    [Fact]
    public void AThreadKeptInLinePushesNobodyElseOut()
    {
        ManualResetEventSlim end = Gate();
        GuestRun job = Runner("job", 97, Core2, end, end);
        GuestRun secondJob = Runner("job2", 98, Core2, end, end);
        GuestRun file = Runner("file", 158, AnyCore, end, end);
        JustGotItsCore(file, 0);
        GuestRun sound = InLine("sound", 93, Core0, end);
        Assert.All([job, secondJob, file], runner => Assert.False(Scheduler.ShouldYield(runner.Thread)));

        GuestRun render = InLine("render", 94, Core0, end);
        Assert.False(Scheduler.ShouldYield(job.Thread));
        Assert.True(Scheduler.ShouldYield(secondJob.Thread));
        Assert.False(Scheduler.ShouldYield(file.Thread));
        end.Set();
        JoinAll(job, secondJob, file, sound, render);
    }

    /// <summary>A loader that blocks in its hold gives its core away there and then.</summary>
    [Fact]
    public void ALoaderThatBlocksLeavesAtOnce()
    {
        ManualResetEventSlim sleep = Gate(), wake = Gate(), end = Gate();
        GuestRun render = Runner("render", 94, Core0, end, end);
        GuestRun main = Runner("main", 96, Core1, end, end);
        GuestRun file = _h.Start(
            _ =>
            {
                _order.Enqueue("file");
                sleep.Wait();
                using (Scheduler.Block())
                {
                    wake.Wait();
                }
            },
            "file",
            158,
            AnyCore);
        Until(() => _order.Contains("file"), "the file thread to take a core");
        JustGotItsCore(file, 0);
        GuestRun job = InLine("job", 98, Core2, end);
        Assert.False(Scheduler.ShouldYield(file.Thread));
        sleep.Set();
        Until(() => _order.Contains("job"), "the job thread to run");
        wake.Set();
        end.Set();
        JoinAll(render, main, file, job);
    }

    /// <summary>With the starved threads' turn on too: the starved loader's core comes from a runner in its hold only once
    /// that ends.</summary>
    [Fact]
    public void AStarvedThreadWaitsForTheEndOfAHoldToo()
    {
        Scheduler.StarvedPick = true;
        ManualResetEventSlim end = Gate();
        GuestRun render = Runner("render", 94, Core0, end, end);
        GuestRun main = Runner("main", 96, Core1, end, end);
        GuestRun loader = Runner("loader", 160, AnyCore, end, end);
        JustGotItsCore(loader, 0);
        GuestRun file = InLine("file", 158, AnyCore, end);
        file.Thread.InLineSince = 1;
        Assert.All([render, main, loader], runner => Assert.False(Scheduler.ShouldYield(runner.Thread)));
        JustGotItsCore(loader, Scheduler.HoldCycles);
        Assert.False(Scheduler.ShouldYield(render.Thread));
        Assert.False(Scheduler.ShouldYield(main.Thread));
        Assert.True(Scheduler.ShouldYield(loader.Thread));
        end.Set();
        JoinAll(render, main, loader, file);
    }

    /// <summary>Two loaders of one priority: the turn between equals waits for the end of the hold too, and the loader that
    /// a higher priority then pushes out comes back before its equal, as with the key off.</summary>
    [Fact]
    public void ALoaderInItsHoldGivesNoTurnToAnEqual()
    {
        ManualResetEventSlim check = Gate(), jobEnd = Gate(), end = Gate();
        GuestRun render = Runner("render", 94, Core0, end, end);
        GuestRun main = Runner("main", 96, Core1, end, end);
        GuestRun file = Runner("file", 158, AnyCore, check, end);
        JustGotItsCore(file, 0);
        GuestRun secondFile = InLine("file2", 158, AnyCore, end);
        Assert.False(Scheduler.ShouldYield(file.Thread));
        GuestRun job = InLine("job", 98, Core2, jobEnd);
        Assert.False(Scheduler.ShouldYield(file.Thread));

        JustGotItsCore(file, Scheduler.HoldCycles);
        Assert.True(Scheduler.ShouldYield(file.Thread));
        check.Set();
        Until(() => _order.Contains("job"), "the job thread to run");
        Until(() => Scheduler.IsWaitingForCore(file.Thread), "the file thread in line");
        jobEnd.Set();
        Until(() => _order.Contains("file"), "the file thread to run again");
        Assert.True(Scheduler.IsWaitingForCore(secondFile.Thread));
        Assert.Equal(["job", "file"], _order);
        end.Set();
        JoinAll(render, main, file, secondFile, job);
    }

    /// <summary>With only an equal in line: it has its turn once the hold ends, and at once with the key off.</summary>
    [Theory]
    [InlineData(true, 0, false)]
    [InlineData(true, Scheduler.HoldCycles, true)]
    [InlineData(false, 0, true)]
    public void AnEqualHasItsTurnAfterTheHold(bool key, long cycles, bool leaves)
    {
        Scheduler.MinHold = key;
        ManualResetEventSlim end = Gate();
        GuestRun render = Runner("render", 94, Core0, end, end);
        GuestRun main = Runner("main", 96, Core1, end, end);
        GuestRun file = Runner("file", 158, AnyCore, end, end);
        GuestRun secondFile = InLine("file2", 158, AnyCore, end);
        JustGotItsCore(file, cycles);
        Assert.Equal(leaves, Scheduler.ShouldYield(file.Thread));
        end.Set();
        JoinAll(render, main, file, secondFile);
    }

    /// <summary>The compat core's runner stands for a processor of its own: it has no hold against its equals.</summary>
    [Fact]
    public void TheCompatCoresRunnerGivesItsTurnAtOnce()
    {
        ManualResetEventSlim slice = Gate(), end = Gate();
        GuestRun render = Runner("render", 94, Core0, end, end);
        GuestRun main = Runner("main", 96, Core1, end, end);
        bool running = false;
        GuestRun compat = _h.Start(
            th =>
            {
                Volatile.Write(ref running, true);
                slice.Wait();
                Scheduler.YieldToEquals(th);
                end.Wait();
            },
            "compat",
            158,
            AnyCore);
        Until(() => Volatile.Read(ref running), "the compat core's runner to take a core");
        GuestRun equal = InLine("equal", 158, AnyCore, end);
        JustGotItsCore(compat, 0);
        slice.Set();
        Until(() => _order.Contains("equal"), "the equal to run");
        end.Set();
        JoinAll(render, main, compat, equal);
    }

    /// <summary>The cores lost with under 0.5 ms run are counted with the key off as well: the report of a run without it
    /// says what it would change.</summary>
    [Theory]
    [InlineData(0, 1)]
    [InlineData(Scheduler.HoldCycles, 0)]
    public void AShortTurnLostIsCounted(long cycles, int counted)
    {
        Scheduler.MinHold = false;
        ManualResetEventSlim check = Gate(), end = Gate();
        GuestRun render = Runner("render", 94, Core0, end, end);
        GuestRun main = Runner("main", 96, Core1, end, end);
        GuestRun file = Runner("file", 158, AnyCore, check, end);
        JustGotItsCore(file, cycles);
        GuestRun job = InLine("job", 98, Core2, end);
        long before = Scheduler.ShortTurnLosses;
        check.Set();
        Until(() => Scheduler.IsWaitingForCore(file.Thread), "the file thread in line");
        Assert.Equal(before + counted, Scheduler.ShortTurnLosses);
        Assert.Contains($"; low-priority cores lost with under 0.5 ms run {before + counted}; ", Scheduler.StarvedLine());
        end.Set();
        JoinAll(render, main, file, job);
    }

    [Fact]
    public void TheLogTellsTheStateOfTheKey()
    {
        Scheduler.MinHold = false;
        Assert.Contains(" ms (VITASHARP_SCHED_MIN_HOLD off); ", Scheduler.StarvedLine());
        Scheduler.MinHold = true;
        Assert.Contains(" ms (VITASHARP_SCHED_MIN_HOLD on); ", Scheduler.StarvedLine());
    }
}
