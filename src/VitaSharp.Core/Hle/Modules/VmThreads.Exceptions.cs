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

    /// <summary>The answer of <see cref="Deliver"/> for a process none of whose threads ever waited for its exceptions.</summary>
    internal const string NoWaiter = "not delivered (no thread of the process waits for them)";

    private readonly object _exceptionLock = new();
    [SnapshotMissing] // states of builds before it: no exception was ever queued
    private readonly List<VmException> _pendingExceptions = [];
    [SnapshotMissing] // states of builds before it: no thread waited in sceKernelWaitException
    private readonly List<GuestThread> _exceptionWaiters = [];
    [SnapshotMissing] // states of builds before it: delivery was never armed
    private volatile bool _exceptionDeliveryArmed;
    [SnapshotIgnore] // diagnostics only: the delivered exceptions whose thread the runtime has not resumed yet
    private readonly Dictionary<int, InFlightException> _inFlight = [];

    /// <summary>A delivered exception until the runtime resumes its thread (diagnostics: a second exception of the
    /// thread meanwhile, the context the runtime applied).</summary>
    private sealed class InFlightException(VmException exception)
    {
        public VmException Exception { get; } = exception;
        public long DeliveredAt { get; } = System.Diagnostics.Stopwatch.GetTimestamp();
        public bool Taken { get; set; }
        public bool ContextSet { get; set; }
    }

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
                    if (_inFlight.TryGetValue(taken.ThreadUid, out InFlightException? inFlight))
                    {
                        inFlight.Taken = true;
                    }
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
    /// <paramref name="answer"/> says who got it, or why nobody did.
    /// </summary>
    internal bool Deliver(GuestThread thread, uint kind, uint address, uint pc, out string answer)
    {
        GuestThread[] waiters;
        int pendingCount;
        InFlightException? previous;
        VmException exception = new(thread.Uid, kind, address, pc);
        lock (_exceptionLock)
        {
            if (!_exceptionDeliveryArmed || _exceptionWaiters.Contains(thread))
            {
                answer = _exceptionDeliveryArmed ? "not delivered (the thread is the one that waits for them)" : NoWaiter;
                return false;
            }

            _pendingExceptions.Add(exception);
            pendingCount = _pendingExceptions.Count;
            waiters = [.. _exceptionWaiters];
            _inFlight.TryGetValue(thread.Uid, out previous);
            _inFlight[thread.Uid] = new InFlightException(exception);
        }

        answer = $"delivered to {(waiters.Length == 0 ? "the queue (no waiter now)" : $"'{waiters[0].Name}'")}";
        if (previous != null)
        {
            Log.Warn($"[vm-exception] second exception of thread '{thread.Name}' uid=0x{thread.Uid:X} while the first ({KindName(previous.Exception.Kind)} at pc 0x{previous.Exception.Pc:X8}, delivered {ElapsedMs(previous.DeliveredAt)} ms ago) is not resumed yet: taken by the waiter {(previous.Taken ? "yes" : "no")}, context set {(previous.ContextSet ? "yes" : "no")}");
        }

        Log.Info($"[vm-exception] {KindName(kind)} of thread '{thread.Name}' uid=0x{thread.Uid:X} at pc 0x{pc:X8} ({CodeAt(pc, thread.Core.State->Thumb != 0)}) address 0x{address:X8} (kind 0x{kind:X}): thread suspended, {answer}; queue {pendingCount} pending, {waiters.Length} waiting");
        foreach (GuestThread waiter in waiters)
        {
            lock (waiter.WaitLock)
            {
                Monitor.PulseAll(waiter.WaitLock);
            }
        }

        return true;
    }

    private static string KindName(uint kind) => kind switch
    {
        KindDataAbort => "data abort",
        KindPrefetchAbort => "prefetch abort",
        _ => "debug event (BKPT)",
    };

    private static long ElapsedMs(long since) => (long)System.Diagnostics.Stopwatch.GetElapsedTime(since).TotalMilliseconds;

    /// <summary>The instruction set and the first code words at <paramref name="pc"/> (the log tells ARM code run as
    /// Thumb, or a stale translation, from the bytes the thread was meant to run).</summary>
    private static string CodeAt(uint pc, bool thumb)
    {
        string set = thumb ? "Thumb" : "ARM";
        if (!GuestMemory.IsMapped(pc) || !GuestMemory.IsMapped(pc + 7))
        {
            return $"{set}, code unmapped";
        }

        return $"{set}, code {GuestMemory.R32(pc):X8} {GuestMemory.R32(pc + 4):X8}";
    }

    /// <summary>
    /// The runtime read (<paramref name="set"/> false) or wrote the context of a thread whose delivered exception is
    /// not resumed yet: one log line with the pc, the instruction set, the CPSR, r0-r3, sp, lr and the code at the pc.
    /// Nothing for the other context accesses (a garbage collector's).
    /// </summary>
    internal void NoteContextAccess(GuestThread thread, bool set)
    {
        InFlightException? inFlight;
        lock (_exceptionLock)
        {
            if (!_inFlight.TryGetValue(thread.Uid, out inFlight))
            {
                return;
            }

            if (set)
            {
                inFlight.ContextSet = true;
            }
        }

        Cpu.CpuState* s = thread.Core.State;
        Log.Info($"[vm-exception] context {(set ? "set" : "read")} for '{thread.Name}' uid=0x{thread.Uid:X} by '{GuestThread.Current?.Name}' ({KindName(inFlight.Exception.Kind)} at pc 0x{inFlight.Exception.Pc:X8}, {ElapsedMs(inFlight.DeliveredAt)} ms after it): pc 0x{s->R[15]:X8} ({CodeAt(s->R[15], s->Thumb != 0)}) cpsr 0x{s->Cpsr:X8} r0 0x{s->R[0]:X8} r1 0x{s->R[1]:X8} r2 0x{s->R[2]:X8} r3 0x{s->R[3]:X8} sp 0x{s->R[13]:X8} lr 0x{s->R[14]:X8}");
    }

    /// <summary>The runtime resumed a thread: its delivered exception (if any) is done; logged with where it goes on.</summary>
    internal void NoteResumed(GuestThread thread)
    {
        InFlightException? inFlight;
        lock (_exceptionLock)
        {
            if (!_inFlight.Remove(thread.Uid, out inFlight))
            {
                return;
            }
        }

        Cpu.CpuState* s = thread.Core.State;
        Log.Info($"[vm-exception] '{thread.Name}' uid=0x{thread.Uid:X} resumed by '{GuestThread.Current?.Name}' {ElapsedMs(inFlight.DeliveredAt)} ms after its {KindName(inFlight.Exception.Kind)} at pc 0x{inFlight.Exception.Pc:X8}: goes on at pc 0x{s->R[15]:X8} ({(s->Thumb != 0 ? "Thumb" : "ARM")}){(inFlight.ContextSet ? "" : ", context not set")}");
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
