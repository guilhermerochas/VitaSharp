using System.Collections.Concurrent;
using System.Diagnostics;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The turn of a starved thread (Scheduler.StarvedPick.cs, VITASHARP_SCHED_STARVED_PICK=1) and where it must not act.
/// The threads are FIFA 13's: render on core 0, main on core 1, two job threads on core 2 and the file thread, the
/// lowest priority, on any. With the masks off the second job thread runs on main's core while main waits, and the file
/// thread, which the console would run there, got no core for up to 134 ms: the commentary's next block came late and
/// the voice stayed on the same words. Whether the wait is long is set by the test (the time it got in line), never by
/// host timing.
/// </summary>
[Collection("guest")]
public sealed class SchedulerStarvedPickTests : IDisposable
{
    private const int Core0 = 0x10000, Core1 = 0x20000, Core2 = 0x40000, AnyCore = 0x70000;

    private readonly HleHarness _h;
    private readonly List<ManualResetEventSlim> _gates = [];
    private readonly ConcurrentQueue<string> _order = new();
    private readonly bool _starvedPick = Scheduler.StarvedPick;
    private readonly bool _affinity = Scheduler.CoreAffinity;
    private readonly bool _equalSlicing = Scheduler.EqualPrioritySlicing;

    public SchedulerStarvedPickTests(GuestMemoryFixture fx)
    {
        Scheduler.StarvedPick = true;
        Scheduler.CoreAffinity = false;
        _h = new HleHarness(fx, "starved");
    }

    public void Dispose()
    {
        foreach (ManualResetEventSlim gate in _gates)
        {
            gate.Set();
        }

        _h.Dispose();
        Scheduler.StarvedPick = _starvedPick;
        Scheduler.CoreAffinity = _affinity;
        Scheduler.EqualPrioritySlicing = _equalSlicing;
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
        GuestRun run = _h.Start(th =>
        {
            Volatile.Write(ref running, true);
            check.Wait();
            Scheduler.Yield(th);
            _order.Enqueue(name);
            end.Wait();
        }, name, priority, affinity);
        Until(() => Volatile.Read(ref running), $"{name} to take a core");
        return run;
    }

    /// <summary>A thread in line for a core, every core being taken.</summary>
    private GuestRun InLine(string name, int priority, int affinity, ManualResetEventSlim end)
    {
        GuestRun run = _h.Start(_ =>
        {
            _order.Enqueue(name);
            end.Wait();
        }, name, priority, affinity);
        Until(() => Scheduler.IsWaitingForCore(run.Thread), $"{name} in line for a core");
        return run;
    }

    /// <summary>The thread has been in line for long, or only just (a wait below the limit, whatever the host does).</summary>
    private static void SetWait(GuestRun run, bool starved)
    {
        run.Thread.InLineSince = starved ? 1 : Stopwatch.GetTimestamp() + (Stopwatch.Frequency * 3600);
    }

    private void JoinAll(params GuestRun[] runs)
    {
        foreach (GuestRun run in runs)
        {
            _h.Join(run);
        }
    }

    /// <summary>The starved file thread takes the core of the second job thread, the one the console would not be running
    /// (its core has the first one), keeps it against that thread, and leaves it the moment main, whose core it is on
    /// the console, is ready again.</summary>
    [Fact]
    public void AStarvedThreadTakesTheCoreOfARunnerTheConsoleWouldNotRun()
    {
        ManualResetEventSlim check = Gate(), jobCheck = Gate(), end = Gate();
        GuestRun render = Runner("render", 94, Core0, check, end);
        GuestRun job = Runner("job", 96, Core2, check, end);
        GuestRun secondJob = Runner("job2", 98, Core2, jobCheck, end);
        GuestRun file = InLine("file", 158, AnyCore, end);

        SetWait(file, starved: false);
        Assert.All([render, job, secondJob], runner => Assert.False(Scheduler.ShouldYield(runner.Thread))); // not yet

        SetWait(file, starved: true);
        Assert.False(Scheduler.ShouldYield(render.Thread));
        Assert.False(Scheduler.ShouldYield(job.Thread));
        Assert.True(Scheduler.ShouldYield(secondJob.Thread));
        jobCheck.Set();
        Until(() => _order.Contains("file"), "the file thread to run");
        Until(() => Scheduler.IsWaitingForCore(secondJob.Thread), "the second job thread in line");
        Assert.False(Scheduler.ShouldYield(file.Thread)); // the higher priority it took the core from does not take it back
        Assert.False(Scheduler.ShouldYield(render.Thread));
        Assert.False(Scheduler.ShouldYield(job.Thread));

        GuestRun main = InLine("main", 96, Core1, end);
        Assert.True(Scheduler.ShouldYield(file.Thread)); // on the console main's core is main's again
        check.Set();
        end.Set();
        JoinAll(render, job, secondJob, file, main);
    }

    /// <summary>A thread the console would not run either gets nothing, however long it waits: three higher priorities
    /// on their own three cores (strict priority), and three without masks (which the console also runs at once).</summary>
    [Theory]
    [InlineData(Core0, Core1, Core2)]
    [InlineData(0, 0, 0)]
    [InlineData(AnyCore, AnyCore, AnyCore)]
    [InlineData(Core0, AnyCore, Core2)]
    public void AThreadTheConsoleWouldNotRunKeepsWaiting(int first, int second, int third)
    {
        ManualResetEventSlim check = Gate(), end = Gate();
        GuestRun[] runners =
        [
            Runner("first", 94, first, check, end),
            Runner("second", 96, second, check, end),
            Runner("third", 98, third, check, end),
        ];
        GuestRun file = InLine("file", 158, AnyCore, end);
        SetWait(file, starved: true);
        Assert.All(runners, runner => Assert.False(Scheduler.ShouldYield(runner.Thread)));
        check.Set();
        Until(() => _order.Count == 3, "the three checks");
        Assert.True(Scheduler.IsWaitingForCore(file.Thread));
        end.Set();
        JoinAll([.. runners, file]);
        Assert.Equal("file", _order.Last());
    }

    /// <summary>A starved thread pinned to the core of a higher priority waits for it, as on the console, with another
    /// core's runner there for the taking.</summary>
    [Fact]
    public void AStarvedThreadPinnedToABusyCoreKeepsWaiting()
    {
        ManualResetEventSlim check = Gate(), end = Gate();
        GuestRun render = Runner("render", 94, Core0, check, end);
        GuestRun job = Runner("job", 96, Core2, check, end);
        GuestRun secondJob = Runner("job2", 98, Core2, check, end);
        GuestRun pinned = InLine("pinned", 158, Core0, end);
        SetWait(pinned, starved: true);
        Assert.All([render, job, secondJob], runner => Assert.False(Scheduler.ShouldYield(runner.Thread)));
        check.Set();
        end.Set();
        JoinAll(render, job, secondJob, pinned);
    }

    /// <summary>A freed core goes to the starved thread the console would run before a higher priority whose own core is
    /// taken; with the key off it goes by priority alone, as before.</summary>
    [Theory]
    [InlineData(true, "file")]
    [InlineData(false, "job2")]
    public void AFreedCoreGoesToTheStarvedThreadFirst(bool key, string expected)
    {
        Scheduler.StarvedPick = key;
        ManualResetEventSlim check = Gate(), mainEnd = Gate(), end = Gate();
        check.Set();
        GuestRun render = Runner("render", 94, Core0, check, end);
        GuestRun job = Runner("job", 96, Core2, check, end);
        GuestRun main = Runner("main", 96, Core1, check, mainEnd);
        Until(() => _order.Count == 3, "the three runners");
        GuestRun secondJob = InLine("job2", 98, Core2, end);
        GuestRun file = InLine("file", 158, AnyCore, end);
        SetWait(file, starved: true);
        SetWait(secondJob, starved: true);
        mainEnd.Set();
        Until(() => _order.Count == 4, "a thread to take the freed core");
        Assert.Equal(expected, _order.Last());
        end.Set();
        JoinAll(render, job, main, secondJob, file);
    }

    /// <summary>Higher priorities whose masks fit on three cores together are all running on the console, wherever a
    /// flexible one of them happens to be: a starved low priority takes the core of none, also when it is pinned to the
    /// core left over or when masks of two cores overlap.</summary>
    [Theory]
    [InlineData(Core0, AnyCore, Core1, Core2)]
    [InlineData(AnyCore, Core0 | Core1, Core0 | Core1, AnyCore)]
    [InlineData(AnyCore, Core1 | Core2, Core2, AnyCore)]
    public void RunnersWhoseMasksFitTogetherKeepTheirCores(int first, int second, int third, int low)
    {
        ManualResetEventSlim check = Gate(), end = Gate();
        GuestRun[] runners =
        [
            Runner("first", 90, first, check, end),
            Runner("second", 91, second, check, end),
            Runner("third", 92, third, check, end),
        ];
        GuestRun file = InLine("file", 158, low, end);
        SetWait(file, starved: true);
        Assert.All(runners, runner => Assert.False(Scheduler.ShouldYield(runner.Thread)));
        check.Set();
        end.Set();
        JoinAll([.. runners, file]);
    }

    /// <summary>A freed core goes to the highest priority in line the console would run, also when that thread only just
    /// got in line and a lower one has been starved for long.</summary>
    [Fact]
    public void AFreedCoreGoesToAHigherPriorityThatJustArrivedBeforeTheStarvedOne()
    {
        ManualResetEventSlim check = Gate(), firstEnd = Gate(), end = Gate();
        check.Set();
        GuestRun first = Runner("first", 80, Core0, check, firstEnd);
        GuestRun job = Runner("job", 85, Core2, check, end);
        GuestRun secondJob = Runner("job2", 90, Core2, check, end);
        Until(() => _order.Count == 3, "the three runners");
        GuestRun main = InLine("main", 96, Core1, end);
        GuestRun file = InLine("file", 158, AnyCore, end);
        SetWait(main, starved: false);
        SetWait(file, starved: true);
        firstEnd.Set();
        Until(() => _order.Count >= 4, "a thread to take the freed core");
        Assert.Equal("main", _order.ElementAt(3));
        end.Set();
        JoinAll(first, job, secondJob, main, file);
    }

    /// <summary>A thread that has its core by the rule gives its turn to an equal (the equal-priority turn), not to the
    /// higher priority the core was taken from, whether that one has been in line for long or not.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheTurnOfAnEqualStaysWithTheEqual(bool jobStarved)
    {
        Scheduler.EqualPrioritySlicing = true;
        ManualResetEventSlim check = Gate(), jobCheck = Gate(), fileCheck = Gate(), end = Gate();
        GuestRun render = Runner("render", 94, Core0, check, end);
        GuestRun job = Runner("job", 96, Core2, check, end);
        GuestRun secondJob = Runner("job2", 98, Core2, jobCheck, end);
        GuestRun file = _h.Start(th =>
        {
            _order.Enqueue("file");
            fileCheck.Wait();
            Scheduler.Yield(th);
            end.Wait();
        }, "file", 158, AnyCore);
        Until(() => Scheduler.IsWaitingForCore(file.Thread), "the file thread in line");
        SetWait(file, starved: true);
        jobCheck.Set();
        Until(() => _order.Contains("file"), "the file thread to run");
        Until(() => Scheduler.IsWaitingForCore(secondJob.Thread), "the second job thread in line");
        GuestRun loader = InLine("loader", 158, AnyCore, end);
        SetWait(loader, starved: false);
        SetWait(secondJob, starved: jobStarved);
        fileCheck.Set();
        Until(() => _order.Count == 2, "a thread to take the file thread's turn");
        Assert.Equal("loader", _order.Last());
        check.Set();
        end.Set();
        JoinAll(render, job, secondJob, file, loader);
    }

    /// <summary>A thread of several cores that runs already keeps its core when it wakes a thread pinned to another
    /// one's core: on the console the woken thread takes the place of the one on its own core. FIFA 13's file thread
    /// signals the sound thread of core 0 between a clip's header and its first block: losing its core there, the voice
    /// saw one without the other and repeated its ring for good.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ARunnerOfSeveralCoresKeepsItsCoreFromAThreadPinnedToAnotherOnes(bool key)
    {
        Scheduler.StarvedPick = key;
        ManualResetEventSlim check = Gate(), end = Gate();
        GuestRun render = Runner("render", 94, Core0, check, end);
        GuestRun main = Runner("main", 96, Core1, check, end);
        GuestRun file = Runner("file", 158, AnyCore, check, end);
        GuestRun sound = InLine("sound", 93, Core0, end);
        SetWait(sound, starved: false);
        Assert.Equal(key, Scheduler.ShouldYield(render.Thread));
        Assert.False(Scheduler.ShouldYield(main.Thread));
        Assert.Equal(!key, Scheduler.ShouldYield(file.Thread));
        check.Set();
        end.Set();
        JoinAll(render, main, file, sound);
    }

    /// <summary>It leaves its core when the console would take it too: the third core's own thread wakes; and games
    /// that give every thread every core, or no mask, keep strict priority.</summary>
    [Theory]
    [InlineData(Core0, Core1, AnyCore, Core2)]
    [InlineData(AnyCore, AnyCore, AnyCore, AnyCore)]
    [InlineData(0, 0, 0, 0)]
    [InlineData(0, 0, AnyCore, 0)]
    [InlineData(Core0, Core1, Core2, AnyCore)]
    public void TheLowestRunnerLeavesWhenTheConsoleWouldTakeItsCoreToo(int first, int second, int low, int woken)
    {
        ManualResetEventSlim check = Gate(), end = Gate();
        GuestRun render = Runner("render", 94, first, check, end);
        GuestRun main = Runner("main", 96, second, check, end);
        GuestRun file = Runner("file", 158, low, check, end);
        GuestRun job = InLine("job", 97, woken, end);
        SetWait(job, starved: false);
        Assert.False(Scheduler.ShouldYield(render.Thread));
        Assert.False(Scheduler.ShouldYield(main.Thread));
        Assert.True(Scheduler.ShouldYield(file.Thread));
        check.Set();
        end.Set();
        JoinAll(render, main, file, job);
    }

    /// <summary>A pinned runner is not protected: waiting for its own core with another one busy on lower work is what
    /// the masks cost (FIFA 13 went from 38 to 19 frames/s with them on).</summary>
    [Fact]
    public void APinnedLowPriorityRunnerStillGivesItsCore()
    {
        ManualResetEventSlim check = Gate(), end = Gate();
        GuestRun render = Runner("render", 94, Core0, check, end);
        GuestRun main = Runner("main", 96, Core1, check, end);
        GuestRun loader = Runner("loader", 158, Core2, check, end);
        GuestRun sound = InLine("sound", 93, Core0, end);
        SetWait(sound, starved: false);
        Assert.False(Scheduler.ShouldYield(render.Thread));
        Assert.True(Scheduler.ShouldYield(loader.Thread));
        check.Set();
        end.Set();
        JoinAll(render, main, loader, sound);
    }

    /// <summary>The rule looks at the cores at every check of every thread: it allocates nothing.</summary>
    [Fact]
    public void TheRuleAllocatesNothing()
    {
        ManualResetEventSlim check = Gate(), end = Gate();
        GuestRun render = Runner("render", 94, Core0, check, end);
        GuestRun job = Runner("job", 96, Core2, check, end);
        GuestRun secondJob = Runner("job2", 98, Core2, check, end);
        GuestRun file = InLine("file", 158, AnyCore, end);
        SetWait(file, starved: true);
        Assert.True(Scheduler.ShouldYield(secondJob.Thread));
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            Scheduler.ShouldYield(render.Thread);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        check.Set();
        end.Set();
        JoinAll(render, job, secondJob, file);
    }

    /// <summary>The key is off unless it is 1, and off the rule never asks a runner for its core.</summary>
    [Fact]
    public void ByDefaultAStarvedThreadKeepsWaiting()
    {
        Assert.False(Scheduler.StarvedPickFrom(null));
        Assert.False(Scheduler.StarvedPickFrom("0"));
        Assert.True(Scheduler.StarvedPickFrom("1"));
        Scheduler.StarvedPick = false;
        ManualResetEventSlim check = Gate(), end = Gate();
        GuestRun render = Runner("render", 94, Core0, check, end);
        GuestRun job = Runner("job", 96, Core2, check, end);
        GuestRun secondJob = Runner("job2", 98, Core2, check, end);
        GuestRun file = InLine("file", 158, AnyCore, end);
        SetWait(file, starved: true);
        Assert.All([render, job, secondJob], runner => Assert.False(Scheduler.ShouldYield(runner.Thread)));
        check.Set();
        end.Set();
        JoinAll(render, job, secondJob, file);
    }
}
