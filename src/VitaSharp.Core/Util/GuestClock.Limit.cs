using VitaSharp.Core.Kernel;

namespace VitaSharp.Core.Util;

/// <summary>
/// A front-end that decides when guest time passes (a libretro frontend calls the core once per frame) gives the clock a
/// limit: it goes on as always until it reads the limit and stands there until the next one. The time spent at the limit
/// never reaches the guest, as the time paused does not (<see cref="Freeze"/>). Without a limit, the default, nothing here
/// changes a reading.
/// </summary>
public static partial class GuestClock
{
    private const long NoLimit = long.MaxValue;

    private static long s_limit = NoLimit;

    /// <summary>Pulsed when the limit moves: waits for guest time past it sleep on this instead of looking again and
    /// again.</summary>
    private static readonly object s_limitMoved = new();

    /// <summary>Lets the clock go on until it reads <paramref name="ticks"/>, from the reading it stands at (a limit it
    /// already passed stops it where it is).</summary>
    public static void RunUntil(long ticks)
    {
        MoveLimit(Math.Max(ticks, Ticks));
    }

    /// <summary>Takes the limit away: the clock follows the host again, from the reading it stands at.</summary>
    public static void RunFreely()
    {
        MoveLimit(NoLimit);
    }

    private static void MoveLimit(long ticks)
    {
        lock (s_lagLock)
        {
            long limit = s_limit, reading = LiveWithoutLimit(out _);
            if (reading > limit)
            {
                Interlocked.Add(ref s_offset, limit - reading);
            }

            Volatile.Write(ref s_limit, ticks);
        }

        lock (s_limitMoved)
        {
            Monitor.PulseAll(s_limitMoved);
        }
    }

    /// <summary>The live reading, past the limit too: real time, the offset, minus the time left out. The offset is read
    /// before real time: a reader that meets <see cref="MoveLimit"/> halfway is never behind the limit it stood at.</summary>
    private static long LiveWithoutLimit(out long limit)
    {
        limit = Volatile.Read(ref s_limit);
        long offset = Interlocked.Read(ref s_offset);
        long realElapsed = RealElapsed;
        return realElapsed + offset - LagAt(realElapsed);
    }

    /// <summary>A wait for guest time past the limit: sleeps until the limit moves. False when the calling guest thread is
    /// asked to stop; true also after a while without either (the caller looks again: the emulation may be paused).</summary>
    private static bool WaitAtLimit()
    {
        lock (s_limitMoved)
        {
            if (LiveWithoutLimit(out long limit) >= limit)
            {
                Monitor.Wait(s_limitMoved, 50);
            }
        }

        return GuestThread.Current?.Core.StopRequested != true;
    }
}
