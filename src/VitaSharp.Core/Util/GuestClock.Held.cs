namespace VitaSharp.Core.Util;

public static partial class GuestClock
{
    /// <summary>Test seam: the host sleep of <see cref="SleepPastLimit"/> (null: the real one), which a host may make as
    /// long as it likes.</summary>
    internal static Action<int>? HostSleepForTest { get; set; }

    /// <summary>The clock stands at the limit (tests).</summary>
    internal static bool AtLimit => LiveWithoutLimit(out long limit) >= limit;

    /// <summary>
    /// The sleep of a save or load that waits for the guest's threads to reach their safe points, which may take guest
    /// time: a display queue callback waits for its vblank, and a game under a frontend that gives the time
    /// (<see cref="RunUntil"/>) nearly always has one waiting past the limit. The clock goes on for as long as the sleep
    /// really takes (a <c>Sleep(1)</c> takes 15.6 ms where nobody asked Windows for the 1 ms timer), and stands again after
    /// it.
    /// </summary>
    internal static void SleepPastLimit(int milliseconds)
    {
        long limit = Volatile.Read(ref s_limit);
        bool limited = limit != NoLimit && !Frozen;
        if (limited)
        {
            RunFreely();
        }

        try
        {
            if (HostSleepForTest is { } sleep)
            {
                sleep(milliseconds);
            }
            else
            {
                Thread.Sleep(milliseconds);
            }
        }
        finally
        {
            // not over a limit the front-end gave meanwhile
            if (limited && Volatile.Read(ref s_limit) == NoLimit)
            {
                RunUntil(limit);
            }
        }
    }
}
