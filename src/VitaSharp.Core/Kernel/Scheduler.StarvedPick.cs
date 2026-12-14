using System.Diagnostics;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Kernel;

/// <summary>
/// The turn of a starved thread. With the affinity masks off (the default, see <see cref="CoreAffinity"/>) the emulated
/// cores are one pool, so several threads of one core run at once on all of them and a lower-priority thread that the
/// console would run on another core meanwhile waits for as long as they work: FIFA 13's file thread (priority 158, any
/// core) behind its render, audio and job threads (cores 0 and 2), ready up to 134 ms without a core, its commentary's
/// next block late and the voice stuck on the same words.
/// With the masks on, a pinned thread waits for its own busy core with another one free, which costs more than the host
/// can pay (FIFA 13 went from 38 to 19 frames/s). This rule uses the masks only to say who the console would be running
/// now (<see cref="ConsoleOwners"/>): a thread of that set in line for <see cref="StarvedMilliseconds"/> takes the core
/// of the lowest-priority runner outside it, and keeps it against the threads outside the set. No core is ever left
/// free, nobody waits for a given core, and a thread the console would not run either gets nothing: strict priority
/// holds. Without masks the set is the threads that run already, and the rule never acts.
/// </summary>
public static partial class Scheduler
{
    /// <summary>How long a thread is in line before the rule looks at it: shorter waits are ordinary hand-overs.</summary>
    internal const int StarvedMilliseconds = 2;

    /// <summary>The rule is on (<see cref="EnvVars.SchedStarvedPick"/>=1; default off).</summary>
    public static bool StarvedPick = StarvedPickFrom(Environment.GetEnvironmentVariable(EnvVars.SchedStarvedPick));

    /// <summary>Statistics: cores given by the rule, and waits for a core that lasted over 2, 10 and 28 ms.</summary>
    public static long StarvedPicks, WaitsOver2Ms, WaitsOver10Ms, WaitsOver28Ms;

    /// <summary>The longest wait of the low-priority threads (0x80 and up: a game's file and loader threads).</summary>
    public static long LongestLowPriorityWaitMicroseconds;

    /// <summary><see cref="StarvedPick"/> for a value of <see cref="EnvVars.SchedStarvedPick"/> (null: unset).</summary>
    internal static bool StarvedPickFrom(string? value) => value == "1";

    /// <summary>The session report's line about waits for an emulated core.</summary>
    internal static string StarvedLine()
    {
        return $"PERF core line: waits over 2 ms {WaitsOver2Ms}, 10 ms {WaitsOver10Ms}, 28 ms {WaitsOver28Ms}; longest of a low-priority thread {LongestLowPriorityWaitMicroseconds / 1000.0:F1} ms; cores given to starved threads {StarvedPicks} ({EnvVars.SchedStarvedPick} {OnOff(StarvedPick)})";
    }

    /// <summary>Counts a wait for a core that ended. The caller holds the pool's lock.</summary>
    private static void CountLongWait(GuestThread t, long microseconds)
    {
        if (microseconds < 2000)
        {
            return;
        }

        WaitsOver2Ms++;
        if (microseconds >= 10000)
        {
            WaitsOver10Ms++;
        }

        if (microseconds >= 28000)
        {
            WaitsOver28Ms++;
        }

        if (t.Priority >= 0x80 && microseconds > LongestLowPriorityWaitMicroseconds)
        {
            LongestLowPriorityWaitMicroseconds = microseconds;
        }
    }

    /// <summary>The thread has been in line for <see cref="StarvedMilliseconds"/>.</summary>
    private static bool IsStarved(GuestThread t, long now)
    {
        return t.InLineSince != 0 && now - t.InLineSince >= StarvedMilliseconds * Stopwatch.Frequency / 1000;
    }

    /// <summary>The rule has something to decide: a starved thread in line, or a runner that got its core from it. The
    /// caller holds the pool's lock.</summary>
    private static bool StarvedRuleApplies(Pool pool, int cores)
    {
        if (!StarvedPick || CoreAffinity || pool != s_app)
        {
            return false;
        }

        for (int core = 0; core < cores; core++)
        {
            if (pool.Owners[core] is { StarvedTurn: true })
            {
                return true;
            }
        }

        long now = Stopwatch.GetTimestamp();
        foreach (GuestThread waiter in pool.Waiting)
        {
            if (IsStarved(waiter, now))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The runners the console would be running now too, one bit per emulated core they hold, and the first starved
    /// thread in line it would run (its place in the line, -1: none). threadmgr's placement with the masks: by priority,
    /// then runners before waiters, then arrival, each thread on a free core of its mask; one that may run on several
    /// leaves the cores others are pinned to for last. The caller holds the pool's lock.
    /// </summary>
    private static int ConsoleOwners(Pool pool, int cores, out int starved)
    {
        starved = -1;
        int count = pool.Waiting.Count;
        Span<bool> seen = count <= 256 ? stackalloc bool[256] : new bool[count];
        seen[..count].Clear();
        int seenOwners = 0;
        int pinned = 0;
        for (int core = 0; core < cores; core++)
        {
            if (pool.Owners[core] is { } owner)
            {
                pinned |= PinnedCore(owner.Affinity, cores);
            }
        }

        foreach (GuestThread waiter in pool.Waiting)
        {
            pinned |= PinnedCore(waiter.Affinity, cores);
        }

        int free = (int)((1L << cores) - 1);
        int runs = 0;
        long now = Stopwatch.GetTimestamp();
        while (free != 0)
        {
            GuestThread? next = null;
            int nextCore = -1;
            int nextWaiter = -1;
            for (int core = 0; core < cores; core++)
            {
                if (pool.Owners[core] is { } owner && ((seenOwners >> core) & 1) == 0 && (next == null || owner.Priority < next.Priority))
                {
                    next = owner;
                    nextCore = core;
                }
            }

            for (int i = 0; i < count; i++)
            {
                if (!seen[i] && (next == null || pool.Waiting[i].Priority < next.Priority))
                {
                    next = pool.Waiting[i];
                    nextWaiter = i;
                }
            }

            if (next == null)
            {
                break;
            }

            if (nextWaiter >= 0)
            {
                seen[nextWaiter] = true;
            }
            else
            {
                seenOwners |= 1 << nextCore;
            }

            int allowed = MaskCores(next.Affinity, cores) & free;
            if (allowed == 0)
            {
                continue; // its core is taken: it waits on the console
            }

            int unpinned = allowed & ~pinned;
            int candidates = unpinned != 0 ? unpinned : allowed;
            free &= ~(candidates & -candidates);
            if (nextWaiter < 0)
            {
                runs |= 1 << nextCore;
            }
            else if (starved < 0 && IsStarved(next, now))
            {
                starved = nextWaiter;
            }
        }

        return runs;
    }

    /// <summary>The core of a mask with a single one, as a bit (0: the thread may run on several).</summary>
    private static int PinnedCore(int affinity, int cores)
    {
        int mask = MaskCores(affinity, cores);
        return (mask & (mask - 1)) == 0 ? mask : 0;
    }

    /// <summary>The core of the lowest-priority runner outside <paramref name="console"/> (-1: none, or a core is free
    /// and no runner has to leave).</summary>
    private static int CoreForStarved(Pool pool, int cores, int console)
    {
        int victim = -1;
        for (int core = 0; core < cores; core++)
        {
            GuestThread? owner = pool.Owners[core];
            if (owner == null)
            {
                return -1;
            }

            if (((console >> core) & 1) == 0 && (victim < 0 || owner.Priority > pool.Owners[victim]!.Priority))
            {
                victim = core;
            }
        }

        return victim;
    }
}
