using System.Collections.Concurrent;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The scheduler's contract with the guest, as threadmgr does it (FW 3.74, os0:kd/threadmgr.skprx): who gets an emulated
/// core first, by priority and by arrival; when a running thread gives its core away (a higher-priority thread
/// waiting, or an equal-priority one with every core busy); where a thread that gave its core away goes back in line
/// (the head of its priority when preempted, the tail when it made room for an equal-priority thread). A performance
/// change that alters the order among threads breaks one of these.
/// The order is forced by the test, never by host timing: holder threads keep the application's cores busy until they
/// are let go, each thread is seen in line for a core (<see cref="Scheduler.IsWaitingForCore"/>) before the next one
/// starts, and the outcome is the order the threads got their core in.
/// </summary>
[Collection("guest")]
public sealed class SchedulerContractTests(GuestMemoryFixture fx) : IDisposable
{
    private readonly HleHarness _h = new(fx, "sched");
    private readonly List<ManualResetEventSlim> _gates = [];
    private readonly ConcurrentQueue<string> _order = new();

    public void Dispose()
    {
        foreach (ManualResetEventSlim gate in _gates)
        {
            gate.Set();
        }

        _h.Dispose();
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

    /// <summary>A thread that takes a core and keeps it (it never checks for preemption) until its gate opens.</summary>
    private GuestRun Holder(ManualResetEventSlim gate, string name)
    {
        bool running = false;
        GuestRun run = _h.Start(_ =>
        {
            Volatile.Write(ref running, true);
            gate.Wait();
        }, name, 64);
        Until(() => Volatile.Read(ref running), $"{name} to take a core");
        return run;
    }

    /// <summary>Fills the application's cores, all but <paramref name="leaveFree"/>, with holders.</summary>
    private List<GuestRun> FillCores(ManualResetEventSlim gate, int leaveFree = 0)
    {
        Assert.Equal(3, Scheduler.Cores); // the Vita gives applications three cores
        var holders = new List<GuestRun>();
        for (int i = 0; i < Scheduler.Cores - leaveFree; i++)
        {
            holders.Add(Holder(gate, $"holder{i}"));
        }

        return holders;
    }

    /// <summary>Starts a thread that writes its name down once it has a core, and makes sure it is in line first.</summary>
    private GuestRun Queued(string name, int priority, Action<GuestThread>? then = null)
    {
        GuestRun run = _h.Start(th =>
        {
            _order.Enqueue(name);
            then?.Invoke(th);
        }, name, priority);
        Until(() => Scheduler.IsWaitingForCore(run.Thread), $"{name} in line for a core");
        return run;
    }

    private void JoinAll(IEnumerable<GuestRun> runs)
    {
        foreach (GuestRun run in runs)
        {
            _h.Join(run);
        }
    }

    /// <summary>Freed cores go to the highest-priority threads waiting (lower number first), whatever the order the
    /// threads got in line in: with three cores freed at once, the three highest priorities run and the others stay in
    /// line until one of them is done.</summary>
    [Fact]
    public void FreedCoresGoToTheHighestPriorityWaiters()
    {
        ManualResetEventSlim gate = Gate(), hold = Gate();
        List<GuestRun> holders = FillCores(gate);
        GuestRun[] waiters = [.. new[] { 160, 100, 130, 191, 64 }.Select(priority => Queued($"p{priority}", priority, _ => hold.Wait()))];
        gate.Set(); // every holder lets go: three cores free at once
        Until(() => _order.Count == 3, "three waiters to take the freed cores");
        Assert.Equal(["p100", "p130", "p64"], _order.Order());
        Assert.True(Scheduler.IsWaitingForCore(waiters[0].Thread)); // p160
        Assert.True(Scheduler.IsWaitingForCore(waiters[3].Thread)); // p191
        hold.Set();
        JoinAll(holders);
        JoinAll(waiters);
        Assert.Equal(["p160", "p191"], _order.Skip(3).Order());
    }

    /// <summary>A thread that waited for a core accounts the wait (count and host time) and, the wait being long, who
    /// held the other cores when it got one; the F8 thread description and the PERF cycles line show it. The wait's length
    /// is forced by the test (the holders let go only after the waiter is seen in line and 2 ms have passed), not
    /// judged against a host-time limit.</summary>
    [Fact]
    public void AWaitForACoreIsAccountedWithTheThreadsThatHeldTheCores()
    {
        ManualResetEventSlim first = Gate(), rest = Gate();
        List<GuestRun> holders = [Holder(first, "holder0"), Holder(rest, "holder1"), Holder(rest, "holder2")];
        GuestRun waiter = Queued("waiter", 160);
        Assert.Equal(0, waiter.Thread.CoreWaitCount);
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (waited.Elapsed < TimeSpan.FromMilliseconds(2))
        {
            Thread.Yield();
        }

        first.Set(); // one core: the waiter takes it while holder1 and holder2 keep theirs
        _h.Join(waiter);
        rest.Set();
        JoinAll(holders);
        Assert.Equal(1, waiter.Thread.CoreWaitCount);
        Assert.True(waiter.Thread.CoreWaitTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency >= 2);
        Assert.True(waiter.Thread.LongestCoreWaitMicroseconds >= 2000);
        // the 2 ms with every core held count as such; only the hand-over to the host running the waiter is latency
        Assert.True(waiter.Thread.CoreBusyWaitTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency >= 2);
        Assert.True(waiter.Thread.CoreBusyWaitTicks <= waiter.Thread.CoreWaitTicks);
        Assert.DoesNotContain("'holder0'", waiter.Thread.LongestCoreWaitHolders);
        Assert.Contains("'holder1'", waiter.Thread.LongestCoreWaitHolders);
        Assert.Contains("'holder2'", waiter.Thread.LongestCoreWaitHolders);
        Assert.Contains("core-waits=1", waiter.Thread.Describe());
    }

    /// <summary>
    /// A new longest wait for a core records its holders without allocating on the waiting thread: the record was a
    /// string built there (5.7 KB), so a blocking sceKernelLockMutex under host load, whose waiter took its core back
    /// late, broke MutexLockAllocationTests 2-3 times in 64. The waiter waits twice, the second time longer than the
    /// first (a new longest wait, so it records again); the lengths are forced by the test, as above.
    /// </summary>
    [Fact]
    public void ALongerWaitForACoreAllocatesNothingOnTheWaitingThread()
    {
        ManualResetEventSlim released = Gate(), go = Gate(), again = Gate(), releasedAgain = Gate();
        long allocated = -1;
        GuestRun waiter = _h.Start(self =>
        {
            Scheduler.Release(self);
            released.Set();
            go.Wait();
            Scheduler.Acquire(self); // warm-up: the first long wait
            Scheduler.Release(self);
            releasedAgain.Set();
            again.Wait();
            long before = GC.GetAllocatedBytesForCurrentThread();
            Scheduler.Acquire(self);
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        }, "waiter", 160);
        released.Wait();
        WaitBehindHolders(waiter, go, 2000);
        releasedAgain.Wait();
        long firstLongest = waiter.Thread.LongestCoreWaitMicroseconds;
        WaitBehindHolders(waiter, again, firstLongest + 2000);
        _h.Join(waiter);
        Assert.Equal(2, waiter.Thread.CoreWaitCount);
        Assert.True(firstLongest >= 2000, $"first wait {firstLongest} us");
        Assert.True(waiter.Thread.LongestCoreWaitMicroseconds > firstLongest, "the second wait is a new longest one, so it recorded its holders");
        // the threads that still held a core when it got one, never the waiter itself (a core handed to it put it among
        // the holders before the wait was noted)
        Assert.Equal(0L, allocated);
        Assert.DoesNotContain("'waiter'", waiter.Thread.LongestCoreWaitHolders);
    }

    /// <summary>Fills the cores with holders, lets <paramref name="waiter"/> get in line through <paramref name="go"/>,
    /// keeps the cores at least <paramref name="microseconds"/> and lets the holders go.</summary>
    private void WaitBehindHolders(GuestRun waiter, ManualResetEventSlim go, long microseconds)
    {
        ManualResetEventSlim gate = Gate();
        List<GuestRun> holders = FillCores(gate);
        go.Set();
        Until(() => Scheduler.IsWaitingForCore(waiter.Thread), "the waiter in line for a core");
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (waited.Elapsed < TimeSpan.FromTicks(microseconds * 10))
        {
            Thread.Yield();
        }

        gate.Set();
        JoinAll(holders);
    }

    /// <summary>With one core freed at a time, the order is the full priority order.</summary>
    [Fact]
    public void OneFreedCoreAtATimeRunsTheWaitersInPriorityOrder()
    {
        ManualResetEventSlim rest = Gate(), first = Gate();
        GuestRun one = Holder(first, "holder-first");
        List<GuestRun> others = [Holder(rest, "holder-a"), Holder(rest, "holder-b")];
        GuestRun[] waiters = [Queued("p160", 160), Queued("p100", 100), Queued("p130", 130), Queued("p191", 191), Queued("p64", 64)];
        first.Set(); // one core: each waiter runs, finishes and hands it to the next
        JoinAll(waiters);
        Assert.Equal(["p64", "p100", "p130", "p160", "p191"], _order);
        rest.Set();
        _h.Join(one);
        JoinAll(others);
    }

    /// <summary>Threads of the same priority get a freed core in the order they got in line (threadmgr's ready queue is
    /// first come first served within a priority), not in whatever order the host wakes them.</summary>
    [Fact]
    public void EqualPriorityWaitersTakeTheCoreInArrivalOrder()
    {
        ManualResetEventSlim rest = Gate(), first = Gate();
        GuestRun one = Holder(first, "holder-first");
        List<GuestRun> others = [Holder(rest, "holder-a"), Holder(rest, "holder-b")];
        var waiters = new List<GuestRun>();
        for (int i = 0; i < 6; i++)
        {
            waiters.Add(Queued($"w{i}", 120));
        }

        first.Set();
        JoinAll(waiters);
        Assert.Equal(["w0", "w1", "w2", "w3", "w4", "w5"], _order);
        rest.Set();
        _h.Join(one);
        JoinAll(others);
    }

    /// <summary>
    /// When a running thread gives its core away at a check (<see cref="Scheduler.ShouldYield"/>): a higher-priority
    /// thread waits; an equal-priority one waits and every core is busy. A lower-priority waiter never takes the core
    /// of a running thread.
    /// </summary>
    [Fact]
    public void ARunningThreadYieldsOnlyToHigherOrEqualPriority()
    {
        ManualResetEventSlim gate = Gate(), runnerGate = Gate();
        List<GuestRun> holders = FillCores(gate, leaveFree: 1);
        bool running = false;
        GuestRun runner = _h.Start(_ =>
        {
            Volatile.Write(ref running, true);
            runnerGate.Wait();
        }, "runner", 120);
        Until(() => Volatile.Read(ref running), "the runner to take the last core");
        GuestThread r = runner.Thread;
        Assert.False(Scheduler.ShouldYield(r)); // nobody waiting
        GuestRun lower = Queued("p150", 150);
        Assert.False(Scheduler.ShouldYield(r)); // a lower priority does not preempt
        GuestRun equal = Queued("p120", 120);
        Assert.True(Scheduler.ShouldYield(r)); // equal priority, every core busy: it gets a turn
        GuestRun higher = Queued("p60", 60);
        Assert.True(Scheduler.ShouldYield(r)); // higher priority: preempts
        runnerGate.Set();
        gate.Set();
        JoinAll([runner, higher, equal, lower]);
        JoinAll(holders);
    }

    /// <summary>
    /// A thread preempted by a higher-priority one goes back to the head of its priority: once the higher-priority
    /// thread is done, it runs again before the equal-priority thread that was already waiting (threadmgr re-queues the
    /// preempted thread at the head of its ready queue; the wake-ups and new threads join the tail).
    /// </summary>
    [Fact]
    public void APreemptedThreadRunsAgainBeforeItsEqualPriorityWaiters()
    {
        ManualResetEventSlim gate = Gate(), go = Gate();
        List<GuestRun> holders = FillCores(gate, leaveFree: 1);
        bool running = false;
        GuestRun preempted = _h.Start(th =>
        {
            Volatile.Write(ref running, true);
            go.Wait();
            Scheduler.Yield(th); // its check: the higher-priority thread is waiting
            _order.Enqueue("preempted");
        }, "preempted", 120);
        Until(() => Volatile.Read(ref running), "the thread to be preempted to take the last core");
        GuestRun waiting = Queued("equal", 120);
        GuestRun higher = Queued("higher", 60);
        go.Set();
        JoinAll([preempted, higher, waiting]);
        Assert.Equal(["higher", "preempted", "equal"], _order);
        gate.Set();
        JoinAll(holders);
    }

    /// <summary>A thread that gives its core to an equal-priority thread (every core busy) goes to the tail of its
    /// priority: the threads of its priority that were waiting all run before it does again.</summary>
    [Fact]
    public void AThreadYieldingToItsEqualsGoesBehindThem()
    {
        ManualResetEventSlim gate = Gate(), go = Gate();
        List<GuestRun> holders = FillCores(gate, leaveFree: 1);
        bool running = false;
        GuestRun yielder = _h.Start(th =>
        {
            Volatile.Write(ref running, true);
            go.Wait();
            Scheduler.Yield(th);
            _order.Enqueue("yielder");
        }, "yielder", 120);
        Until(() => Volatile.Read(ref running), "the yielding thread to take the last core");
        GuestRun first = Queued("first", 120), second = Queued("second", 120);
        go.Set();
        JoinAll([yielder, first, second]);
        Assert.Equal(["first", "second", "yielder"], _order);
        gate.Set();
        JoinAll(holders);
    }
    /// <summary>A freed core wakes only the thread it goes to (threadmgr dispatches the head of the ready queue; Ryujinx's
    /// KScheduler and Vita3K's notify_one wake just that thread): the other threads in line sleep on. Waking them all made
    /// every hand-over a race among the waiting host threads, and with few host cores the chosen thread waited behind
    /// threads that only went back to sleep while guest time ran (Dead Space's mixer worker, 6-14 ms per wake-up on one
    /// host core: its music stopped). Same priority and a higher one waiting behind: each freed core wakes one thread.</summary>
    [Fact]
    public void AFreedCoreWakesOnlyTheThreadItGoesTo()
    {
        ManualResetEventSlim rest = Gate(), first = Gate(), hold = Gate();
        GuestRun one = Holder(first, "holder-first");
        List<GuestRun> others = [Holder(rest, "holder-a"), Holder(rest, "holder-b")];
        GuestRun[] waiters = [Queued("w1", 120, _ => hold.Wait()), Queued("w2", 120), Queued("w3", 64), Queued("w4", 191)];
        long[] before = [.. waiters.Select(w => Interlocked.Read(ref w.Thread.CoreWakes))];
        first.Set(); // one core freed: it goes to w3 (the highest priority), and only w3 is woken
        _h.Join(one);
        Until(() => _order.Count == 2, "w3 to hand its core to the next in line");
        Assert.Equal(["w3", "w1"], _order); // w3 finished: the core went to w1 (120, first in line), w1 keeps it
        Assert.Equal(0, Interlocked.Read(ref waiters[1].Thread.CoreWakes) - before[1]); // w2: still in line, never woken
        Assert.Equal(0, Interlocked.Read(ref waiters[3].Thread.CoreWakes) - before[3]); // w4: still in line, never woken
        Assert.True(Scheduler.IsWaitingForCore(waiters[1].Thread));
        Assert.True(Scheduler.IsWaitingForCore(waiters[3].Thread));
        hold.Set(); // w1's core goes to w2 (120 before 191)
        Until(() => _order.Contains("w2"), "w2 to take w1's core");
        rest.Set(); // only then a core for w4 (two cores freed at once go to two threads at once, in no set order)
        JoinAll(waiters);
        JoinAll(others);
        Assert.Equal(["w3", "w1", "w2", "w4"], _order.Take(4));
    }

    /// <summary>
    /// A freed core is the chosen thread's from the hand-over on, whether or not the host has run that thread yet: a
    /// second core freed meanwhile goes to the next thread in line at once, as threadmgr dispatches the ready queue's
    /// head onto each idle core. Before, the freed core only woke its thread and stayed free until that thread ran and
    /// took it, and the next waiter could not take the other free core while the first was still in line ahead of it:
    /// with several cores free, each waiter waited for the host to run the one before it (Dead Space's mixer workers on
    /// two host cores, up to 11.6 ms ready while every core was free, and its music stopped). The host running w1 late
    /// is forced by the test (<see cref="Scheduler.AfterCoreWake"/> holds w1 until w2 has run), not by host timing.
    /// </summary>
    [Fact]
    public void ASecondFreedCoreGoesToTheNextWaiterWhileTheFirstIsNotRunYet()
    {
        ManualResetEventSlim first = Gate(), second = Gate(), rest = Gate(), late = Gate();
        GuestRun holder0 = Holder(first, "holder0");
        GuestRun holder1 = Holder(second, "holder1");
        GuestRun holder2 = Holder(rest, "holder2");
        GuestRun w1 = Queued("w1", 160);
        GuestRun w2 = Queued("w2", 160);
        int w1Held = 0;
        Scheduler.AfterCoreWake = thread =>
        {
            if (thread == w1.Thread && Interlocked.Exchange(ref w1Held, 1) == 0)
            {
                late.Wait(); // the host has not run w1 yet
            }
        };
        try
        {
            first.Set(); // a core for w1 (first in line), which the host runs late
            _h.Join(holder0);
            Until(() => Volatile.Read(ref w1Held) == 1, "w1 to be woken for the freed core");
            second.Set(); // another core: w2's, though w1 has not taken its own yet
            _h.Join(holder1);
            Until(() => _order.Contains("w2"), "w2 to run on the second freed core while w1 is late");
            Assert.DoesNotContain("w1", _order);
            Assert.False(Scheduler.IsWaitingForCore(w1.Thread)); // w1 has its core: it is out of the line
        }
        finally
        {
            late.Set();
            Scheduler.AfterCoreWake = null;
        }

        _h.Join(w1);
        _h.Join(w2);
        rest.Set();
        _h.Join(holder2);
        Assert.Equal(["w2", "w1"], _order);
    }

    /// <summary>
    /// A higher-priority thread made ready while every core runs a lower-priority one (woken from a wait) takes a core at
    /// the next check of a running thread, and in the end the core given up is the lowest-priority runner's, as threadmgr
    /// preempts the lowest-priority running thread: the runner that happened to check first (p100) gives its core to the
    /// woken thread, then takes back the core of the lowest-priority runner (p160) at that one's check; p130 keeps its
    /// core. The checks happen in an order forced by the test (each runner's gate), never by host timing. The F8 thread
    /// description tells the thread holding a core from the one in line for one.
    /// </summary>
    [Fact]
    public void AWokenHigherPriorityThreadEndsUpPreemptingTheLowestPriorityRunner()
    {
        ManualResetEventSlim released = Gate(), wake = Gate(), finish = Gate();
        GuestRun sleeper = _h.Start(th =>
        {
            Scheduler.Release(th); // in a wait: no core
            released.Set();
            wake.Wait();
            Scheduler.Acquire(th); // woken: ready again
            _order.Enqueue("p64");
            finish.Wait();
        }, "p64", 64);
        released.Wait();
        var checks = new Dictionary<int, ManualResetEventSlim>();
        var runners = new Dictionary<int, GuestRun>();
        foreach (int priority in new[] { 100, 130, 160 })
        {
            ManualResetEventSlim check = Gate();
            checks[priority] = check;
            bool running = false;
            string name = $"p{priority}";
            runners[priority] = _h.Start(th =>
            {
                Volatile.Write(ref running, true);
                check.Wait();
                Scheduler.Yield(th); // its periodic check
                _order.Enqueue(name);
                finish.Wait();
            }, name, priority);
            Until(() => Volatile.Read(ref running), $"{name} to take a core");
        }

        wake.Set();
        Until(() => Scheduler.IsWaitingForCore(sleeper.Thread), "the woken thread in line for a core");
        Assert.All(runners.Values, runner => Assert.True(Scheduler.ShouldYield(runner.Thread)));
        checks[100].Set(); // p100 checks first: its core goes to the woken thread, p100 to the head of its priority
        Until(() => _order.Contains("p64") && Scheduler.IsWaitingForCore(runners[100].Thread), "p64 to run and p100 to wait");
        checks[160].Set(); // the lowest-priority runner checks: p100, waiting, is higher, so p160 gives its core to p100
        Until(() => _order.Contains("p100"), "p100 to take p160's core");
        checks[130].Set(); // p130 checks: nobody above it waits, it keeps its core
        Until(() => _order.Contains("p130"), "p130's check");
        Assert.True(Scheduler.IsWaitingForCore(runners[160].Thread));
        Assert.False(Scheduler.IsWaitingForCore(runners[130].Thread));
        // the F8 thread files say who holds a core and who is in line for one
        Assert.Contains(" core=in-line", runners[160].Thread.Describe());
        Assert.Contains(" core=held", runners[130].Thread.Describe());
        Assert.Equal(["p64", "p100", "p130"], _order);
        finish.Set();
        JoinAll([sleeper, .. runners.Values]);
        Assert.Equal("p160", _order.Last());
    }

    /// <summary>
    /// The delay threadmgr arms (FW 3.74, os0:kd/threadmgr.skprx, the delay common to every sceKernelDelayThread*
    /// export): a request of 1 to 199 us waits 200 us; the *200 exports raise anything under 201 us to 201 us first. The
    /// HLE used the request as is (a 1 us delay slept 30 us of guest time, the host reschedule latency) and 200 us as the
    /// *200 floor. Read from the delay's armed deadline on a stopped guest clock, never from the host's clock.
    /// </summary>
    [Theory]
    [InlineData("sceKernelDelayThread", 1u, 200L)]
    [InlineData("sceKernelDelayThread", 199u, 200L)]
    [InlineData("sceKernelDelayThread", 200u, 200L)]
    [InlineData("sceKernelDelayThread", 250u, 250L)]
    [InlineData("sceKernelDelayThreadCB", 1u, 200L)]
    [InlineData("sceKernelDelayThread200", 0u, 201L)]
    [InlineData("sceKernelDelayThread200", 200u, 201L)]
    [InlineData("sceKernelDelayThread200", 300u, 300L)]
    [InlineData("sceKernelDelayThreadCB200", 0u, 201L)]
    public void ADelayWaitsAtLeastThreadmgrsMinimum(string function, uint requestedUs, long armedUs)
    {
        using var clock = ControlledGuestClock.Stop();
        ThreadMgr threadMgr = _h.Module<ThreadMgr>();
        GuestRun sleeper = _h.Start(_ => Call(threadMgr, function, requestedUs), "delayer", 160);
        Until(() => sleeper.Thread.WaitLimitUs >= 0, "the delay to be armed");
        long armed = sleeper.Thread.WaitLimitUs;
        clock.Advance(armedUs + 1);
        _h.Join(sleeper);
        Assert.Equal(armedUs, armed);
    }
}
