using VitaSharp.Core.Util;

namespace VitaSharp.Core.Kernel;

/// <summary>
/// Models the Vita's CPU cores: at most <see cref="Cores"/> guest threads execute at any moment, chosen by priority
/// (lower number = higher priority, strict: a runnable higher-priority thread preempts the lowest-priority runner at
/// once, see <see cref="PreemptForWaiters"/>).
/// Guest threads are host threads; a thread holds a "core" while it runs guest code or non-blocking HLE, and releases
/// it while blocked in a kernel wait or sleep. Without this, every guest thread runs truly in parallel on the host,
/// and games whose job systems rely on the real scheduling (3 cores, priorities) hit races that never occur on
/// hardware.
/// The Vita gives applications three of its four cores; the fourth runs the system software: the shell's threads
/// (SceShell, libpaf's job and text threads, the IME plugin...) share that one core and never run in parallel with
/// each other. libpaf relies on it (two of the shell's job threads swapping the same resource's file object without a
/// lock freed it under the other when they ran concurrently). Threads of a process that
/// <see cref="Emulator.RunsOnSystemCore"/> are scheduled on that separate single core.
/// The order among ready threads is threadmgr's (FW 3.74, os0:kd/threadmgr.skprx): a ready queue per priority, a
/// thread made ready (woken, created, back from a wait) joins the tail of its priority, and a running thread that a
/// higher-priority one preempts goes back to the head of its priority, so it runs again before the equal-priority
/// threads that were already waiting. A free core goes to the first thread of the highest priority waiting.
/// A freed core wakes only that thread (its own <see cref="GuestThread.CoreWake"/>), as threadmgr dispatches the one
/// thread at the head of the ready queue and Ryujinx's KScheduler / Vita3K's notify_one wake just the chosen thread.
/// Waking every waiter (Monitor.PulseAll) and polling every 2 ms made each hand-over a race among all the waiting
/// host threads: with fewer host cores than waiters the chosen thread could wait a host time slice behind threads
/// that only went back to sleep, and guest time kept running meanwhile (Dead Space's mixer worker, 6-14 ms to get its
/// core back with one host core).
/// The freed core is the chosen thread's from the hand-over on (<see cref="GrantFreeCores"/>), so several cores freed at
/// once go to several threads at once instead of one after the other as the host runs each.
/// No time slicing among equal priorities: threadmgr picks another thread only when a strictly higher priority is ready
/// (its pick keeps the running thread when the best ready priority is equal or lower, 0x8100a720), a thread made ready
/// asks for a reschedule only when its priority is higher than the running one's (0x810016e4, the SGI handler
/// 0x81009bdc), and nothing on a timer asks for one (the interrupt-exit check 0xBB56D42F only looks at that request), so
/// a running thread keeps its core against its equals until it waits, exits or is preempted. The compat core (a separate
/// hardware core here borrowing an emulated one) is the exception: it gives way to equals between its slices
/// (<see cref="YieldToEquals"/>). <see cref="EnvVars.SchedEqualSlice"/>=1 brings back the old turn among equals (A/B).
/// Cores have an identity and threads an affinity, as in threadmgr: application threads share one ready queue (the
/// global queue for priorities 0x80-0xFB, 0x8100178c/0x810015a4), and a core picking its next thread takes the first
/// one of the highest priority whose affinity mask has that core (0x8100a720; a mask of 0 is the process's default,
/// every application core). A thread made ready is placed on a core first (0x81001a28): among the cores of its mask,
/// the one running the lowest priority below its own (a free core is the lowest), on a tie the core it last ran on,
/// else round-robin; that core is the one preempted, an SGI to it (0x81001b3c, 0x8100a1d4). A thread pinned to a busy
/// core waits for that core even with another core free, and preempts only a runner inside its mask.
/// <see cref="EnvVars.SchedAffinity"/>=0 ignores the masks (A/B).
/// </summary>
public static partial class Scheduler
{
    /// <summary>Cores available to the application (the Vita reserves the 4th for the system). 0 = unlimited.</summary>
    public static int Cores = 3;

    /// <summary>Cores of the system software (the shell process). 0 = unlimited.</summary>
    public static int SystemCores = 1;

    private sealed class Pool
    {
        public readonly object L = new();
        public int Running;
        public readonly List<GuestThread> Waiting = new();
        /// <summary>The threads holding a core now (diagnostics: who a long wait for a core was behind).</summary>
        public readonly List<GuestThread> Holders = new();
        /// <summary>The thread on each emulated core (null: free).</summary>
        public readonly GuestThread?[] Owners = new GuestThread?[MaxCores];
        /// <summary>threadmgr's round-robin among equally good cores (0x81001a28).</summary>
        public int NextCore;
    }

    /// <summary>Cores a pool tracks by identity; a larger <see cref="Cores"/> is clamped to it.</summary>
    private const int MaxCores = 32;

    /// <summary>A wait for a core at least this long records who held the cores (<see cref="GuestThread.LongestCoreWaitHolders"/>).</summary>
    private const long LongCoreWaitMicroseconds = 1000;

    private static readonly Pool s_app = new(), s_sys = new();

    /// <summary>Statistics (PERF sched): acquires that had to wait for a core, and waits repeated after a wake-up that
    /// did not get one (another thread took it, or a timeout poll).</summary>
    public static long AcquireBlocked, AcquireRewaits;

    /// <summary>How long a thread in line sleeps before it looks at the cores again without being woken: only a safety
    /// net (every core hand-over wakes the chosen thread itself), so it is long.</summary>
    internal const int SafetyPollMilliseconds = 100;

    /// <summary>A running thread also gives its core to an equal-priority one at its periodic check when every core is
    /// busy (the turn among equals VitaSharp had before 01/12/2026). On by default again: the three scheduler changes
    /// of 01/12/2026 left Metal Gear Solid 3 stuck at the collection logo in about 5 of 12 boots (0 of 4 with all three
    /// off), so they stay off until the lost FIOS operation is found; <see cref="EnvVars.SchedEqualSlice"/>=0 gives
    /// threadmgr's rule (no turn among equals).</summary>
    public static bool EqualPrioritySlicing = EqualSliceFrom(Environment.GetEnvironmentVariable(EnvVars.SchedEqualSlice));

    /// <summary><see cref="EqualPrioritySlicing"/> for a value of <see cref="EnvVars.SchedEqualSlice"/> (null: unset).</summary>
    internal static bool EqualSliceFrom(string? value) => value != "0";

    /// <summary><see cref="CoreAffinity"/> for a value of <see cref="EnvVars.SchedAffinity"/> (null: unset).</summary>
    internal static bool AffinityFrom(string? value) => value == "1";

    /// <summary><see cref="TailOnPriorityChange"/> for a value of <see cref="EnvVars.SchedPriorityTail"/> (null: unset).</summary>
    internal static bool PriorityTailFrom(string? value) => value == "1";

    /// <summary>"scheduler: equal-priority turn on (VITASHARP_SCHED_EQUAL_SLICE), affinity masks off
    /// (VITASHARP_SCHED_AFFINITY), priority change to tail off (VITASHARP_SCHED_PRIORITY_TAIL), starved threads' turn off
    /// (VITASHARP_SCHED_STARVED_PICK)": the four switchable
    /// rules as this run has them, for the F8 capture's context.txt.</summary>
    public static string ModeLine()
    {
        return $"scheduler: equal-priority turn {OnOff(EqualPrioritySlicing)} ({EnvVars.SchedEqualSlice}), affinity masks {OnOff(CoreAffinity)} ({EnvVars.SchedAffinity}), priority change to tail {OnOff(TailOnPriorityChange)} ({EnvVars.SchedPriorityTail}), starved threads' turn {OnOff(StarvedPick)} ({EnvVars.SchedStarvedPick})";
    }

    private static string OnOff(bool on) => on ? "on" : "off";

    /// <summary>Statistics and tests: preemptions asked of a running thread the moment a higher priority got in line.</summary>
    public static long PreemptRequests;

    private static Pool PoolOf(GuestThread t) => t.OnSystemCore ? s_sys : s_app;
    private static int CoresOf(Pool pool) => Math.Min(pool == s_sys ? SystemCores : Cores, MaxCores);

    /// <summary>Honour the threads' affinity masks (threadmgr's placement). Off by default since the Metal Gear Solid 3
    /// logo hang (see <see cref="EqualPrioritySlicing"/>): every thread may run on every core of its pool;
    /// <see cref="EnvVars.SchedAffinity"/>=1 turns the masks on.</summary>
    public static bool CoreAffinity = AffinityFrom(Environment.GetEnvironmentVariable(EnvVars.SchedAffinity));

    /// <summary>
    /// The cores of a pool of <paramref name="cores"/> that a thread's affinity mask allows, one bit per core. The mask
    /// is threadmgr's: SCE_KERNEL_CPU_MASK_USER_0..2 (0x10000 &lt;&lt; n) or the kernel form (1 &lt;&lt; n); 0, or a mask
    /// with no core of the pool (the system core's bit on an application thread), is the process's default, every core.
    /// </summary>
    internal static int AllowedCores(int affinity, int cores)
    {
        return CoreAffinity ? MaskCores(affinity, cores) : (int)((1L << cores) - 1);
    }

    /// <summary><see cref="AllowedCores"/> with the masks always honoured (what the console would allow).</summary>
    private static int MaskCores(int affinity, int cores)
    {
        int all = (int)((1L << cores) - 1);
        int mask = (((affinity >> 16) & 0xF) | (affinity & 0xF)) & all;
        return mask == 0 ? all : mask;
    }

    private static bool Allows(GuestThread t, int core, int cores)
    {
        return ((AllowedCores(t.Affinity, cores) >> core) & 1) != 0;
    }

    /// <summary>The core a thread is placed on among <paramref name="candidates"/> (equally good cores): the one it last
    /// ran on, else the next in round-robin, as threadmgr does (0x81001a28).</summary>
    private static int PlaceAmong(Pool pool, int cores, GuestThread t, int candidates, bool advance)
    {
        int last = t.LastCore;
        if (last >= 0 && last < cores && ((candidates >> last) & 1) != 0)
        {
            return last;
        }

        for (int i = 0; i < cores; i++)
        {
            int core = (pool.NextCore + i) % cores;
            if (((candidates >> core) & 1) != 0)
            {
                if (advance)
                {
                    pool.NextCore = (core + 1) % cores;
                }

                return core;
            }
        }

        return -1;
    }

    /// <summary>Blocks until the calling thread may run guest code.</summary>
    public static void Acquire(GuestThread t)
    {
        if (t.HasCore)
        {
            return;
        }

        Pool pool = PoolOf(t);
        int cores = CoresOf(pool);
        if (cores <= 0)
        {
            return;
        }

        AcquireCore(t, pool, cores);
    }

    /// <summary>Takes a core once one is free and <paramref name="t"/> is the thread a free core goes to (see
    /// <see cref="GrantFreeCores"/>); <paramref name="t"/> may already be in the waiting list (<see cref="Yield"/> puts it back there itself). In line,
    /// the thread sleeps on its own <see cref="GuestThread.CoreWake"/> until a hand-over picks it.</summary>
    private static void AcquireCore(GuestThread t, Pool pool, int cores)
    {
        bool woken = false;
        bool tookFreeCore = false;
        long waitStarted = 0;
        while (true)
        {
            lock (pool.L)
            {
                if (t.CoreGranted)
                {
                    // a freed core was handed to this thread (GrantFreeCores): counted as running since then
                    t.CoreGranted = false;
                    t.HasCore = true;
                    if (MinHold)
                    {
                        t.TurnSince = GuestClock.HostNow(); // the host may have run it late
                    }

                    long running = waitStarted != 0 ? NoteCoreWait(t, pool, waitStarted) : 0;
                    NoteWaitParts(t, pool, waitStarted, running, tookFreeCore);

                    t.CoreLostTo = 0; // a core came before it got in line: no wait to report
                    t.Core.LagReadyAt = WorkClock.Enabled ? t.WorkMark.ReadyAt(out _) : 0;
                    t.Core.ResetThrottle();
                    t.WorkMark.TookCore();
                    return;
                }

                // in line at the tail of its priority (a preempted thread is already at the head), and every free core is
                // placed: the thread takes one only if threadmgr would dispatch it there now
                if (!pool.Waiting.Contains(t))
                {
                    pool.Waiting.Add(t);
                }

                GrantFreeCores(pool, cores, t);
                if (t.CoreGranted)
                {
                    tookFreeCore = true;
                    continue;
                }

                if (waitStarted == 0)
                {
                    waitStarted = GuestClock.HostNow();
                    t.InLineSince = waitStarted;
                    t.CoreHandedAt = 0;
                    t.WorkMark.InCoreLine = true; // every core it may run on taken: it would wait on the console too
                    AcquireBlocked++;
                    PreemptForWaiters(pool, cores);
                    // who runs on the cores this thread may take as it gets in line, with the preemptions just asked
                    // (F8 core-waits); noted again at each safety poll of a long wait
                    t.NoteInLineHolders(pool.Owners, cores, AllowedCores(t.Affinity, cores));
                }
                else if (woken)
                {
                    AcquireRewaits++; // woken without a core (a stale wake-up): back to sleep
                }
                else
                {
                    // a safety poll of a long wait: who runs on the cores this thread may take (F8 core-waits)
                    t.NoteInLineHolders(pool.Owners, cores, AllowedCores(t.Affinity, cores));
                }
            }

            woken = t.CoreWake.Wait(SafetyPollMilliseconds);
            if (woken)
            {
                Interlocked.Increment(ref t.CoreWakes);
                AfterCoreWake?.Invoke(t);
            }
        }
    }

    /// <summary>Tests: runs on a thread woken in line for a core, before it looks at the cores (it stands for the host
    /// running that thread late).</summary>
    public static Action<GuestThread>? AfterCoreWake;

    /// <summary>
    /// Every free core goes to the thread it is for, and that thread is woken: the core is its own from then on (counted
    /// as running, out of the line), as threadmgr dispatches the head of the ready queue onto each idle core. The
    /// threads in line are served by priority, then arrival (a preempted thread is at the head of its priority), each
    /// taking a free core its affinity mask allows (<see cref="PlaceAmong"/>); one pinned to busy cores is passed over
    /// and the next one takes the free core, as a core's pick walks the queue for the first thread it may run
    /// (0x8100a720). Before, a free core only woke its thread, which had to run and take it itself, and the next free
    /// core went to the next thread only after that: with several cores free at once, each waiter waited for the host
    /// to run the one before it (Dead Space's mixer workers, up to 11.6 ms ready with every core free on two host
    /// cores). <paramref name="self"/> (the caller, in line itself) is not woken. The caller holds the pool's lock.
    /// </summary>
    /// <param name="starvedTurn">The core comes from a thread that had it by the starved threads' rule and gives its
    /// turn away: the rule decides who is next, also with nobody in line for long.</param>
    /// <param name="protectNext">The thread the rule chooses keeps the core as a starved one does.</param>
    /// <param name="byPriority">The core comes from a thread that priority alone made leave: priority alone says who is
    /// next, as it said who leaves (the rule could hand the core back to the thread that left).</param>
    private static void GrantFreeCores(Pool pool, int cores, GuestThread? self = null, bool starvedTurn = false, bool byPriority = false, bool protectNext = false)
    {
        while (pool.Running < cores && pool.Waiting.Count > 0)
        {
            int free = 0;
            for (int core = 0; core < cores; core++)
            {
                if (pool.Owners[core] == null)
                {
                    free |= 1 << core;
                }
            }

            if (free == 0)
            {
                return;
            }

            int best = -1;
            int bestCores = 0;
            if (!byPriority && (starvedTurn || StarvedRuleApplies(pool, cores)))
            {
                // the first thread the console would run, whatever its wait: the rule takes a core only for a starved
                // one, but a core that is free goes by priority among them
                ConsoleOwners(pool, cores, out best, out _);
                bestCores = free;
            }

            bool byRule = best >= 0;
            for (int i = 0; !byRule && i < pool.Waiting.Count; i++)
            {
                GuestThread waiter = pool.Waiting[i];
                if (best >= 0 && waiter.Priority >= pool.Waiting[best].Priority)
                {
                    continue;
                }

                int allowed = AllowedCores(waiter.Affinity, cores) & free;
                if (allowed != 0)
                {
                    best = i;
                    bestCores = allowed;
                }
            }

            if (best < 0)
            {
                return; // the free cores are outside every waiting thread's mask
            }

            GuestThread next = pool.Waiting[best];
            pool.Waiting.RemoveAt(best);
            int placed = PlaceAmong(pool, cores, next, bestCores, advance: true);
            pool.Owners[placed] = next;
            next.CoreIndex = placed;
            pool.Running++;
            pool.Holders.Add(next);
            next.CoreGranted = true;
            long now = GuestClock.HostNow();
            bool starved = byRule && IsStarved(next, now, cores);
            if (starved)
            {
                StarvedPicks++;
                next.StarvedTurns++;
            }

            next.InLineSince = 0;
            next.StarvedTurn = starved || (byRule && protectNext); // not for one that only found a core free
            next.CoreHandedAt = now;
            StartTurn(next, now);
            next.WorkMark.Granted();
            if (next != self && next.CoreWake.CurrentCount == 0)
            {
                next.CoreWake.Release();
            }
        }
    }

    /// <summary>Takes <paramref name="t"/> off its core (the caller holds the pool's lock).</summary>
    private static void LeaveCore(Pool pool, GuestThread t)
    {
        int core = t.CoreIndex;
        if (core >= 0 && core < MaxCores && pool.Owners[core] == t)
        {
            pool.Owners[core] = null;
            t.LastCore = core;
        }

        t.CoreIndex = -1;
        t.StarvedTurn = false;
        pool.Running--;
        pool.Holders.Remove(t);
        t.HasCore = false;
        t.CountCoreRelease();
    }

    public static void Release(GuestThread t)
    {
        Release(t, null);
    }

    /// <summary>
    /// <see cref="Release(GuestThread)"/> for a caller that holds the lock of <paramref name="sync"/>: a thread ahead of
    /// real time first sleeps until the clock is where it blocks, and it leaves the lock for that. The clock can stand
    /// still meanwhile (the emulation paused, a frontend that has not given the next frame), and whoever then needed the
    /// object waited for ever: a save state writing a mutex two threads were contending for. True when the lock was left:
    /// the caller looks at the object again.
    /// </summary>
    public static bool Release(GuestThread t, object? sync)
    {
        if (!t.HasCore)
        {
            return false;
        }

        bool leftLock = false;
        if (t == GuestThread.Current)
        {
            t.ChargeSchedulerWork(); // the HLE call that blocks or yields here went through the scheduler
            bool ahead = t.Core.SettleLedger(t.Core.PendingInstructions);
            t.Core.PendingInstructions = 0;
            if (ahead && sync != null)
            {
                leftLock = true;
                Monitor.Exit(sync);
                try
                {
                    t.Core.PaceBeforeBlocking();
                }
                finally
                {
                    Monitor.Enter(sync);
                }
            }
            else if (ahead)
            {
                t.Core.PaceBeforeBlocking();
            }
        }

        Pool pool = PoolOf(t);
        lock (pool.L)
        {
            LeaveCore(pool, t);
            GrantFreeCores(pool, CoresOf(pool));
        }

        t.CountWaitRelease();
        return leftLock;
    }

    /// <summary>Called by a running thread at its periodic check and when it is interrupted: a higher-priority thread is
    /// waiting for its core (threadmgr preempts only for a strictly higher priority, see the class summary).</summary>
    public static bool ShouldYield(GuestThread t)
    {
        return ShouldYield(t, EqualPrioritySlicing, endsHold: false);
    }

    private static bool ShouldYield(GuestThread t, bool toEquals, bool endsHold)
    {
        Pool pool = PoolOf(t);
        int cores = CoresOf(pool);
        if (cores <= 0)
        {
            return false;
        }

        if (pool.Waiting.Count == 0)
        {
            // nobody in line: only a mask that left the thread's core moves it
            int core = t.CoreIndex;
            return core >= 0 && core < cores && !Allows(t, core, cores);
        }

        lock (pool.L)
        {
            if (MustLeaveCore(pool, cores, t))
            {
                return true;
            }

            return toEquals && pool.Running >= cores && (endsHold || !IsHeld(pool, t, cores)) && SamePriorityWaiting(pool, t.Priority, t.CoreIndex, cores)
                && AnEqualTakesTheTurn(pool, cores, t.CoreIndex);
        }
    }

    /// <summary>The running thread's core is one threadmgr reschedules now: a thread in line is placed on it
    /// (<see cref="PreemptedCores"/>), or the thread's own mask no longer allows it. The caller holds the pool's lock.</summary>
    private static bool MustLeaveCore(Pool pool, int cores, GuestThread t)
    {
        int core = t.CoreIndex;
        if (core < 0 || core >= cores)
        {
            return false;
        }

        return ((PreemptedCores(pool, cores) >> core) & 1) != 0 || !Allows(t, core, cores);
    }

    /// <summary>
    /// The cores a thread in line preempts now, one bit per core: the threads in line are placed in order (priority, then
    /// arrival), each on the core of its mask running the lowest priority below its own (<see cref="PlaceAmong"/> on a
    /// tie), which then counts as running it, as threadmgr places a thread made ready (0x81001a28) and sends that core
    /// the reschedule SGI when the thread outranks its runner (0x81001b3c). A free core in the mask means no preemption
    /// (the thread takes it). The caller holds the pool's lock.
    /// </summary>
    private static int PreemptedCores(Pool pool, int cores)
    {
        return PreemptedCores(pool, cores, out _);
    }

    /// <param name="byRule">the cores among them whose runner outranks the thread that gets it, or would not have been
    /// the one chosen by priority: the console would not be running it (Scheduler.StarvedPick.cs)</param>
    private static int PreemptedCores(Pool pool, int cores, out int byRule)
    {
        byRule = 0;
        int count = pool.Waiting.Count;
        if (count == 0)
        {
            return 0;
        }

        Span<int> runningPriority = stackalloc int[MaxCores];
        for (int core = 0; core < cores; core++)
        {
            GuestThread? owner = pool.Owners[core];
            runningPriority[core] = owner == null ? int.MaxValue : owner.Priority;
        }

        Span<bool> placed = count <= 256 ? stackalloc bool[256] : new bool[count];
        placed[..count].Clear();
        int preempted = 0;
        int held = 0; // cores a thread in line is placed on once their runner's hold ends (Scheduler.MinHold.cs)
        int console = -1; // who the console would run: worked out only when the answer may change something
        Span<bool> consoleWaiters = count <= 256 ? stackalloc bool[256] : new bool[count];
        consoleWaiters[..count].Clear();
        bool runnersKeep = SomeRunnerKeepsItsCore(pool, cores);
        if (StarvedRuleApplies(pool, cores))
        {
            console = ConsoleOwners(pool, cores, out _, out int starved, consoleWaiters[..count]);
            int victim = starved >= 0 ? CoreForStarved(pool, cores, console) : -1;
            if (victim >= 0)
            {
                placed[starved] = true;
                runningPriority[victim] = int.MinValue;
                if (IsHeld(pool, pool.Owners[victim]!, cores))
                {
                    held |= 1 << victim;
                    NoteHeldBack(pool.Waiting[starved]);
                }
                else
                {
                    preempted |= 1 << victim;
                    byRule |= 1 << victim;
                }
            }
        }

        for (int round = 0; round < count; round++)
        {
            int best = -1;
            for (int i = 0; i < count; i++)
            {
                if (!placed[i] && (best < 0 || pool.Waiting[i].Priority < pool.Waiting[best].Priority))
                {
                    best = i;
                }
            }

            if (best < 0)
            {
                break; // the starved thread was the only one left
            }

            placed[best] = true;
            GuestThread waiter = pool.Waiting[best];
            int allowed = AllowedCores(waiter.Affinity, cores);
            int lowest = waiter.Priority;
            int candidates = 0;
            for (int core = 0; core < cores; core++)
            {
                if (((allowed >> core) & 1) == 0 || runningPriority[core] <= waiter.Priority)
                {
                    continue;
                }

                if (runningPriority[core] > lowest)
                {
                    lowest = runningPriority[core];
                    candidates = 0;
                }

                if (runningPriority[core] == lowest)
                {
                    candidates |= 1 << core;
                }
            }

            if (candidates == 0)
            {
                continue; // no core of its mask runs a lower priority: it waits
            }

            int target = PlaceAmong(pool, cores, waiter, candidates, advance: false);
            bool mayKeep = runnersKeep && (((preempted | held) >> target) & 1) == 0 && KeepsItsCore(pool, cores, target);
            if (mayKeep && console < 0)
            {
                console = ConsoleOwners(pool, cores, out _, out _, consoleWaiters[..count]);
            }

            if (mayKeep && ((console >> target) & 1) != 0)
            {
                // the console runs that thread too: the place is a runner's it would not run, whatever its priority when
                // it would run the thread in line, by priority when it would run neither
                target = CoreForStarved(pool, cores, console, preempted | held);
                if (target < 0 || (!consoleWaiters[best] && pool.Owners[target]!.Priority <= waiter.Priority))
                {
                    continue;
                }

                byRule |= 1 << target;
            }

            if (pool.Owners[target] is { } runner && ((held >> target) & 1) == 0)
            {
                if (IsHeld(pool, runner, cores))
                {
                    held |= 1 << target;
                    NoteHeldBack(waiter);
                }
                else
                {
                    preempted |= 1 << target;
                }
            }

            runningPriority[target] = waiter.Priority;
        }

        return preempted;
    }

    /// <summary>
    /// A thread got in line (or a priority or a mask changed): the runner of every core it is placed on
    /// (<see cref="PreemptedCores"/>) leaves its guest code at its next block boundary and gives its core away
    /// (<see cref="Yield"/>), as threadmgr asks that core to reschedule at once (an SGI to it, 0x81009b1c; the handler
    /// makes the thread ready and drops the core's next-thread choice when the new thread's priority is higher,
    /// 0x81009bdc). Before, the runner only saw the waiter at its periodic check, up to ~0.25 ms of guest time later.
    /// The caller holds the pool's lock.
    /// </summary>
    private static void PreemptForWaiters(Pool pool, int cores)
    {
        if (pool.Waiting.Count == 0)
        {
            return;
        }

        int preempted = PreemptedCores(pool, cores);
        for (int core = 0; preempted != 0 && core < cores; core++)
        {
            if (((preempted >> core) & 1) != 0 && pool.Owners[core] is { } victim)
            {
                Interlocked.Increment(ref PreemptRequests);
                victim.Core.InterruptRequested = true;
            }
        }
    }

    /// <summary>
    /// A thread's priority changed (sceKernelChangeThreadPriority): a runner now below a waiting thread is preempted at
    /// once, as threadmgr reschedules on the change instead of at a later check. A thread in line for a core leaves its
    /// place and joins the tail of its new priority, also when the priority did not change: threadmgr takes a ready
    /// thread off its queue (0x81001964) and puts it back at the end (0x810015a4) in the change (0x81002b80). A running
    /// thread (the caller changing its own priority) is not re-queued: it keeps its core unless a ready thread now has a
    /// strictly higher priority (the change asks for a reschedule only then, 0x8100b930), so changing to the same
    /// priority is no yield.
    /// </summary>
    public static void PriorityChanged(GuestThread t)
    {
        Pool pool = PoolOf(t);
        int cores = CoresOf(pool);
        if (cores <= 0)
        {
            return;
        }

        lock (pool.L)
        {
            if (TailOnPriorityChange && pool.Waiting.Remove(t))
            {
                pool.Waiting.Add(t);
            }

            PreemptForWaiters(pool, cores);
        }
    }

    /// <summary>A thread in line joins the tail of its new priority when its priority changes (threadmgr). Off by default
    /// since the Metal Gear Solid 3 logo hang (see <see cref="EqualPrioritySlicing"/>): it keeps its place, as before
    /// 01/12/2026; <see cref="EnvVars.SchedPriorityTail"/>=1 turns it on.</summary>
    public static bool TailOnPriorityChange = PriorityTailFrom(Environment.GetEnvironmentVariable(EnvVars.SchedPriorityTail));

    /// <summary>A thread's affinity mask changed (sceKernelChangeThreadCpuAffinityMask): a runner whose core left its
    /// mask leaves it at once, and a thread in line may now preempt a core of its new mask.</summary>
    public static void AffinityChanged(GuestThread t)
    {
        Pool pool = PoolOf(t);
        int cores = CoresOf(pool);
        if (cores <= 0)
        {
            return;
        }

        lock (pool.L)
        {
            if (t.HasCore && t.CoreIndex >= 0 && !Allows(t, t.CoreIndex, cores))
            {
                t.Core.InterruptRequested = true;
            }

            PreemptForWaiters(pool, cores);
        }
    }

    /// <summary>
    /// Gives the core away if a higher-priority thread wants it, and takes one again. Preempted by a higher-priority
    /// thread, it goes back to the head of its priority, as threadmgr re-queues a preempted thread.
    /// </summary>
    public static void Yield(GuestThread t)
    {
        Yield(t, EqualPrioritySlicing, endsHold: false);
    }

    /// <summary>
    /// <see cref="Yield"/> that also gives the core to an equal-priority thread when every core is busy, going to the
    /// tail of its priority behind it. Only for the compat core's runner, which stands for a separate hardware core and
    /// must not keep an emulated ARM core from the threads of its priority.
    /// </summary>
    public static void YieldToEquals(GuestThread t)
    {
        Yield(t, true, endsHold: true);
    }

    private static void Yield(GuestThread t, bool toEquals, bool endsHold)
    {
        if (!t.HasCore || !ShouldYield(t, toEquals, endsHold))
        {
            return;
        }

        if (t == GuestThread.Current)
        {
            t.ChargeSchedulerWork(); // the HLE call that blocks or yields here went through the scheduler
            t.Core.SettleThrottle(t.Core.PendingInstructions);
            t.Core.PendingInstructions = 0;
        }
        Pool pool = PoolOf(t);
        int cores = CoresOf(pool);
        lock (pool.L)
        {
            int core = t.CoreIndex;
            // the next thread is the rule's to choose when this one had its core by it or leaves it for it: by priority
            // alone the core could go back to the thread that just left
            bool starvedTurn = t.StarvedTurn || (core >= 0 && core < cores && SomeRunnerKeepsItsCore(pool, cores) && KeepsItsCore(pool, cores, core));
            int preempted = PreemptedCores(pool, cores, out int byRule);
            bool outranked = core >= 0 && ((preempted >> core) & 1) != 0;
            // a thread that takes the place by priority alone is an ordinary runner: it had no turn to keep
            bool protectNext = starvedTurn;
            if (outranked)
            {
                CountTurnLost(pool, t, cores);
                protectNext = ((byRule >> core) & 1) != 0;
                starvedTurn |= protectNext;
                pool.Waiting.Insert(0, t);
                t.CountPreemption();
            }
            else
            {
                pool.Waiting.Add(t); // an equal took its turn, or its mask left this core
            }

            t.WorkMark.InCoreLine = true;

            LeaveCore(pool, t);
            GrantFreeCores(pool, cores, starvedTurn: starvedTurn, byPriority: outranked && !starvedTurn, protectNext: protectNext);
            if (outranked)
            {
                MarkCoreLoss(pool, t, core);
            }

            PreemptForWaiters(pool, cores); // the preempted thread may outrank another runner
        }
        Thread.Yield();
        AcquireCore(t, pool, cores);
    }

    /// <summary>Accounts a wait for a core that just ended (the caller holds the pool's lock): the thread's total, and
    /// for a long one, who held the cores (they are the threads the wait was behind). Returns the moment it ended.</summary>
    private static long NoteCoreWait(GuestThread t, Pool pool, long waitStarted)
    {
        long now = GuestClock.HostNow();
        long ticks = now - waitStarted;
        long handed = t.CoreHandedAt;
        // the last hand-over to this thread ends the part of the wait with every core taken; without one (a core came
        // free and the thread took it at its own poll) the whole wait counts as such
        t.CoreBusyWaitTicks += handed > waitStarted ? handed - waitStarted : ticks;
        t.CoreWaitTicks += ticks;
        t.CoreWaitCount++;
        long microseconds = ticks * 1_000_000 / System.Diagnostics.Stopwatch.Frequency;
        if (pool == s_app)
        {
            CountLongWait(t, microseconds);
        }

        if (microseconds < LongCoreWaitMicroseconds || microseconds <= t.LongestCoreWaitMicroseconds)
        {
            return now;
        }

        t.LongestCoreWaitMicroseconds = microseconds;
        t.RecordCoreWaitHolders(pool.Holders);
        return now;
    }

    private static bool SamePriorityWaiting(Pool pool, int priority, int core, int cores)
    {
        foreach (GuestThread w in pool.Waiting)
        {
            if (w.Priority == priority && (core < 0 || Allows(w, core, cores)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The thread is in line for a core (tests and diagnostics).</summary>
    internal static bool IsWaitingForCore(GuestThread t)
    {
        Pool pool = PoolOf(t);
        lock (pool.L)
        {
            return pool.Waiting.Contains(t);
        }
    }

    /// <summary>
    /// The thread's place in line for a core, 1 for the next one a free core goes to (0: not in line), in threadmgr's
    /// ready-queue order: every thread of a higher priority first, then the ones of its priority that got in line
    /// before it (F8 thread line, "line=N"). The affinity masks may still let a later thread take a core it cannot.
    /// </summary>
    internal static int PlaceInLine(GuestThread t)
    {
        Pool pool = PoolOf(t);
        lock (pool.L)
        {
            int index = pool.Waiting.IndexOf(t);
            if (index < 0)
            {
                return 0;
            }

            int ahead = 0;
            for (int i = 0; i < pool.Waiting.Count; i++)
            {
                int priority = pool.Waiting[i].Priority;
                if (priority < t.Priority || (priority == t.Priority && i < index))
                {
                    ahead++;
                }
            }

            return ahead + 1;
        }
    }

    /// <summary>Forgets all core bookkeeping (process exec after every thread has exited).</summary>
    public static void Reset()
    {
        foreach (Pool? pool in new[] { s_app, s_sys })
        {
            lock (pool.L)
            {
                pool.Running = 0;
                pool.NextCore = 0;
                Array.Clear(pool.Owners);
                foreach (GuestThread holder in pool.Holders)
                {
                    holder.StarvedTurn = false;
                    holder.CoreGranted = false;
                    holder.CoreIndex = -1;
                }

                pool.Holders.Clear();
                foreach (GuestThread w in pool.Waiting)
                {
                    if (w.CoreWake.CurrentCount == 0)
                    {
                        w.CoreWake.Release();
                    }
                }

                pool.Waiting.Clear();
            }
        }
    }

    /// <summary>Releases the current thread's core for the duration of a blocking host wait.</summary>
    public static Blocked Block() => new(GuestThread.Current, null);

    /// <summary>
    /// <see cref="Block()"/> for a caller that holds the lock of <paramref name="sync"/> (once) and waits on it: the thread
    /// leaves the lock to sleep off its lead on real time (<see cref="Release(GuestThread, object)"/>) and to take a core
    /// back, both of which last as long as the emulation is paused. The caller holds the lock again after each, and looks
    /// at what it waits for after this call: <see cref="Blocked.LeftLock"/> says whether a pulse may have passed.
    /// </summary>
    public static Blocked Block(object sync) => new(GuestThread.Current, sync);

    public readonly struct Blocked : IDisposable
    {
        private readonly GuestThread? _thread;
        private readonly object? _sync;

        /// <summary>The lock was free for others on the way to block.</summary>
        public readonly bool LeftLock;

        internal Blocked(GuestThread? t, object? sync)
        {
            _thread = t;
            _sync = sync;
            if (t != null)
            {
                t.BlockedInHost = true;
                LeftLock = Release(t, sync);
            }
        }

        public void Dispose()
        {
            if (_thread != null)
            {
                if (WorkClock.Enabled)
                {
                    _thread.WorkMark.Ready(); // made ready by the host: counts for the others' timed waits until it runs
                }

                if (_sync != null)
                {
                    Monitor.Exit(_sync);
                }

                try
                {
                    Acquire(_thread);
                }
                finally
                {
                    if (_sync != null)
                    {
                        Monitor.Enter(_sync);
                    }
                }

                _thread.WorkMark.TookCore();
                _thread.BlockedInHost = false;
            }
        }
    }
}
