using System.Diagnostics;

namespace VitaSharp.Core.Cpu;

/// <summary>
/// The phone profile's slow cores (Util/PhoneProfile.cs, VITASHARP_PHONE_CORE_SLOWDOWN): a desktop core runs the guest's
/// code several times faster than the phone's A76, so the profile shows the phone's slow paths but not its frame time.
/// With a factor k above 1, the thread spins (k-1) times the host time of each stretch of guest code it ran, so that
/// stretch takes k times as long on its core, as on a core k times slower. Only guest code counts: the host work of an
/// HLE call (which can block in a wait) and the time outside <see cref="Run"/> are not stretched. A CPU quota (Job
/// objects, cgroups) cannot do this: it slices the time into periods of full speed and none. The stretch is paid at
/// the end of each stretch of guest code (an HLE call, the end of the run) and at the pacing window inside a long one
/// (~0.25 ms of guest time), so the pacing that follows already sees the slower core.
/// </summary>
public sealed unsafe partial class CpuCore
{
    /// <summary>The slowdown of the cores created from now on (1 = off; the phone profile sets it).</summary>
    public static double DefaultSlowdown = 1.0;

    /// <summary>This core's slowdown factor (from <see cref="DefaultSlowdown"/> when it was created; values at or
    /// below 1 = off).</summary>
    internal double Slowdown { get; set; } = DefaultSlowdown;

    /// <summary>The host clock the slowdown measures with (a simulated one in tests).</summary>
    internal Func<long> SlowdownClock { get; set; } = Stopwatch.GetTimestamp;

    /// <summary>Spins the given host ticks (a recorder in tests).</summary>
    internal Action<long> SlowdownSpin { get; set; } = SpinHostTicks;

    /// <summary>Host ticks this core spun to be slower (the thread's own; diagnostics and tests).</summary>
    public long SlowdownSpunTicks;

    /// <summary>When the current stretch of guest code started (0: the thread is in host work).</summary>
    private long _slowGuestSince;

    /// <summary>Host ticks of guest code ran and not yet stretched.</summary>
    private long _slowGuestTicks;

    /// <summary>The thread enters guest code.</summary>
    private void ResumeSlowdown()
    {
        if (Slowdown > 1.0)
        {
            _slowGuestSince = SlowdownClock();
        }
    }

    /// <summary>Stretches the guest code ran since <see cref="ResumeSlowdown"/>; <paramref name="stillInGuest"/>: the
    /// thread goes on in guest code (the pacing window), so a new stretch starts after the spin.</summary>
    private void PaySlowdown(bool stillInGuest)
    {
        if (Slowdown <= 1.0)
        {
            return;
        }

        long since = _slowGuestSince;
        if (since != 0)
        {
            _slowGuestTicks += Math.Max(0, SlowdownClock() - since);
            _slowGuestSince = 0;
        }

        long spin = (long)(_slowGuestTicks * (Slowdown - 1.0));
        _slowGuestTicks = 0;
        if (spin > 0)
        {
            SlowdownSpin(spin);
            SlowdownSpunTicks += spin;
        }

        if (stillInGuest)
        {
            _slowGuestSince = SlowdownClock();
        }
    }

    /// <summary>Keeps the host core busy for <paramref name="ticks"/> Stopwatch ticks (a slow core is a busy one, not
    /// a sleeping one).</summary>
    private static void SpinHostTicks(long ticks)
    {
        long end = Stopwatch.GetTimestamp() + ticks;
        while (Stopwatch.GetTimestamp() < end)
        {
            Thread.SpinWait(20);
        }
    }
}
