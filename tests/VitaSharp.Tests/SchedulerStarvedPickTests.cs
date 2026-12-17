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

    /// <summary>A thread pinned to one core takes nobody's, however long it waits and although the console would be
    /// running it: main (core 1) behind the sound and render threads of core 0. With such turns FIFA 13's render thread
    /// waited two to three times as long for a core and the game went no faster. With the masks off these threads go by
    /// priority alone.</summary>
    [Fact]
    public void AStarvedThreadOfOneCoreTakesNobodysCore()
    {
        ManualResetEventSlim check = Gate(), end = Gate();
        GuestRun sound = Runner("sound", 93, Core0, check, end);
        GuestRun render = Runner("render", 94, Core0, check, end);
        GuestRun job = Runner("job", 96, Core2, check, end);
        GuestRun main = InLine("main", 97, Core1, end);
        SetWait(main, starved: true);
        Assert.All([sound, render, job], runner => Assert.False(Scheduler.ShouldYield(runner.Thread)));
        check.Set();
        end.Set();
        JoinAll(sound, render, job, main);
    }

    /// <summary>Nor does its wait change who a freed core goes to: the highest priority in line, as without the
    /// rule.</summary>
    [Fact]
    public void AFreedCoreGoesByPriorityWhenOnlyThreadsOfOneCoreAreStarved()
    {
        ManualResetEventSlim check = Gate(), firstEnd = Gate(), end = Gate();
        check.Set();
        GuestRun first = Runner("first", 90, Core1, check, firstEnd);
        GuestRun sound = Runner("sound", 93, Core0, check, end);
        GuestRun job = Runner("job", 96, Core2, check, end);
        Until(() => _order.Count == 3, "the three runners");
        GuestRun render = InLine("render", 94, Core0, end);
        GuestRun main = InLine("main", 96, Core1, end);
        SetWait(render, starved: true);
        SetWait(main, starved: true);
        firstEnd.Set();
        Until(() => _order.Count >= 4, "a thread to take the freed core");
        Assert.Equal("render", _order.ElementAt(3));
        end.Set();
        JoinAll(first, sound, job, render, main);
    }

    /// <summary>Two cores in a mask are enough, and no mask is every core: such a thread still takes its turn from the
    /// second thread of a busy core.</summary>
    [Theory]
    [InlineData(Core1 | Core2)]
    [InlineData(0)]
    public void AStarvedThreadOfSeveralCoresStillTakesItsTurn(int mask)
    {
        ManualResetEventSlim check = Gate(), end = Gate();
        GuestRun sound = Runner("sound", 93, Core0, check, end);
        GuestRun render = Runner("render", 94, Core0, check, end);
        GuestRun job = Runner("job", 96, Core2, check, end);
        GuestRun file = InLine("file", 158, mask, end);
        SetWait(file, starved: true);
        Assert.False(Scheduler.ShouldYield(sound.Thread));
        Assert.True(Scheduler.ShouldYield(render.Thread));
        Assert.False(Scheduler.ShouldYield(job.Thread));
        check.Set();
        end.Set();
        JoinAll(sound, render, job, file);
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

    /// <summary>A thread the console would run takes its core at once from a runner the console would not, also one of a
    /// higher priority, and the two do not go on taking it from each other.</summary>
    [Fact]
    public void AWokenThreadTakesTheCoreOfTheSecondThreadOfABusyCore()
    {
        ManualResetEventSlim check = Gate(), otherCheck = Gate(), end = Gate();
        GuestRun render = Runner("render", 94, Core0, check, end);
        GuestRun other = Runner("other", 95, Core0, otherCheck, end);
        GuestRun file = Runner("file", 158, AnyCore, check, end);
        GuestRun main = InLine("main", 96, Core1, end);
        SetWait(main, starved: false);
        Assert.False(Scheduler.ShouldYield(render.Thread));
        Assert.True(Scheduler.ShouldYield(other.Thread));
        Assert.False(Scheduler.ShouldYield(file.Thread));
        otherCheck.Set();
        Until(() => _order.Contains("main"), "main to run");
        Until(() => Scheduler.IsWaitingForCore(other.Thread), "the other thread in line");
        Assert.All([render, main, file], runner => Assert.False(Scheduler.ShouldYield(runner.Thread))); // settled
        check.Set();
        end.Set();
        JoinAll(render, other, file, main);
    }

    /// <summary>A second thread of a busy core waits, as on the console: neither main nor the file thread leaves for
    /// it.</summary>
    [Fact]
    public void AWokenThreadTheConsoleWouldNotRunTakesNoCore()
    {
        ManualResetEventSlim check = Gate(), end = Gate();
        GuestRun render = Runner("render", 94, Core0, check, end);
        GuestRun main = Runner("main", 96, Core1, check, end);
        GuestRun file = Runner("file", 158, AnyCore, check, end);
        GuestRun other = InLine("other", 95, Core0, end);
        SetWait(other, starved: false);
        Assert.All([render, main, file], runner => Assert.False(Scheduler.ShouldYield(runner.Thread)));
        check.Set();
        end.Set();
        JoinAll(render, main, file, other);
    }

    /// <summary>The turn a runner of several cores gives to an equal stays with the equal, not with a second thread of a
    /// busy core.</summary>
    [Fact]
    public void TheTurnOfARunnerOfSeveralCoresGoesToItsEqual()
    {
        Scheduler.EqualPrioritySlicing = true;
        ManualResetEventSlim check = Gate(), fileCheck = Gate(), end = Gate();
        GuestRun render = Runner("render", 94, Core0, check, end);
        GuestRun main = Runner("main", 96, Core1, check, end);
        GuestRun file = Runner("file", 158, AnyCore, fileCheck, end);
        GuestRun other = InLine("other", 95, Core0, end);
        GuestRun loader = InLine("loader", 158, AnyCore, end);
        SetWait(other, starved: false);
        SetWait(loader, starved: false);
        fileCheck.Set();
        Until(() => !_order.IsEmpty, "a thread to take the file thread's turn");
        Assert.Equal("loader", _order.First());
        check.Set();
        end.Set();
        JoinAll(render, main, file, other, loader);
    }

    /// <summary>A low-priority thread that loses its core and waits is in the report, with the thread that took it.</summary>
    [Fact]
    public void ALostCoreIsReported()
    {
        ManualResetEventSlim check = Gate(), end = Gate();
        GuestRun render = Runner("render", 94, Core0, end, end);
        GuestRun main = Runner("main", 96, Core1, end, end);
        GuestRun loader = Runner("loader of the report", 158, AnyCore, check, end);
        GuestRun job = _h.Start(_ => end.Wait(), "job", 97, Core2);
        Until(() => Scheduler.IsWaitingForCore(job.Thread), "the job thread in line");
        check.Set();
        Until(() => Scheduler.IsWaitingForCore(loader.Thread), "the loader in line");
        Until(() => Volatile.Read(ref loader.Thread.InLineSince) != 0, "the loader's wait to count");
        Thread.Sleep(5); // a wait over the reported 1 ms; longer on a busy host changes nothing
        end.Set();
        JoinAll(render, main, loader, job);
        Assert.Contains($"loader of the report 0x{loader.Thread.Uid:X} to 0x{job.Thread.Uid:X} ", Scheduler.CoreLossLine());
    }

    /// <summary>Only a starved thread, and the one a starved turn goes to, keep their core by the rule: a job thread that
    /// merely found a core free gives it to the render thread that outranks it, whatever the rule did before.</summary>
    [Fact]
    public void AThreadThatFoundAFreeCoreIsNotProtected()
    {
        ManualResetEventSlim renderCheck = Gate(), renderSleep = Gate(), renderWake = Gate(), fileEnd = Gate(), end = Gate();
        GuestRun render = _h.Start(
            th =>
            {
                _order.Enqueue("render first");
                renderCheck.Wait();
                Scheduler.Yield(th);
                _order.Enqueue("render again");
                renderSleep.Wait();
                using (Scheduler.Block())
                {
                    _order.Enqueue("render asleep");
                    renderWake.Wait();
                }

                _order.Enqueue("render awake");
                end.Wait();
            },
            "render",
            94,
            Core0);
        Until(() => _order.Contains("render first"), "render to take a core");
        GuestRun main = Runner("main", 96, Core1, end, end);
        GuestRun file = _h.Start(_ => fileEnd.Wait(), "file", 158, AnyCore);
        GuestRun sound = _h.Start(
            _ =>
            {
                _order.Enqueue("sound");
                end.Wait();
            },
            "sound",
            93,
            Core0);
        Until(() => Scheduler.IsWaitingForCore(sound.Thread), "the sound thread in line");
        renderCheck.Set();
        Until(() => _order.Contains("sound"), "the sound thread to run");
        fileEnd.Set();
        Until(() => _order.Contains("render again"), "render on the file thread's core");
        renderSleep.Set();
        Until(() => _order.Contains("render asleep"), "render to sleep");
        ManualResetEventSlim jobCheck = Gate();
        GuestRun job = Runner("job", 97, Core2, jobCheck, end);
        renderWake.Set();
        Until(() => Scheduler.IsWaitingForCore(render.Thread), "render in line");
        Assert.True(Scheduler.ShouldYield(job.Thread));
        jobCheck.Set();
        Until(() => _order.Contains("render awake"), "render on the job thread's core");
        end.Set();
        JoinAll(render, main, file, sound, job);
    }

    /// <summary>A thread that takes a runner's core by priority is an ordinary runner, also when the one that left kept its
    /// core by the rule: the thread that outranks it takes the place, as when it had found the core free.</summary>
    [Fact]
    public void AThreadThatTookItsCoreByPriorityIsNotProtected()
    {
        ManualResetEventSlim fileCheck = Gate(), end = Gate();
        GuestRun render = Runner("render", 94, Core0, end, end);
        GuestRun main = Runner("main", 96, Core1, end, end);
        GuestRun file = Runner("file", 158, AnyCore, fileCheck, end);
        GuestRun job = InLine("job", 97, Core2, end);
        SetWait(job, starved: false);
        fileCheck.Set();
        Until(() => _order.Contains("job"), "the job thread on the file thread's core");
        GuestRun other = InLine("other", 95, Core0, end);
        SetWait(other, starved: false);
        Assert.True(Scheduler.ShouldYield(job.Thread));
        end.Set();
        JoinAll(render, main, file, job, other);
    }

    /// <summary>A runner of several cores gives its turn to an equal that can take it, not to one whose only core is busy:
    /// it would take its own core again, at every check.</summary>
    [Theory]
    [InlineData(true, Core0, false)]
    [InlineData(true, AnyCore, true)]
    [InlineData(false, Core0, true)]
    public void ARunnerOfSeveralCoresLeavesOnlyForAnEqualThatTakesItsTurn(bool key, int equal, bool leaves)
    {
        Scheduler.StarvedPick = key;
        Scheduler.EqualPrioritySlicing = true;
        ManualResetEventSlim end = Gate();
        GuestRun render = Runner("render", 94, Core0, end, end);
        GuestRun main = Runner("main", 96, Core1, end, end);
        GuestRun file = Runner("file", 158, AnyCore, end, end);
        GuestRun loader = InLine("loader", 158, equal, end);
        SetWait(loader, starved: false);
        Assert.Equal(leaves, Scheduler.ShouldYield(file.Thread));
        end.Set();
        JoinAll(render, main, file, loader);
    }

    /// <summary>The turn given to an equal is no lost core: such turns, one after the other, would push the real ones out
    /// of the report.</summary>
    [Fact]
    public void ATurnGivenToAnEqualIsNotReportedAsALostCore()
    {
        Scheduler.EqualPrioritySlicing = true;
        ManualResetEventSlim fileCheck = Gate(), end = Gate();
        GuestRun render = Runner("render", 94, Core0, end, end);
        GuestRun main = Runner("main", 96, Core1, end, end);
        GuestRun file = Runner("giver of a turn", 158, AnyCore, fileCheck, end);
        GuestRun loader = InLine("loader", 158, AnyCore, end);
        SetWait(loader, starved: false);
        fileCheck.Set();
        Until(() => _order.Contains("loader"), "the loader to take the turn");
        Until(() => Volatile.Read(ref file.Thread.InLineSince) != 0, "the giver's wait to count");
        Thread.Sleep(5); // a wait over the reported 1 ms; longer on a busy host changes nothing
        end.Set();
        JoinAll(render, main, file, loader);
        Assert.DoesNotContain("giver of a turn", Scheduler.CoreLossLine());
    }

    /// <summary>Two cores in a mask are several: the runner keeps its core while the mask names them, and no longer from
    /// the moment it names one.</summary>
    [Fact]
    public void TheProtectionOfARunnerOfTwoCoresEndsWithItsMask()
    {
        ManualResetEventSlim end = Gate();
        GuestRun render = Runner("render", 94, Core0, end, end);
        GuestRun main = Runner("main", 96, Core1, end, end);
        GuestRun file = Runner("file", 158, Core1 | Core2, end, end);
        GuestRun sound = InLine("sound", 93, Core0, end);
        SetWait(sound, starved: false);
        Assert.False(Scheduler.ShouldYield(file.Thread));
        Assert.True(Scheduler.ShouldYield(render.Thread));
        file.Thread.Affinity = Core2;
        Scheduler.AffinityChanged(file.Thread);
        Assert.True(Scheduler.ShouldYield(file.Thread));
        Assert.False(Scheduler.ShouldYield(render.Thread));
        end.Set();
        JoinAll(render, main, file, sound);
    }

    /// <summary>The whole hand-over: the woken sound thread runs on its core, the render thread it took it from waits in
    /// line, and the file thread keeps its own core all along.</summary>
    [Fact]
    public void TheWokenThreadRunsWhileTheRunnerOfSeveralCoresGoesOn()
    {
        ManualResetEventSlim renderCheck = Gate(), end = Gate();
        GuestRun render = Runner("render", 94, Core0, renderCheck, end);
        GuestRun main = Runner("main", 96, Core1, end, end);
        GuestRun file = Runner("file", 158, AnyCore, end, end);
        GuestRun sound = InLine("sound", 93, Core0, end);
        SetWait(sound, starved: false);
        renderCheck.Set();
        Until(() => _order.Contains("sound"), "the sound thread to run");
        Until(() => Scheduler.IsWaitingForCore(render.Thread), "the render thread in line");
        SetWait(render, starved: false);
        Assert.False(Scheduler.ShouldYield(file.Thread));
        Assert.False(Scheduler.IsWaitingForCore(file.Thread));
        Assert.False(Scheduler.ShouldYield(sound.Thread));
        end.Set();
        JoinAll(render, main, file, sound);
    }

    /// <summary>With the key off the masks and the time in line decide nothing: whatever they are, the runner of the lowest
    /// priority leaves for the thread in line that outranks it and no other one does, and no core counts as given by the
    /// rule. The same threads with the key on answer otherwise for some of the masks, so the comparison can fail.</summary>
    [Fact]
    public void WithTheKeyOffOnlyThePriorityDecides()
    {
        int[] masks = [0, Core0, Core1, Core2, Core1 | Core2, AnyCore];
        ManualResetEventSlim check = Gate(), end = Gate();
        GuestRun render = Runner("render", 94, Core0, check, end);
        GuestRun job = Runner("job", 96, Core2, check, end);
        GuestRun file = Runner("file", 158, AnyCore, check, end);
        GuestRun sound = InLine("sound", 93, Core0, end);
        GuestRun loader = InLine("loader", 160, AnyCore, end);
        GuestRun[] threads = [render, job, file, sound, loader];
        int[] original = [.. threads.Select(run => run.Thread.Affinity)];
        long picks = Scheduler.StarvedPicks;
        int combinations = 0, otherwiseWithTheKey = 0;
        foreach (bool starved in new[] { false, true })
        {
            SetWait(sound, starved);
            SetWait(loader, starved);
            for (int combination = 0; combination < masks.Length * masks.Length * masks.Length * masks.Length * masks.Length; combination++)
            {
                int rest = combination;
                foreach (GuestRun run in threads)
                {
                    run.Thread.Affinity = masks[rest % masks.Length];
                    rest /= masks.Length;
                }

                Scheduler.StarvedPick = false;
                Assert.True(
                    !Scheduler.ShouldYield(render.Thread) && !Scheduler.ShouldYield(job.Thread) && Scheduler.ShouldYield(file.Thread),
                    $"masks {combination}, starved {starved}");
                Scheduler.StarvedPick = true;
                otherwiseWithTheKey += Scheduler.ShouldYield(file.Thread) ? 0 : 1;
                combinations++;
            }
        }

        Scheduler.StarvedPick = false;
        Assert.Equal(2 * 7776, combinations);
        Assert.True(otherwiseWithTheKey > 0);
        for (int i = 0; i < threads.Length; i++)
        {
            threads[i].Thread.Affinity = original[i];
        }

        check.Set();
        end.Set();
        JoinAll(threads);
        Assert.Equal(picks, Scheduler.StarvedPicks);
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
