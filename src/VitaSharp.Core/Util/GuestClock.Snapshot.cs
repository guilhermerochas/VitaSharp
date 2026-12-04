using System.Diagnostics;

namespace VitaSharp.Core.Util;

public static partial class GuestClock
{
    /// <summary>Save states: the guest time in microseconds (host tick rates differ between devices).</summary>
    internal static long SnapshotMicroseconds => ToMicroseconds(Math.Max(Ticks, Volatile.Read(ref s_lastObserved)));

    /// <summary>Save state load, while the emulation is paused: the frozen clock reads the saved time and resumes from
    /// it, so guest time continues from where the state was saved (also the observed-time floor). What belongs to the time
    /// before the load goes: the reading the clock stood at for a late thread, and the limit (<see cref="RunUntil"/>),
    /// which is the saved time until the front-end gives more, and the storage device's reservations
    /// (<see cref="IoTiming.ClockRestored"/>).</summary>
    internal static void RestoreMicroseconds(long us)
    {
        if (!Frozen)
        {
            throw new InvalidOperationException("the guest clock is restored only while the emulation is paused");
        }

        long ticks = (long)(us * (Stopwatch.Frequency / 1_000_000.0));
        Volatile.Write(ref s_frozen, ticks);
        Volatile.Write(ref s_lastObserved, ticks);
        lock (s_lagLock)
        {
            Volatile.Write(ref s_lagFloor, long.MinValue);
            if (s_limit != NoLimit)
            {
                Volatile.Write(ref s_limit, ticks);
            }
        }

        IoTiming.ClockRestored();
    }
}
