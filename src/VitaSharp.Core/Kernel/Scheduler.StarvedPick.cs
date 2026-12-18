using System.Diagnostics;
using System.Globalization;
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
/// now (<see cref="ConsoleOwners"/>): a thread of that set whose mask names several cores (<see cref="IsStarved"/>),
/// in line for <see cref="StarvedMilliseconds"/>, takes the core
/// of the lowest-priority runner outside it, and keeps it against the threads outside the set. A runner of the set
/// whose mask names several cores keeps its core too, however it got it (<see cref="IsOfSeveralCores"/>). No core is
/// ever left free, and a thread the console would not run either gets nothing: strict priority holds. Without masks the
/// set is the threads that run already, and the rule never acts.
/// </summary>
public static partial class Scheduler
{
    /// <summary>The console's cores for a game, the ones its masks name: with another number the masks say nothing.</summary>
    private const int ConsoleCores = 3;

    /// <summary>How long a thread is in line before the rule looks at it: shorter waits are ordinary hand-overs.</summary>
    internal const int StarvedMilliseconds = 2;

    /// <summary>The rule is on (<see cref="EnvVars.SchedStarvedPick"/>; default: off).</summary>
    public static bool StarvedPick = StarvedPickFrom(Environment.GetEnvironmentVariable(EnvVars.SchedStarvedPick));

    /// <summary>Statistics: cores given by the rule, and waits for a core that lasted over 2, 10 and 28 ms.</summary>
    public static long StarvedPicks, WaitsOver2Ms, WaitsOver10Ms, WaitsOver28Ms;

    /// <summary>The longest wait of the low-priority threads (0x80 and up: a game's file and loader threads), and how
    /// many of theirs lasted over 10 and 28 ms.</summary>
    public static long LongestLowPriorityWaitMicroseconds, LowPriorityWaitsOver10Ms, LowPriorityWaitsOver28Ms;

    /// <summary><see cref="StarvedPick"/> for a value of <see cref="EnvVars.SchedStarvedPick"/> (null: unset; anything
    /// but 1 is off).</summary>
    internal static bool StarvedPickFrom(string? value) => value?.Trim() == "1";

    /// <summary>A session starts, maybe in the process of the one before (Android, libretro): the waits in its report are
    /// its own. Not for another executable in the same session (<see cref="Reset"/>).</summary>
    internal static void NewSession()
    {
        lock (s_app.L)
        {
            StarvedPicks = 0;
            WaitsOver2Ms = 0;
            WaitsOver10Ms = 0;
            WaitsOver28Ms = 0;
            LongestLowPriorityWaitMicroseconds = 0;
            LowPriorityWaitsOver10Ms = 0;
            LowPriorityWaitsOver28Ms = 0;
            HeldBack = 0;
            LongestHeldBackMicroseconds = 0;
            ShortTurnLosses = 0;
            s_longestWait = default;
        }

        ForgetCoreLosses();
    }

    /// <summary>The session report's line about waits for an emulated core.</summary>
    internal static string StarvedLine()
    {
        return string.Create(CultureInfo.InvariantCulture,
            $"PERF core line: waits over 2 ms {WaitsOver2Ms}, 10 ms {WaitsOver10Ms}, 28 ms {WaitsOver28Ms}; longest of a low-priority thread {LongestLowPriorityWaitMicroseconds / 1000.0:F1} ms; cores given to starved threads {StarvedPicks} ({EnvVars.SchedStarvedPick} {OnOff(StarvedPick)}); {HoldText()}; low-priority waits over 10 ms {LowPriorityWaitsOver10Ms}, 28 ms {LowPriorityWaitsOver28Ms}");
    }

    /// <summary>Counts a wait for a core that ended. The caller holds the pool's lock.</summary>
    private static void CountLongWait(GuestThread t, long microseconds)
    {
        if (t.CoreLostTo != 0)
        {
            NoteCoreLoss(t, microseconds);
        }

        if (microseconds < 2000)
        {
            return;
        }

        int lowPriority = t.Priority >= LowPriority ? 1 : 0;
        WaitsOver2Ms++;
        if (microseconds >= 10000)
        {
            WaitsOver10Ms++;
            LowPriorityWaitsOver10Ms += lowPriority;
        }

        if (microseconds >= 28000)
        {
            WaitsOver28Ms++;
            LowPriorityWaitsOver28Ms += lowPriority;
        }

        if (t.Priority >= 0x80 && microseconds > LongestLowPriorityWaitMicroseconds)
        {
            LongestLowPriorityWaitMicroseconds = microseconds;
        }
    }

    /// <summary>
    /// The thread has been in line for <see cref="StarvedMilliseconds"/> and its mask names several cores: the console
    /// gives it whichever is idle, so behind the threads of one busy core it goes on there and stops here. A thread of
    /// one core goes by priority alone, as with the rule off: with turns for these too FIFA 13's render thread waited two
    /// to three times as long for a core, and the game went no faster.
    /// </summary>
    private static bool IsStarved(GuestThread t, long now, int cores)
    {
        return t.InLineSince != 0 && now - t.InLineSince >= StarvedMilliseconds * Stopwatch.Frequency / 1000
            && IsOfSeveralCores(t, cores);
    }

    /// <summary>The rule has something to decide: a starved thread in line, or a runner that got its core from it. The
    /// caller holds the pool's lock.</summary>
    private static bool StarvedRuleApplies(Pool pool, int cores)
    {
        if (!StarvedPick || CoreAffinity || pool != s_app || cores != ConsoleCores)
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

        long now = GuestClock.HostNow();
        foreach (GuestThread waiter in pool.Waiting)
        {
            if (IsStarved(waiter, now, cores))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The thread may run on two cores or more (no mask at all: on every one). Such a runner does not lose its
    /// core on the console when it wakes a thread pinned to another one, which takes the place of its own core's runner.
    /// FIFA 13's file thread signals the sound thread between a clip's header and its first block: without its core
    /// there, the voice thread saw the header alone, the one time it looks, and the commentary repeated its ring from
    /// then on. A pinned runner gets no such protection: the wait for a given core is what the masks cost.
    /// </summary>
    private static bool IsOfSeveralCores(GuestThread t, int cores)
    {
        int mask = MaskCores(t.Affinity, cores);
        return (mask & (mask - 1)) != 0;
    }

    /// <summary>The runner of <paramref name="core"/> keeps it against the threads the console would not run in its
    /// place: it got it by the rule, or its mask names several cores. Only for a runner in the console's set.</summary>
    private static bool KeepsItsCore(Pool pool, int cores, int core)
    {
        return pool.Owners[core] is { } owner && (owner.StarvedTurn || IsOfSeveralCores(owner, cores));
    }

    /// <summary>A runner may have its core to keep (<see cref="KeepsItsCore"/>). The caller holds the pool's lock.</summary>
    private static bool SomeRunnerKeepsItsCore(Pool pool, int cores)
    {
        if (!StarvedPick || CoreAffinity || pool != s_app || cores != ConsoleCores)
        {
            return false;
        }

        for (int core = 0; core < cores; core++)
        {
            if (KeepsItsCore(pool, cores, core))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The runner of <paramref name="core"/> has a thread of its priority to give its turn to. The rule says who takes the
    /// turn of a runner that keeps its core (<see cref="KeepsItsCore"/>): an equal the console would not run in its place
    /// does not get it, and the runner would leave only to take its own core again, at every check. The caller holds the
    /// pool's lock, and has found such a thread in line.
    /// </summary>
    private static bool AnEqualTakesTheTurn(Pool pool, int cores, int core)
    {
        if (core < 0 || core >= cores || !SomeRunnerKeepsItsCore(pool, cores) || !KeepsItsCore(pool, cores, core))
        {
            return true;
        }

        int console = ConsoleOwners(pool, cores, out _, out _);
        if (((console >> core) & 1) == 0)
        {
            return true; // nothing of the rule's to keep: by priority and arrival, as ever
        }

        ConsoleOwners(pool, cores, out int first, out _, default, without: core);
        return first >= 0 && pool.Waiting[first].Priority <= pool.Owners[core]!.Priority;
    }

    /// <summary>
    /// The runners the console would be running now too, one bit per emulated core they hold, and the threads in line it
    /// would run: the first of them (<paramref name="first"/>) and the first starved one (<paramref name="starved"/>),
    /// as places in the line (-1: none). By priority, then runners before waiters, then arrival, a thread is in the set
    /// when it and all those before it fit on different cores of their masks: no lower priority ever takes the place of
    /// a higher one that some placement has room for. The caller holds the pool's lock.
    /// </summary>
    private static int ConsoleOwners(Pool pool, int cores, out int first, out int starved)
    {
        return ConsoleOwners(pool, cores, out first, out starved, default);
    }

    /// <param name="waiters">one flag per thread in line, set for the ones the console would run</param>
    /// <param name="without">a core whose runner is left out, as if it had gone (-1: none)</param>
    private static int ConsoleOwners(Pool pool, int cores, out int first, out int starved, Span<bool> waiters, int without = -1)
    {
        first = -1;
        starved = -1;
        int count = pool.Waiting.Count;
        Span<bool> seen = count <= 256 ? stackalloc bool[256] : new bool[count];
        seen[..count].Clear();
        int seenOwners = without < 0 ? 0 : 1 << without;
        int placements = 1; // the sets of cores the threads taken so far can fill, one bit per set; now only the empty one
        int taken = 0;
        int runs = 0;
        long now = GuestClock.HostNow();
        while (taken < cores)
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

            int with = AddToPlacements(placements, MaskCores(next.Affinity, cores), cores);
            if (with == 0)
            {
                continue; // the cores of its mask are taken: it waits on the console
            }

            placements = with;
            taken++;
            if (nextWaiter < 0)
            {
                runs |= 1 << nextCore;
                continue;
            }

            if (nextWaiter < waiters.Length)
            {
                waiters[nextWaiter] = true;
            }

            if (first < 0)
            {
                first = nextWaiter;
            }

            if (starved < 0 && IsStarved(next, now, cores))
            {
                starved = nextWaiter;
            }
        }

        return runs;
    }

    /// <summary>The sets of cores that can be filled with one more thread of mask <paramref name="mask"/> (0: it fits
    /// in none). Bit s of a value stands for the set of cores s, itself one bit per core.</summary>
    private static int AddToPlacements(int placements, int mask, int cores)
    {
        int with = 0;
        for (int set = 0; set < 1 << cores; set++)
        {
            if (((placements >> set) & 1) == 0)
            {
                continue;
            }

            for (int core = 0; core < cores; core++)
            {
                int bit = 1 << core;
                if ((mask & bit) != 0 && (set & bit) == 0)
                {
                    with |= 1 << (set | bit);
                }
            }
        }

        return with;
    }

    /// <summary>The core of the lowest-priority runner outside <paramref name="console"/> (-1: none, or a core is free
    /// and no runner has to leave). Cores in <paramref name="leaving"/> are given away already.</summary>
    private static int CoreForStarved(Pool pool, int cores, int console, int leaving = 0)
    {
        int victim = -1;
        for (int core = 0; core < cores; core++)
        {
            GuestThread? owner = pool.Owners[core];
            if (owner == null)
            {
                return -1;
            }

            if ((((console | leaving) >> core) & 1) == 0 && (victim < 0 || owner.Priority > pool.Owners[victim]!.Priority))
            {
                victim = core;
            }
        }

        return victim;
    }
}
