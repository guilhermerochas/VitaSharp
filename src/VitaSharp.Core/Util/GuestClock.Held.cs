using System.Diagnostics;

namespace VitaSharp.Core.Util;

public static partial class GuestClock
{
    /// <summary>
    /// The sleep of a save or load that waits for the guest's threads to reach their safe points, which may take guest
    /// time: a display queue callback waits for its vblank, and a game under a frontend that gives the time
    /// (<see cref="RunUntil"/>) nearly always has one waiting past the limit. A clock that stands there goes on for as
    /// long as the sleep.
    /// </summary>
    internal static void SleepPastLimit(int milliseconds)
    {
        Thread.Sleep(milliseconds);
        long limit = Volatile.Read(ref s_limit);
        if (limit != NoLimit && !Frozen && Ticks >= limit)
        {
            RunUntil(limit + milliseconds * Stopwatch.Frequency / 1000);
        }
    }
}
