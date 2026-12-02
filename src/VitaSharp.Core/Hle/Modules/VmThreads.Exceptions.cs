using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using VitaSharp.Core.SaveState;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Hle.Modules;

/// <summary>
/// CPU exceptions of a process's threads handed to its managed runtime (threadmgr 3.74, studied: the syscall
/// <c>_sceKernelWaitException</c> and the user-mode abort path). A user thread whose data abort (a translation, domain
/// or permission fault), prefetch abort or debug event (BKPT) has its bit in the thread's mask is suspended (status
/// 0x100) and a record {+4 thread uid, +8 kind, +0x10 the fault address for a data abort} goes to the process's
/// exception queue, or straight to a thread waiting in <c>sceKernelWaitException</c> (<c>sceKernelWaitExceptionForMono</c>
/// forwards there) whose mask has the kind. The waiter (Mono's 'PssExceptionHandlerThread') reads the suspended
/// thread's context, turns a null access into a NullReferenceException and resumes it. VitaSharp arms the delivery for a
/// process when one of its threads first waits there (every thread of the process counts as having the kinds in its
/// mask); with no waiter nothing changes (an unmapped access reads zeros, a BKPT is a fault).
/// </summary>
public sealed unsafe partial class VmThreads
{
    /// <summary>Exception kinds of the record (and bits of the wait's mask): data abort, prefetch abort, debug event.</summary>
    public const uint KindDataAbort = 0x1, KindPrefetchAbort = 0x100, KindDebug = 0x200;

    private const uint AllKinds = KindDataAbort | KindPrefetchAbort | KindDebug;
    private const uint MaxInfoSize = 0x18;

    private readonly object _exceptionLock = new();
    [SnapshotMissing] // states of builds before it: no exception was ever queued
    private readonly List<VmException> _pendingExceptions = [];
    [SnapshotMissing] // states of builds before it: no thread waited in sceKernelWaitException
    private readonly List<GuestThread> _exceptionWaiters = [];
    [SnapshotMissing] // states of builds before it: delivery was never armed
    private volatile bool _exceptionDeliveryArmed;

    /// <summary>A delivered exception: the thread, its kind, the fault address (data abort) and the faulting pc.</summary>
    public readonly record struct VmException(int ThreadUid, uint Kind, uint Address, uint Pc);

    /// <summary>A thread of this process waits (or has waited) for its exceptions: faults are delivered to it.</summary>
    internal bool ExceptionDeliveryArmed => _exceptionDeliveryArmed;

    /// <summary>
    /// sceKernelWaitException(mask, info, timeout): waits until a thread of the process takes an exception whose kind
    /// is in <paramref name="mask"/> (0x1, 0x100, 0x200), takes its record off the queue and fills
    /// <paramref name="info"/> (+0 size, at most 0x18; +4 uid, +8 kind, +0x10 the fault address of a data abort).
    /// </summary>
    [Hle("sceKernelWaitExceptionForMono", Cost = HleCost.SchedulerWait)]
    [Hle("sceKernelWaitException", Cost = HleCost.SchedulerWait)]
    [Hle("sceKernelWaitExceptionCB", Cost = HleCost.SchedulerWait, CallbackWait = true)]
    [Hle("sceKernelWaitExceptionCBForMono", Cost = HleCost.SchedulerWait)] // libkernel.suprx 3.74: forwards to sceKernelWaitExceptionCB
    [Hle("_sceKernelWaitException")] // the SceThreadmgr syscalls behind them
    [Hle("_sceKernelWaitExceptionCB", CallbackWait = true)]
    internal int WaitException(uint mask, uint info, Ptr<uint> timeout)
    {
        if ((mask & ~AllKinds) != 0)
        {
            return SceError.ILLEGAL_TYPE;
        }

        uint infoSize = 0;
        if (info != 0)
        {
            infoSize = GuestMemory.R32(info);
            if (infoSize > MaxInfoSize)
            {
                return SceError.ILLEGAL_SIZE;
            }
        }

        GuestThread self = GuestThread.Current!;
        ArmExceptionDelivery(self, mask);
        int result;
        VmException taken = default;
        lock (self.WaitLock)
        {
            result = Kernel.Wait.Until(self.WaitLock, (Module: this, Mask: mask), static state => state.Module.HasPending(state.Mask), timeout, null, timeout.IsNull ? "exception (forever)" : "exception");
            if (result == SceError.OK && !TryTake(mask, out taken))
            {
                result = SceError.WAIT_TIMEOUT;
            }
        }

        lock (_exceptionLock)
        {
            _exceptionWaiters.Remove(self);
        }

        if (result == SceError.OK && info != 0)
        {
            WriteRecord(info, infoSize, taken);
        }

        return result;
    }

    private void ArmExceptionDelivery(GuestThread self, uint mask)
    {
        bool first;
        lock (_exceptionLock)
        {
            _exceptionWaiters.Add(self);
            first = !_exceptionDeliveryArmed;
            _exceptionDeliveryArmed = true;
        }

        if (first)
        {
            Log.Info($"[vm-exception] '{self.Name}' waits for the process's exceptions (mask 0x{mask:X}): data aborts, prefetch aborts and BKPTs of its threads are delivered to it");
            if ((mask & KindDataAbort) != 0)
            {
                GuestThread.ArmDataAborts(Emu);
            }
        }
    }

    private bool HasPending(uint mask)
    {
        lock (_exceptionLock)
        {
            foreach (VmException pending in _pendingExceptions)
            {
                if ((pending.Kind & mask) != 0)
                {
                    return true;
                }
            }

            return false;
        }
    }

    private bool TryTake(uint mask, out VmException taken)
    {
        lock (_exceptionLock)
        {
            for (int i = 0; i < _pendingExceptions.Count; i++)
            {
                if ((_pendingExceptions[i].Kind & mask) != 0)
                {
                    taken = _pendingExceptions[i];
                    _pendingExceptions.RemoveAt(i);
                    return true;
                }
            }
        }

        taken = default;
        return false;
    }

    private static void WriteRecord(uint info, uint infoSize, VmException taken)
    {
        if (infoSize >= 0x8)
        {
            GuestMemory.W32(info + 4, (uint)taken.ThreadUid);
        }

        if (infoSize >= 0xC)
        {
            GuestMemory.W32(info + 8, taken.Kind);
        }

        if (infoSize >= 0x14 && taken.Kind == KindDataAbort)
        {
            GuestMemory.W32(info + 0x10, taken.Address);
        }
    }

    /// <summary>
    /// The CPU exception of <paramref name="thread"/> (already suspended by the caller) goes to the queue and wakes the
    /// waiters. False when no thread of the process waits for exceptions, or the thread is the waiter itself.
    /// </summary>
    internal bool Deliver(GuestThread thread, uint kind, uint address, uint pc)
    {
        GuestThread[] waiters;
        lock (_exceptionLock)
        {
            if (!_exceptionDeliveryArmed || _exceptionWaiters.Contains(thread))
            {
                return false;
            }

            _pendingExceptions.Add(new VmException(thread.Uid, kind, address, pc));
            waiters = [.. _exceptionWaiters];
        }

        string what = kind switch
        {
            KindDataAbort => "data abort",
            KindPrefetchAbort => "prefetch abort",
            _ => "debug event (BKPT)",
        };
        Log.Info($"[vm-exception] {what} of thread '{thread.Name}' uid=0x{thread.Uid:X} at pc 0x{pc:X8} address 0x{address:X8} (kind 0x{kind:X}): thread suspended, delivered to {(waiters.Length == 0 ? "the queue (no waiter now)" : $"'{waiters[0].Name}'")}");
        foreach (GuestThread waiter in waiters)
        {
            lock (waiter.WaitLock)
            {
                Monitor.PulseAll(waiter.WaitLock);
            }
        }

        return true;
    }

    /// <summary>Tests and diagnostics: the records no waiter has taken yet.</summary>
    internal VmException[] PendingExceptions()
    {
        lock (_exceptionLock)
        {
            return [.. _pendingExceptions];
        }
    }
}
