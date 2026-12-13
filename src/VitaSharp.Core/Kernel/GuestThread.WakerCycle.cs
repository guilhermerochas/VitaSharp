using System.Diagnostics;
using System.Text;
using VitaSharp.Core.Cpu;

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

    /// <summary>The object whose signal made the current waker one (null: the waker started this thread), for the log.</summary>
    private KernelObject? _wakerObject;

    /// <summary>The most lines a second the limit writes; the next line says how many were left out.</summary>
    private const int WakerLimitLinesPerSecond = 5;

    private static readonly object s_wakerLimitLogLock = new();
    private static long s_wakerLimitLogSecond;
    private static int s_wakerLimitLinesThisSecond, s_wakerLimitLinesLeftOut;

    /// <summary>Every wait that ends at the limit is a frame frozen that long: a line each, with who waited for whom and
    /// what the thread at the end of the chain was doing.</summary>
    private void LogWakerLimit(GuestThread waker, long limitTicks)
    {
        int leftOut;
        lock (s_wakerLimitLogLock)
        {
            long second = Stopwatch.GetTimestamp() / Stopwatch.Frequency;
            if (second != s_wakerLimitLogSecond)
            {
                s_wakerLimitLogSecond = second;
                s_wakerLimitLinesThisSecond = 0;
            }

            if (s_wakerLimitLinesThisSecond == WakerLimitLinesPerSecond)
            {
                s_wakerLimitLinesLeftOut++;
                return;
            }

            s_wakerLimitLinesThisSecond++;
            leftOut = s_wakerLimitLinesLeftOut;
            s_wakerLimitLinesLeftOut = 0;
        }

        string more = leftOut > 0 ? $" ({leftOut} more like this left out before)" : "";
        Util.Log.Warn($"'{Name}' waited {limitTicks * 1000 / Stopwatch.Frequency} ms for its waker '{waker.Name}' to make progress; going on{more}; chain: {DescribeWakerChain()}");
    }

    /// <summary>
    /// "'A' (prio 160) before sceX waits for 'B' (semaphore s, signalled 101.2 ms ago; 31200 cycles past it, 'B' 400) ->
    /// 'B' (prio 161) Running in sceY core=held, blocked in the host pc=0x... lr=0x...": from this thread, each held one
    /// in turn, then the first that is not held, or "back to 'A'" for a ring. The others run meanwhile: a look, not a
    /// snapshot.
    /// </summary>
    internal string DescribeWakerChain()
    {
        var text = new StringBuilder();
        GuestThread thread = this;
        for (int link = 0; link < MaxWakerRing; link++)
        {
            GuestThread? waker = Volatile.Read(ref thread._waker);
            if (waker == null || !thread.IsWaitingForWaker)
            {
                break;
            }

            string signal = thread._wakerObject?.WaitDescription ?? "its start";
            double signalAgoMs = (Util.GuestClock.HostNow() - Volatile.Read(ref thread._wakerSignalTicks)) * 1000.0 / Stopwatch.Frequency;
            text.Append($"'{thread.Name}' (prio {thread.Priority}) before {thread.CallName()} waits for '{waker.Name}' ({signal}, {signalAgoMs:F1} ms ago; {Volatile.Read(ref thread._wakerWaitTarget)} cycles past it, '{waker.Name}' {waker.Progress - Volatile.Read(ref thread._wakerBase)}) -> ");
            thread = waker;
            if (thread == this)
            {
                return text.Append($"back to '{Name}'").ToString();
            }
        }

        CpuState* state = thread.Core.State;
        string core = thread.HasCore ? " core=held" : "";
        string host = thread.BlockedInHost ? ", blocked in the host" : thread.Core.InThrottle ? ", sleeping off its pacing" : "";
        return text.Append($"'{thread.Name}' (prio {thread.Priority}) {thread.ShortState()}{core}{host} pc=0x{state->R[15]:X8} lr=0x{state->R[14]:X8}{thread.DescribeHostActivity()}").ToString();
    }

    /// <summary>The system call the thread is at: the one it is about to make while it is held for its waker.</summary>
    private string CallName() => _emu.Hle.GetFunction(Core.State->SvcImm).Name;
}
