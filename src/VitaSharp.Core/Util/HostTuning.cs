namespace VitaSharp.Core.Util;

/// <summary>
/// Host-dependent trade-offs the front end chooses before the emulator starts. The defaults are the desktop's.
/// </summary>
public static class HostTuning
{
    /// <summary>
    /// True on phones (set by the Android app): nothing spins waiting for time to pass. <see cref="PreciseSleep.Until"/>
    /// sleeps the whole wait instead of spinning its last half millisecond (vblank waits, timed guest waits, the
    /// syscall wake-up latency), and the vblank callback notifier sleeps to the next vblank instead of polling every
    /// millisecond. A spinning core on a phone takes power and thermal headroom from the cores that run the game, and
    /// Linux's nanosleep is accurate to tens of microseconds there (the app lowers the hot threads' timer slack too).
    /// The desktop keeps spinning: Windows' timers are coarser.
    /// </summary>
    public static bool AvoidBusyWaits;

    /// <summary>
    /// True in the desktop's phone profile (Util/PhoneProfile.cs, VITASHARP_PHONE_PRECISE_WAITS=0 turns it off): the
    /// waits end as on time as the phone's nanosleep although <see cref="AvoidBusyWaits"/> is set. On Android the
    /// kernel timer is accurate to tens of microseconds and nothing spins; on Windows the high-resolution timer fires
    /// about half a millisecond after a short expiry (delay_late_500us of the TestGame: p50 529 us on the PC profile
    /// against 89 us on the phone), so the profile keeps the one stretch a desktop spins before a deadline (the
    /// timer's measured lateness, on the timer thread or at the end of <see cref="PreciseSleep.Until"/>). Where the
    /// host timer is precise (Linux) that stretch is tens of microseconds. The vblank notifier still sleeps.
    /// </summary>
    public static bool PhoneTimerAccuracy;

    /// <summary>Whether a wait may spin the host timer's lateness to end on its deadline: on the desktop, and in the
    /// phone profile (<see cref="PhoneTimerAccuracy"/>); never on a phone.</summary>
    public static bool SpinToDeadline => !AvoidBusyWaits || PhoneTimerAccuracy;
}
