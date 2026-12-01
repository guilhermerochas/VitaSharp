using VitaSharp.Core.Util;

namespace VitaSharp.Core.Kernel;

/// <summary>
/// Models the Vita's CPU cores: at most <see cref="Cores"/> guest threads execute at any moment, chosen by priority
/// (lower number = higher priority, strict: a runnable higher-priority thread preempts the lowest-priority runner at
/// once, see <see cref="PreemptLowestRunner"/>).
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
/// </summary>
public static class Scheduler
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
    }

    /// <summary>A wait for a core at least this long records who held the cores (<see cref="GuestThread.LongestCoreWaitHolders"/>).</summary>
    private const long LongCoreWaitMicroseconds = 1000;

    private static readonly Pool s_app = new(), s_sys = new();

    /// <summary>Statistics (PERF sched): acquires that had to wait for a core, and waits repeated after a wake-up that
    /// did not get one (another thread took it, or a timeout poll).</summary>
    public static long AcquireBlocked, AcquireRewaits;

    /// <summary>How long a thread in line sleeps before it looks at the cores again without being woken: only a safety
    /// net (every core hand-over wakes the chosen thread itself), so it is long.</summary>
    internal const int SafetyPollMilliseconds = 100;

    /// <summary>A/B (<see cref="EnvVars.SchedEqualSlice"/>=1): a running thread also gives its core to an equal-priority one
    /// at its periodic check when every core is busy (the turn among equals VitaSharp had before 01/12/2026).</summary>
    public static bool EqualPrioritySlicing = Environment.GetEnvironmentVariable(EnvVars.SchedEqualSlice) == "1";

    /// <summary>Statistics and tests: preemptions asked of a running thread the moment a higher priority got in line.</summary>
    public static long PreemptRequests;

    private static Pool PoolOf(GuestThread t) => t.OnSystemCore ? s_sys : s_app;
    private static int CoresOf(Pool pool) => pool == s_sys ? SystemCores : Cores;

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

    /// <summary>Takes a core once one is free and <paramref name="t"/> is first in line (see <see cref="FirstInLine"/>);
    /// <paramref name="t"/> may already be in the waiting list (<see cref="Yield"/> puts it back there itself). In line,
    /// the thread sleeps on its own <see cref="GuestThread.CoreWake"/> until a hand-over picks it.</summary>
    private static void AcquireCore(GuestThread t, Pool pool, int cores)
    {
        bool woken = false;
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
                    if (waitStarted != 0)
                    {
                        NoteCoreWait(t, pool, waitStarted);
                    }

                    t.Core.LagReadyAt = WorkClock.Enabled ? t.WorkMark.ReadyAt(out _) : 0;
                    t.Core.ResetThrottle();
                    t.WorkMark.TookCore();
                    return;
                }

                bool queued = pool.Waiting.Contains(t);
                if (pool.Running < cores && FirstInLine(pool, t))
                {
                    if (queued)
                    {
                        pool.Waiting.Remove(t);
                    }

                    pool.Running++;
                    t.HasCore = true;
                    if (waitStarted != 0)
                    {
                        NoteCoreWait(t, pool, waitStarted);
                    }

                    pool.Holders.Add(t);
                    t.Core.LagReadyAt = WorkClock.Enabled ? t.WorkMark.ReadyAt(out _) : 0;
                    t.Core.ResetThrottle();
                    t.WorkMark.TookCore();
                    GrantFreeCores(pool, cores); // any other free core goes to the next in line now
                    return;
                }

                if (waitStarted == 0)
                {
                    waitStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                    t.CoreHandedAt = 0;
                }

                if (!queued)
                {
                    pool.Waiting.Add(t);
                    t.WorkMark.InCoreLine = true; // every core taken: it would wait on the console too
                    AcquireBlocked++;
                    PreemptLowestRunner(pool, cores);
                }
                else if (woken)
                {
                    AcquireRewaits++; // woken without a core (a stale wake-up): back to sleep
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
    /// Every free core goes to the thread it is for (the first of the highest priority waiting), and that thread is
    /// woken: the core is its own from then on (counted as running, out of the line), as threadmgr dispatches the head
    /// of the ready queue onto each idle core. Before, a free core only woke its thread, which had to run and take it
    /// itself, and the next free core went to the next thread only after that: with several cores free at once, each
    /// waiter waited for the host to run the one before it (Dead Space's mixer workers, up to 11.6 ms ready with every
    /// core free on two host cores). The caller holds the pool's lock.
    /// </summary>
    private static void GrantFreeCores(Pool pool, int cores)
    {
        while (pool.Running < cores && pool.Waiting.Count > 0)
        {
            int best = 0;
            for (int i = 1; i < pool.Waiting.Count; i++)
            {
                if (pool.Waiting[i].Priority < pool.Waiting[best].Priority)
                {
                    best = i;
                }
            }

            GuestThread next = pool.Waiting[best];
            pool.Waiting.RemoveAt(best);
            pool.Running++;
            pool.Holders.Add(next);
            next.CoreGranted = true;
            next.CoreHandedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            next.WorkMark.Granted();
            if (next.CoreWake.CurrentCount == 0)
            {
                next.CoreWake.Release();
            }
        }
    }

    /// <summary>
    /// <paramref name="t"/> is the thread a free core goes to: no waiting thread has a higher priority, and none of its
    /// own priority is ahead of it in the waiting list (a thread not in the list yet is behind all of them). Without
    /// the second rule the equal-priority waiters took a freed core in whatever order the host woke them, and a thread
    /// arriving just then could pass all of them.
    /// </summary>
    private static bool FirstInLine(Pool pool, GuestThread t)
    {
        bool passedSelf = false;
        foreach (GuestThread w in pool.Waiting)
        {
            if (w == t)
            {
                passedSelf = true;
                continue;
            }

            if (w.Priority < t.Priority || (w.Priority == t.Priority && !passedSelf))
            {
                return false;
            }
        }

        return true;
    }

    public static void Release(GuestThread t)
    {
        if (!t.HasCore)
        {
            return;
        }

        if (t == GuestThread.Current)
        {
            t.Core.SettleThrottle(t.Core.PendingInstructions);
            t.Core.PendingInstructions = 0;
        }
        Pool pool = PoolOf(t);
        lock (pool.L)
        {
            pool.Running--;
            pool.Holders.Remove(t);
            t.HasCore = false;
            t.CountCoreRelease();
            GrantFreeCores(pool, CoresOf(pool));
        }
    }

    /// <summary>Called by a running thread at its periodic check and when it is interrupted: a higher-priority thread is
    /// waiting for its core (threadmgr preempts only for a strictly higher priority, see the class summary).</summary>
    public static bool ShouldYield(GuestThread t)
    {
        return ShouldYield(t, EqualPrioritySlicing);
    }

    private static bool ShouldYield(GuestThread t, bool toEquals)
    {
        Pool pool = PoolOf(t);
        int cores = CoresOf(pool);
        if (cores <= 0 || pool.Waiting.Count == 0)
        {
            return false;
        }

        lock (pool.L)
        {
            return HigherPriorityWaiting(pool, t.Priority) || (toEquals && pool.Running >= cores && SamePriorityWaiting(pool, t.Priority));
        }
    }

    /// <summary>
    /// A thread got in line (or a priority changed) while every core is busy: the lowest-priority runner below the best
    /// waiting priority leaves its guest code at its next block boundary and gives its core away (<see cref="Yield"/>),
    /// as threadmgr asks the core running the lowest priority to reschedule at once (an SGI to that core, 0x81009b1c;
    /// the handler makes the thread ready and drops the core's next-thread choice when the new thread's priority is
    /// higher, 0x81009bdc). Before, the runner only saw the waiter at its periodic check, up to ~0.25 ms of guest time
    /// later. The caller holds the pool's lock.
    /// </summary>
    private static void PreemptLowestRunner(Pool pool, int cores)
    {
        if (pool.Running < cores || pool.Waiting.Count == 0)
        {
            return;
        }

        int best = int.MaxValue;
        foreach (GuestThread waiter in pool.Waiting)
        {
            best = Math.Min(best, waiter.Priority);
        }

        GuestThread? victim = null;
        foreach (GuestThread holder in pool.Holders)
        {
            if (holder.Priority > best && (victim == null || holder.Priority > victim.Priority))
            {
                victim = holder;
            }
        }

        if (victim != null)
        {
            Interlocked.Increment(ref PreemptRequests);
            victim.Core.InterruptRequested = true;
        }
    }

    /// <summary>A thread's priority changed (sceKernelChangeThreadPriority): a runner now below a waiting thread is
    /// preempted at once, as threadmgr reschedules on the change instead of at a later check.</summary>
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
            PreemptLowestRunner(pool, cores);
        }
    }

    /// <summary>
    /// Gives the core away if a higher-priority thread wants it, and takes one again. Preempted by a higher-priority
    /// thread, it goes back to the head of its priority, as threadmgr re-queues a preempted thread.
    /// </summary>
    public static void Yield(GuestThread t)
    {
        Yield(t, EqualPrioritySlicing);
    }

    /// <summary>
    /// <see cref="Yield"/> that also gives the core to an equal-priority thread when every core is busy, going to the
    /// tail of its priority behind it. Only for the compat core's runner, which stands for a separate hardware core and
    /// must not keep an emulated ARM core from the threads of its priority.
    /// </summary>
    public static void YieldToEquals(GuestThread t)
    {
        Yield(t, true);
    }

    private static void Yield(GuestThread t, bool toEquals)
    {
        if (!t.HasCore || !ShouldYield(t, toEquals))
        {
            return;
        }

        if (t == GuestThread.Current)
        {
            t.Core.SettleThrottle(t.Core.PendingInstructions);
            t.Core.PendingInstructions = 0;
        }
        Pool pool = PoolOf(t);
        int cores = CoresOf(pool);
        lock (pool.L)
        {
            if (HigherPriorityWaiting(pool, t.Priority))
            {
                pool.Waiting.Insert(0, t);
                t.CountPreemption();
            }
            else
            {
                pool.Waiting.Add(t);
            }

            t.WorkMark.InCoreLine = true;

            pool.Running--;
            pool.Holders.Remove(t);
            t.HasCore = false;
            t.CountCoreRelease();
            GrantFreeCores(pool, cores);
            PreemptLowestRunner(pool, cores); // the preempted thread may outrank another runner
        }
        Thread.Yield();
        AcquireCore(t, pool, cores);
    }

    /// <summary>Accounts a wait for a core that just ended (the caller holds the pool's lock): the thread's total, and
    /// for a long one, who held the cores (they are the threads the wait was behind).</summary>
    private static void NoteCoreWait(GuestThread t, Pool pool, long waitStarted)
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        long ticks = now - waitStarted;
        long handed = t.CoreHandedAt;
        // the last hand-over to this thread ends the part of the wait with every core taken; without one (a core came
        // free and the thread took it at its own poll) the whole wait counts as such
        t.CoreBusyWaitTicks += handed > waitStarted ? handed - waitStarted : ticks;
        t.CoreWaitTicks += ticks;
        t.CoreWaitCount++;
        long microseconds = ticks * 1_000_000 / System.Diagnostics.Stopwatch.Frequency;
        if (microseconds < LongCoreWaitMicroseconds || microseconds <= t.LongestCoreWaitMicroseconds)
        {
            return;
        }

        t.LongestCoreWaitMicroseconds = microseconds;
        t.RecordCoreWaitHolders(pool.Holders);
    }

    private static bool HigherPriorityWaiting(Pool pool, int priority)
    {
        foreach (GuestThread w in pool.Waiting)
        {
            if (w.Priority < priority)
            {
                return true;
            }
        }

        return false;
    }

    private static bool SamePriorityWaiting(Pool pool, int priority)
    {
        foreach (GuestThread w in pool.Waiting)
        {
            if (w.Priority == priority)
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

    /// <summary>Forgets all core bookkeeping (process exec after every thread has exited).</summary>
    public static void Reset()
    {
        foreach (Pool? pool in new[] { s_app, s_sys })
        {
            lock (pool.L)
            {
                pool.Running = 0;
                foreach (GuestThread holder in pool.Holders)
                {
                    holder.CoreGranted = false;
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
    public static Blocked Block() => new(GuestThread.Current);

    public readonly struct Blocked : IDisposable
    {
        private readonly GuestThread? _thread;
        public Blocked(GuestThread? t)
        {
            _thread = t;
            if (t != null)
            {
                t.BlockedInHost = true;
                Release(t);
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

                Acquire(_thread);
                _thread.WorkMark.TookCore();
                _thread.BlockedInHost = false;
            }
        }
    }
}
