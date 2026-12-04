using VitaSharp.Core.Cpu;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Kernel;

/// <summary>
/// CPU exceptions delivered to the kernel's exception handlers. On the Vita an undefined instruction, a prefetch abort
/// or a data abort enters the exception vector in undefined or abort mode, and the SceExcpmgr vector runs the chain of
/// handlers kernel modules registered for that kind (<see cref="ProcessmgrKernel.ExceptionVector"/>) in priority order.
/// The thread manager's own handlers come after the plugins' (priority 4: an abort of a user thread goes to the process's
/// exceptions, <see cref="TryDeliverToRuntime"/>; priority 6 ends the process when it did not). VitaSharp does the same when a handler is registered: the
/// thread enters the exception mode (<see cref="ExceptionModes.EnterException"/>) and runs the chain; a handler that
/// takes the exception returns to user code itself (RFE, SUBS PC, LR), and one that reaches the default handler gets
/// the fault reported as before. With no handler registered nothing changes.
/// </summary>
public sealed unsafe partial class GuestThread
{
    /// <summary>SCE_EXCP_* kinds (SceExcpmgr): undefined instruction, prefetch abort, data abort.</summary>
    public const uint ExceptionUndefined = 1, ExceptionPrefetchAbort = 3, ExceptionDataAbort = 4;

    /// <summary>DFSR/IFSR status of a translation fault on a page (short descriptors, FS = 0b00111) and the WnR bit.</summary>
    public const uint FaultTranslationPage = 0x7, FaultWrite = 1u << 11;

    /// <summary>Size of the abort and undefined mode stacks a thread gets the first time an exception enters a handler.</summary>
    private const uint ExceptionStackSize = 0x4000;

    private uint _exceptionStack;
    private string? _deliveredFault;
    private uint _deliveredFaultPc;
    private uint _deliveredKind;
    private long _deliveredSequence; // the exception's record in the system's CpuExceptionLedger (0: none)
    private ProcessmgrKernel? _exceptionManager; // the one whose chain the thread entered

    /// <summary>CPSR.M of the thread's CPU (diagnostics and tests).</summary>
    internal uint CpuMode => Core.State->Mode;

    /// <summary>The exception manager of <paramref name="process"/> (null when it has none).</summary>
    private static ProcessmgrKernel? ExceptionManagerOf(Emulator? process)
    {
        if (process?.Hle is not { } hle)
        {
            return null;
        }

        foreach (Hle.HleModule module in hle.Modules)
        {
            if (module is ProcessmgrKernel manager)
            {
                return manager;
            }
        }

        return null;
    }

    /// <summary>
    /// The exception manager that has handlers for <paramref name="kind"/> and the vector it enters: the kernel
    /// process's (where kernel modules register them), else the thread's own process's (the kernel before a kernel
    /// process exists). Null when no handler is registered.
    /// </summary>
    private ProcessmgrKernel? ExceptionManager(uint kind, out uint vector)
    {
        vector = 0;
        if (_emu == null)
        {
            return null;
        }

        foreach (Emulator? process in new[] { _emu.Vita.KernelProcess, _emu })
        {
            if (ExceptionManagerOf(process) is { } manager && manager.ExceptionVector(kind) is not 0 and uint entry)
            {
                vector = entry;
                return manager;
            }
        }

        return null;
    }

    /// <summary>
    /// Enters the kernel's handler chain for exception <paramref name="kind"/> raised by the instruction at
    /// <paramref name="faultPc"/> (the state's pc and execution state are the faulting instruction's). False when no
    /// handler is registered or the fault happened in a handler (an exception mode), and the caller reports it.
    /// </summary>
    internal bool TryDeliverException(CpuState* s, uint kind, uint faultPc, string message)
    {
        if (s->Mode is ExceptionModes.Abort or ExceptionModes.Undefined)
        {
            return false;
        }

        if (ExceptionManager(kind, out uint vector) is not { } manager)
        {
            return false;
        }

        EnsureExceptionStacks(s, manager);
        _exceptionManager = manager;
        manager.EnterExceptionNesting();
        uint mode = kind == ExceptionUndefined ? ExceptionModes.Undefined : ExceptionModes.Abort;
        uint link;
        if (kind == ExceptionDataAbort)
        {
            link = faultPc + 8;
        }
        else if (kind == ExceptionUndefined && s->Thumb != 0)
        {
            // the address of the next instruction
            link = faultPc + (Decoder.IsThumb32(GuestMemory.Read<ushort>(faultPc)) ? 4u : 2u);
        }
        else
        {
            link = faultPc + 4;
        }

        if (kind == ExceptionPrefetchAbort)
        {
            s->Ifar = faultPc;
            s->Ifsr = FaultTranslationPage;
        }
        else if (kind == ExceptionDataAbort)
        {
            s->Dfar = s->AbortAddr;
            s->Dfsr = s->AbortStatus;
        }

        _deliveredFault = message;
        _deliveredFaultPc = faultPc;
        _deliveredKind = kind;
        uint faultAddress = kind == ExceptionDataAbort ? s->AbortAddr : faultPc;
        bool thumb = s->Thumb != 0;
        s->Exit = ExitReason.None;
        ExceptionModes.EnterException(s, mode, link, vector);
        Emulator handlerProcess = _emu.Vita.KernelProcess ?? _emu;
        _deliveredSequence = _emu.Vita.CpuExceptions.Deliver(kind, Name, faultPc, faultAddress, thumb, vector, handlerProcess.Kernel.Symbolize(vector));
        return true;
    }

    /// <summary>A handler returned from the exception delivered to the thread (<see cref="ExceptionModes.ExceptionReturned"/>):
    /// the ledger records where to and in which mode.</summary>
    internal void ExceptionReturned(CpuState* s)
    {
        if (_deliveredSequence == 0 || _emu == null)
        {
            return;
        }

        _emu.Vita.CpuExceptions.Resolve(_deliveredSequence, CpuExceptionLedger.Outcome.Returned, s->R[15], s->Mode);
        _deliveredSequence = 0;
    }

    /// <summary>
    /// True when the thread reached the default handler at the end of the chain (no handler took the exception): the
    /// interrupted state is put back and <paramref name="message"/> is the fault as VitaSharp reports it.
    /// </summary>
    internal bool ReachedDefaultExceptionHandler(CpuState* s, out string message, out uint kind)
    {
        message = "";
        kind = _deliveredKind;
        uint code = _exceptionManager?.DefaultExceptionHandlerCode ?? 0;
        if (code == 0 || s->SvcPc != code || _deliveredFault == null)
        {
            return false;
        }

        ExceptionModes.WriteCpsr(s, ExceptionModes.ReadSpsr(s));
        s->R[15] = _deliveredFaultPc;
        s->SvcPc = _deliveredFaultPc;
        message = $"{_deliveredFault} (no exception handler took it)";
        _deliveredFault = null;
        return true;
    }

    /// <summary>
    /// Every kernel handler passed the exception on (the interrupted state is back in place): an abort goes to the
    /// process's exceptions next, as the thread manager's handler does after the plugins' (threadmgr 3.74: registered
    /// for the data and prefetch aborts with priority 4; an undefined instruction never goes to the process). One the
    /// process does not take is let through (data abort). False: the caller reports the fault.
    /// </summary>
    private bool TakeUnhandledException(CpuState* s, uint kind)
    {
        long sequence = _deliveredSequence;
        _deliveredSequence = 0;
        string? answer = null;
        if (kind == ExceptionDataAbort)
        {
            // the fault that entered the chain: an abort inside a handler replaced AbortAddr, not the DFAR
            s->AbortAddr = s->Dfar;
            TakeByProcessOrLetThrough(s, sequence);
            return true;
        }

        uint faultPc = s->SvcPc;
        if (kind == ExceptionPrefetchAbort && TryDeliverToRuntime(s, VmThreads.KindPrefetchAbort, faultPc, out answer))
        {
            _emu?.Vita.CpuExceptions.Resolve(sequence, CpuExceptionLedger.Outcome.ToProcess, faultPc, ExceptionModes.User, answer);
            return true;
        }

        _emu?.Vita.CpuExceptions.Resolve(sequence, CpuExceptionLedger.Outcome.Reported, faultPc, s->Mode, answer);
        return false;
    }

    /// <summary>A data abort no kernel handler took: the process's exceptions get it, else its page is let through.</summary>
    private void TakeByProcessOrLetThrough(CpuState* s, long sequence)
    {
        uint faultPc = s->SvcPc;
        if (TryDeliverToRuntime(s, VmThreads.KindDataAbort, s->AbortAddr, out string answer))
        {
            // the runtime may have set the thread's context already: nothing here reads or writes it
            _emu?.Vita.CpuExceptions.Resolve(sequence, CpuExceptionLedger.Outcome.ToProcess, faultPc, ExceptionModes.User, answer);
            return;
        }

        _emu?.Vita.CpuExceptions.Resolve(sequence, CpuExceptionLedger.Outcome.LetThrough, faultPc, s->Mode, answer);
        LetDataAbortThrough(s);
    }

    /// <summary>
    /// A guest access hit a page no block maps while a data abort handler is registered (<see cref="ExitReason.DataAbort"/>,
    /// <see cref="DataAborts"/>): the access enters the kernel's data abort chain (abort mode, LR = the instruction + 8,
    /// DFSR/DFAR). One no handler takes goes to the process's exceptions, and one they do not take is let through.
    /// </summary>
    private void TakeDataAbort(CpuState* s)
    {
        s->Exit = ExitReason.None;
        Cpu.Native.HostFaultLedger.Taken(s);
        bool write = (s->AbortStatus & DataAborts.WriteNotRead) != 0;
        string message = $"Data abort: {(write ? "write to" : "read of")} unmapped address 0x{s->AbortAddr:X8} at 0x{s->SvcPc:X8}";
        // a delivered one is logged by the system's CpuExceptionLedger
        if (TryDeliverException(s, ExceptionDataAbort, s->SvcPc, message))
        {
            return;
        }

        bool inHandler = s->Mode is ExceptionModes.Abort or ExceptionModes.Undefined;
        string reason = inHandler ? "none (the fault is inside an exception handler)" : "none registered";
        long sequence = _emu?.Vita.CpuExceptions.Deliver(ExceptionDataAbort, Name, s->SvcPc, s->AbortAddr, s->Thumb != 0, 0, reason) ?? 0;
        TakeByProcessOrLetThrough(s, sequence);
    }

    private VmThreads? _vmThreads;

    /// <summary>
    /// The exception of a user-mode thread goes to its process's managed runtime (<see cref="VmThreads.Deliver"/>) when
    /// a thread of the process waits for exceptions: the thread stops at the faulting instruction, suspended (it parks
    /// at the top of the run loop) until the runtime resumes it, as the threadmgr suspends it. False otherwise.
    /// <paramref name="answer"/> says who got it, or why nobody did.
    /// </summary>
    internal bool TryDeliverToRuntime(CpuState* s, uint kind, uint address, out string answer)
    {
        answer = VmThreads.NoWaiter;
        if (s->Mode != ExceptionModes.User || _emu?.Hle is not { } hle)
        {
            answer = "not delivered (the fault is in kernel code)";
            return false;
        }

        if (_vmThreads == null)
        {
            foreach (Hle.HleModule module in hle.Modules)
            {
                if (module is VmThreads vm)
                {
                    _vmThreads = vm;
                    break;
                }
            }
        }

        if (_vmThreads is not { ExceptionDeliveryArmed: true } runtime)
        {
            return false;
        }

        // the thread's context is final before the waiter can see the record: the waiter reads it, writes its own and
        // may resume the thread before this host thread gets past Deliver, and nothing here may overwrite that (the
        // threadmgr suspends the thread, then queues the record and wakes the waiter)
        uint pc = s->SvcPc;
        uint savedPc = s->R[15];
        ExitReason savedExit = s->Exit;
        s->R[15] = pc;
        s->Exit = ExitReason.None;
        lock (_suspendLock)
        {
            SuspendCount++;
        }

        if (!runtime.Deliver(this, kind, address, pc, out answer))
        {
            lock (_suspendLock)
            {
                SuspendCount--;
            }

            s->R[15] = savedPc;
            s->Exit = savedExit;
            return false;
        }

        DeliveredToRuntime?.Invoke(this);
        return true;
    }

    /// <summary>Tests: runs on the faulting thread right after its exception went to the runtime's waiter, before it
    /// parks (an adverse order is forced from here: the waiter sets the context and resumes the thread first).</summary>
    internal static Action<GuestThread>? DeliveredToRuntime { get; set; }

    /// <summary>
    /// A data abort no handler took: the page of the faulting address is let through (<see cref="GuestMemory.TolerateFault"/>)
    /// and the instruction runs again, reading zeros, as it does with no handler registered.
    /// </summary>
    private void LetDataAbortThrough(CpuState* s)
    {
        s->Exit = ExitReason.None;
        GuestMemory.TolerateFault(s->MemBase, s->AbortAddr);
        if (Interlocked.Increment(ref s_dataAbortsLetThrough) <= 8)
        {
            Log.Info($"Data abort at 0x{s->R[15]:X8} on unmapped address 0x{s->AbortAddr:X8}{GuestMemory.DescribeUnmapped(s->AbortAddr)} taken by no handler: the page reads zeros, as before");
        }
    }

    private static int s_dataAbortsLetThrough;

    /// <summary>
    /// A data abort handler exists in <paramref name="emu"/>'s system now (registered, or a default handler every
    /// kind enters): guest accesses start checking the page mapping (<see cref="DataAborts.Arm"/>), at once for the
    /// calling thread; the first time, every process's translated code is dropped so new code carries the guards.
    /// </summary>
    internal static void ArmDataAborts(Emulator emu)
    {
        if (VitaSystem.DataAbortGuardsOff)
        {
            return;
        }

        if (Current is { } thread)
        {
            thread.Core.State->AbortGuard = 1;
        }

        bool first = false;
        foreach (Emulator process in emu.Vita.ProcessesAndKernel)
        {
            first |= process.Code.ArmDataAborts();
        }

        emu.Vita.DataAbortHandlerRegistered = true;
        if (first)
        {
            Log.Info(Cpu.Native.HostFaultAborts.ModeLine(true));
        }
    }

    /// <summary>The thread's abort and undefined mode stacks (kernel memory), made the first time it takes an exception.</summary>
    private void EnsureExceptionStacks(CpuState* s, ProcessmgrKernel manager)
    {
        if (_exceptionStack == 0)
        {
            _exceptionStack = manager.AllocateExceptionStack(ExceptionStackSize, Name);
        }

        // an exception taken from user mode starts on an empty stack (one exception at a time per thread)
        s->BankedSp[ExceptionModes.Bank(ExceptionModes.Abort)] = _exceptionStack + ExceptionStackSize;
        s->BankedSp[ExceptionModes.Bank(ExceptionModes.Undefined)] = _exceptionStack + ExceptionStackSize / 2;
    }

    /// <summary>Save states: the privileged CPU state (<see cref="CpuState.ControlXor"/>, the banked registers and the
    /// fault registers), the exception stacks and the fault being delivered.</summary>
    private void WriteExceptionState(SaveState.SnapshotWriter w, CpuState* s)
    {
        w.Write(s->ControlXor);
        for (int i = 0; i < 6; i++)
        {
            w.Write(s->BankedSp[i]);
            w.Write(s->BankedLr[i]);
            w.Write(s->Spsr[i]);
        }

        for (int i = 0; i < 10; i++)
        {
            w.Write(s->BankedHigh[i]);
        }

        w.Write(s->Dfsr);
        w.Write(s->Dfar);
        w.Write(s->Ifsr);
        w.Write(s->Ifar);
        w.Write(s->Adfsr);
        w.Write(s->Aifsr);
        w.Write(_exceptionStack);
        w.Write(_deliveredFault);
        w.Write(_deliveredFaultPc);
        // appended (read only when present): the kind being delivered (a data abort no handler takes is let through)
        w.Write(_deliveredKind);
    }

    private void ReadExceptionState(SaveState.SnapshotReader r, CpuState* s)
    {
        s->ControlXor = r.ReadUInt32();
        for (int i = 0; i < 6; i++)
        {
            s->BankedSp[i] = r.ReadUInt32();
            s->BankedLr[i] = r.ReadUInt32();
            s->Spsr[i] = r.ReadUInt32();
        }

        for (int i = 0; i < 10; i++)
        {
            s->BankedHigh[i] = r.ReadUInt32();
        }

        s->Dfsr = r.ReadUInt32();
        s->Dfar = r.ReadUInt32();
        s->Ifsr = r.ReadUInt32();
        s->Ifar = r.ReadUInt32();
        s->Adfsr = r.ReadUInt32();
        s->Aifsr = r.ReadUInt32();
        _exceptionStack = r.ReadUInt32();
        _deliveredFault = r.ReadString();
        _deliveredFaultPc = r.ReadUInt32();
        _deliveredKind = r.AtEnd ? 0 : r.ReadUInt32();
        if (_exceptionStack != 0 || _deliveredFault != null)
        {
            // the manager whose chain the thread entered: the kernel process's, where kernel modules register handlers
            _exceptionManager = ExceptionManagerOf(_emu?.Vita.KernelProcess) ?? ExceptionManagerOf(_emu);
        }
    }

    /// <summary>Frees the exception stacks when the thread ends.</summary>
    private void FreeExceptionStacks()
    {
        if (_exceptionStack == 0)
        {
            return;
        }

        _exceptionManager?.FreeExceptionStack(_exceptionStack);
        _exceptionStack = 0;
    }
}
