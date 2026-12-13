namespace VitaSharp.Core.Kernel;

/// <summary>
/// Threads that wait for each other's progress in a ring (<see cref="WaitForWaker"/>).
/// <para>
/// A thread that takes a signal without blocking keeps its emulated core, so the threads that depend on it go on
/// doing so while it takes a dependency of its own. Two threads that each took the other's signal, or a ring of three
/// (a chain of jobs that comes back to the first thread), can then each be further past their waker's signal than the
/// waker is: all of them hold their cores at a system call, none makes progress, and only the host limit let them go
/// (100 ms of a frozen frame).
/// </para>
/// <para>
/// The Vita's cores share one clock and none of these threads waits there, so a ring only says that the pairs were
/// aligned at different moments here; it has no right order to keep. The dependency of the oldest signal is dropped:
/// its waker has gone furthest since (it is itself held at a later system call, past what it did right after that
/// signal), and the others stay in step. Nothing changes for a chain that ends in a thread that is not waiting.
/// </para>
/// </summary>
public sealed unsafe partial class GuestThread
{
    /// <summary>The longest ring looked for. Every thread in one holds an emulated core, and the Vita has four.</summary>
    private const int MaxWakerRing = 16;

    /// <summary>Statistics (PERF sched): rings of threads waiting for each other undone.</summary>
    public static long WakerCyclesReleased;

    /// <summary>Odd while the thread is held in <see cref="WaitForWaker"/>; a new pair of values for each wait, so
    /// another thread can tell that the wait it looked at is still the same one. Written by the thread itself.</summary>
    private int _wakerWaitSequence;

    /// <summary>How far past the waking call the waker has to get for the current wait to end.</summary>
    private long _wakerWaitTarget;

    /// <summary>The host time of the signal that made the current waker one (<see cref="KernelObject.SignalHostTicks"/>).</summary>
    private long _wakerSignalTicks;

    /// <summary>The current wait cannot end yet: the waker holds its core and has not got to the target.</summary>
    private bool IsHeldBy(GuestThread waker)
    {
        return WakerStillRunning(waker) && waker.Progress - Volatile.Read(ref _wakerBase) < Volatile.Read(ref _wakerWaitTarget);
    }

    /// <summary>
    /// The held thread is part of a ring of threads held by one another, and its dependency is the ring's oldest (so
    /// exactly one of them lets go). No ring member makes progress, so a ring seen whole at one moment stays until it
    /// is undone: the waits are read once, then checked to be the same ones.
    /// </summary>
    private bool HoldsOldestOfAWakerRing()
    {
        Span<int> sequences = stackalloc int[MaxWakerRing];
        int count = 0;
        GuestThread thread = this;
        do
        {
            int sequence = Volatile.Read(ref thread._wakerWaitSequence);
            GuestThread? waker = Volatile.Read(ref thread._waker);
            if ((sequence & 1) == 0 || waker == null || count == MaxWakerRing || !thread.IsHeldBy(waker) || thread.DependsLongerThan(this))
            {
                return false;
            }

            sequences[count++] = sequence;
            thread = waker;
        }
        while (thread != this);

        Interlocked.MemoryBarrier();
        for (int i = 0; i < count; i++)
        {
            if (Volatile.Read(ref thread._wakerWaitSequence) != sequences[i])
            {
                return false;
            }

            GuestThread? waker = Volatile.Read(ref thread._waker);
            if (waker == null)
            {
                return false;
            }

            thread = waker;
        }

        return thread == this;
    }

    /// <summary>Its waker's signal is older than <paramref name="other"/>'s (the same moment: the lower UID's).</summary>
    private bool DependsLongerThan(GuestThread other)
    {
        long ticks = Volatile.Read(ref _wakerSignalTicks);
        long otherTicks = Volatile.Read(ref other._wakerSignalTicks);
        return ticks < otherTicks || (ticks == otherTicks && Uid < other.Uid);
    }
}
