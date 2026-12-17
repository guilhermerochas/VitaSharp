using System.Diagnostics;
using System.Globalization;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Kernel;

/// <summary>
/// The least turn of a low-priority thread, off by default (<see cref="EnvVars.SchedMinHold"/>). The console has no such
/// thing: threadmgr takes the core at once for a higher priority, and so does <see cref="PreemptForWaiters"/> without
/// the key. It makes up for an emulated processor slower than the console's. There the higher priorities leave their
/// cores idle for most of a frame and a loader thread that gets one goes on undisturbed; here they fill the frame, the
/// loader loses its core within microseconds of getting it, over and over, and waits milliseconds for the next. What it
/// writes in two steps (the header of a block, then its data) is then seen half done by the thread that reads it, for
/// far longer than any game was tested with.
/// With the key on, a runner of priority 0x80 or lower that may run on several cores (<see cref="IsOfSeveralCores"/>)
/// is not preempted until it has run <see cref="HoldCycles"/> guest cycles since it got its core, nor for longer than
/// <see cref="HoldMilliseconds"/> of host time. A thread that blocks leaves its core at once, as ever. The thread that
/// would take the core waits for that one, as if it were placed there already: sent to another core it would push out a
/// runner of a higher priority. The runner sees the end of its hold at its periodic check (~0.25 ms of guest time).
/// </summary>
public static partial class Scheduler
{
    /// <summary>0.5 ms at 444 MHz.</summary>
    internal const long HoldCycles = 222_000;

    /// <summary>The most a hold lasts in host time, however slowly the guest code runs.</summary>
    internal const int HoldMilliseconds = 2;

    /// <summary>The hold is on (<see cref="EnvVars.SchedMinHold"/>; default: off).</summary>
    public static bool MinHold = MinHoldFrom(Environment.GetEnvironmentVariable(EnvVars.SchedMinHold));

    /// <summary>Statistics: threads in line that a hold kept waiting, the longest any of them then waited for a core, and
    /// the cores a thread the hold is for lost with less than <see cref="HoldCycles"/> run (counted without the key
    /// too).</summary>
    public static long HeldBack, LongestHeldBackMicroseconds, ShortTurnLosses;

    /// <summary><see cref="MinHold"/> for a value of <see cref="EnvVars.SchedMinHold"/> (null: unset; anything but 1 is
    /// off).</summary>
    internal static bool MinHoldFrom(string? value) => value?.Trim() == "1";

    /// <summary>The thread may not be preempted yet. The caller holds the pool's lock.</summary>
    private static bool IsHeld(Pool pool, GuestThread t, int cores)
    {
        if (!MinHold || pool != s_app || t.Priority < LowPriority || !IsOfSeveralCores(t, cores))
        {
            return false;
        }

        long elapsed = Stopwatch.GetTimestamp() - t.TurnSince;
        return elapsed < HoldMilliseconds * Stopwatch.Frequency / 1000 && TurnCycles(t) < HoldCycles;
    }

    /// <summary>The guest cycles the thread has run since it got its core. Another thread sees them up to the runner's
    /// last exit from its code, a periodic check at most.</summary>
    private static long TurnCycles(GuestThread t) => t.OwnCycles - t.TurnStartCycles;

    /// <summary>A core was given to the thread. The caller holds the pool's lock.</summary>
    private static void StartTurn(GuestThread t, long now)
    {
        t.TurnSince = now;
        t.TurnStartCycles = t.OwnCycles;
        if (t.HeldBackSince != 0)
        {
            LongestHeldBackMicroseconds = Math.Max(LongestHeldBackMicroseconds, (now - t.HeldBackSince) * 1_000_000 / Stopwatch.Frequency);
            t.HeldBackSince = 0;
        }
    }

    /// <summary>A thread in line waits because of another's hold: counted once per wait. The caller holds the pool's
    /// lock.</summary>
    private static void NoteHeldBack(GuestThread waiter)
    {
        if (waiter.HeldBackSince == 0)
        {
            waiter.HeldBackSince = Stopwatch.GetTimestamp();
            HeldBack++;
        }
    }

    /// <summary>The thread is preempted. The caller holds the pool's lock.</summary>
    private static void CountTurnLost(Pool pool, GuestThread t, int cores)
    {
        if (pool == s_app && t.Priority >= LowPriority && IsOfSeveralCores(t, cores) && TurnCycles(t) < HoldCycles)
        {
            ShortTurnLosses++;
        }
    }

    /// <summary>The hold's part of the session report's line about waits for a core.</summary>
    private static string HoldText()
    {
        return string.Create(CultureInfo.InvariantCulture,
            $"switches put off by a hold {HeldBack}, the longest {LongestHeldBackMicroseconds / 1000.0:F1} ms ({EnvVars.SchedMinHold} {OnOff(MinHold)}); low-priority cores lost with under 0.5 ms run {ShortTurnLosses}");
    }
}
