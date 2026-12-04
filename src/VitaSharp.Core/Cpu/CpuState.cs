using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace VitaSharp.Core.Cpu;

public enum ExitReason : int
{
    None = 0,
    Svc = 1,
    Undefined = 2,
    Breakpoint = 3,
    BudgetExpired = 4,
    Halt = 5,
    Yield = 6,
    /// <summary>Managed only (never set by generated code): an SVC was handled inside CpuCore.Run and the thread must leave it
    /// (suspension, pause) before going on at the state's pc.</summary>
    Handled = 7,
    /// <summary>VMSR entered or left VFP short-vector mode (FPSCR LEN/STRIDE); handled inside CpuCore.Run.</summary>
    FpMode = 8,
    /// <summary>A guest data access hit a page no block maps while a data abort handler exists (<see cref="DataAborts"/>):
    /// SvcPc and R15 are the faulting instruction, AbortAddr/AbortStatus the fault, every register as before it.</summary>
    DataAbort = 9,
}

/// <summary>
/// Architectural state of one Cortex-A9 core as seen by user code. Unmanaged and pinned in native
/// memory so both the interpreter and JIT-compiled blocks address fields through a raw pointer.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 16)]
public unsafe struct CpuState
{
    public fixed uint R[16];
    public uint N, Z, C, V;
    public uint Q;
    public uint GE;           // 4 bits, GE[3:0]
    public uint Thumb;        // CPSR.T
    public uint ITState;      // CPSR.IT (only meaningful across block boundaries)
    public uint Fpscr;        // includes NZCV in [31:28]
    public uint TpidrUro;     // CP15 c13 user read-only thread id (TLS pointer)
    public uint TpidrUrw;     // CP15 c13 user read/write thread id
    public uint ExclusiveAddr;
    public ulong ExclusiveValue;
    public uint ExclusiveValid;
    public ExitReason Exit;
    public uint SvcImm;
    public uint SvcPc;        // address of the SVC instruction
    public long Budget;       // remaining instruction budget before a reschedule
    public uint ExclusiveGen; // generation of the reserved granule at LDREX (see Arm.StoreExclusive*)
    public uint AbortGuard;   // nonzero: guest data accesses check the page mapping table (DataAborts, a DABT handler exists)
    public uint AbortAddr;    // the faulting address of a data abort being raised (DFAR once it is taken)
    public uint AbortStatus;  // its fault status (DFSR once it is taken); with AbortAddr keeps D 16-byte aligned
    public fixed ulong D[32]; // VFP/NEON register file (D0-D31 == Q0-Q15)
    // Absorbs writes past D31 by UNPREDICTABLE NEON encodings (register lists / Q pairs that run off the end): the
    // handlers index D directly, and without this they would overwrite the fields below (or the heap).
    public fixed ulong DGuard[16];

    // ---- native backend bookkeeping (see CpuCore.Run): generated code accounts every block it runs here and returns
    // to the dispatcher once CycleAcc reaches CheckWindow, LinkBreak is set or a block cannot be chained.
    public long CycleAcc;      // cycles since the last pacing check (the dispatcher's "sinceCheck")
    public long CheckWindow;   // pacing check interval; 0 = return after every block (probes)
    public long NBlocks;       // blocks / instructions run since entering native code
    public long NInstr;
    public nint LastExitSlot;  // link slot of the static exit that returned (0 = dynamic exit)
    public uint LinkBreak;     // set when the thread must return to the dispatcher (interrupt, stop)
    public uint CalloutFault;  // a callout threw: the exception is rethrown by the dispatcher
    public uint MxcsrHost;     // host SSE control word at native entry (restored at exit and around every host call)
    public uint MxcsrGuest;    // the same with flush-to-zero + denormals-are-zero, round to nearest (ARM FZ mode)
    public uint MxcsrNeon;     // Advanced SIMD fast paths: denormals-are-zero only, round to nearest (results flushed explicitly, like the handlers)
    public uint TierUpRequest; // a SIMD-heavy native block ran out of its execution budget: recompile it with the IL backend; 2: an ARM64 block
                               // found FPSCR outside the mode it was compiled for and returned before running: interpret it
    public uint ExTmp;         // native STREX scratch (value being stored)
    public uint ExTmpHi;       // native STREXD scratch (high word; ExTmp:ExTmpHi are read as one 64-bit value)
    public uint StoreLogCount; // verify mode: guest stores of the current native block (address, size, old value)
    public nint StoreLog;
    // ---- the thread's process: every backend addresses guest memory through MemBase (its address space, see
    // Memory.AddressSpace), and native indirect exits look blocks up in the process's DispatchTable (block addresses
    // of different processes may be equal)
    public byte* MemBase;
    public nint DispatchTable;
    public long NSimdOps;      // profiling (VITASHARP_NATIVE_COUNTERS): VFP/NEON IR ops and conditional branches of
    public long NCondBranches; // the native blocks run since entering native code (counted per block execution)

    // ---- privileged state (exception modes, see ExceptionModes): only kernel exception handlers use it. A cleared
    // state is user mode, so nothing above changes for user code, and the generated code never reads these fields.
    public uint ControlXor;            // CPSR bits 9:6 and 4:0 (E, A, I, F, M) xor 0x10: 0 = user mode, nothing masked
    public fixed uint BankedSp[6];     // R13 of the modes not running (index: ExceptionModes.Bank)
    public fixed uint BankedLr[6];     // R14 of the modes not running
    public fixed uint Spsr[6];         // the saved program status register of each exception mode (0: user/system has none)
    public fixed uint BankedHigh[10];  // R8-R12 of user/system (0..4) and of FIQ mode (5..9), the one not running
    public uint Dfsr, Dfar;            // CP15 c5/c6 fault status and address of the last data abort
    public uint Ifsr, Ifar;            // ... and of the last prefetch abort
    public uint Adfsr, Aifsr;          // auxiliary fault status registers (IMPLEMENTATION DEFINED, kept as written)

    // ---- ARM64 return stack (Arm64Emitter.A64Opt.ReturnStack): a guest call (BL/BLX imm) pushes {return key, host
    // address of the code that continues there}, a guest return (BX LR, POP {pc}) pops the top and, when the key matches
    // its target, returns there with a host RET (predicted by the core's return address stack). The trampoline empties
    // it at every entry into native code, so a host address never outlives the native run that pushed it.
    public uint RsbTop;                // index of the top entry (RsbEntries - 1 mask)
    public fixed ulong Rsb[2 * RsbEntries]; // entry k: word 2k = key (pc | thumb, NativeRuntime.NoKey when empty) in its low half, word 2k + 1 = host address

    // ---- host fault data aborts (HostFaultLedger): who runs on this state, so the fault handler needs no lookup
    public uint AbortFault;            // the ledger's number of the host fault being raised as a data abort (0: none)
    public uint HostThreadId;          // the host thread running this state
    public fixed ulong ThreadName[ThreadNameBytes / 8]; // its guest thread's name (UTF-8, zero padded)

    /// <summary>Bytes of <see cref="ThreadName"/> (a guest thread's name has at most 31 characters).</summary>
    public const int ThreadNameBytes = 32;

    /// <summary>Entries of the ARM64 return stack (a power of two).</summary>
    public const int RsbEntries = 8;

    /// <summary>CPSR bits 9:6 and 4:0 (endianness, A/I/F masks, mode).</summary>
    public readonly uint Control => ControlXor ^ ExceptionModes.User;

    /// <summary>CPSR.M: the processor mode (<see cref="ExceptionModes.User"/> for a cleared state).</summary>
    public readonly uint Mode => Control & 0x1F;

    /// <summary>The CPSR. Writing it changes the user-visible bits only (flags, Q, GE, IT, T); the mode and the masks
    /// change through <see cref="ExceptionModes.WriteCpsr"/>.</summary>
    public uint Cpsr
    {
        readonly get => (N << 31) | (Z << 30) | (C << 29) | (V << 28) | (Q << 27)
                        | ((ITState & 3) << 25) | ((GE & 0xF) << 16) | ((ITState >> 2) << 10)
                        | (Thumb << 5) | Control;
        set
        {
            N = (value >> 31) & 1;
            Z = (value >> 30) & 1;
            C = (value >> 29) & 1;
            V = (value >> 28) & 1;
            Q = (value >> 27) & 1;
            GE = (value >> 16) & 0xF;
            Thumb = (value >> 5) & 1;
            ITState = ((value >> 25) & 3) | (((value >> 10) & 0x3F) << 2);
        }
    }

    public uint Sp { readonly get => R[13]; set => R[13] = value; }
    public uint Lr { readonly get => R[14]; set => R[14] = value; }
    public uint Pc { readonly get => R[15]; set => R[15] = value; }

    public static CpuState* Allocate()
    {
        var p = (CpuState*)NativeMemory.AlignedAlloc((nuint)sizeof(CpuState), 64);
        Unsafe.InitBlockUnaligned(p, 0, (uint)sizeof(CpuState));
        p->Fpscr = 0x0300_0000; // default NaN + flush-to-zero as set by the Vita runtime
        p->MemBase = Memory.GuestMemory.Base; // the allocating thread's address space (CpuCore binds a process's own)
        return p;
    }

    /// <summary>Writes the thread running on <paramref name="p"/> into it (<see cref="ThreadName"/>).</summary>
    public static void SetThread(CpuState* p, string name, uint hostThreadId)
    {
        var bytes = new Span<byte>(p->ThreadName, ThreadNameBytes);
        bytes.Clear();
        System.Text.Unicode.Utf8.FromUtf16(name, bytes, out _, out _);
        p->HostThreadId = hostThreadId;
    }

    public static void Free(CpuState* p) => NativeMemory.AlignedFree(p);

    // VFP single/double views
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ref uint S(CpuState* s, int n) => ref ((uint*)s->D)[n];
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ref float F(CpuState* s, int n) => ref ((float*)s->D)[n];
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ref double Dbl(CpuState* s, int n) => ref ((double*)s->D)[n];
}
