using System.Collections.Concurrent;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The scheduler's contract with the guest, as threadmgr does it (FW 3.74, os0:kd/threadmgr.skprx): who gets an emulated
/// core first, by priority and by arrival; when a running thread gives its core away (a higher-priority thread
/// waiting, never an equal-priority one: threadmgr has no time slice among equals); that a higher priority getting in
/// line (woken, created, its priority changed) interrupts the lowest-priority runner at once; where a thread that gave
/// its core away goes back in line (the head of its priority when preempted, the tail when the compat core made room
/// for an equal-priority thread). A performance
/// change that alters the order among threads breaks one of these.
/// The order is forced by the test, never by host timing: holder threads keep the application's cores busy until they
/// are let go, each thread is seen in line for a core (<see cref="Scheduler.IsWaitingForCore"/>) before the next one
/// starts, and the outcome is the order the threads got their core in.
/// Since the Metal Gear Solid 3 logo hang the three threadmgr rules of 01/12/2026 (no turn among equals, affinity
/// masks, priority change to the tail) are off by default and switched on by their keys: these tests switch them on
/// (threadmgr's mode) and the tests named "ByDefault..." check the default mode, so both stay covered.
/// </summary>
[Collection("guest")]
public sealed class SchedulerContractTests : IDisposable
{
    private readonly HleHarness _h;
    private readonly List<ManualResetEventSlim> _gates = [];
    private readonly ConcurrentQueue<string> _order = new();
    private readonly bool _equalSlicing = Scheduler.EqualPrioritySlicing;
    private readonly bool _affinity = Scheduler.CoreAffinity;
    private readonly bool _tail = Scheduler.TailOnPriorityChange;

    public SchedulerContractTests(GuestMemoryFixture fx)
    {
        SetMode(threadmgr: true);
        _h = new HleHarness(fx, "sched");
    }

    /// <summary>threadmgr's rules (the keys at 0/1/1) or the default ones (no keys).</summary>
    private static void SetMode(bool threadmgr)
    {
        Scheduler.EqualPrioritySlicing = !threadmgr;
        Scheduler.CoreAffinity = threadmgr;
        Scheduler.TailOnPriorityChange = threadmgr;
    }

    public void Dispose()
    {
        Scheduler.EqualPrioritySlicing = _equalSlicing;
        Scheduler.CoreAffinity = _affinity;
        Scheduler.TailOnPriorityChange = _tail;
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
    private GuestRun Holder(ManualResetEventSlim gate, string name, int priority = 64)
    {
        bool running = false;
        GuestRun run = _h.Start(_ =>
        {
            Volatile.Write(ref running, true);
            gate.Wait();
        }, name, priority);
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
    /// ran on the cores of its mask while it was in line (each with its core and what it ran); the F8 thread description and the PERF cycles line show it. The wait's length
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
        // the threads on the cores it may run on when it got in line (the wait is behind them), each with its core
        Assert.Contains("'holder0'", waiter.Thread.LongestCoreWaitHolders);
        Assert.Contains("'holder1'", waiter.Thread.LongestCoreWaitHolders);
        Assert.Contains("'holder2'", waiter.Thread.LongestCoreWaitHolders);
        Assert.Contains(" cpu=", waiter.Thread.LongestCoreWaitHolders);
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
            long before = ThreadAllocations.Start();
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
    /// When a running thread gives its core away at a check (<see cref="Scheduler.ShouldYield"/>): only when a
    /// higher-priority thread waits. An equal-priority waiter does not get a turn even with every core busy (threadmgr
    /// FW 3.74 picks another thread only for a strictly higher ready priority, 0x8100a720, and no timer asks for a
    /// reschedule), and a lower-priority one never takes the core of a running thread.
    /// </summary>
    /// <summary>
    /// With no key set the scheduler runs the rules it had before 01/12/2026 (Metal Gear Solid 3 stuck at the logo in
    /// about 5 of 12 boots with the new ones, 0 of 4 without): a turn among equals, no affinity masks, a priority change
    /// keeps the place in line; each key switches its threadmgr rule on, and the F8 context line names all three.
    /// </summary>
    [Fact]
    public void ByDefaultTheSchedulerRunsTheRulesFromBefore0112()
    {
        Assert.True(Scheduler.EqualSliceFrom(null));
        Assert.False(Scheduler.EqualSliceFrom("0"));
        Assert.False(Scheduler.AffinityFrom(null));
        Assert.True(Scheduler.AffinityFrom("1"));
        Assert.False(Scheduler.PriorityTailFrom(null));
        Assert.True(Scheduler.PriorityTailFrom("1"));
        SetMode(threadmgr: false);
        Assert.Equal(
            "scheduler: equal-priority turn on (VITASHARP_SCHED_EQUAL_SLICE), affinity masks off (VITASHARP_SCHED_AFFINITY), priority change to tail off (VITASHARP_SCHED_PRIORITY_TAIL), starved threads' turn off (VITASHARP_SCHED_STARVED_PICK)",
            Scheduler.ModeLine());
        SetMode(threadmgr: true);
        Assert.Equal(
            "scheduler: equal-priority turn off (VITASHARP_SCHED_EQUAL_SLICE), affinity masks on (VITASHARP_SCHED_AFFINITY), priority change to tail on (VITASHARP_SCHED_PRIORITY_TAIL), starved threads' turn off (VITASHARP_SCHED_STARVED_PICK)",
            Scheduler.ModeLine());
    }

    /// <summary>Default mode: a running thread gives its core to an equal-priority thread in line at its check when
    /// every core is busy (the turn among equals).</summary>
    [Fact]
    public void ByDefaultARunningThreadGivesItsCoreToAnEqual()
    {
        SetMode(threadmgr: false);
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
        GuestRun lower = Queued("p150", 150);
        Assert.False(Scheduler.ShouldYield(r)); // a lower priority does not preempt
        GuestRun equal = Queued("p120", 120);
        Assert.True(Scheduler.ShouldYield(r)); // equal priority, every core busy: its turn
        runnerGate.Set();
        gate.Set();
        JoinAll([runner, equal, lower]);
        JoinAll(holders);
    }

    /// <summary>Default mode: the cores are one pool, so a thread pinned to a busy core runs on the free one at once.</summary>
    [Fact]
    public void ByDefaultAPinnedThreadTakesAnyFreeCore()
    {
        SetMode(threadmgr: false);
        ManualResetEventSlim first = Gate(), rest = Gate();
        GuestRun pinnedHolder = Holder(first, "holder-pinned-core");
        GuestRun otherHolder = Holder(rest, "holder-other");
        int pinnedCore = pinnedHolder.Thread.CoreIndex;
        GuestRun pinned = _h.Start(_ => _order.Enqueue("pinned"), "pinned", 64, 0x10000 << pinnedCore);
        _h.Join(pinned); // ran with its own core still held
        Assert.Equal(["pinned"], _order);
        first.Set();
        rest.Set();
        _h.Join(pinnedHolder);
        _h.Join(otherHolder);
    }

    /// <summary>Default mode: a thread in line keeps its place when its priority changes, so the raised thread runs
    /// before the two equals that got in line after it.</summary>
    [Fact]
    public void ByDefaultAReadyThreadKeepsItsPlaceWhenItsPriorityChanges()
    {
        SetMode(threadmgr: false);
        ManualResetEventSlim rest = Gate(), first = Gate();
        ThreadMgr threadMgr = _h.Module<ThreadMgr>();
        GuestRun one = Holder(first, "holder-first");
        List<GuestRun> others = [Holder(rest, "holder-a"), Holder(rest, "holder-b")];
        GuestRun raised = Queued("raised", 130);
        GuestRun[] equals = [Queued("a", 120), Queued("b", 120)];
        Assert.Equal(0, threadMgr.sceKernelChangeThreadPriority(raised.Thread.Uid, 120));
        first.Set();
        JoinAll([raised, .. equals]);
        Assert.Equal(["raised", "a", "b"], _order);
        rest.Set();
        _h.Join(one);
        JoinAll(others);
    }

    [Fact]
    public void ARunningThreadYieldsOnlyToAHigherPriority()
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
        Assert.False(Scheduler.ShouldYield(r)); // equal priority, every core busy: no time slice among equals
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
        string described = "";
        GuestRun preempted = _h.Start(th =>
        {
            Volatile.Write(ref running, true);
            go.Wait();
            Scheduler.Yield(th); // its check: the higher-priority thread is waiting
            described = th.Describe();
            _order.Enqueue("preempted");
        }, "preempted", 120);
        Until(() => Volatile.Read(ref running), "the thread to be preempted to take the last core");
        GuestRun waiting = Queued("equal", 120);
        GuestRun higher = Queued("higher", 60);
        go.Set();
        JoinAll([preempted, higher, waiting]);
        Assert.Equal(["higher", "preempted", "equal"], _order);
        Assert.Equal(1, preempted.Thread.Preemptions);
        Assert.Contains(" preempted=1", described); // the F8 thread line
        gate.Set();
        JoinAll(holders);
    }

    /// <summary>A running thread keeps its core against equal-priority threads in line, every core busy, at its check:
    /// they run when it gives the core up itself (here: it finishes), in their arrival order. The old turn among equals
    /// made it give the core away and go behind them.</summary>
    [Fact]
    public void ARunningThreadKeepsItsCoreAgainstItsEquals()
    {
        ManualResetEventSlim gate = Gate(), go = Gate();
        List<GuestRun> holders = FillCores(gate, leaveFree: 1);
        bool running = false;
        GuestRun runner = _h.Start(th =>
        {
            Volatile.Write(ref running, true);
            go.Wait();
            Scheduler.Yield(th); // its check: only equals wait
            _order.Enqueue("runner");
        }, "runner", 120);
        Until(() => Volatile.Read(ref running), "the runner to take the last core");
        GuestRun first = Queued("first", 120), second = Queued("second", 120);
        Assert.False(runner.Thread.Core.InterruptRequested); // equals in line interrupt nobody
        go.Set();
        JoinAll([runner, first, second]);
        Assert.Equal(["runner", "first", "second"], _order);
        Assert.Equal(0, runner.Thread.Preemptions);
        gate.Set();
        JoinAll(holders);
    }

    /// <summary>The compat core's runner (a separate hardware core borrowing an emulated one) gives its core to an
    /// equal-priority thread between slices when every core is busy and goes to the tail of its priority: the threads
    /// of its priority that were waiting all run before it does again.</summary>
    [Fact]
    public void TheCompatCoreYieldingToItsEqualsGoesBehindThem()
    {
        ManualResetEventSlim gate = Gate(), go = Gate();
        List<GuestRun> holders = FillCores(gate, leaveFree: 1);
        bool running = false;
        GuestRun yielder = _h.Start(th =>
        {
            Volatile.Write(ref running, true);
            go.Wait();
            Scheduler.YieldToEquals(th);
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
    /// A higher-priority thread made ready while every core runs a lower-priority one (woken from a wait) is placed on the
    /// core running the lowest priority (p160) and only that core gives way, as threadmgr places a thread made ready on the
    /// lowest-priority core of its mask and sends the reschedule to that core alone (0x81001a28, 0x81001b3c): p100 and
    /// p130 keep their cores at their checks (before, every runner above the woken thread's priority gave way at its next
    /// check, and the core given up was whichever checked first). The checks happen in an order forced by the test (each
    /// runner's gate), never by host timing. The F8 thread description tells the thread holding a core (and which core)
    /// from the one in line for one.
    /// </summary>
    [Fact]
    public void AWokenHigherPriorityThreadPreemptsOnlyTheLowestPriorityRunner()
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
        Assert.True(Scheduler.ShouldYield(runners[160].Thread));
        Assert.False(Scheduler.ShouldYield(runners[100].Thread));
        Assert.False(Scheduler.ShouldYield(runners[130].Thread));
        int preemptedCore = runners[160].Thread.CoreIndex;
        checks[100].Set(); // p100 checks first: the woken thread is not placed on its core, it keeps it
        Until(() => _order.Contains("p100"), "p100's check");
        Assert.True(Scheduler.IsWaitingForCore(sleeper.Thread));
        checks[160].Set(); // the lowest-priority runner checks: its core goes to the woken thread
        Until(() => _order.Contains("p64") && Scheduler.IsWaitingForCore(runners[160].Thread), "p64 to take p160's core");
        Assert.Equal(preemptedCore, sleeper.Thread.CoreIndex);
        checks[130].Set(); // p130 checks: nobody above it waits, it keeps its core
        Until(() => _order.Contains("p130"), "p130's check");
        Assert.True(Scheduler.IsWaitingForCore(runners[160].Thread));
        Assert.False(Scheduler.IsWaitingForCore(runners[130].Thread));
        // the F8 thread files say who holds a core (and which) and who is in line for one (and where it last ran)
        Assert.Contains(" core=in-line last-cpu=" + preemptedCore, runners[160].Thread.Describe());
        Assert.Contains(" core=held cpu=" + runners[130].Thread.CoreIndex, runners[130].Thread.Describe());
        Assert.Equal(["p100", "p64", "p130"], _order);
        finish.Set();
        JoinAll([sleeper, .. runners.Values]);
        Assert.Equal("p160", _order.Last());
    }

    /// <summary>
    /// A higher-priority thread getting in line while every core runs a lower priority interrupts the lowest-priority
    /// runner at once (its core leaves guest code at the next block boundary and gives way), as threadmgr sends the
    /// reschedule SGI to that core (0x81009b1c) instead of waiting for a periodic check (before: up to ~0.25 ms of guest
    /// time later). Equal and lower priorities in line interrupt nobody. Read from the runners' interrupt requests, with
    /// holders that never run guest code, so nothing depends on host timing.
    /// </summary>
    [Fact]
    public void AHigherPriorityInLineInterruptsTheLowestPriorityRunnerAtOnce()
    {
        ManualResetEventSlim gate = Gate();
        var runners = new Dictionary<int, GuestRun>();
        foreach (int priority in new[] { 100, 160, 130 })
        {
            runners[priority] = Holder(gate, $"p{priority}", priority);
        }

        GuestRun lower = Queued("p170", 170);
        GuestRun equal = Queued("p160", 160);
        Assert.All(runners.Values, runner => Assert.False(runner.Thread.Core.InterruptRequested));
        GuestRun higher = Queued("p64", 64);
        Assert.True(runners[160].Thread.Core.InterruptRequested); // the lowest-priority runner
        Assert.False(runners[100].Thread.Core.InterruptRequested);
        Assert.False(runners[130].Thread.Core.InterruptRequested);
        runners[160].Thread.Core.InterruptRequested = false;
        gate.Set();
        JoinAll(runners.Values);
        JoinAll([higher, equal, lower]);
    }

    /// <summary>
    /// sceKernelChangeThreadPriority reschedules at once: raising a thread in line above a runner interrupts the
    /// lowest-priority runner, and a runner lowering its own priority below a thread in line is interrupted itself
    /// (before: both waited for the runner's next periodic check). Read from the interrupt requests, as above.
    /// </summary>
    [Fact]
    public void AChangedPriorityPreemptsTheRunnerItPassesAtOnce()
    {
        ManualResetEventSlim gate = Gate();
        ThreadMgr threadMgr = _h.Module<ThreadMgr>();
        var runners = new Dictionary<int, GuestRun>();
        foreach (int priority in new[] { 100, 130, 160 })
        {
            runners[priority] = Holder(gate, $"p{priority}", priority);
        }

        GuestRun waiter = Queued("waiter", 170);
        Assert.All(runners.Values, runner => Assert.False(runner.Thread.Core.InterruptRequested));
        Assert.Equal(0, threadMgr.sceKernelChangeThreadPriority(waiter.Thread.Uid, 120)); // above p130 and p160
        Assert.True(runners[160].Thread.Core.InterruptRequested);
        Assert.False(runners[130].Thread.Core.InterruptRequested);
        Assert.False(runners[100].Thread.Core.InterruptRequested);
        runners[160].Thread.Core.InterruptRequested = false;
        Assert.Equal(0, threadMgr.sceKernelChangeThreadPriority(runners[160].Thread.Uid, 110)); // the runner passes it
        Assert.False(runners[160].Thread.Core.InterruptRequested);
        Assert.True(runners[130].Thread.Core.InterruptRequested); // now the lowest below the waiter
        runners[130].Thread.Core.InterruptRequested = false;
        gate.Set();
        JoinAll(runners.Values);
        _h.Join(waiter);
    }

    /// <summary>
    /// The affinity mask picks the cores, as threadmgr's pick takes only a thread whose mask has the picking core
    /// (0x8100a720): a thread pinned to a busy core waits for that core even with another core free, a thread allowed
    /// everywhere passes it and takes the free core, and the pinned thread runs on its own core once that one is freed
    /// (before: the cores were one pool, and the pinned thread took the free core at once). Read from the core each
    /// thread runs on (<see cref="GuestThread.CoreIndex"/>), with the order forced by gates.
    /// </summary>
    [Fact]
    public void APinnedThreadWaitsForItsCoreWhileAnotherIsFree()
    {
        ManualResetEventSlim first = Gate(), rest = Gate();
        GuestRun pinnedHolder = Holder(first, "holder-pinned-core");
        GuestRun otherHolder = Holder(rest, "holder-other");
        int pinnedCore = pinnedHolder.Thread.CoreIndex;
        Assert.InRange(pinnedCore, 0, 2);
        Assert.NotEqual(pinnedCore, otherHolder.Thread.CoreIndex);
        var ranOn = new ConcurrentDictionary<string, int>();
        GuestRun pinned = _h.Start(th =>
        {
            ranOn["pinned"] = th.CoreIndex;
            _order.Enqueue("pinned");
        }, "pinned", 64, 0x10000 << pinnedCore);
        Until(() => Scheduler.IsWaitingForCore(pinned.Thread) || _order.Contains("pinned"), "the pinned thread to wait or run");
        Assert.True(Scheduler.IsWaitingForCore(pinned.Thread)); // a core is free, but not its own
        GuestRun anywhere = _h.Start(th =>
        {
            ranOn["anywhere"] = th.CoreIndex;
            _order.Enqueue("anywhere");
        }, "anywhere", 64);
        _h.Join(anywhere); // passes the pinned thread: the free core is in its mask
        Assert.True(Scheduler.IsWaitingForCore(pinned.Thread));
        Assert.Contains(" affinity=0x" + (0x10000 << pinnedCore).ToString("X"), pinned.Thread.Describe());
        first.Set(); // its core is freed
        _h.Join(pinnedHolder);
        _h.Join(pinned);
        Assert.Equal(pinnedCore, ranOn["pinned"]);
        Assert.NotEqual(pinnedCore, ranOn["anywhere"]);
        Assert.Equal(["anywhere", "pinned"], _order);
        rest.Set();
        _h.Join(otherHolder);
    }

    /// <summary>
    /// A higher-priority thread pinned to one core preempts that core's runner, never a lower-priority runner outside
    /// its mask (threadmgr places a thread made ready among the cores of its mask, 0x81001a28); allowed on two cores, it
    /// preempts the one running the lower priority of the two. Read from the interrupt requests, as above.
    /// </summary>
    [Fact]
    public void AHigherPriorityThreadPreemptsOnlyARunnerInsideItsMask()
    {
        ManualResetEventSlim gate = Gate();
        var runners = new Dictionary<int, GuestRun>();
        foreach (int priority in new[] { 100, 160, 130 })
        {
            runners[priority] = Holder(gate, $"p{priority}", priority);
        }

        int core100 = runners[100].Thread.CoreIndex;
        int core130 = runners[130].Thread.CoreIndex;
        GuestRun pinned = _h.Start(_ => _order.Enqueue("pinned"), "pinned", 64, 0x10000 << core100);
        Until(() => Scheduler.IsWaitingForCore(pinned.Thread), "the pinned thread in line for a core");
        Assert.True(runners[100].Thread.Core.InterruptRequested); // its only core
        Assert.False(runners[160].Thread.Core.InterruptRequested); // the lowest priority, but outside its mask
        Assert.False(runners[130].Thread.Core.InterruptRequested);
        Assert.True(Scheduler.ShouldYield(runners[100].Thread));
        Assert.False(Scheduler.ShouldYield(runners[160].Thread));
        runners[100].Thread.Core.InterruptRequested = false;
        GuestRun two = _h.Start(_ => _order.Enqueue("two"), "two", 64, (0x10000 << core100) | (0x10000 << core130));
        Until(() => Scheduler.IsWaitingForCore(two.Thread), "the two-core thread in line for a core");
        Assert.True(runners[130].Thread.Core.InterruptRequested); // core100 is already the pinned thread's
        Assert.False(runners[160].Thread.Core.InterruptRequested);
        Assert.True(Scheduler.ShouldYield(runners[130].Thread));
        Assert.False(Scheduler.ShouldYield(runners[160].Thread));
        runners[100].Thread.Core.InterruptRequested = false;
        runners[130].Thread.Core.InterruptRequested = false;
        gate.Set();
        JoinAll(runners.Values);
        JoinAll([pinned, two]);
    }

    /// <summary>
    /// Among cores running the same lower priority, a thread made ready preempts the core it last ran on, as threadmgr
    /// prefers the thread's last core (TCB 0xC8) over its round-robin (0x81001a28); before, the first runner found gave
    /// way.
    /// </summary>
    [Fact]
    public void AThreadMadeReadyPreemptsTheCoreItLastRanOnAmongEqualRunners()
    {
        ManualResetEventSlim released = Gate(), wake = Gate(), gate = Gate();
        GuestRun waker = _h.Start(th =>
        {
            Scheduler.Release(th); // in a wait: no core
            released.Set();
            wake.Wait();
            Scheduler.Acquire(th); // woken: ready again
            _order.Enqueue("waker");
        }, "waker", 64);
        released.Wait();
        List<GuestRun> holders = [Holder(gate, "h0", 160), Holder(gate, "h1", 160), Holder(gate, "h2", 160)];
        waker.Thread.LastCore = holders[2].Thread.CoreIndex; // where it ran last (set while it waits)
        wake.Set();
        Until(() => Scheduler.IsWaitingForCore(waker.Thread), "the woken thread in line for a core");
        Assert.True(holders[2].Thread.Core.InterruptRequested);
        Assert.False(holders[0].Thread.Core.InterruptRequested);
        Assert.False(holders[1].Thread.Core.InterruptRequested);
        holders[2].Thread.Core.InterruptRequested = false;
        gate.Set();
        JoinAll(holders);
        _h.Join(waker);
    }

    /// <summary>
    /// F8 core-waits: a thread pinned to one core that waits for it names the thread on that core, the core, what that
    /// thread was running (guest code or the HLE call, blocked in the host, pacing) and whether a preemption was asked
    /// of it and not taken yet, as seen when the waiter got in line. Before, the record was the holders left when the
    /// wait ended, which for a wait behind a single core is nobody (MGS3: 'SceFiosCallback', prio 66 pinned to core 2,
    /// waited 1315 ms "behind []"). The holder here never takes the preemption (a holder of the harness does not run
    /// guest code), so the record shows it as asked and not taken; the wait's length is forced as above.
    /// </summary>
    [Fact]
    public void ALongWaitForAPinnedCoreNamesItsRunnerAndWhatItRuns()
    {
        ManualResetEventSlim pinnedGate = Gate(), rest = Gate();
        GuestRun lowOnPinnedCore = Holder(pinnedGate, "low-pinned-core", 160);
        List<GuestRun> others = [Holder(rest, "other0", 160), Holder(rest, "other1", 160)];
        int core = lowOnPinnedCore.Thread.CoreIndex;
        GuestRun pinned = _h.Start(_ => _order.Enqueue("pinned"), "pinned", 66, 0x10000 << core);
        Until(() => Scheduler.IsWaitingForCore(pinned.Thread), "the pinned thread in line for its core");
        Assert.True(lowOnPinnedCore.Thread.Core.InterruptRequested); // the preemption it asked of its core's runner
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (waited.Elapsed < TimeSpan.FromMilliseconds(2))
        {
            Thread.Yield();
        }

        pinnedGate.Set();
        _h.Join(pinned);
        string holders = pinned.Thread.LongestCoreWaitHolders;
        Assert.True(holders.Contains($"'low-pinned-core' 0x{lowOnPinnedCore.Thread.Uid:X} prio 160 cpu={core} ", StringComparison.Ordinal), holders);
        Assert.True(holders.Contains("(preemption asked, not taken)", StringComparison.Ordinal), holders);
        Assert.DoesNotContain("'other0'", holders); // outside its mask: not what it waited behind
        Assert.DoesNotContain("'other1'", holders);
        Assert.Contains("cpu=" + core, pinned.Thread.Describe());
        rest.Set();
        JoinAll(others);
        _h.Join(lowOnPinnedCore);
    }

    /// <summary>
    /// sceKernelChangeThreadCpuAffinityMask on a running thread moves it off a core its new mask leaves at once (its
    /// interrupt is raised and its check gives the core away); a mask that keeps the core changes nothing.
    /// </summary>
    [Fact]
    public void ARunnerWhoseMaskLeavesItsCoreGivesItAwayAtOnce()
    {
        ManualResetEventSlim gate = Gate();
        ThreadMgr threadMgr = _h.Module<ThreadMgr>();
        GuestRun runner = Holder(gate, "runner", 100);
        int core = runner.Thread.CoreIndex;
        Assert.Equal(0x70000, threadMgr.sceKernelChangeThreadCpuAffinityMask(runner.Thread.Uid, 0x10000 << core));
        Assert.False(runner.Thread.Core.InterruptRequested);
        Assert.False(Scheduler.ShouldYield(runner.Thread));
        threadMgr.sceKernelChangeThreadCpuAffinityMask(runner.Thread.Uid, 0x10000 << ((core + 1) % 3));
        Assert.True(runner.Thread.Core.InterruptRequested);
        Assert.True(Scheduler.ShouldYield(runner.Thread));
        runner.Thread.Core.InterruptRequested = false;
        gate.Set();
        _h.Join(runner);
    }

    /// <summary>
    /// A thread in line whose priority changes joins the tail of its new priority (threadmgr FW 3.74 takes the ready
    /// thread off its queue, 0x81001964, and puts it back at the end, 0x810015a4): it got in line first, at a lower
    /// priority, and once raised to the priority of the two threads in line after it, it runs after both of them. The
    /// scheduler kept its place, and it ran first.
    /// </summary>
    [Fact]
    public void AReadyThreadWhosePriorityChangesJoinsTheTailOfItsNewPriority()
    {
        ManualResetEventSlim rest = Gate(), first = Gate();
        ThreadMgr threadMgr = _h.Module<ThreadMgr>();
        GuestRun one = Holder(first, "holder-first");
        List<GuestRun> others = [Holder(rest, "holder-a"), Holder(rest, "holder-b")];
        GuestRun raised = Queued("raised", 130);
        GuestRun[] equals = [Queued("a", 120), Queued("b", 120)];
        Assert.Equal(0, threadMgr.sceKernelChangeThreadPriority(raised.Thread.Uid, 120));
        first.Set(); // one core: each waiter runs, finishes and hands it to the next
        JoinAll([raised, .. equals]);
        Assert.Equal(["a", "b", "raised"], _order);
        rest.Set();
        _h.Join(one);
        JoinAll(others);
    }

    /// <summary>
    /// Changing a ready thread to the priority it already has still moves it to the tail of that priority (threadmgr
    /// re-queues it whatever the new priority is): the first in line goes behind its two equals, and the F8 thread line
    /// shows its place ("line=1" before, "line=3" after).
    /// </summary>
    [Fact]
    public void AReadyThreadChangedToItsOwnPriorityGoesBehindItsEquals()
    {
        ManualResetEventSlim rest = Gate(), first = Gate();
        ThreadMgr threadMgr = _h.Module<ThreadMgr>();
        GuestRun one = Holder(first, "holder-first");
        List<GuestRun> others = [Holder(rest, "holder-a"), Holder(rest, "holder-b")];
        GuestRun[] waiters = [Queued("w0", 120), Queued("w1", 120), Queued("w2", 120)];
        Assert.Contains(" line=1", waiters[0].Thread.Describe());
        Assert.Equal(0, threadMgr.sceKernelChangeThreadPriority(waiters[0].Thread.Uid, 120));
        Assert.Contains(" line=3", waiters[0].Thread.Describe());
        Assert.Contains(" line=1", waiters[1].Thread.Describe());
        first.Set();
        JoinAll(waiters);
        Assert.Equal(["w1", "w2", "w0"], _order);
        rest.Set();
        _h.Join(one);
        JoinAll(others);
    }

    /// <summary>
    /// A running thread that sets its own priority to the one it has keeps its core: threadmgr does not re-queue the
    /// running thread and asks for a reschedule only when a ready thread now has a strictly higher priority (0x8100b930),
    /// so it is no yield to the equal-priority thread in line, which runs only once the runner is done.
    /// </summary>
    [Fact]
    public void ARunnerSettingItsOwnPriorityAgainKeepsItsCore()
    {
        ManualResetEventSlim gate = Gate(), go = Gate();
        ThreadMgr threadMgr = _h.Module<ThreadMgr>();
        List<GuestRun> holders = FillCores(gate, leaveFree: 1);
        bool running = false;
        bool yielded = true;
        GuestRun runner = _h.Start(th =>
        {
            Volatile.Write(ref running, true);
            go.Wait();
            threadMgr.sceKernelChangeThreadPriority(th.Uid, 120);
            yielded = th.Core.InterruptRequested || Scheduler.ShouldYield(th);
            Scheduler.Yield(th); // its check: only an equal waits
            _order.Enqueue("runner");
        }, "runner", 120);
        Until(() => Volatile.Read(ref running), "the runner to take the last core");
        GuestRun equal = Queued("equal", 120);
        go.Set();
        JoinAll([runner, equal]);
        Assert.False(yielded);
        Assert.Equal(["runner", "equal"], _order);
        Assert.Equal(0, runner.Thread.Preemptions);
        gate.Set();
        JoinAll(holders);
    }

    /// <summary>The cores a mask allows: SCE_KERNEL_CPU_MASK_USER_0..2 (0x10000 &lt;&lt; n) or the kernel form, and 0 or a
    /// mask with none of the pool's cores (the system core's 0x80000 on an application thread) is every core.</summary>
    [Theory]
    [InlineData(0, 3, 0b111)]
    [InlineData(0x10000, 3, 0b001)]
    [InlineData(0x20000, 3, 0b010)]
    [InlineData(0x40000, 3, 0b100)]
    [InlineData(0x60000, 3, 0b110)]
    [InlineData(0x70000, 3, 0b111)]
    [InlineData(0x80000, 3, 0b111)]
    [InlineData(0x2, 3, 0b010)]
    [InlineData(0x80000, 1, 0b1)]
    public void AnAffinityMaskAllowsItsCores(int affinity, int cores, int allowed)
    {
        Assert.Equal(allowed, Scheduler.AllowedCores(affinity, cores));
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

    /// <summary>Gives the test process a SceProcessParam with this SDK version (+0xC).</summary>
    private void SetSdkVersion(uint sdkVersion)
    {
        uint processParam = _h.Alloc(0x34);
        GuestMemory.W32(processParam, 0x34);
        GuestMemory.W32(processParam + 4, 0x32505350); // "PSP2"
        GuestMemory.W32(processParam + 8, 6);
        GuestMemory.W32(processParam + 0xC, sdkVersion);
        typeof(VitaSharp.Core.Loader.Linker).GetProperty("ProcessParam")!.SetValue(_h.Emu.Linker, processParam);
    }

    /// <summary>
    /// A delay of 0 us (threadmgr 3.74, the delay common to every sceKernelDelayThread* export): INVALID_ARGUMENT for a
    /// process built with an SDK newer than 0x020FFFFF and for the kernel process, with no wait and the core kept;
    /// served (0) for an older SDK and for a process without an SDK version. The F8 thread line counts the refused ones.
    /// </summary>
    [Theory]
    [InlineData("sceKernelDelayThread", 0x03570011u, false, true)]
    [InlineData("sceKernelDelayThread", 0x02100000u, false, true)]
    [InlineData("sceKernelDelayThreadCB", 0x02100000u, false, true)]
    [InlineData("sceKernelDelayThread", 0x020FFFFFu, false, false)]
    [InlineData("sceKernelDelayThreadCB", 0x01800000u, false, false)]
    [InlineData("sceKernelDelayThread", 0u, false, false)]
    [InlineData("sceKernelDelayThread", 0x01800000u, true, true)]
    public void AZeroDelayIsRefusedForNewSdksAndTheKernel(string function, uint sdkVersion, bool kernelThread, bool refused)
    {
        SetSdkVersion(sdkVersion);
        ThreadMgr threadMgr = _h.Module<ThreadMgr>();
        int result = 1;
        int released = -1;
        string described = "";
        _h.OnGuest(th =>
        {
            th.KernelMode = kernelThread;
            int before = th.WaitReleases;
            result = Call(threadMgr, function, 0u);
            released = th.WaitReleases - before;
            described = th.Describe();
            th.KernelMode = false;
        });
        Assert.Equal(refused ? SceError.INVALID_ARGUMENT : 0, result);
        Assert.Equal(0, released);
        Assert.Equal(refused, described.Contains(" refused-delays=1", StringComparison.Ordinal));
    }

    /// <summary>The A/B key serves a 0 us delay for every program again.</summary>
    [Fact]
    public void TheDelayZeroKeyServesAZeroDelay()
    {
        SetSdkVersion(0x03570011);
        ThreadMgr threadMgr = _h.Module<ThreadMgr>();
        bool before = ThreadMgr.ZeroDelayYields;
        ThreadMgr.ZeroDelayYields = true;
        try
        {
            _h.OnGuest(_ => Assert.Equal(0, Call(threadMgr, "sceKernelDelayThread", 0u)));
        }
        finally
        {
            ThreadMgr.ZeroDelayYields = before;
        }
    }

    /// <summary>
    /// A program that polls with sceKernelDelayThread(0) and gets the error at once spins on its core: on the console a
    /// higher-priority thread preempts it there, and that is what lets the loop end when every core is taken.
    /// </summary>
    [Fact]
    public void ALoopOfRefusedDelaysIsPreemptedByAHigherPriority()
    {
        SetSdkVersion(0x03570011);
        ManualResetEventSlim gate = Gate();
        List<GuestRun> holders = FillCores(gate, leaveFree: 1);
        ThreadMgr threadMgr = _h.Module<ThreadMgr>();
        bool polling = false;
        bool flag = false;
        GuestRun poller = _h.Start(th =>
        {
            while (!Volatile.Read(ref flag))
            {
                Assert.Equal(SceError.INVALID_ARGUMENT, Call(threadMgr, "sceKernelDelayThread", 0u));
                Volatile.Write(ref polling, true);
                if (Scheduler.ShouldYield(th)) // the check the CPU core makes between blocks of guest code
                {
                    Scheduler.Yield(th);
                }
            }
        }, "poller", 160);
        Until(() => Volatile.Read(ref polling), "the poller to spin");
        GuestRun setter = _h.Start(_ => Volatile.Write(ref flag, true), "setter", 100);
        _h.Join(setter);
        _h.Join(poller);
        gate.Set();
        JoinAll(holders);
    }
}
