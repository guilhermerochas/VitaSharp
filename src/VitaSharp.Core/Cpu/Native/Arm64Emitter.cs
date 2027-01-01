using static VitaSharp.Core.Cpu.Native.Arm64Assembler;

namespace VitaSharp.Core.Cpu.Native;

/// <summary>
/// Lowers an <see cref="IrBlock"/> to AArch64 machine code (<see cref="Arm64Assembler"/>) for the native runtime's
/// frame: x19 = CpuState*, x20 = guest memory base (fastmem: host address = x20 + UXTW guest address), sp = the
/// trampoline frame (host FPCR, guest FPCR, then spill slots). x0-x8, x16 and x17 are scratch; temps live in
/// x9-x15 (caller-saved) and x21-x28 (callee-saved: they survive callouts), allocated by <see cref="LinearScan"/>.
/// Every 32-bit value lives in a W register, so its X register is zero-extended and can index guest memory.
/// <para>
/// Guest and host flags agree (ARM64 NZCV after ADDS/SUBS/ADCS/SBCS on W registers is exactly ARM32 AddWithCarry, C
/// after subtraction is NOT borrow), so flag temps are a CSET away. FPCR holds the guest mode (FZ, DN, round to
/// nearest: the Vita's FPSCR and the Advanced SIMD standard mode) for the whole time generated code runs, and the
/// host mode only around callouts: AArch64 flushes denormals with tininess detected before rounding like ARMv7, so
/// VFP and NEON arithmetic needs no fix-ups (the x64 emitter's min-normal slow paths do not exist here).
/// </para>
/// Calls follow AAPCS64 (arguments in x0-x3, no shadow space, sp 16-byte aligned). x18 (platform register on Apple
/// and Windows) is never touched.
/// </summary>
public sealed unsafe partial class Arm64Emitter
{
    private const int X0 = 0, X1 = 1, X2 = 2, X3 = 3, X4 = 4, X5 = 5, X6 = 6, X7 = 7, X8 = 8, X9 = 9, X10 = 10, X16 = 16, X17 = 17;
    private const int State = 19, MemBase = 20;

    /// <summary>Callee-saved registers available for temps (survive callouts).</summary>
    private static readonly int[] s_calleeSaved = [21, 22, 23, 24, 25, 26, 27, 28];
    /// <summary>The callee-saved temps when x26-x28 hold the pinned block counters.</summary>
    private static readonly int[] s_calleeSavedPinned = [21, 22, 23, 24, 25];
    /// <summary>The callee-saved temps when only x28 (budget) and x26 (dirty-page table) are pinned (<see cref="Runtime.NoBlockCounts"/>).</summary>
    private static readonly int[] s_calleeSavedBudgetOnly = [21, 22, 23, 24, 25, 27];
    /// <summary>With <see cref="Runtime.NoBlockCounts"/>: the dirty-page table of the state's address space (guest base -
    /// <see cref="Memory.DirtyPages.TableBytes"/>), set by the trampoline.</summary>
    private const int PinDirty = 26;
    /// <summary>Caller-saved registers available for temps (not across callouts).</summary>
    private static readonly int[] s_callerSaved = [9, 10, 11, 12, 13, 14, 15];
    /// <summary>Pinned block counters (<see cref="A64Opt.PinnedCounters"/>): blocks, instructions, and CycleAcc - CheckWindow
    /// (the window is full once it is &gt;= 0). Loaded by the trampoline, stored back by the epilogue.</summary>
    private const int PinBlocks = 26, PinInstr = 27, PinBudget = 28;

    /// <summary><see cref="StaticRegs"/>: the host register of each guest register R0-R14, -1 for the ones that stay in the
    /// state. R0-R7 are in x5-x12 and R12-R14 (IP, SP, LR) in x13-x15: the registers hot code uses most (arguments,
    /// locals, the stack and return addresses). R8-R11 are loaded and stored per block as without the key, so the
    /// temps keep x21-x25 and x27: with all fifteen fixed, one temp was left and the spills made the loops longer
    /// than without the key (arm sum 38.6 against 33.2 host instructions per iteration). x0-x4, x16, x17 stay scratch.</summary>
    private static readonly int[] s_guestHost = [5, 6, 7, 8, 9, 10, 11, 12, -1, -1, -1, -1, 13, 14, 15];

    /// <summary>The host register that holds guest register <paramref name="r"/> (0-14) under <see cref="StaticRegs"/>, -1
    /// when it stays in the state.</summary>
    public static int GuestHostRegister(int r) => s_guestHost[r];

    /// <summary>Guest register <paramref name="r"/> lives in a host register under <see cref="StaticRegs"/>.</summary>
    private static bool IsFixed(uint r) => r < 15 && s_guestHost[r] >= 0;

    public const int SpillSlots = 64;
    private const int FrameHostFpcr = 0, FrameGuestFpcr = 8, SpillBase = 16;
    private const int FrameSize = SpillBase + 8 * SpillSlots; // 528, 16-byte aligned
    private const int SavedRegs = 96;                          // x19-x30

    /// <summary>FPCR bits the guest mode owns: AHP, DN, FZ, RMode, FZ16.</summary>
    private const uint FpcrGuestMask = 0x07C80000, FpcrGuestBits = 0x03000000; // DN | FZ, round to nearest

    // CpuState field offsets
    private static readonly int s_offR = 0;
    private static readonly int s_offN = StateLayout.Of(nameof(CpuState.N));
    private static readonly int s_offCycleAcc = StateLayout.Of(nameof(CpuState.CycleAcc));
    private static readonly int s_offCheckWindow = StateLayout.Of(nameof(CpuState.CheckWindow));
    private static readonly int s_offNBlocks = StateLayout.Of(nameof(CpuState.NBlocks));
    private static readonly int s_offNInstr = StateLayout.Of(nameof(CpuState.NInstr));
    private static readonly int s_offLastExitSlot = StateLayout.Of(nameof(CpuState.LastExitSlot));
    private static readonly int s_offLinkBreak = StateLayout.Of(nameof(CpuState.LinkBreak));
    private static readonly int s_offRsbTop = StateLayout.Of(nameof(CpuState.RsbTop));
    private static readonly int s_offRsb = StateLayout.Of(nameof(CpuState.Rsb));
    private static readonly int s_offThumb = StateLayout.Of(nameof(CpuState.Thumb));
    private static readonly int s_offFpscr = StateLayout.Of(nameof(CpuState.Fpscr));
    private static readonly int s_offMemBase = StateLayout.Of(nameof(CpuState.MemBase));
    private static readonly int s_offDispatchTable = StateLayout.Of(nameof(CpuState.DispatchTable));
    private static readonly int s_offD = StateLayout.Of(nameof(CpuState.D));
    private static readonly int s_offExit = StateLayout.Of(nameof(CpuState.Exit));
    private static readonly int s_offTierUp = StateLayout.Of(nameof(CpuState.TierUpRequest));

    /// <summary>Code-quality optimisations of this emitter, each of which can be turned off for bisection
    /// (<see cref="Util.EnvVars.NativeA64NoOpt"/>: a comma-separated list of the names in <see cref="OptNames"/>, or all).</summary>
    [Flags]
    public enum A64Opt
    {
        None = 0,
        /// <summary>Block accounting in pinned registers (x26 blocks, x27 instructions, x28 cycles minus the window):
        /// three ALU instructions and a B.GE per exit instead of three memory read-modify-writes and a compare with
        /// the window in memory. Changes the trampoline too (<see cref="Runtime.PinnedCounters"/>).</summary>
        PinnedCounters = 1,
        /// <summary>Static exits to a later guest address skip the LinkBreak load (every cycle of linked blocks has an
        /// exit to an address at or below its block's start, which keeps the check).</summary>
        BackEdgeBreak = 2,
        /// <summary>CondBranch on the host NZCV left by the AddC/SubC/TestNZ that produced its flag temps (B.cond,
        /// no compare of materialised flags).</summary>
        FuseBranch = 4,
        /// <summary>Adjacent 32-bit state stores/loads (SetReg/SetFlag/StoreState, GetReg/GetFlag) as STP/LDP.</summary>
        PairState = 8,
        /// <summary>Guest D/Q registers stay in host v18-v31 between VecOps of a straight-line region (write-through:
        /// the register file in memory stays current, so only reloads are removed).</summary>
        VecCache = 16,
        /// <summary>FPCR is switched back to the guest mode lazily after a callout (only before FP code, a branch,
        /// a label or an exit), so consecutive callouts share one switch pair.</summary>
        LazyFpcr = 32,
        /// <summary>The VFP fast-path FPSCR mode check in 4 instructions (UBFX of bits 16-25) instead of 6.</summary>
        FastFpCheck = 64,
        /// <summary>The dirty-page mark after a guest store indexes from the address temp's own register (no copy).</summary>
        DirtyReg = 128,
        /// <summary>Stored constants that need MOVZ + MOVK (R15 values, addresses) come from the literal pool: one LDR.</summary>
        StoreLiteral = 256,
        /// <summary>Linked static exits become direct branches patched into the code (<see cref="Runtime.PatchLinks"/>,
        /// set by the runtime that owns the code arena; with pinned counters only).</summary>
        PatchLinks = 512,
        /// <summary>Conditional instructions that fall through keep the dirty guest state cached across their region
        /// (the frontend's <see cref="ArmFrontend.DeferRegions"/>): flags a later instruction supersedes are never
        /// materialised, and only the slots the region writes are stored before its branch.</summary>
        DeferRegions = 1024,
        /// <summary>Exits end in tails shared by the block (one epilogue jump per block), the cold paths of patched exits
        /// go after the block's code (a linked exit is accounting, checks and the B), and unreachable abort paths are
        /// left out.</summary>
        ExitStubs = 2048,
        /// <summary>Static exits skip the stores of registers and flags their (already decoded) target block overwrites
        /// before reading them (<see cref="StateLiveness"/>): the N Z C V a compare-and-branch leaves are usually dead.</summary>
        Successors = 4096,
        /// <summary>With pinned counters, blocks keep only the cycle budget (x28): the executed block and instruction
        /// counts (statistics: the PERF cycles line) are not kept, which saves two instructions per block and frees
        /// x26/x27 for temps. VITASHARP_NATIVE_COUNTERS=1 keeps counting (<see cref="Runtime.NoBlockCounts"/>).</summary>
        NoBlockCounts = 8192,
        /// <summary>A guest DMB right after another, with no memory access between them, is dropped (<see cref="IrPasses.MergeFences"/>).</summary>
        MergeFences = 16384,
        /// <summary>Guest stores through one base register at constant offsets spanning less than a page, in straight-line
        /// code, share one dirty-page mark after the last of them (<see cref="PlanMarks"/>): pushes, STM and struct stores.</summary>
        GroupMarks = 32768,
        /// <summary>A block with scalar VFP code checks the FPSCR mode once at its entry instead of at every VFP op:
        /// in the Vita's mode (VMSR, the only way to change it, ends a block) every op runs inline with no handler path, so
        /// FpOps stop being call sites for register allocation; in another mode the block returns at once and the
        /// dispatcher interprets it (<see cref="CpuState.TierUpRequest"/> = 2).</summary>
        FpEntryCheck = 65536,
        /// <summary>Indirect exits read a dispatch-table entry's key and arena offset with one plain 64-bit load
        /// (<see cref="NativeRuntime.DispatchEntry"/>) instead of two acquire loads and a second key check.</summary>
        PackedDispatch = 131072,
        /// <summary>A block ending in a conditional branch is translated together with the (already executed) blocks
        /// that follow its not-taken path, up to 4 blocks / 128 instructions (<see cref="NativeArm64Compiler"/>): the
        /// guest state stays in temps across them, and each continued branch saves an exit and a block entry.</summary>
        Superblocks = 262144,
        /// <summary>The SIMD register cache is write-back: VecOp and inline FpOp results stay in v18-v31 until a branch,
        /// label, call, exit, eviction or another access to the register file in memory needs them stored.</summary>
        LazyVec = 524288,
        /// <summary>With <see cref="PackedDispatch"/>: the indirect-exit table is two-way set associative
        /// (<see cref="NativeRuntime.TwoWay"/>), so colliding hot targets stop sending each other through the dispatcher.</summary>
        AssocDispatch = 1048576,
        /// <summary>With <see cref="VecCache"/> and <see cref="FpEntryCheck"/>: single-precision VFP operands and results
        /// live in the SIMD register cache too (4-byte entries in lane 0; odd S registers of a cached D register read
        /// with one DUP), instead of a store and a reload of the register file per operation.</summary>
        SingleCache = 2097152,
        /// <summary>The abort exit of a data abort guard (<see cref="IrBuilder.GuardBranch"/>) is laid out after the
        /// block's code: the guarded access costs the mapping-table load and a <c>cbz</c> not taken, instead of a
        /// taken branch over an inline exit of a dozen instructions per access (blocks of a title whose kernel module
        /// registered a data abort handler were twice their size).</summary>
        ColdGuards = 4194304,
        /// <summary>With <see cref="PatchLinks"/> and <see cref="ExitStubs"/>: a return stack for guest calls and returns
        /// (<see cref="CpuState.Rsb"/>). A BL/BLX imm exit pushes its return key and the host address right after its patch
        /// site and links with a host BL; a guest return (BX LR, POP {pc}) whose target matches the top entry returns
        /// there with a host RET, which the core predicts from its own return address stack. Before, every return was a
        /// dispatch-table lookup and an indirect BR, mispredicted whenever the function has more than one caller.</summary>
        ReturnStack = 8388608,
        /// <summary>With <see cref="SingleCache"/>: VLDR Sd loads guest memory straight into a cache register
        /// (<c>ldr s</c>) and VSTR Sd stores a cached S register straight to guest memory (<c>str s</c>), with no trip
        /// through a general register (<c>ldr w</c> + <c>fmov</c>); and an attempt to pair state accesses only writes
        /// back the cache when the pair is formed and touches the register file (before, every VLDR/VSTR S stored every
        /// dirty cache entry: Dead Space's matrix block wrote 36 S registers per iteration).</summary>
        SingleDirect = 16777216,
        /// <summary>Guest accesses through one base register at small constant offsets (struct fields, LDM/STM, VLDR runs, stack
        /// slots) share one host pointer: <c>add xP, x20, wBase, uxtw</c> once, then each access is one
        /// <c>ldr/str [xP, #offset]</c>, instead of an <c>add</c> of the offset in 32 bits and a <c>[x20, wAddr, uxtw]</c>
        /// access each (<see cref="FoldAddressOffsets"/>).</summary>
        BaseOffset = 33554432,
        All = 67108863,
    }

    public static readonly string[] OptNames = ["pin", "backedge", "fuse", "pair", "vcache", "fpcr", "fpcheck", "dirty", "lit", "patch", "cond", "stub", "succ", "count", "fence", "group", "fpentry", "packed", "chain", "vlazy", "assoc", "scache", "guard", "rsb", "sdirect", "abase"];

    /// <summary>Enabled optimisations (tests may change it; the trampoline's pinned-counter mode is fixed per runtime).</summary>
    public static A64Opt Opts = ParseOpts(Environment.GetEnvironmentVariable(Util.EnvVars.NativeA64NoOpt));

    /// <summary>
    /// Static register allocation (on on Android, off elsewhere): the guest's R0-R7 and R12-R14 live in
    /// fixed host registers (<see cref="GuestHostRegister"/>) for the whole native run, like Box64's and FEX's mapping of
    /// the x86 registers. Runtimes built with it (<see cref="Runtime.StaticRegs"/>, pinned counters only) load them in the
    /// trampoline and store them in the epilogue; tests may change it before building a runtime.
    /// </summary>
    public static bool StaticRegs = OnByDefault(OperatingSystem.IsAndroid());

    /// <summary>The static registers and the native flags go on together on Android, where both were measured together on a
    /// phone (FIFA 13); the 64-bit VFP accesses (<see cref="NativeArm64Compiler.WideVfp"/>) go on with them.
    /// Elsewhere the code is the one without them.</summary>
    internal static bool OnByDefault(bool android) => android;

    /// <summary>
    /// Grouped dirty-page marks in blocks whose data aborts come through host faults (<see cref="Util.EnvVars.JitFaultMarks"/>=1,
    /// off by default; tests may change it): without it every store there marks its own page. See <see cref="PlanMarks"/>.
    /// </summary>
    public static bool GroupFaultMarks = Environment.GetEnvironmentVariable(Util.EnvVars.JitFaultMarks)?.Trim() == "1";

    public static A64Opt ParseOpts(string? noOpt)
    {
        if (string.IsNullOrWhiteSpace(noOpt))
        {
            return A64Opt.All;
        }

        A64Opt a64Opt = A64Opt.All;
        foreach (string raw in noOpt.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (raw.Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                return A64Opt.None;
            }

            int i = Array.FindIndex(OptNames, n => n.Equals(raw, StringComparison.OrdinalIgnoreCase));
            if (i >= 0)
            {
                a64Opt &= ~(A64Opt)(1 << i);
            }
        }
        return a64Opt;
    }

    private static bool On(A64Opt a64Opt) => (Opts & a64Opt) != 0;

    /// <summary>Debug knob for tests: restricts the temp registers so spilling paths get exercised.</summary>
    public static int MaxTempRegisters = int.MaxValue;
    /// <summary>Debug: check the register allocation of every block (tests).</summary>
    public static bool VerifyAllocation;
    /// <summary>Verify mode: blocks record every guest store (see <see cref="X64Emitter.LogStores"/>).</summary>
    public static bool LogStores = NativeVerifier.Enabled;

    private readonly Arm64Assembler _assembler = new();
    private IrBlock _ir = null!;
    private int[] _loc = null!;
    private int[] _labels = new int[16]; // grows, never per block
    private int _abort;
    private bool _checkExit;
    private Runtime _rt;

    /// <summary>Addresses of the runtime entry points the code jumps to or calls.</summary>
    public struct Runtime
    {
        public ulong Epilogue;
        public ulong Callout;
        /// <summary>Nonzero: indirect exits look their target up in the dispatch table (each thread's state holds its
        /// process's, <see cref="CpuState.DispatchTable"/>).</summary>
        public ulong DispatchTable;
        /// <summary>The trampoline keeps the block counters in x26-x28 (<see cref="A64Opt.PinnedCounters"/>): blocks
        /// compiled for this runtime must account in them.</summary>
        public bool PinnedCounters;
        /// <summary>Linked static exits are patched into direct branches (<see cref="A64Opt.PinnedCounters"/> code only):
        /// each exit has a patch site, a B to the next instruction until linked, then a B to the target block; its link
        /// slot is two words, the target and the patch site (<see cref="PatchSites"/>, <see cref="NativeRuntime.Link"/>).</summary>
        public bool PatchLinks;
        /// <summary>With <see cref="PinnedCounters"/>: the trampoline and the blocks keep only the cycle budget, not the
        /// block and instruction counts (<see cref="A64Opt.NoBlockCounts"/>).</summary>
        public bool NoBlockCounts;
        /// <summary>Start of the code arena: dispatch-table entries hold code offsets from it (<see cref="A64Opt.PackedDispatch"/>; 0: not packed).</summary>
        public ulong CodeBase;
        /// <summary>The dispatch table is two-way set associative (<see cref="A64Opt.AssocDispatch"/>, packed entries only).</summary>
        public bool TwoWayDispatch;
        /// <summary>With <see cref="PinnedCounters"/>: the trampoline keeps the guest's R0-R7 and R12-R14 in fixed host registers
        /// (<see cref="Arm64Emitter.StaticRegs"/>); blocks compiled for this runtime read and write them there.</summary>
        public bool StaticRegs;
        /// <summary>With <see cref="PinnedCounters"/>: the trampoline keeps the guest's N Z C V in the host's NZCV
        /// (<see cref="Arm64Emitter.NativeFlags"/>); blocks compiled for this runtime find and leave them there.</summary>
        public bool NativeFlags;
    }

    /// <summary>Byte offsets in the last prepared block of each static exit's patch site (<see cref="Runtime.PatchLinks"/>),
    /// indexed like the link slots; -1 where an exit has none.</summary>
    public readonly List<int> PatchSites = new();

    /// <summary>The B instruction from <paramref name="site"/> to <paramref name="target"/>, or 0 when out of range (+-128 MiB).</summary>
    public static uint BranchWord(long site, long target)
    {
        long d = target - site;
        if ((d & 3) != 0 || d < -(1L << 27) || d >= 1L << 27)
        {
            return 0;
        }

        return 0x14000000u | (uint)((d >> 2) & 0x3FFFFFF);
    }

    /// <summary>An unlinked patch site: B to the next instruction (the link-slot path).</summary>
    public const uint UnlinkedSiteWord = 0x14000001;

    /// <summary>Kind of a patch site, in the low two bits of its <see cref="PatchSites"/> offset and of its link slot's
    /// second word (<see cref="A64Opt.ReturnStack"/>): a call site links with a BL, and both a call site and the return
    /// landing right after it go to their slot paths through a B two words ahead when unlinked.</summary>
    public const int SiteCall = 1, SiteLanding = 2, SiteKindMask = 3;

    /// <summary>An unlinked call or landing site: B +2 (the word after the next one, which branches to its slot path).</summary>
    public const uint UnlinkedPairSiteWord = 0x14000002;

    /// <summary>The word a patch site of the given kind (<see cref="SiteCall"/>, <see cref="SiteLanding"/>, 0) holds
    /// linked to <paramref name="target"/> (0: unlinked); 0 when the target is out of B range.</summary>
    public static uint SiteWord(long site, int kind, long target)
    {
        if (target == 0)
        {
            return kind == 0 ? UnlinkedSiteWord : UnlinkedPairSiteWord;
        }

        uint b = BranchWord(site, target);
        return b != 0 && kind == SiteCall ? b | 0x80000000u : b; // BL = B with bit 31
    }

    /// <summary>Whether blocks compiled for <paramref name="rt"/> use the return stack (<see cref="A64Opt.ReturnStack"/>):
    /// it needs patched exits with out-of-line stubs, and the differential verifier runs blocks one at a time.</summary>
    public static bool UsesReturnStack(Runtime rt) =>
        On(A64Opt.ReturnStack) && On(A64Opt.ExitStubs) && rt.PinnedCounters && rt.PatchLinks && !NativeVerifier.Enabled;

    private bool _count = true;

    /// <summary><see cref="Runtime.StaticRegs"/> for the block being compiled: R0-R7 and R12-R14 are in <see cref="s_guestHost"/>.</summary>
    private bool _sra;

    /// <summary>Scratch registers the lowerings below used from x5-x10, which hold guest registers under
    /// <see cref="StaticRegs"/>: each is one that is free at its use (the old ones otherwise, so that code is unchanged).</summary>
    private int _scratchExit = X8, _scratchConst = X8, _scratchMark = X8, _scratchA = X5, _scratchB = X6, _scratchRsb0 = X8, _scratchRsb1 = X9, _scratchRsb2 = X10;

    /// <summary>The temps' registers under <see cref="StaticRegs"/>: none caller-saved; x25 and x27, or only x25 when
    /// x26/x27 hold the block counts.</summary>
    private static readonly int[] s_noRegisters = [], s_calleeSavedSra = [21, 22, 23, 24, 25, 27], s_calleeSavedSraCounting = [21, 22, 23, 24, 25];
    private bool _pin, _backEdge, _fuse, _pair, _vcache, _lazyFpcr, _fastFpCheck, _dirtyReg, _storeLit;

    /// <summary>Records where the block's code has host addresses (<see cref="Arm64Assembler.KeepRelocations"/>).</summary>
    public bool KeepRelocations
    {
        get => _assembler.KeepRelocations;
        set => _assembler.KeepRelocations = value;
    }

    /// <summary>With <see cref="KeepRelocations"/>, after the block was encoded: its host addresses.</summary>
    public List<CodeRelocation> Relocations => _assembler.Relocations;

    /// <summary>The addresses code compiled for <paramref name="rt"/> and <paramref name="slots"/> holds.</summary>
    internal static HostAddresses HostAddressesOf(Runtime rt, nint* slots, int slotWords) =>
        new(rt.Epilogue, rt.Callout, rt.CodeBase, s_gensBase, (ulong)slots, slotWords);

    private nint* _slotBase;
    private int _slotStride;
    private Func<int, nint>? _slotFromBase;

    private nint SlotFromBase(int exit) => (nint)(_slotBase + exit * _slotStride);

    /// <summary><see cref="Prepare"/> with the link slot of the k-th exit at <paramref name="slots"/> + k *
    /// <paramref name="stride"/>, through one delegate made per emitter (no closure per block).</summary>
    public bool PrepareWithSlots(IrBlock ir, Runtime rt, nint* slots, int stride, nint tierUpCounter = 0)
    {
        _slotBase = slots;
        _slotStride = stride;
        return Prepare(ir, rt, _slotFromBase ??= SlotFromBase, tierUpCounter);
    }

    /// <summary>
    /// Allocates registers and lowers the block. <paramref name="slotFor"/> returns the address of the link slot of
    /// the k-th static exit. Returns false when the block needs more spill slots than the frame has.
    /// </summary>
    /// <summary>Stopwatch ticks the last <see cref="Prepare"/> spent in register allocation (compile-phase statistics).</summary>
    public long AllocTicks;

    public bool Prepare(IrBlock ir, Runtime rt, Func<int, nint> slotFor, nint tierUpCounter = 0)
    {
        _farExits = false;
        if (!PrepareOnce(ir, rt, slotFor, tierUpCounter))
        {
            return false;
        }

        if (!_nativeFlags || _assembler.Count <= s_maxShortBranchWords)
        {
            return true;
        }

        // no label of the block may be out of a TBZ's reach: the same IR again, with the long form of its exits
        _farExits = true;
        return PrepareOnce(ir, rt, slotFor, tierUpCounter);
    }

    private bool PrepareOnce(IrBlock ir, Runtime rt, Func<int, nint> slotFor, nint tierUpCounter)
    {
        _ir = ir;
        _rt = rt;
        _assembler.Reset();
        HotBytes = 0;
        GuestStores = PageMarks = 0;
        PatchSites.Clear();
        A64Opt opts = Opts;
        _pin = rt.PinnedCounters;
        _count = !(rt.PinnedCounters && rt.NoBlockCounts);
        _backEdge = (opts & A64Opt.BackEdgeBreak) != 0;
        _fuse = (opts & A64Opt.FuseBranch) != 0;
        _pair = (opts & A64Opt.PairState) != 0;
        _vcache = (opts & A64Opt.VecCache) != 0;
        _lazyFpcr = (opts & A64Opt.LazyFpcr) != 0;
        _fastFpCheck = (opts & A64Opt.FastFpCheck) != 0;
        _dirtyReg = (opts & A64Opt.DirtyReg) != 0;
        _storeLit = (opts & A64Opt.StoreLiteral) != 0;
        _stub = (opts & A64Opt.ExitStubs) != 0;
        _rsb = UsesReturnStack(rt);
        _sra = rt.StaticRegs && rt.PinnedCounters;
        _nativeFlags = rt.NativeFlags && rt.PinnedCounters;
        _scratchExit = _sra ? X0 : X8;
        _scratchConst = _sra ? X17 : X8;
        _scratchMark = _sra ? X4 : X8;
        _scratchA = _sra ? X16 : X5;
        _scratchB = _sra ? X17 : X6;
        _scratchRsb0 = _sra ? X2 : X8;
        _scratchRsb1 = _sra ? X3 : X9;
        _scratchRsb2 = _sra ? X4 : X10;
        _abortUsed = _slotPathUsed = _tailZeroUsed = false;
        _abortReloadUsed = _abortReloadInStateUsed = false;
        EnterWithGuestRegisters();
        bool fpEntry = false, calls = false, faultExits = false;
        {
            Span<IrInst> all = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(ir.Insts);
            // a short-vector expansion runs in vector mode: the entry check would send it back to the interpreter
            bool checkFp = (opts & A64Opt.FpEntryCheck) != 0 && !NativeVerifier.Enabled && !ir.VectorMode;
            foreach (ref IrInst x in all)
            {
                if (x.Op == IrOp.FpOp && checkFp)
                {
                    x.Imm |= (uint)FpFlags.Checked;
                    fpEntry = true;
                }
                if (LinearScan.IsCallSite(x))
                {
                    calls = true;
                }

                if (x.Op == IrOp.Nop && x.Imm == IrBuilder.FaultMark)
                {
                    faultExits = true;
                }
            }
        }
        _coldExits.Clear();
        _coldUnlinked.Clear();
        _coldMarks.Clear();
        _guardRegions.Clear();
        ForgetHostFlags();
        _fpcrHost = false;
        Array.Fill(_vcOff, -1);
        Array.Clear(_vcDirty);
        _vcAny = _vcAnyDirty = false;
        _vlazy = _vcache && (opts & A64Opt.LazyVec) != 0;
        _scache = _vcache && (opts & A64Opt.SingleCache) != 0;
        _sdirect = _scache && (opts & A64Opt.SingleDirect) != 0;
        bool groupMarks = (opts & A64Opt.GroupMarks) != 0 && (!faultExits || GroupFaultMarks);
        if ((opts & A64Opt.BaseOffset) != 0 && !LogStores && Memory.GuestMemory.TopWraps && !_farExits)
        {
            // (_farExits: the first pass over this IR did it)
            // a store marking its own page needs its guest address: with a pointer that is one more add (no gain)
            FoldAddressOffsets(ir, foldStores: !Memory.DirtyPages.Enabled || groupMarks);
        }

        // before the allocation: a fault exit that marks stores of a group keeps the group's base live up to it. Without
        // GroupFaultMarks a host fault can stop an instruction between two of its stores: each marks its own page then
        PlanMarks(ir, groupMarks, faultExits);

        if (_sdirect)
        {
            CountUses(ir);
        }
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        int[]? loc = _sra
            ? LinearScan.Allocate(ir, s_noRegisters, _nativeFlags ? FlagsCalleeSaved() : _count ? s_calleeSavedSraCounting : s_calleeSavedSra, SpillSlots, MaxTempRegisters, VerifyAllocation, reuse: true, PlanStaticRegs(ir, abortExits: faultExits || HasGuards(ir)))
            : LinearScan.Allocate(ir, s_callerSaved, _nativeFlags ? FlagsCalleeSaved() : _pin ? _count ? s_calleeSavedPinned : s_calleeSavedBudgetOnly : s_calleeSaved, SpillSlots, MaxTempRegisters, VerifyAllocation, reuse: true);
        AllocTicks = System.Diagnostics.Stopwatch.GetTimestamp() - t0;
        if (loc == null)
        {
            return false;
        }

        _loc = loc;
        if (_labels.Length < ir.Labels)
        {
            _labels = new int[Math.Max(ir.Labels, _labels.Length * 2)];
        }

        for (int i = 0; i < ir.Labels; i++)
        {
            _labels[i] = _assembler.NewLabel();
        }

        if (_nativeFlags)
        {
            PlanNativeFlags(ir);
            _abortFlagsSaved = _assembler.NewLabel();
            _abortFlagsInState = _assembler.NewLabel();
            _abortReloadInState = _assembler.NewLabel();
        }

        _abort = _assembler.NewLabel();
        _abortReload = _assembler.NewLabel();
        _tail = _assembler.NewLabel();
        _tailZero = _assembler.NewLabel();
        _slotPath = _assembler.NewLabel();
        _checkExit = calls;
        int tierUp = _assembler.NewLabel(), fpMode = _assembler.NewLabel();
        if (tierUpCounter != 0)
        {
            _assembler.LdrLit(X16, (ulong)tierUpCounter);
            _assembler.Ldr(X17, X16, 0);
            if (_nativeFlags)
            {
                _assembler.SubImm(X17, X17, 1);
                _assembler.Str(X17, X16, 0);
                _assembler.Cbz(X17, tierUp);
            }
            else
            {
                _assembler.SubsImm(X17, X17, 1);
                _assembler.Str(X17, X16, 0);
                _assembler.BCond(Cond.EQ, tierUp);
            }
        }
        if (fpEntry)
        {
            // FPSCR[25:16] == DN FZ, RMode 0, STRIDE 0, LEN 0, bit 19 clear (see FpOp)
            LdState(X16, s_offFpscr);
            _assembler.Ubfx(X16, X16, 16, 10);
            if (_nativeFlags)
            {
                _assembler.SubImm(X16, X16, 0x300);
                _assembler.Cbnz(X16, fpMode);
            }
            else
            {
                _assembler.CmpImm(X16, 0x300);
                _assembler.BCond(Cond.NE, fpMode);
            }
        }
        int exitIndex = 0;
        Span<IrInst> insts = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(ir.Insts);
        _faultRegions.Clear();
        FaultSites.Clear();
        int faultMark = -1;
        bool exclusiveSinceMark = false;
        bool fpcrAtMark = false;
        FlagPlaces flagsAtMark = default;
        for (int i = 0; i < insts.Length; i++)
        {
            if (insts[i].Op == IrOp.Nop && insts[i].Imm == IrBuilder.FaultMark)
            {
                // an instruction whose faults enter a data abort exit starts: the SIMD cache is written back first, so
                // at any of its accesses the register file in the state holds what the instructions before it left
                if (_vcAnyDirty)
                {
                    VcFlushAll();
                }

                ReloadGuestRegisters(); // the fault's exit stores the host registers (StaticRegs)
                if (_nativeFlags)
                {
                    _cur = i;
                    flagsAtMark = FaultFlags(i);
                }

                faultMark = _assembler.Count;
                exclusiveSinceMark = false;
                fpcrAtMark = _fpcrHost;
                continue;
            }

            if (insts[i].Op == IrOp.BranchIf && insts[i].Imm == IrBuilder.FaultExitBranch)
            {
                // the exit the code never branches into: laid out after the block (see X64Emitter.Prepare)
                int end = i + 1;
                while (insts[end].Op != IrOp.Label || insts[end].Imm != insts[i].Imm2)
                {
                    end++;
                }

                if (faultMark >= 0 && faultMark < _assembler.Count)
                {
                    _faultRegions.Add((faultMark, _assembler.Count, i + 1, end, fpcrAtMark, exclusiveSinceMark, flagsAtMark));
                }

                faultMark = -1;
                i = end;
                continue;
            }

            if (insts[i].Op == IrOp.BranchIf && insts[i].Imm == IrBuilder.GuardBranch && On(A64Opt.ColdGuards))
            {
                i = ColdGuard(insts, i);
                continue;
            }

            if (_sdirect && i + 1 < insts.Length && TryDirectSingle(insts, i))
            {
                i++;
                continue;
            }

            if (_pair && i + 1 < insts.Length && TryPair(insts[i], insts[i + 1]))
            {
                i++;
                continue;
            }
            _cur = i;
            exclusiveSinceMark |= insts[i].Op is IrOp.LdrEx or IrOp.StrEx;
            Lower(insts[i], slotFor, ref exitIndex);
        }
        if (_stub && EndsInJump(_assembler.Words))
        {
            HotBytes = _assembler.Count * 4; // everything below is entered by a branch only
        }

        _exitCost = 0; // the abort path charges the whole block
        if (_abortReloadUsed)
        {
            // a callout stopped the block: the guest registers are in the state (the call destroyed the host ones), and
            // the epilogue stores the host registers
            if (_abortReloadInStateUsed)
            {
                _assembler.Bind(_abortReloadInState);
                StateFlagsTo(_assembler, SavedFlags);
            }

            _assembler.Bind(_abortReload);
            LoadGuestRegisters(_assembler);
        }

        if (_nativeFlags && _abortUsed)
        {
            EmitAbortFlags();
        }

        if (_abortUsed || !_stub)
        {
            _assembler.Bind(_abort);
            EmitAccounting();
            ExitZero();
        }
        if (tierUpCounter != 0)
        {
            _assembler.Bind(tierUp);
            StorePc(ir.StartPc); // linked exits into this block may have left R15 to their cold paths (StateLiveness.ColdPc)
            if (!_stub)
            {
                _assembler.StrX(ZR, State, s_offLastExitSlot);
            }

            _assembler.MovImm(X16, 1);
            _assembler.Str(X16, State, s_offTierUp);
            if (_stub)
            {
                ExitZero();
            }
            else
            {
                JumpTo(rt.Epilogue);
            }
        }
        if (fpEntry)
        {
            // another FPSCR mode: nothing ran yet; the dispatcher interprets the block (CpuCore.Run)
            _assembler.Bind(fpMode);
            StorePc(ir.StartPc);
            if (!_stub)
            {
                _assembler.StrX(ZR, State, s_offLastExitSlot);
            }

            _assembler.MovImm(X16, 2);
            _assembler.Str(X16, State, s_offTierUp);
            if (_stub)
            {
                ExitZero();
            }
            else
            {
                JumpTo(rt.Epilogue);
            }
        }
        // the data abort exits entered by host faults (HostFaultAborts): each starts with no SIMD register cached (the
        // fault mark wrote them back; what the instruction loaded into the cache since is UNKNOWN for an aborted
        // instruction), the host flags unknown and the FPCR as it was at the mark
        foreach ((int start, int end, int irFrom, int irTo, bool fpcrHost, bool exclusive, FlagPlaces flags) in _faultRegions)
        {
            Array.Fill(_vcOff, -1);
            Array.Clear(_vcDirty);
            _vcAny = _vcAnyDirty = false;
            ForgetHostFlags();
            EnterWithGuestRegisters();
            _fpcrHost = fpcrHost;
            if (_nativeFlags)
            {
                SetPlaces(flags);
            }

            int stub = _assembler.Count;
            if (exclusive)
            {
                ExclusiveScratch(save: false); // the fault came while x5-x8 were scratch: R0-R3 are in the state
            }

            MarkFaultedGroup(irFrom - 1);

            for (int k = irFrom; k < irTo; k++)
            {
                _cur = k;
                Lower(insts[k], slotFor, ref exitIndex);
            }

            FaultSites.Add(((uint)start * 4, (uint)end * 4, (uint)stub * 4));
        }

        foreach ((int label, int irFrom, int irTo, int hfN, int hfZ, int hfC, int hfV, FlagPlaces flags) in _guardRegions)
        {
            // a guard's abort exit, entered by the cbz with the state of the guard's branch: the SIMD cache written back
            // (its registers are not relied on), the guest FPCR and the host flags of that point
            _assembler.Bind(label);
            Array.Fill(_vcOff, -1);
            Array.Clear(_vcDirty);
            _vcAny = _vcAnyDirty = false;
            _hfN = hfN;
            _hfZ = hfZ;
            _hfC = hfC;
            _hfV = hfV;
            EnterWithGuestRegisters();
            if (_nativeFlags)
            {
                SetPlaces(flags);
            }

            _fpcrHost = false;
            for (int k = irFrom; k < irTo; k++)
            {
                _cur = k;
                Lower(insts[k], slotFor, ref exitIndex);
            }
        }

        foreach ((int cold, int back) in _coldMarks)
        {
            // the first store to a clean page: set its byte (x16 = page index, kept from the check)
            _assembler.Bind(cold);
            _assembler.MovImm(_scratchMark, 1);
            _assembler.LdStReg(LsKind.Strb, _scratchMark, PinDirty, X16, xIndex: true);
            _assembler.B(back);
        }
        if (_nativeFlags)
        {
            AuditHostFlags(default);
        }

        if (_stub)
        {
            EmitSharedTails();
        }

        return true;
    }

    // ------------------------------------------------------------------ shared exit tails (A64Opt.ExitStubs)

    /// <summary><see cref="A64Opt.ExitStubs"/>: the block's exit paths end in tails shared by all its exits, and the
    /// cold paths of patched exits (window full, link break, unlinked) are laid out after the block's code.</summary>
    private bool _stub, _rsb, _abortUsed, _slotPathUsed, _tailZeroUsed;
    private int _tail, _tailZero, _slotPath;
    private readonly List<(int Label, nint Slot, uint? Pc)> _coldExits = new();
    /// <summary>Unlinked paths of patched exits (the site's B to the next word leads here): the slot path.</summary>
    private readonly List<(int Label, nint Slot, uint? Pc)> _coldUnlinked = new();
    /// <summary>Dirty-page marks of clean pages, laid out after the block (<see cref="MarkDirtyReg"/>).</summary>
    private readonly List<(int Cold, int Back)> _coldMarks = new();

    // data abort guards laid out of line (A64Opt.ColdGuards): the exit's label, its IR range and the host flags at the
    // guard's branch
    private readonly List<(int Label, int IrFrom, int IrTo, int HfN, int HfZ, int HfC, int HfV, FlagPlaces Flags)> _guardRegions = new();

    /// <summary>
    /// The guard branch at <paramref name="i"/> (<see cref="IrBuilder.GuardBranch"/>): the branch's own preamble (SIMD
    /// cache written back, guest FPCR), a <c>cbz</c> of the mapping-table byte to the abort exit, which is laid out after
    /// the block, and the IR index to go on from: the region's end label, lowered next as after an inline exit.
    /// </summary>
    private int ColdGuard(Span<IrInst> insts, int i)
    {
        _cur = i;
        if (_vcAnyDirty)
        {
            VcFlushAll();
        }

        ReloadGuestRegisters(); // the guard's exit stores the host registers (StaticRegs)
        if (_fpcrHost)
        {
            EnsureGuestFpcr();
        }

        int mapped = UseZ(insts[i].A, X0);
        int exit = _assembler.NewLabel();
        _assembler.Cbz(mapped, exit);
        int end = i + 1;
        while (insts[end].Op != IrOp.Label || insts[end].Imm != insts[i].Imm2)
        {
            end++;
        }

        _guardRegions.Add((exit, i + 1, end, _hfN, _hfZ, _hfC, _hfV, CurrentPlaces()));
        return end - 1;
    }

    /// <summary>Stores a static exit's target to R15 (<see cref="StateLiveness.ColdPc"/>).</summary>
    private void StorePc(uint pc)
    {
        if (_storeLit && MovImmIsLong(pc))
        {
            _assembler.LdrLitW(X0, pc);
        }
        else
        {
            _assembler.MovImm(X0, pc);
        }

        StState(X0, s_offR + 60);
    }

    /// <summary>Returns to the dispatcher with LastExitSlot = x16 (the exit's link slot).</summary>
    private void ExitSlot()
    {
        if (_stub)
        {
            _assembler.B(_tail);
            return;
        }
        _assembler.StrX(X16, State, s_offLastExitSlot);
        JumpTo(_rt.Epilogue);
    }

    /// <summary>Returns to the dispatcher with no link slot (indirect exits, aborts, tier-up).</summary>
    private void ExitZero()
    {
        if (_stub)
        {
            _tailZeroUsed = true;
            _assembler.B(_tailZero);
            return;
        }
        _assembler.StrX(ZR, State, s_offLastExitSlot);
        JumpTo(_rt.Epilogue);
    }

    private void EmitSharedTails()
    {
        Arm64Assembler assembler = _assembler;
        foreach ((int label, nint slot, uint? pc) in _coldUnlinked)
        {
            assembler.Bind(label);
            if (pc is uint p)
            {
                StorePc(p);
            }

            LoadSlotAddress(slot);
            assembler.B(_slotPath);
        }
        foreach ((int label, nint slot, uint? pc) in _coldExits)
        {
            assembler.Bind(label);
            if (pc is uint p)
            {
                StorePc(p);
            }

            LoadSlotAddress(slot);
            assembler.B(_tail);
        }
        if (_slotPathUsed)
        {
            // unlinked patch site (or a target out of B range): the link slot, x16 = its address
            assembler.Bind(_slotPath);
            assembler.LdrX(X17, X16, 0);
            assembler.Cbz(X17, _tail, true);
            assembler.Br(X17);
        }
        if (_tailZeroUsed)
        {
            assembler.Bind(_tailZero);
            assembler.Mov(X16, ZR, x: true);
        }
        assembler.Bind(_tail);
        assembler.StrX(X16, State, s_offLastExitSlot);
        JumpTo(_rt.Epilogue);
    }

    /// <summary>Encodes the prepared code (position independent: <paramref name="address"/> is not needed).</summary>
    public byte[] Assemble(ulong address) => _assembler.Finish();

    /// <summary><see cref="Assemble"/> into the assembler's buffer (valid until the next encoding on this emitter).</summary>
    public ReadOnlySpan<byte> AssembleSpan() => _assembler.FinishSpan();

    /// <summary>Bytes of the prepared instructions: what <see cref="AssembleSpan"/> holds before its literal pool.</summary>
    public int CodeBytes => _assembler.Count * 4;

    // data abort exits entered by host faults (IrBuilder.FaultExits): the word range of the instruction's accesses, the
    // IR of the exit and the FPCR state at the fault mark
    private readonly List<(int Start, int End, int IrFrom, int IrTo, bool FpcrHost, bool Exclusive, FlagPlaces Flags)> _faultRegions = new();

    /// <summary>
    /// After <see cref="Prepare"/>: the block's data abort fault sites as byte offsets from the code's start (a host fault
    /// at an offset in [Start, End) enters the exit at Stub, <see cref="HostFaultAborts"/>). The code is position
    /// independent and its literal pool follows it, so the offsets hold wherever it is placed.
    /// </summary>
    public List<(uint Start, uint End, uint Stub)> FaultSites { get; } = new();

    /// <summary>After <see cref="Prepare"/>: the bytes of the block before its cold paths (0: not laid out apart); no
    /// path falls from one part into the other.</summary>
    public int HotBytes { get; private set; }

    /// <summary>After <see cref="Prepare"/>: the bytes of instructions, the literal pool after them not counted.</summary>
    public int InstructionBytes => _assembler.Count * 4;

    /// <summary>Whether the last instruction is an unconditional B, BR or RET.</summary>
    private static bool EndsInJump(IReadOnlyList<uint> words)
    {
        if (words.Count == 0)
        {
            return false;
        }

        uint last = words[^1];
        return (last & 0xFC000000) == 0x14000000 || (last & 0xFFFFFC1F) is 0xD61F0000 or 0xD65F0000;
    }

    /// <summary>The words of the prepared block (tests).</summary>
    public IReadOnlyList<uint> Words => _assembler.Words;

    private void JumpTo(ulong target)
    {
        _assembler.LdrLit(X16, target, target == _rt.Epilogue ? RelocationKind.Epilogue : RelocationKind.Unknown);
        _assembler.Br(X16);
    }

    /// <summary>x16 = the address of an exit's link slot.</summary>
    private void LoadSlotAddress(nint slot)
    {
        long word = _slotBase == null ? -1 : (nint*)slot - _slotBase;
        if (word is >= 0 and <= ushort.MaxValue)
        {
            _assembler.LdrLit(X16, (ulong)slot, RelocationKind.Slot, (ushort)word);
        }
        else
        {
            _assembler.LdrLit(X16, (ulong)slot);
        }
    }

    // ------------------------------------------------------------------ operand helpers

    private bool IsConst(int t, out uint v) => _ir.TryConst(t, out v);
    private bool InReg(int t, out int r)
    {
        r = t >= 0 ? _loc[t] : -1;
        return r >= 0;
    }
    private int SlotOff(int t) => SpillBase + 8 * (-(_loc[t] + 2));

    /// <summary>Loads temp <paramref name="t"/> into W<paramref name="r"/>.</summary>
    private void LoadTo(int r, int t)
    {
        if (IsConst(t, out uint v))
        {
            _assembler.MovImm(r, v);
        }
        else if (InReg(t, out int s))
        {
            if (s != r)
            {
                _assembler.Mov(r, s);
            }
        }
        else
        {
            _assembler.Ldr(r, SP, SlotOff(t));
        }
    }

    /// <summary>A register holding temp t: its own, or <paramref name="scratch"/> loaded with it.</summary>
    private int Use(int t, int scratch)
    {
        if (!IsConst(t, out _) && InReg(t, out int r))
        {
            return r;
        }

        LoadTo(scratch, t);
        return scratch;
    }

    /// <summary>Like <see cref="Use"/>, but the constant 0 is WZR (only for operand fields where 31 means the zero register).</summary>
    private int UseZ(int t, int scratch) => t < 0 || (IsConst(t, out uint v) && v == 0) ? ZR : Use(t, scratch);

    /// <summary>Like <see cref="UseZ"/> for a value that is only stored: a constant needing MOVZ + MOVK is one literal-pool
    /// load instead (<see cref="A64Opt.StoreLiteral"/>; the load's latency is off the critical path of a store).</summary>
    private int UseStored(int t, int scratch)
    {
        if (_storeLit && IsConst(t, out uint v) && MovImmIsLong(v))
        {
            _assembler.LdrLitW(scratch, v);
            return scratch;
        }
        return UseZ(t, scratch);
    }

    private int Def(int t, int scratch) => t >= 0 && InReg(t, out int r) ? r : scratch;

    private void Commit(int t, int r)
    {
        if (t < 0)
        {
            return;
        }

        if (InReg(t, out int own))
        {
            if (own != r)
            {
                _assembler.Mov(own, r);
            }

            return;
        }
        _assembler.Str(r, SP, SlotOff(t));
    }

    private void LdState(int r, int off) => _assembler.Ldr(r, State, off);
    private void StState(int r, int off) => _assembler.Str(r, State, off);

    /// <summary>State offset of a 32-bit state store (SetReg/SetFlag/StoreState) or load (GetReg/GetFlag/LoadState), else -1.</summary>
    private static int StateOffset(in IrInst x, bool store) => (store, x.Op) switch
    {
        (true, IrOp.SetReg) or (false, IrOp.GetReg) => s_offR + 4 * (int)x.Imm,
        (true, IrOp.SetFlag) or (false, IrOp.GetFlag) => s_offN + 4 * (int)x.Imm,
        (true, IrOp.StoreState) or (false, IrOp.LoadState) => (int)x.Imm,
        _ => -1,
    };

    /// <summary>
    /// <see cref="A64Opt.PairState"/>: two consecutive 32-bit state stores (or loads) of adjacent fields as one STP (LDP).
    /// The register flushes the frontend emits before exits and conditional regions are runs of these (R0..R15, then
    /// N Z C V, which follow R15 in the state). Only ops that keep the host flags are paired, so the flag tracking of
    /// <see cref="Lower"/> needs no update.
    /// </summary>
    private bool TryPair(in IrInst x, in IrInst y)
    {
        Arm64Assembler assembler = _assembler;
        if (_sra && (IsGuestRegisterAccess(x) || IsGuestRegisterAccess(y)))
        {
            return false; // the fixed guest registers are host registers (StaticRegs): no state access to pair
        }

        if (_nativeFlags && (x.Op is IrOp.GetFlag or IrOp.SetFlag || y.Op is IrOp.GetFlag or IrOp.SetFlag))
        {
            return false; // the guest flags are in NZCV (NativeFlags)
        }

        if (_sdirect)
        {
            // A64Opt.SingleDirect: words of the register file go through the SIMD register cache, never as a pair;
            // a pair of other state words leaves the cache alone
            int so1 = StateOffset(x, true), so2 = StateOffset(y, true);
            int lo1 = StateOffset(x, false), lo2 = StateOffset(y, false);
            bool stores = so1 >= 0 && so2 == so1 + 4 && FitsPairW(so1);
            bool loads = lo1 >= 0 && lo2 == lo1 + 4 && FitsPairW(lo1) && x.D >= 0 && y.D >= 0;
            int first = stores ? so1 : lo1;
            if (!stores && !loads || InRegisterFile(first) || InRegisterFile(first + 4))
            {
                return false;
            }
        }
        else if (_vcAnyDirty && (x.Op is IrOp.LoadState or IrOp.StoreState || y.Op is IrOp.LoadState or IrOp.StoreState))
        {
            VcFlushAll();
        }

        int o1 = StateOffset(x, true), o2 = StateOffset(y, true);
        if (o1 >= 0 && o2 == o1 + 4 && FitsPairW(o1))
        {
            if (_nativeFlags)
            {
                NeedFlagTemp(x.A);
                NeedFlagTemp(y.A);
            }

            int r1 = UseStored(x.A, X0), r2 = UseStored(y.A, X1);
            assembler.StpW(r1, r2, State, o1);
            StateWritten(o1, 8);
            return true;
        }
        o1 = StateOffset(x, false);
        o2 = StateOffset(y, false);
        if (o1 >= 0 && o2 == o1 + 4 && FitsPairW(o1) && x.D >= 0 && y.D >= 0)
        {
            int d1 = Def(x.D, X0), d2 = Def(y.D, X1);
            if (d1 == d2)
            {
                return false;
            }

            assembler.LdpW(d1, d2, State, o1);
            Commit(x.D, d1);
            Commit(y.D, d2);
            return true;
        }
        return false;
    }

    /// <summary><see cref="A64Opt.SingleDirect"/> for the block being compiled.</summary>
    private bool _sdirect;

    /// <summary>Uses of each temp in the block (<see cref="A64Opt.SingleDirect"/>: a loaded word used only by the store
    /// that follows it needs no general register).</summary>
    private int[] _uses = new int[256];

    private void CountUses(IrBlock ir)
    {
        int n = ir.TempCount;
        if (_uses.Length < n)
        {
            _uses = new int[Math.Max(n, _uses.Length * 2)];
        }

        Array.Clear(_uses, 0, n);
        foreach (ref readonly IrInst x in System.Runtime.InteropServices.CollectionsMarshal.AsSpan(ir.Insts))
        {
            if (x.A >= 0)
            {
                _uses[x.A]++;
            }

            if (x.B >= 0)
            {
                _uses[x.B]++;
            }

            if (x.C >= 0)
            {
                _uses[x.C]++;
            }

            if (x.E >= 0)
            {
                _uses[x.E]++;
            }
        }
    }

    /// <summary>
    /// <see cref="A64Opt.SingleDirect"/>: the frontend's VLDR Sd (Load32 of a temp used only by the StoreState of the
    /// S register that follows) becomes <c>ldr s</c> into a cache register, and VSTR Sd (LoadState of a cached S register
    /// used only by the Store32 that follows) becomes <c>str s</c> from it. False when the pair at
    /// <paramref name="i"/> is not one of these; the ops are then lowered one by one.
    /// </summary>
    private bool TryDirectSingle(Span<IrInst> insts, int i)
    {
        ref readonly IrInst x = ref insts[i];
        ref readonly IrInst y = ref insts[i + 1];
        if (x.Op == IrOp.Load32 && y.Op == IrOp.StoreState && x.D >= 0 && y.A == x.D && _uses[x.D] == 1
            && InRegisterFile((int)y.Imm) && (y.Imm & 3) == 0)
        {
            _cur = i;
            _vcBusy = 0;
            int r = Dst(0); // taken first: an eviction's store may use x16
            GuestAccess(LsKind.LdrS, r, x);
            Put((int)y.Imm - s_offD, r, 4);
            return true;
        }

        if (x.Op == IrOp.LoadState && y.Op == IrOp.Store32 && x.D >= 0 && y.B == x.D && y.A != x.D && _uses[x.D] == 1
            && !LogStores && InRegisterFile((int)x.Imm) && (x.Imm & 3) == 0)
        {
            int cached = VcFind((int)x.Imm - s_offD, 4);
            if (cached < 0)
            {
                return false;
            }

            _cur = i + 1; // the store's dirty mark (PlanMarks)
            _vcUse[cached] = ++_vcClock;
            GuestAccess(LsKind.StrS, VcFirst + cached, y);
            MarkPlanned(y);
            return true;
        }

        return false;
    }

    /// <summary>A plain store wrote state bytes [off, off + len): cached copies of SIMD registers there are stale.</summary>
    private void StateWritten(int off, int len) => VcInvalidate(off - s_offD, len);

    // ------------------------------------------------------------------ static registers (StaticRegs)

    /// <summary>GetReg/SetReg of the fixed guest registers (host registers under <see cref="StaticRegs"/>).</summary>
    private static bool IsGuestRegisterAccess(in IrInst x) => x.Op is IrOp.GetReg or IrOp.SetReg && IsFixed(x.Imm);

    /// <summary>Under <see cref="StaticRegs"/> the fixed guest registers in the state are stale while generated code runs: no IR may
    /// address them as plain state words (the frontend reads and writes them with GetReg/SetReg only).</summary>
    private void CheckNotGuestRegister(int offset)
    {
        if (_sra && offset >= s_offR && offset < s_offR + 60 && (offset - s_offR) % 4 == 0 && IsFixed((uint)(offset - s_offR) / 4))
        {
            throw new InvalidOperationException($"state access at offset {offset} (a fixed guest register) with static registers");
        }
    }

    private static bool HasGuards(IrBlock ir)
    {
        foreach (ref readonly IrInst x in System.Runtime.InteropServices.CollectionsMarshal.AsSpan(ir.Insts))
        {
            if (x.Op == IrOp.BranchIf && x.Imm == IrBuilder.GuardBranch)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Stores the fixed guest registers (R0-R7, R12-R14) from their host registers to the state (5 STP + 1 STR).</summary>
    private static void StoreGuestRegisters(Arm64Assembler assembler)
    {
        for (int r = 0; r < 8; r += 2)
        {
            assembler.StpW(s_guestHost[r], s_guestHost[r + 1], State, s_offR + 4 * r);
        }

        assembler.StpW(s_guestHost[12], s_guestHost[13], State, s_offR + 48);
        assembler.Str(s_guestHost[14], State, s_offR + 56);
    }

    /// <summary>Loads the fixed guest registers (R0-R7, R12-R14) from the state into their host registers.</summary>
    private static void LoadGuestRegisters(Arm64Assembler assembler)
    {
        for (int r = 0; r < 8; r += 2)
        {
            assembler.LdpW(s_guestHost[r], s_guestHost[r + 1], State, s_offR + 4 * r);
        }

        assembler.LdpW(s_guestHost[12], s_guestHost[13], State, s_offR + 48);
        assembler.Ldr(s_guestHost[14], State, s_offR + 56);
    }

    /// <summary>The fixed guest registers (R0-R7, R12-R14) as a mask of bits 1 &lt;&lt; r.</summary>
    private const uint FixedMask = 0x70FF;

    /// <summary>Under <see cref="StaticRegs"/>, at this point of the straight-line code: the fixed guest registers whose
    /// value is only in the state (a call destroyed x5-x15 and nothing has needed them since). No branch, label, exit,
    /// guard or fault mark is lowered with one of these left (<see cref="ReloadGuestRegisters"/>).</summary>
    private uint _onlyInState;

    /// <summary>The fixed guest registers the state may hold an old value of: written since they were last stored, or not
    /// stored since the last entry or label (what the code before left in them is not known). Never one of
    /// <see cref="_onlyInState"/>.</summary>
    private uint _newerThanState;

    /// <summary>The state of every way into a piece of code (block entry, label, out-of-line exit): every fixed guest
    /// register is in its host register, and the state may be old.</summary>
    private void EnterWithGuestRegisters()
    {
        _onlyInState = 0;
        _newerThanState = _sra ? FixedMask : 0;
    }

    /// <summary>Stores the fixed guest registers the state has an old value of, adjacent ones as pairs.</summary>
    private void StoreChangedGuestRegisters()
    {
        for (int r = 0; r < 15; r += 2)
        {
            uint pair = (_newerThanState >> r) & 3;
            if (pair == 3)
            {
                _assembler.StpW(s_guestHost[r], s_guestHost[r + 1], State, s_offR + 4 * r);
            }
            else if (pair != 0)
            {
                int single = pair == 1 ? r : r + 1;
                StState(s_guestHost[single], s_offR + 4 * single);
            }
        }
    }

    /// <summary>Loads the fixed guest registers that are only in the state among R<paramref name="even"/> and the next one
    /// (the pair costs the same one instruction).</summary>
    private void ReloadGuestPair(int even)
    {
        uint pair = (_onlyInState >> even) & 3;
        if (pair == 3)
        {
            _assembler.LdpW(s_guestHost[even], s_guestHost[even + 1], State, s_offR + 4 * even);
        }
        else if (pair != 0)
        {
            int single = pair == 1 ? even : even + 1;
            LdState(s_guestHost[single], s_offR + 4 * single);
        }

        _onlyInState &= ~(3u << even);
    }

    /// <summary>Loads every fixed guest register that is only in the state (LDR and LDP: NZCV and the scratch registers
    /// stay as they are).</summary>
    private void ReloadGuestRegisters()
    {
        for (int r = 0; r < 15 && _onlyInState != 0; r += 2)
        {
            ReloadGuestPair(r);
        }
    }

    /// <summary>The guest register whose host register <paramref name="host"/> is, as a mask (0: none).</summary>
    private static uint GuestMaskOfHost(int host)
    {
        int guest = Array.IndexOf(s_guestHost, host);
        return guest >= 0 ? 1u << guest : 0;
    }

    /// <summary>
    /// Ops that can be lowered with guest registers only in the state: straight-line code that neither leaves the block nor
    /// uses x5-x15 other than as the guest registers its temps were planned in (<see cref="PlanStaticRegs"/>; GetReg and
    /// SetReg keep <see cref="_onlyInState"/> themselves). Everything else (labels, branches, exits, the exclusives'
    /// scratch registers, ops with a handler path of their own) finds all of them in their host registers.
    /// </summary>
    private static bool KeepsRegistersInState(in IrInst x) => x.Op is IrOp.GetReg or IrOp.SetReg or IrOp.Callout
        || (!LinearScan.IsCallSite(x) && x.Op is not (IrOp.Label or IrOp.CondBranch or IrOp.BranchIf or IrOp.ExitStatic
            or IrOp.ExitDynamic or IrOp.LdrEx or IrOp.StrEx));

    private int[] _planned = new int[256], _planDef = new int[256], _planLast = new int[256], _planUses = new int[256];

    /// <summary>
    /// <see cref="StaticRegs"/>: the temps that live in a guest register's host register instead of a register of their
    /// own (the location of each temp, -1 for the others; <see cref="LinearScan.Allocate"/> keeps them there).
    /// <list type="bullet">
    /// <item>The value of GetReg Rn (no code at all) while nothing writes Rn and no call site (callout, handler path)
    /// comes before its last use: the call stores and reloads every guest register, and a handler may change it.</item>
    /// <item>An ALU or load result whose first SetReg is Rn's, computed straight into
    /// Rn's host register (no move), when no value of the old Rn is used from the definition on, nothing reads or writes
    /// Rn and no branch, label, exit, call site or fault mark lies between the definition and that SetReg (a path that
    /// skipped the SetReg would see the new value), and no call site or other write of Rn comes before the result's last
    /// use. In blocks with data abort exits or guards (<paramref name="abortExits"/>) also no guest memory access between
    /// the definition and that SetReg: their exits store the registers an instruction started with, which an early write
    /// would have replaced (the defining load itself may fault: a faulting load writes nothing).</item>
    /// </list>
    /// Operands of LDREX/STREX stay out: those lowerings use x5-x8 as scratch around a store and reload of R0-R3.
    /// </summary>
    private int[] PlanStaticRegs(IrBlock ir, bool abortExits)
    {
        int n = ir.TempCount;
        if (_planned.Length < n)
        {
            int size = Math.Max(n, _planned.Length * 2);
            _planned = new int[size];
            _planDef = new int[size];
            _planLast = new int[size];
            _planUses = new int[size];
        }

        int[] planned = _planned, def = _planDef, last = _planLast, uses = _planUses;
        Array.Fill(planned, -1, 0, n);
        Array.Fill(def, -1, 0, n);
        Array.Fill(last, -1, 0, n);
        Array.Clear(uses, 0, n);
        Span<IrInst> insts = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(ir.Insts);
        for (int i = 0; i < insts.Length; i++)
        {
            ref readonly IrInst x = ref insts[i];
            foreach (int t in (ReadOnlySpan<int>)[x.D, x.D2, x.Fn, x.Fz, x.Fc, x.Fv])
            {
                if (t >= 0)
                {
                    def[t] = i;
                }
            }

            foreach (int t in (ReadOnlySpan<int>)[x.A, x.B, x.C, x.E])
            {
                if (t >= 0)
                {
                    last[t] = i;
                    uses[t]++;
                    if (x.Op is IrOp.LdrEx or IrOp.StrEx)
                    {
                        uses[t] = int.MinValue / 2; // never planned
                    }
                }
            }
        }

        // the values of GetReg
        for (int i = 0; i < insts.Length; i++)
        {
            ref readonly IrInst x = ref insts[i];
            if (x.Op != IrOp.GetReg || !IsFixed(x.Imm) || x.D < 0 || ir.IsConst[x.D] || uses[x.D] < 0)
            {
                continue;
            }

            int t = x.D, end = Math.Max(last[t], i);
            bool ok = true;
            for (int j = i + 1; j <= end && ok; j++)
            {
                ref readonly IrInst y = ref insts[j];
                ok = !LinearScan.IsCallSite(y) && !(y.Op == IrOp.SetReg && y.Imm == x.Imm && y.A != t);
            }

            if (ok)
            {
                planned[t] = s_guestHost[x.Imm];
            }
        }

        // results computed in place
        for (int i = 0; i < insts.Length; i++)
        {
            ref readonly IrInst x = ref insts[i];
            int u = x.D;
            if (u < 0 || ir.IsConst[u] || planned[u] >= 0 || uses[u] <= 0 || !ComputesInPlace(x.Op))
            {
                continue;
            }

            int k = i + 1;
            while (k < insts.Length && !(insts[k].Op == IrOp.SetReg && insts[k].A == u))
            {
                k++;
            }

            if (k >= insts.Length || !IsFixed(insts[k].Imm))
            {
                continue;
            }

            uint reg = insts[k].Imm;
            int host = s_guestHost[reg];
            int end = Math.Max(last[u], k);
            bool ok = true;
            // every value already in the host register dies before the definition, or at it when the op is one
            // instruction that reads its operands before it writes (add x5, x5, x6 for R0 = R0 + R1)
            int lastAllowed = ReadsBeforeWrite(x.Op) ? i : i - 1;
            for (int t = 0; t < n && ok; t++)
            {
                ok = planned[t] != host || def[t] >= i || Math.Max(last[t], def[t]) <= lastAllowed;
            }

            for (int j = i + 1; j < k && ok; j++)
            {
                ref readonly IrInst y = ref insts[j];
                ok = !LinearScan.IsCallSite(y) && !(y.Op is IrOp.Label or IrOp.CondBranch or IrOp.BranchIf or IrOp.ExitStatic or IrOp.ExitDynamic)
                    && !(y.Op == IrOp.Nop && y.Imm == IrBuilder.FaultMark) && !(y.Op is IrOp.GetReg or IrOp.SetReg && y.Imm == reg)
                    && !(abortExits && AccessesGuestMemory(y.Op));
            }

            for (int j = k + 1; j <= end && ok; j++)
            {
                ref readonly IrInst y = ref insts[j];
                ok = !LinearScan.IsCallSite(y) && !(y.Op == IrOp.SetReg && y.Imm == reg && y.A != u);
            }

            if (ok)
            {
                planned[u] = host;
            }
        }

        return planned;
    }

    /// <summary>Ops whose lowering writes their single result register once, from operands in other registers (the
    /// results <see cref="PlanStaticRegs"/> may compute in a guest register's host register).</summary>
    /// <summary>Ops lowered to one instruction (<see cref="Bin"/> and the unary ones) whose operands are read before the
    /// result is written, so the result may take the register of an operand that dies there.</summary>
    /// <remarks>AddC/SubC (<see cref="ArithFlags"/>): one ADDS/SUBS/ADCS/SBCS writes the result, after the operands and
    /// the carry-in compare have been read; the CSETs of the flag outputs come after and write other temps. The loads
    /// (<see cref="GuestAccess"/>): one LDR whose address register is read before the result is written, and a load
    /// stopped by a host fault writes nothing (the old value is still there for the data abort exit).</remarks>
    internal static bool ReadsBeforeWrite(IrOp op) => op is IrOp.Add or IrOp.Sub or IrOp.And or IrOp.Or or IrOp.Xor
        or IrOp.AndNot or IrOp.OrNot or IrOp.Mul or IrOp.Not or IrOp.Neg or IrOp.Clz or IrOp.Bswap or IrOp.Rev16
        or IrOp.AddC or IrOp.SubC or IrOp.Load8 or IrOp.Load8S or IrOp.Load16 or IrOp.Load16S or IrOp.Load32;

    /// <summary>Ops that read or write guest memory: in a block with data abort exits or guards, a host fault or guard at
    /// one of them leaves through an exit that stores the registers its instruction started with, so no result planned
    /// in a guest register's host register may be written before one of them and stored to the guest register after.</summary>
    private static bool AccessesGuestMemory(IrOp op) => IsFoldableAccess(op) || op is IrOp.VecLdSt or IrOp.VecOp
        or IrOp.LdrEx or IrOp.StrEx or IrOp.FpOp or IrOp.Fence;

    private static bool ComputesInPlace(IrOp op) => op is IrOp.Add or IrOp.Sub or IrOp.And or IrOp.Or or IrOp.Xor or IrOp.AndNot
        or IrOp.OrNot or IrOp.Mul or IrOp.Not or IrOp.Neg or IrOp.Shl or IrOp.Shr or IrOp.Sar or IrOp.Ror or IrOp.Clz
        or IrOp.Bswap or IrOp.Rev16 or IrOp.RevSh or IrOp.Rbit or IrOp.SExt8 or IrOp.SExt16 or IrOp.ZExt8 or IrOp.ZExt16
        or IrOp.Bit or IrOp.AddC or IrOp.SubC or IrOp.Load8 or IrOp.Load8S or IrOp.Load16 or IrOp.Load16S or IrOp.Load32;

    // ------------------------------------------------------------------ lowering

    /// <summary>
    /// Adds the block's cycles and counts to the state; leaves CycleAcc in x16. With pinned counters: x26 += 1,
    /// x27 += instructions, ADDS x28 += cycles, so the flags say GE exactly when CycleAcc reached CheckWindow.
    /// </summary>
    /// <summary>Cycles the exit being lowered charges: its own (Imm4 - 1, superblocks: the blocks up to it) or the block's.</summary>
    private uint _exitCost;
    private long ExitCycles => _exitCost != 0 ? _exitCost - 1 : _ir.Cycles;

    private void EmitAccounting()
    {
        Arm64Assembler assembler = _assembler;
        if (_pin)
        {
            if (_count)
            {
                assembler.AddImm(PinBlocks, PinBlocks, 1, true);
                AddConst64(PinInstr, (ulong)_ir.GuestInstructions);
            }
            ulong c = (ulong)Math.Min(ExitCycles, int.MaxValue);
            if (_nativeFlags)
            {
                AddConst64(PinBudget, c); // BranchIfBudgetSpent tests the sign: NZCV are the guest's
            }
            else if (c < 4096 || (IsAddImm((uint)c) && c < 1u << 24))
            {
                assembler.AddsImm(PinBudget, PinBudget, (uint)c, true);
            }
            else
            {
                assembler.MovImm64(_scratchConst, c);
                assembler.Adds(PinBudget, PinBudget, _scratchConst, x: true);
            }
            return;
        }
        assembler.LdrX(X16, State, s_offCycleAcc);
        AddConst64(X16, (ulong)Math.Min(ExitCycles, int.MaxValue));
        assembler.StrX(X16, State, s_offCycleAcc);
        assembler.LdrX(X17, State, s_offNBlocks);
        assembler.AddImm(X17, X17, 1, true);
        assembler.StrX(X17, State, s_offNBlocks);
        assembler.LdrX(X17, State, s_offNInstr);
        AddConst64(X17, (ulong)_ir.GuestInstructions);
        assembler.StrX(X17, State, s_offNInstr);
    }

    private void AddConst64(int r, ulong v)
    {
        if (v == 0)
        {
            return;
        }

        if (v < 4096 || (IsAddImm((uint)v) && v < 1u << 24))
        {
            _assembler.AddImm(r, r, (uint)v, true);
        }
        else
        {
            int scratch = r == X17 ? X8 : _scratchConst; // the unpinned accounting adds to x16/x17
            _assembler.MovImm64(scratch, v);
            _assembler.Add(r, r, scratch, x: true);
        }
    }

    // ------------------------------------------------------------------ host flags (compare + branch fusion)

    /// <summary>Flag temps whose values the host NZCV currently hold (-1: none); valid while only ops that keep the
    /// host flags were lowered since the AddC/SubC/TestNZ that set them.</summary>
    private int _hfN = -1, _hfZ = -1, _hfC = -1, _hfV = -1;

    /// <summary>IR ops whose lowering never writes NZCV (and is not a merge point).</summary>
    private static bool KeepsHostFlags(IrOp op) => op is IrOp.Nop or IrOp.GetReg or IrOp.GetFlag or IrOp.LoadState or IrOp.SetReg
        or IrOp.SetFlag or IrOp.StoreState or IrOp.Add or IrOp.Sub or IrOp.And or IrOp.Or or IrOp.Xor or IrOp.AndNot
        or IrOp.OrNot or IrOp.Mul or IrOp.Not or IrOp.Neg or IrOp.Shl or IrOp.Shr or IrOp.Sar or IrOp.Ror or IrOp.Clz
        or IrOp.Bswap or IrOp.Rev16 or IrOp.RevSh or IrOp.Rbit or IrOp.SExt8 or IrOp.SExt16 or IrOp.ZExt8 or IrOp.ZExt16
        or IrOp.Bit or IrOp.UDiv or IrOp.SDiv or IrOp.UMulL or IrOp.SMulL or IrOp.Load8 or IrOp.Load8S or IrOp.Load16
        or IrOp.Load16S or IrOp.Load32 or IrOp.Store8 or IrOp.Store16 or IrOp.Store32 or IrOp.LoadD or IrOp.StoreD
        or IrOp.Fence or IrOp.CondBranch or IrOp.BranchIf or IrOp.PageMapped or IrOp.HostAddress;

    private void ForgetHostFlags()
    {
        _hfN = _hfZ = _hfC = _hfV = -1;
    }

    /// <summary>Records that the host NZCV now equal these flag temps (call right after the flag-setting instruction).</summary>
    private void HostFlagsAre(int n, int z, int c, int v)
    {
        if (_fuse || _nativeFlags)
        {
            _hfN = n;
            _hfZ = z;
            _hfC = c;
            _hfV = v;
            _places.InRegister = 0;
        }
    }

    /// <summary>Whether CondBranch <paramref name="x"/> can test the host flags: every flag its condition reads is the
    /// temp the host flag currently holds.</summary>
    private bool HostFlagsMatch(in IrInst x)
    {
        static bool Same(int used, int host) => used < 0 || used == host;
        bool any = x.A >= 0 || x.B >= 0 || x.C >= 0 || x.E >= 0;
        return any && x.Imm < 14 && Same(x.A, _hfN) && Same(x.B, _hfZ) && Same(x.C, _hfC) && Same(x.E, _hfV);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void Lower(IrInst x, Func<int, nint> slotFor, ref int exitIndex)
    {
        Arm64Assembler assembler = _assembler;
        if (_nativeFlags)
        {
            PrepareFlags(x);
        }
        else if (_hfN >= 0 || _hfZ >= 0 || _hfC >= 0 || _hfV >= 0)
        {
            if (!KeepsHostFlags(x.Op))
            {
                ForgetHostFlags();
            }
        }
        // merge points and callouts end the SIMD register cache (FpOp reloads it after its handler path instead)
        if (_vcAnyDirty && !KeepsDirtyVec(x))
        {
            VcFlushAll(); // before branches, labels, calls, exits, register-file accesses
        }

        if (_vcAny && x.Op is IrOp.Label or IrOp.Callout)
        {
            VcForget();
        }

        if (_onlyInState != 0)
        {
            if (!KeepsRegistersInState(x))
            {
                ReloadGuestRegisters();
            }
            else if (x.Op != IrOp.GetReg && x.D >= 0 && InReg(x.D, out int result))
            {
                // a result computed in a guest register's host register (PlanStaticRegs), before its SetReg: a load of
                // that register from the state may not come after it
                _onlyInState &= ~GuestMaskOfHost(result);
            }
        }

        if (_fpcrHost && NeedsGuestFpcr(x.Op))
        {
            EnsureGuestFpcr(); // MSR FPCR leaves NZCV alone (branch fusion)
        }

        switch (x.Op)
        {
            case IrOp.Nop:
                return;

            // ---------------- state
            case IrOp.GetReg:
            {
                if (_sra && IsFixed(x.Imm))
                {
                    // the guest register is in its host register: a temp planned there (PlanStaticRegs) needs nothing
                    int host = s_guestHost[x.Imm];
                    if ((_onlyInState & (1u << (int)x.Imm)) != 0)
                    {
                        ReloadGuestPair((int)x.Imm & ~1);
                    }

                    if (x.D < 0 || (InReg(x.D, out int own) && own == host))
                    {
                        return;
                    }

                    int copy = Def(x.D, X0);
                    assembler.Mov(copy, host);
                    Commit(x.D, copy);
                    return;
                }

                int d = Def(x.D, X0);
                LdState(d, s_offR + 4 * (int)x.Imm);
                Commit(x.D, d);
                return;
            }
            case IrOp.GetFlag:
            {
                if (_nativeFlags)
                {
                    LowerGetFlag(x);
                    return;
                }

                int d = Def(x.D, X0);
                LdState(d, s_offN + 4 * (int)x.Imm);
                Commit(x.D, d);
                return;
            }
            case IrOp.LoadState:
            {
                CheckNotGuestRegister((int)x.Imm);
                int d = Def(x.D, X0);
                if (_scache && InRegisterFile((int)x.Imm))
                {
                    LoadRegisterFileWord(d, (int)x.Imm);
                }
                else
                {
                    LdState(d, (int)x.Imm);
                }

                Commit(x.D, d);
                return;
            }
            case IrOp.SetReg:
                if (_sra && IsFixed(x.Imm))
                {
                    LoadTo(s_guestHost[x.Imm], x.A); // nothing when the value was computed in place (PlanStaticRegs)
                    _onlyInState &= ~(1u << (int)x.Imm);
                    _newerThanState |= 1u << (int)x.Imm;
                    return;
                }

                StState(UseStored(x.A, X0), s_offR + 4 * (int)x.Imm);
                return;
            case IrOp.SetFlag:
                if (_nativeFlags)
                {
                    LowerSetFlag(x);
                    return;
                }

                StState(UseStored(x.A, X0), s_offN + 4 * (int)x.Imm);
                return;
            case IrOp.StoreState:
                CheckNotGuestRegister((int)x.Imm);
                if (_scache && InRegisterFile((int)x.Imm))
                {
                    StoreRegisterFileWord(UseZ(x.A, X0), (int)x.Imm);
                    return;
                }

                StState(UseStored(x.A, X0), (int)x.Imm);
                StateWritten((int)x.Imm, 4);
                return;

            // ---------------- ALU
            case IrOp.Add:
            case IrOp.Sub:
            case IrOp.And:
            case IrOp.Or:
            case IrOp.Xor:
            case IrOp.AndNot:
            case IrOp.OrNot:
            case IrOp.Mul:
                Bin(x);
                return;
            case IrOp.Not:
            {
                int d = Def(x.D, X0);
                assembler.Mvn(d, UseZ(x.A, X1));
                Commit(x.D, d);
                return;
            }
            case IrOp.Neg:
            {
                int d = Def(x.D, X0);
                assembler.Neg(d, UseZ(x.A, X1));
                Commit(x.D, d);
                return;
            }
            case IrOp.Shl:
            case IrOp.Shr:
            case IrOp.Sar:
            case IrOp.Ror:
                ShiftOp(x);
                return;
            case IrOp.Clz:
            {
                int d = Def(x.D, X0);
                assembler.Clz(d, UseZ(x.A, X1));
                Commit(x.D, d);
                return;
            }
            case IrOp.Bswap:
            {
                int d = Def(x.D, X0);
                assembler.Rev(d, UseZ(x.A, X1));
                Commit(x.D, d);
                return;
            }
            case IrOp.Rev16:
            {
                int d = Def(x.D, X0);
                assembler.Rev16(d, UseZ(x.A, X1));
                Commit(x.D, d);
                return;
            }
            case IrOp.RevSh:
            {
                int d = Def(x.D, X0);
                assembler.Rev16(d, UseZ(x.A, X1));
                assembler.Sxth(d, d);
                Commit(x.D, d);
                return;
            }
            case IrOp.Rbit:
            {
                int d = Def(x.D, X0);
                assembler.Rbit(d, UseZ(x.A, X1));
                Commit(x.D, d);
                return;
            }
            case IrOp.SExt8:
            case IrOp.SExt16:
            case IrOp.ZExt8:
            case IrOp.ZExt16:
            {
                int d = Def(x.D, X0);
                int s = UseZ(x.A, X1);
                switch (x.Op)
                {
                    case IrOp.SExt8:
                        assembler.Sxtb(d, s);
                        break;
                    case IrOp.SExt16:
                        assembler.Sxth(d, s);
                        break;
                    case IrOp.ZExt8:
                        assembler.Uxtb(d, s);
                        break;
                    default:
                        assembler.Uxth(d, s);
                        break;
                }
                Commit(x.D, d);
                return;
            }
            case IrOp.Bit:
            {
                int d = Def(x.D, X0);
                assembler.Ubfx(d, UseZ(x.A, X1), (int)x.Imm, 1);
                Commit(x.D, d);
                return;
            }
            case IrOp.CmpEq:
            {
                CmpWith(Use(x.A, X1), x.B);
                int d = Def(x.D, X0);
                assembler.Cset(d, Cond.EQ);
                Commit(x.D, d);
                return;
            }
            case IrOp.Select:
            {
                int c = Use(x.C, X2);
                int va = UseZ(x.A, X0), vb = UseZ(x.B, X1);
                assembler.CmpImm(c, 0);
                int d = Def(x.D, X3);
                assembler.Csel(d, va, vb, Cond.NE);
                Commit(x.D, d);
                return;
            }
            case IrOp.UDiv:
            case IrOp.SDiv:
            {
                // ARM64 division is ARM's: x / 0 = 0, INT_MIN / -1 = INT_MIN
                int n = UseZ(x.A, X0), m = UseZ(x.B, X1);
                int d = Def(x.D, X2);
                if (x.Op == IrOp.UDiv)
                {
                    assembler.Udiv(d, n, m);
                }
                else
                {
                    assembler.Sdiv(d, n, m);
                }

                Commit(x.D, d);
                return;
            }

            // ---------------- flags
            case IrOp.AddC:
            case IrOp.SubC:
                ArithFlags(x);
                return;
            case IrOp.TestNZ:
            {
                int s = UseZ(x.A, X0);
                assembler.Tst(s, s);
                HostFlagsAre(x.Fn, x.Fz, -1, -1);
                if (_nativeFlags)
                {
                    return; // each flag temp gets its register when something needs it there (NeedFlagTemp)
                }

                SetFlagOut(x.Fn, Cond.MI);
                SetFlagOut(x.Fz, Cond.EQ);
                return;
            }
            case IrOp.ShiftReg:
                ShiftReg(x);
                return;

            // ---------------- 64-bit
            case IrOp.UMulL:
            case IrOp.SMulL:
            {
                int n = UseZ(x.A, X0), m = UseZ(x.B, X1);
                if (x.Op == IrOp.UMulL)
                {
                    assembler.Umull(X2, n, m);
                }
                else
                {
                    assembler.Smull(X2, n, m);
                }

                if (x.D >= 0)
                {
                    int d = Def(x.D, X3);
                    assembler.Mov(d, X2);
                    Commit(x.D, d);
                }
                if (x.D2 >= 0)
                {
                    int d = Def(x.D2, X3);
                    assembler.LsrImm(d, X2, 32, true);
                    Commit(x.D2, d);
                }
                return;
            }
            case IrOp.Add64:
            {
                int lo1 = UseZ(x.A, X0), hi1 = UseZ(x.B, X1), lo2 = UseZ(x.C, X2), hi2 = UseZ(x.E, X3);
                assembler.Adds(X4, lo1, lo2);
                assembler.Adc(_scratchA, hi1, hi2);
                if (x.D >= 0)
                {
                    Commit(x.D, X4);
                }

                if (x.D2 >= 0)
                {
                    Commit(x.D2, _scratchA);
                }

                return;
            }

            // ---------------- memory
            case IrOp.Load8:
            case IrOp.Load8S:
            case IrOp.Load16:
            case IrOp.Load16S:
            case IrOp.Load32:
            {
                int d = Def(x.D, X0);
                LsKind k = x.Op switch
                {
                    IrOp.Load8 => LsKind.Ldrb,
                    IrOp.Load8S => LsKind.Ldrsb,
                    IrOp.Load16 => LsKind.Ldrh,
                    IrOp.Load16S => LsKind.Ldrsh,
                    _ => LsKind.LdrW,
                };
                GuestAccess(k, d, x);
                Commit(x.D, d);
                return;
            }
            case IrOp.Store8:
            case IrOp.Store16:
            case IrOp.Store32:
            {
                if (LogStores)
                {
                    EmitStoreLog(x);
                }

                int v = UseStored(x.B, X17);
                LsKind k = x.Op == IrOp.Store8 ? LsKind.Strb : x.Op == IrOp.Store16 ? LsKind.Strh : LsKind.StrW;
                GuestAccess(k, v, x);
                MarkPlanned(x);
                return;
            }
            case IrOp.Fence:
                assembler.DmbIsh();
                return;
            case IrOp.HostAddress:
            {
                // x20 + the 32-bit guest base: the pointer of a group of base + offset accesses (A64Opt.BaseOffset)
                int guest = UseZ(x.A, X16);
                int d = Def(x.D, X16);
                assembler.AddExt(d, MemBase, guest, Extend.Uxtw);
                if (!InReg(x.D, out _))
                {
                    assembler.StrX(d, SP, SlotOff(x.D));
                }

                return;
            }
            case IrOp.PageMapped:
            {
                // the mapping-table byte of the page (DataAborts), below the dirty table
                int ad = UseZ(x.A, X16);
                int d = Def(x.D, X0);
                assembler.LsrImm(d, ad, 12);
                assembler.SubImm(X17, MemBase, (uint)Memory.GuestMemory.MappedTableOffset, true);
                assembler.LdStReg(LsKind.Ldrb, d, X17, d, xIndex: true);
                Commit(x.D, d);
                return;
            }
            case IrOp.FpOp:
                FpOp(x);
                return;
            case IrOp.VecOp:
                VecOp(x);
                return;
            case IrOp.LoadD:
            {
                if (_scache)
                {
                    // VLDR Dd: straight into a cache register (A64Opt.SingleCache); the register is taken first, an
                    // eviction's store may use x16
                    _vcBusy = 0;
                    int r = Dst(0);
                    GuestAccess(LsKind.LdrD, r, x);
                    Put((int)x.Imm - s_offD, r, 8);
                    return;
                }

                GuestAccess(LsKind.LdrX, X0, x);
                assembler.StrX(X0, State, (int)x.Imm);
                StateWritten((int)x.Imm, 8);
                return;
            }
            case IrOp.StoreD:
            {
                int cached = _scache ? VcFind((int)x.Imm - s_offD, 8) : -1;
                if (_scache && cached < 0)
                {
                    VcFlushOverlap((int)x.Imm - s_offD, 8); // before the address: a flush may use x16
                }

                if (cached >= 0)
                {
                    // VSTR Dd from its cache register (A64Opt.SingleCache)
                    _vcUse[cached] = ++_vcClock;
                    GuestAccess(LsKind.StrD, VcFirst + cached, x);
                    MarkPlanned(x);
                    return;
                }

                assembler.LdrX(X0, State, (int)x.Imm);
                GuestAccess(LsKind.StrX, X0, x);
                MarkPlanned(x);
                return;
            }
            case IrOp.LdrEx:
                ExclusiveScratch(save: true);
                LoadExclusive(x);
                ExclusiveScratch(save: false);
                return;
            case IrOp.StrEx:
                ExclusiveScratch(save: true);
                StoreExclusive(x);
                ExclusiveScratch(save: false);
                return;

            // ---------------- control
            case IrOp.Label:
                assembler.Bind(_labels[x.Imm]);
                EnterWithGuestRegisters();
                return;
            case IrOp.BranchIf:
            {
                int s = UseZ(x.A, X0);
                if (x.Imm != 0)
                {
                    assembler.Cbnz(s, _labels[x.Imm2]);
                }
                else
                {
                    assembler.Cbz(s, _labels[x.Imm2]);
                }

                return;
            }
            case IrOp.CondBranch:
                CondBranch(x);
                return;
            case IrOp.Callout:
                CallHandler(x.Imm, x.Imm2, x.Imm3);
                return;
            case IrOp.ExitStatic:
            {
                _exitCost = x.Imm4;
                nint slot = slotFor(exitIndex++);
                int ret = assembler.NewLabel();
                // LinkBreak only on back edges: every cycle of linked blocks has an exit to an address at or below its
                // block's start (forward chains end by themselves, at an unlinked exit or the pacing window)
                bool linkBreak = !_backEdge || x.Imm <= _ir.StartPc;
                if (_pin && _rt.PatchLinks)
                {
                    // linked: the patch site is a direct B to the target (no slot load, no indirect branch); unlinked it
                    // falls into the slot path, which also serves a link whose target is out of B range
                    int ret2 = assembler.NewLabel();
                    EmitAccounting();
                    BranchIfBudgetSpent(ret);                          // CycleAcc >= CheckWindow
                    if (linkBreak)
                    {
                        LdState(_scratchExit, s_offLinkBreak);
                        assembler.Cbnz(_scratchExit, ret);
                    }
                    if (_checkExit)
                    {
                        LdState(_scratchExit, s_offExit);
                        assembler.Cbnz(_scratchExit, ret);
                    }
                    while (PatchSites.Count < exitIndex - 1)
                    {
                        PatchSites.Add(-1);
                    }

                    // StateLiveness.ColdPc: the IR left R15 to this exit, which stores it on the paths to the dispatcher only
                    bool coldPc = _stub && (x.Imm3 & StateLiveness.ColdPc) != 0;
                    if (_rsb && x.Imm5 != 0)
                    {
                        CallExit(x.Imm5, slot, slotFor(exitIndex++), ret, coldPc ? x.Imm : null);
                        return;
                    }

                    PatchSites.Add(assembler.Count * 4);
                    assembler.Emit(UnlinkedSiteWord);
                    if (_stub)
                    {
                        // linked, only the accounting, the checks and the patched B are on the hot path (plus one B
                        // word behind the site); the unlinked and return paths go after the block's code
                        int unlinked = assembler.NewLabel();
                        assembler.B(unlinked);
                        _slotPathUsed = true;
                        _coldUnlinked.Add((unlinked, slot, coldPc ? x.Imm : (uint?)null));
                        _coldExits.Add((ret, slot, coldPc ? x.Imm : (uint?)null));
                        return;
                    }
                    LoadSlotAddress(slot);
                    assembler.LdrX(X17, X16, 0);
                    assembler.Cbz(X17, ret2, true);
                    assembler.Br(X17);
                    assembler.Bind(ret);
                    LoadSlotAddress(slot);
                    assembler.Bind(ret2);
                    assembler.StrX(X16, State, s_offLastExitSlot);
                    JumpTo(_rt.Epilogue);
                    return;
                }
                if ((x.Imm3 & StateLiveness.ColdPc) != 0)
                {
                    StorePc(x.Imm); // no patched exit here: R15 on every path
                }

                if (_pin)
                {
                    // the slot address first (it is also the return path's LastExitSlot), the link target load early
                    LoadSlotAddress(slot);
                    EmitAccounting();
                    assembler.LdrX(X17, X16, 0);
                    if (_stub)
                    {
                        ret = _tail;                   // x16 is the slot: every return path is the shared tail
                    }

                    BranchIfBudgetSpent(ret);                          // CycleAcc >= CheckWindow
                    if (linkBreak)
                    {
                        LdState(_scratchExit, s_offLinkBreak);
                        assembler.Cbnz(_scratchExit, ret);
                    }
                    if (_checkExit)
                    {
                        LdState(_scratchExit, s_offExit);
                        assembler.Cbnz(_scratchExit, ret);
                    }
                    assembler.Cbz(X17, ret, true);
                    assembler.Br(X17);
                    if (_stub)
                    {
                        return;
                    }

                    assembler.Bind(ret);
                    assembler.StrX(X16, State, s_offLastExitSlot);
                    JumpTo(_rt.Epilogue);
                    return;
                }
                EmitAccounting();
                WindowChecks(ret, linkBreak);
                LoadSlotAddress(slot);
                assembler.LdrX(X17, X16, 0);
                assembler.Cbz(X17, ret, true);
                assembler.Br(X17);
                assembler.Bind(ret);
                LoadSlotAddress(slot);
                ExitSlot();
                return;
            }
            case IrOp.ExitDynamic:
            {
                _exitCost = x.Imm4;
                int ret = assembler.NewLabel();
                EmitAccounting();
                if (x.Imm == 0 && _rt.DispatchTable != 0 && !NativeRuntime.NoLink)
                {
                    // indirect exit through the dispatch table: key, code, key (see NativeRuntime.Publish). ARM64
                    // reorders loads, so the first two are acquire loads: the code pointer is read after the key and
                    // the second key read after the code pointer.
                    WindowChecks(ret);
                    int pc = X0, th = X1;
                    if (x.A >= 0)
                    {
                        pc = Use(x.A, X0);
                    }
                    else
                    {
                        LdState(X0, s_offR + 60);
                    }

                    if (x.B >= 0)
                    {
                        th = UseZ(x.B, X1);
                    }
                    else
                    {
                        LdState(X1, s_offThumb);
                    }

                    assembler.Orr(X1, pc, th);                                   // key = pc | thumb
                    if (pc != X0)
                    {
                        assembler.Mov(X0, pc);
                    }

                    if (_rsb && x.Imm5 == 1)
                    {
                        ReturnThroughStack();
                    }

                    bool packed = _rt.CodeBase != 0 && (Opts & A64Opt.PackedDispatch) != 0;
                    if (packed && _rt.TwoWayDispatch)
                    {
                        assembler.Ubfx(X2, X0, 2, NativeRuntime.DispatchBits - 1);  // set index: two 16-byte entries
                        assembler.LdrX(X3, State, s_offDispatchTable);
                        assembler.Add(X3, X3, X2, Shift.Lsl, 5, x: true);
                    }
                    else
                    {
                        assembler.Ubfx(X2, X0, 1, NativeRuntime.DispatchBits);
                        assembler.LdrX(X3, State, s_offDispatchTable);                 // the thread's process's table
                        assembler.Add(X3, X3, X2, Shift.Lsl, 4, x: true);            // 16-byte entries
                    }
                    if (packed)
                    {
                        // {key, arena offset} in one single-copy-atomic load: a republished entry is read whole
                        int hit = assembler.NewLabel();
                        assembler.LdrX(X4, X3, 0);
                        if (_rt.TwoWayDispatch)
                        {
                            BranchCompare(assembler, _nativeFlags, X4, X1, ifEqual: true, hit, X2); // 32-bit compare: the key half
                            assembler.LdrX(X4, X3, 16);                          // the set's second way
                        }
                        BranchCompare(assembler, _nativeFlags, X4, X1, ifEqual: false, ret, X2);
                        assembler.Bind(hit);
                        assembler.LdrLit(_scratchA, _rt.CodeBase, RelocationKind.CodeBase);
                        assembler.Add(_scratchA, _scratchA, X4, Shift.Lsr, 32, x: true);
                        assembler.Br(_scratchA);
                        assembler.Bind(ret);
                        ExitZero();
                        return;
                    }
                    assembler.Ldar(X4, X3);
                    BranchCompare(assembler, _nativeFlags, X4, X1, ifEqual: false, ret, X2);
                    assembler.AddImm(_scratchA, X3, 8, true);
                    assembler.Ldar(_scratchB, _scratchA, true);
                    assembler.Ldr(X4, X3, 0);
                    BranchCompare(assembler, _nativeFlags, X4, X1, ifEqual: false, ret, X2);
                    assembler.Br(_scratchB);
                }
                assembler.Bind(ret);
                ExitZero();
                return;
            }
            default:
                throw new NotSupportedException($"IR op {x.Op}");
        }
    }

    /// <summary>
    /// The linked path of a guest call exit (<see cref="A64Opt.ReturnStack"/>), after its accounting and checks: pushes
    /// {<paramref name="returnKey"/>, the landing's host address} on the return stack, then the call site (a BL to the
    /// target once linked) and right after it the landing, the site the callee's return comes back to with a host RET: a
    /// B to the block at the return address once linked (the return already accounted and checked the window). Both
    /// unlinked sites branch two words ahead, to the B words of their slot paths.
    /// </summary>
    private void CallExit(uint returnKey, nint slot, nint landingSlot, int ret, uint? coldPc)
    {
        Arm64Assembler assembler = _assembler;
        int landing = assembler.NewLabel();
        int unlinked = assembler.NewLabel();
        int landingUnlinked = assembler.NewLabel();
        int top = _scratchRsb0, entry = _scratchRsb1, key = _scratchRsb2;
        assembler.Ldr(top, State, s_offRsbTop);
        assembler.AddImm(top, top, 1);
        assembler.AndImm(top, top, CpuState.RsbEntries - 1);
        assembler.Str(top, State, s_offRsbTop);
        assembler.Add(entry, State, top, Shift.Lsl, 4, x: true);
        assembler.MovImm(key, returnKey);
        assembler.Str(key, entry, s_offRsb);
        assembler.Adr(X17, landing);
        assembler.StrX(X17, entry, s_offRsb + 8);
        PatchSites.Add(assembler.Count * 4 | SiteCall);
        assembler.Emit(UnlinkedPairSiteWord);
        assembler.Bind(landing);
        PatchSites.Add(assembler.Count * 4 | SiteLanding);
        assembler.Emit(UnlinkedPairSiteWord);
        assembler.B(unlinked);
        assembler.B(landingUnlinked);
        _slotPathUsed = true;
        _coldUnlinked.Add((unlinked, slot, coldPc));
        _coldUnlinked.Add((landingUnlinked, landingSlot, null)); // the return stored R15 (the return address)
        _coldExits.Add((ret, slot, coldPc));
    }

    /// <summary>
    /// A guest return (<see cref="A64Opt.ReturnStack"/>), with the target key in w1 after the window checks: pops the
    /// return stack and, when the popped key is the target's, returns to its landing with a host RET. Otherwise the
    /// indirect-exit lookup that follows runs as before.
    /// </summary>
    private void ReturnThroughStack()
    {
        Arm64Assembler assembler = _assembler;
        int miss = assembler.NewLabel();
        int top = _scratchRsb0, entry = _scratchRsb1, key = _scratchRsb2;
        assembler.Ldr(top, State, s_offRsbTop);
        assembler.Add(entry, State, top, Shift.Lsl, 4, x: true);
        assembler.SubImm(top, top, 1);
        assembler.AndImm(top, top, CpuState.RsbEntries - 1);
        assembler.Str(top, State, s_offRsbTop);
        assembler.Ldr(key, entry, s_offRsb);
        BranchCompare(assembler, _nativeFlags, key, X1, ifEqual: false, miss, key);
        assembler.LdrX(LR, entry, s_offRsb + 8);
        assembler.Ret(LR);
        assembler.Bind(miss);
    }

    /// <summary>
    /// Branches to <paramref name="ret"/> when the block must return to the dispatcher (expects CycleAcc in x16, or
    /// with pinned counters the flags of <see cref="EmitAccounting"/>).
    /// </summary>
    private void WindowChecks(int ret, bool linkBreak = true)
    {
        Arm64Assembler assembler = _assembler;
        if (!_pin)
        {
            assembler.LdrX(X17, State, s_offCheckWindow);
            assembler.Cmp(X16, X17, true);
        }
        BranchIfBudgetSpent(ret);
        if (linkBreak)
        {
            LdState(X17, s_offLinkBreak);
            assembler.Cbnz(X17, ret);
        }
        if (_checkExit)
        {
            LdState(X17, s_offExit);
            assembler.Cbnz(X17, ret);
        }
    }

    /// <summary>FPCR holds the host mode at this point of the straight-line code (<see cref="A64Opt.LazyFpcr"/>: after a
    /// callout, until code that needs the guest mode).</summary>
    private bool _fpcrHost;

    /// <summary>Switches FPCR back to the guest mode if a callout left the host mode in it.</summary>
    private void EnsureGuestFpcr()
    {
        if (!_fpcrHost)
        {
            return;
        }

        _assembler.LdrX(X16, SP, FrameGuestFpcr);
        _assembler.Msr(SysReg.Fpcr, X16);
        _fpcrHost = false;
    }

    /// <summary>IR ops that need the guest FPCR: FP arithmetic, and every control transfer (labels merge paths, exits
    /// chain into blocks that start in the guest mode).</summary>
    private static bool NeedsGuestFpcr(IrOp op) => op is IrOp.FpOp or IrOp.VecOp or IrOp.Label or IrOp.CondBranch or IrOp.BranchIf
        or IrOp.ExitStatic or IrOp.ExitDynamic;

    /// <summary>
    /// Calls the interpreter handler of <paramref name="op"/> with FPCR in the host mode. The guest mode is restored
    /// right after the call, or with <see cref="A64Opt.LazyFpcr"/> (unless <paramref name="restore"/>) only before the
    /// next op that needs it, so a run of callouts separated by integer code switches FPCR twice instead of twice per call.
    /// Under <see cref="StaticRegs"/> the call destroys x5-x15 and its handler may read and write the guest registers in
    /// the state: the ones the state has an old value of are stored before it, and after it all of them are only in the
    /// state, loaded when something needs them (<see cref="ReloadGuestRegisters"/>). A handler path that merges with code
    /// that made no call (<paramref name="restore"/>) loads them at once, and what it stored is not known after the merge.
    /// </summary>
    private void CallHandler(uint op, uint ins, uint pc, bool restore = false)
    {
        Arm64Assembler assembler = _assembler;
        if (!_fpcrHost)
        {
            assembler.LdrX(X16, SP, FrameHostFpcr);
            assembler.Msr(SysReg.Fpcr, X16);
        }
        if (_sra)
        {
            StoreChangedGuestRegisters();
        }

        assembler.MovSp(X0, State); // mov x0, x19 (ADD #0 is fine for non-SP registers too)
        assembler.MovImm(X1, op);
        assembler.MovImm(X2, ins);
        assembler.MovImm(X3, pc);
        assembler.LdrLit(X16, _rt.Callout, RelocationKind.Callout);
        assembler.Blr(X16);
        if (_sra)
        {
            if (restore)
            {
                LoadGuestRegisters(assembler); // x0 (the result) is not one of them
            }
            else
            {
                _onlyInState = FixedMask;
                _newerThanState = 0;
            }
        }

        if (_lazyFpcr && !restore)
        {
            _fpcrHost = true;
        }
        else
        {
            assembler.LdrX(X16, SP, FrameGuestFpcr);
            assembler.Msr(SysReg.Fpcr, X16);
            _fpcrHost = false;
        }
        _abortUsed = true;
        if (_onlyInState != 0)
        {
            _abortReloadUsed = true;
            assembler.Cbnz(X0, _nativeFlags ? AbortReloadLabel() : _abortReload); // reloads the guest registers, then the abort path
        }
        else if (_nativeFlags)
        {
            assembler.Cbnz(X0, AbortFlagsLabel());
        }
        else
        {
            assembler.Cbnz(X0, _abort); // the abort path ends in the epilogue, which sets the host mode anyway
        }
    }

    /// <summary>The abort exit of a callout that left the guest registers in the state: it loads them, then goes on as the
    /// abort path.</summary>
    private int _abortReload;
    private bool _abortReloadUsed;

    private void SetFlagOut(int t, Cond c)
    {
        if (t < 0)
        {
            return;
        }

        int r = Def(t, X3);
        _assembler.Cset(r, c);
        Commit(t, r);
    }

    /// <summary>Sets the host flags for Wn - t (t as an immediate when encodable).</summary>
    private void CmpWith(int n, int t)
    {
        if (IsConst(t, out uint v))
        {
            if (IsAddImm(v))
            {
                _assembler.CmpImm(n, v);
                return;
            }
            if (IsAddImm(unchecked(0u - v)))
            {
                _assembler.CmnImm(n, unchecked(0u - v));
                return;
            }
        }
        _assembler.Cmp(n, UseZ(t, X17));
    }

    private void Bin(IrInst x)
    {
        Arm64Assembler assembler = _assembler;
        int d = Def(x.D, X0);
        int A = x.A, B = x.B;
        bool commutative = x.Op is IrOp.Add or IrOp.And or IrOp.Or or IrOp.Xor or IrOp.Mul;
        if (commutative && IsConst(A, out _) && !IsConst(B, out _))
        {
            (A, B) = (B, A);
        }

        int n = UseZ(A, X16);
        if (IsConst(B, out uint v))
        {
            switch (x.Op)
            {
                case IrOp.Add when n != ZR:
                    if (IsAddImm(v))
                    {
                        assembler.AddImm(d, n, v);
                        Commit(x.D, d);
                        return;
                    }
                    if (IsAddImm(unchecked(0u - v)))
                    {
                        assembler.SubImm(d, n, unchecked(0u - v));
                        Commit(x.D, d);
                        return;
                    }
                    break;
                case IrOp.Sub when n != ZR:
                    if (IsAddImm(v))
                    {
                        assembler.SubImm(d, n, v);
                        Commit(x.D, d);
                        return;
                    }
                    if (IsAddImm(unchecked(0u - v)))
                    {
                        assembler.AddImm(d, n, unchecked(0u - v));
                        Commit(x.D, d);
                        return;
                    }
                    break;
                case IrOp.And when TryLogicalImm(v, false, out _):
                    assembler.AndImm(d, n, v);
                    Commit(x.D, d);
                    return;
                case IrOp.Or when TryLogicalImm(v, false, out _):
                    assembler.OrrImm(d, n, v);
                    Commit(x.D, d);
                    return;
                case IrOp.Xor when TryLogicalImm(v, false, out _):
                    assembler.EorImm(d, n, v);
                    Commit(x.D, d);
                    return;
                case IrOp.AndNot when TryLogicalImm(~v, false, out _):
                    assembler.AndImm(d, n, ~v);
                    Commit(x.D, d);
                    return;
                case IrOp.OrNot when TryLogicalImm(~v, false, out _):
                    assembler.OrrImm(d, n, ~v);
                    Commit(x.D, d);
                    return;
            }
        }
        int m = UseZ(B, X17);
        switch (x.Op)
        {
            case IrOp.Add:
                assembler.Add(d, n, m);
                break;
            case IrOp.Sub:
                assembler.Sub(d, n, m);
                break;
            case IrOp.And:
                assembler.And(d, n, m);
                break;
            case IrOp.Or:
                assembler.Orr(d, n, m);
                break;
            case IrOp.Xor:
                assembler.Eor(d, n, m);
                break;
            case IrOp.AndNot:
                assembler.Bic(d, n, m);
                break;
            case IrOp.OrNot:
                assembler.Orn(d, n, m);
                break;
            default:
                assembler.Mul(d, n, m);
                break;
        }
        Commit(x.D, d);
    }

    private void ShiftOp(IrInst x)
    {
        Arm64Assembler assembler = _assembler;
        int d = Def(x.D, X0);
        int s = UseZ(x.A, X16);
        if (IsConst(x.B, out uint k))
        {
            int n = (int)(k & 31);
            if (n == 0)
            {
                assembler.Mov(d, s);
            }
            else
            {
                switch (x.Op)
                {
                    case IrOp.Shl:
                        assembler.LslImm(d, s, n);
                        break;
                    case IrOp.Shr:
                        assembler.LsrImm(d, s, n);
                        break;
                    case IrOp.Sar:
                        assembler.AsrImm(d, s, n);
                        break;
                    default:
                        assembler.RorImm(d, s, n);
                        break;
                }
            }
        }
        else
        {
            int m = Use(x.B, X17); // W-register variable shifts use the amount modulo 32, like the IR
            switch (x.Op)
            {
                case IrOp.Shl:
                    assembler.Lslv(d, s, m);
                    break;
                case IrOp.Shr:
                    assembler.Lsrv(d, s, m);
                    break;
                case IrOp.Sar:
                    assembler.Asrv(d, s, m);
                    break;
                default:
                    assembler.Rorv(d, s, m);
                    break;
            }
        }
        Commit(x.D, d);
    }

    /// <summary>ARM AddWithCarry with NZCV outputs (SubC: x - y with ARM's inverted borrow, which is ARM64's too).</summary>
    private void ArithFlags(IrInst x)
    {
        Arm64Assembler assembler = _assembler;
        bool sub = x.Op == IrOp.SubC;
        int n = UseZ(x.A, X16);
        int d = x.D >= 0 ? Def(x.D, X0) : ZR;
        // carry-in: -1 = none (0 for add, 1 for sub)
        int cinConst = -1;
        if (x.C < 0)
        {
            cinConst = sub ? 1 : 0;
        }
        else if (IsConst(x.C, out uint cv))
        {
            cinConst = (int)(cv & 1);
        }

        bool plain = cinConst == (sub ? 1 : 0);
        if (plain && IsConst(x.B, out uint v) && n != ZR)
        {
            if (IsAddImm(v))
            {
                if (sub)
                {
                    assembler.SubsImm(d, n, v);
                }
                else
                {
                    assembler.AddsImm(d, n, v);
                }

                goto flags;
            }
        }
        int m = UseZ(x.B, X17);
        if (plain)
        {
            if (sub)
            {
                assembler.Subs(d, n, m);
            }
            else
            {
                assembler.Adds(d, n, m);
            }
        }
        else
        {
            if (cinConst == 1)
            {
                assembler.Cmp(ZR, ZR);                    // C = 1
            }
            else if (cinConst == 0)
            {
                assembler.Adds(ZR, ZR, ZR);          // C = 0
            }
            else if (!CarryOnHost(x))
            {
                assembler.CmpImm(Use(x.C, X1), 1);                      // C = (carry temp == 1)
            }

            if (sub)
            {
                assembler.Sbcs(d, n, m);
            }
            else
            {
                assembler.Adcs(d, n, m);
            }
        }
    flags:
        HostFlagsAre(x.Fn, x.Fz, x.Fc, x.Fv);
        if (!_nativeFlags)
        {
            SetFlagOut(x.Fn, Cond.MI);
            SetFlagOut(x.Fz, Cond.EQ);
            SetFlagOut(x.Fc, Cond.HS);
            SetFlagOut(x.Fv, Cond.VS);
        }

        if (x.D >= 0)
        {
            Commit(x.D, d);
        }
    }

    /// <summary>ARM register-controlled shift (Shift_C with the amount in the low byte of Rs).</summary>
    private void ShiftReg(IrInst x)
    {
        Arm64Assembler assembler = _assembler;
        uint type = x.Imm;
        bool wantC = x.Fc >= 0;
        assembler.Uxtb(X0, UseZ(x.B, X0));          // w0 = amount 0..255
        int v = UseZ(x.A, X1);
        switch (type)
        {
            case 0: // LSL
                assembler.Lslv(X2, v, X0, true);         // 64-bit: amounts 32..63 shift the value out of the low word
                if (wantC)
                {
                    assembler.Ubfx(X3, X2, 32, 1, true);
                }

                assembler.CmpImm(X0, 32);
                assembler.Csel(X2, ZR, X2, Cond.HS);
                if (wantC)
                {
                    assembler.Csel(X3, ZR, X3, Cond.HI);
                }

                break;
            case 1: // LSR
                assembler.Lsrv(X2, v, X0, true);
                if (wantC)
                {
                    assembler.LslImm(X3, v, 1, true);
                    assembler.Lsrv(X3, X3, X0, true);
                    assembler.AndImm(X3, X3, 1);
                }
                assembler.CmpImm(X0, 32);
                assembler.Csel(X2, ZR, X2, Cond.HS);
                if (wantC)
                {
                    assembler.Csel(X3, ZR, X3, Cond.HI);
                }

                break;
            case 2: // ASR: amounts >= 32 act like 31 (sign fill); clamp to 63 for the 64-bit shift
                assembler.MovImm(X4, 63);
                assembler.CmpImm(X0, 63);
                assembler.Csel(X4, X0, X4, Cond.LO);
                assembler.Sxtw(_scratchA, v);
                assembler.Asrv(X2, _scratchA, X4, true);
                if (wantC)
                {
                    assembler.LslImm(X3, _scratchA, 1, true);
                    assembler.Asrv(X3, X3, X4, true);
                    assembler.AndImm(X3, X3, 1);
                }
                assembler.Mov(X2, X2);                   // keep the low word only (zero-extended)
                break;
            default: // ROR
                assembler.Rorv(X2, v, X0);
                if (wantC)
                {
                    assembler.LsrImm(X3, X2, 31);
                }

                break;
        }
        if (wantC)
        {
            assembler.CmpImm(X0, 0);
            assembler.Csel(X3, UseZ(x.C, X4), X3, Cond.EQ); // amount 0: carry unchanged
            Commit(x.Fc, X3);
        }
        Commit(x.D, X2);
    }

    /// <summary>Jumps to the label when ARM condition Imm does not hold (A=N, B=Z, C=C, E=V).</summary>
    private void CondBranch(IrInst x)
    {
        Arm64Assembler assembler = _assembler;
        int skip = _labels[x.Imm2];
        uint cond = x.Imm;
        if ((_fuse || _nativeFlags) && HostFlagsMatch(x))
        {
            // the host NZCV are the guest flags these temps hold (0/1 values from the same ADDS/SUBS/TST): skip on the
            // inverse condition (ARM32 and ARM64 condition codes are the same)
            assembler.BCond(Invert((Cond)cond), skip);
            return;
        }
        void If(int t, bool set)
        {
            int r = UseZ(t, X0);
            if (set)
            {
                assembler.Cbnz(r, skip);
            }
            else
            {
                assembler.Cbz(r, skip);
            }
        }
        void If0(bool clear)
        {
            if (clear)
            {
                assembler.Cbz(X0, skip);
            }
            else
            {
                assembler.Cbnz(X0, skip);
            }
        }
        switch (cond)
        {
            case 0:
                If(x.B, false);
                break;  // EQ: skip when Z clear
            case 1:
                If(x.B, true);
                break;   // NE
            case 2:
                If(x.C, false);
                break;  // CS
            case 3:
                If(x.C, true);
                break;   // CC
            case 4:
                If(x.A, false);
                break;  // MI
            case 5:
                If(x.A, true);
                break;   // PL
            case 6:
                If(x.E, false);
                break;  // VS
            case 7:
                If(x.E, true);
                break;   // VC
            // with the guest flags in NZCV no condition may write it, and every flag is 0 or 1
            case 8 when _nativeFlags:
            case 9 when _nativeFlags: // HI: C && !Z ; LS: the opposite
                assembler.Bic(X0, UseZ(x.C, X1), UseZ(x.B, X2));
                If0(cond == 8);
                break;
            case 10 when _nativeFlags:
            case 11 when _nativeFlags: // GE: N == V ; LT: N != V
                assembler.Eor(X0, UseZ(x.A, X1), UseZ(x.E, X2));
                If0(cond == 11);
                break;
            case 12 when _nativeFlags:
            case 13 when _nativeFlags: // GT: Z == 0 && N == V ; LE: the opposite
                assembler.Eor(X0, UseZ(x.A, X1), UseZ(x.E, X2));
                assembler.Orr(X0, X0, UseZ(x.B, X1));
                If0(cond == 13);
                break;
            // compound conditions on the full flag values, exactly like Arm.CondPassed (a flag field can hold more than
            // 0/1 after an UNPREDICTABLE encoding wrote past R15)
            case 8:
            case 9: // HI: C != 0 && Z == 0 ; LS: the opposite
                assembler.CmpImm(Use(x.C, X1), 0);
                assembler.Cset(X0, Cond.NE);
                assembler.CmpImm(Use(x.B, X1), 0);
                assembler.Csel(X0, X0, ZR, Cond.EQ);
                if (cond == 8)
                {
                    assembler.Cbz(X0, skip);
                }
                else
                {
                    assembler.Cbnz(X0, skip);
                }

                break;
            case 10:
            case 11: // GE: N == V ; LT: N != V
                assembler.Cmp(UseZ(x.A, X1), UseZ(x.E, X2));
                assembler.BCond(cond == 10 ? Cond.NE : Cond.EQ, skip);
                break;
            case 12:
            case 13: // GT: Z == 0 && N == V ; LE: the opposite
                assembler.Cmp(UseZ(x.A, X1), UseZ(x.E, X2));
                assembler.Cset(X0, Cond.EQ);
                assembler.CmpImm(Use(x.B, X1), 0);
                assembler.Csel(X0, X0, ZR, Cond.EQ);
                if (cond == 12)
                {
                    assembler.Cbz(X0, skip);
                }
                else
                {
                    assembler.Cbnz(X0, skip);
                }

                break;
            default:
                break; // AL
        }
    }

    // ------------------------------------------------------------------ exclusive monitor

    private static readonly ulong s_gensBase = (ulong)System.Runtime.InteropServices.Marshal.UnsafeAddrOfPinnedArrayElement(Arm.s_exclusiveGens, 0);
    private static readonly int s_offExAddr = StateLayout.Of(nameof(CpuState.ExclusiveAddr));
    private static readonly int s_offExValue = StateLayout.Of(nameof(CpuState.ExclusiveValue));
    private static readonly int s_offExValid = StateLayout.Of(nameof(CpuState.ExclusiveValid));
    private static readonly int s_offExGen = StateLayout.Of(nameof(CpuState.ExclusiveGen));

    /// <summary>x3 = address of the generation counter of the granule of guest address w<paramref name="addr"/>.</summary>
    private void GenPointer(int addr)
    {
        _assembler.Ubfx(X2, addr, 3, 12); // (addr >> 3) & (ExclusiveStripes - 1)
        _assembler.LdrLit(X3, s_gensBase, RelocationKind.ExclusiveTable);
        _assembler.Add(X3, X3, X2, Shift.Lsl, 2, x: true);
    }

    /// <summary><see cref="StaticRegs"/>: the exclusive lowerings use x5-x8 (R0-R3) as scratch, so R0-R3 go to the state
    /// before and come back after (their operands and results are never in those registers, see PlanStaticRegs).</summary>
    private void ExclusiveScratch(bool save)
    {
        if (!_sra)
        {
            return;
        }

        for (int r = 0; r < 4; r += 2)
        {
            if (save)
            {
                _assembler.StpW(s_guestHost[r], s_guestHost[r + 1], State, s_offR + 4 * r);
            }
            else
            {
                _assembler.LdpW(s_guestHost[r], s_guestHost[r + 1], State, s_offR + 4 * r);
            }
        }
    }

    /// <summary>LDREX / LDREXD: Arm.ReserveExclusive + read + SetExclusive.</summary>
    private void LoadExclusive(IrInst x)
    {
        Arm64Assembler assembler = _assembler;
        bool dual = x.Imm == 1;
        LoadTo(X1, x.A);
        GenPointer(X1);
        int spin = assembler.NewLabel(), ok = assembler.NewLabel();
        assembler.Bind(spin);
        assembler.Ldar(X4, X3);                       // acquire: the value is read after the generation snapshot
        assembler.Tbz(X4, 0, ok);
        assembler.Yield();                            // an exclusive store of another core is in flight
        assembler.B(spin);
        assembler.Bind(ok);
        StState(X4, s_offExGen);
        if (dual)
        {
            assembler.LdStReg(LsKind.LdrX, X6, MemBase, X1); // one 64-bit read, like Volatile.Read(ulong)
        }
        else
        {
            assembler.LdStReg(LsKind.LdrW, X6, MemBase, X1);      // zero-extended to 64 bits, like SetExclusive(uint)
        }

        StState(X1, s_offExAddr);
        assembler.StrX(X6, State, s_offExValue);
        assembler.MovImm(X7, 1);
        StState(X7, s_offExValid);
        if (dual && x.D2 >= 0)
        {
            int d2 = Def(x.D2, X5);
            assembler.LsrImm(d2, X6, 32, true);
            Commit(x.D2, d2);
        }
        if (x.D >= 0)
        {
            int d = Def(x.D, X0);
            assembler.Mov(d, X6);
            Commit(x.D, d);
        }
    }

    /// <summary>
    /// STREX / STREXD: Arm.StoreExclusive32/64 (lock the granule's generation snap -> snap+1, compare-and-swap the
    /// value against what LDREX read, release snap+2 on success or snap on failure). The compare-and-swaps are
    /// LDAXR/STLXR loops (ARMv8.0: no LSE needed); an unaligned address (which the guest cannot use with exclusives on
    /// hardware) gets a plain compare and store instead of an alignment fault.
    /// </summary>
    private void StoreExclusive(IrInst x)
    {
        Arm64Assembler assembler = _assembler;
        bool dual = x.Imm == 1;
        int fail = assembler.NewLabel(), done = assembler.NewLabel(), lockGen = assembler.NewLabel(), lockFail = assembler.NewLabel(), release = assembler.NewLabel();
        int unaligned = assembler.NewLabel(), casLoop = assembler.NewLabel(), valueFail = assembler.NewLabel(), valueDiffers = assembler.NewLabel();
        LoadTo(X6, x.B);
        if (dual)
        {
            int hi = UseZ(x.C, X7);
            assembler.Orr(X6, X6, hi, Shift.Lsl, 32, x: true);
        } // Rt | Rt2 << 32
        LoadTo(X1, x.A);
        LdState(X16, s_offExValid);
        assembler.Cbz(X16, fail);
        LdState(X16, s_offExAddr);
        assembler.Cmp(X16, X1);
        assembler.BCond(Cond.NE, fail);
        StState(ZR, s_offExValid);
        GenPointer(X1);
        LdState(X4, s_offExGen);
        assembler.AddImm(X5, X4, 1);
        assembler.Bind(lockGen);                      // CAS gen: snap -> snap + 1 (odd: store in flight)
        assembler.Ldaxr(X8, X3);
        assembler.Cmp(X8, X4);
        assembler.BCond(Cond.NE, lockFail);
        assembler.Stlxr(X17, X5, X3);
        assembler.Cbnz(X17, lockGen);
        // value CAS against what LDREX read
        assembler.AddExt(X2, MemBase, X1, Extend.Uxtw);
        assembler.LdrX(X7, State, s_offExValue);
        assembler.TstImm(X1, dual ? 7u : 3u);
        assembler.BCond(Cond.NE, unaligned);
        assembler.Bind(casLoop);
        assembler.Ldaxr(X8, X2, dual);
        assembler.Cmp(X8, X7, dual);
        assembler.BCond(Cond.NE, valueFail);
        assembler.Stlxr(X17, X6, X2, dual);
        assembler.Cbnz(X17, casLoop);
        assembler.MovImm(X0, 1);                      // ok
        assembler.B(release);
        assembler.Bind(unaligned);
        assembler.LdSt(dual ? LsKind.LdrX : LsKind.LdrW, X8, X2, 0);
        assembler.Cmp(X8, X7, dual);
        assembler.BCond(Cond.NE, valueDiffers);
        assembler.LdSt(dual ? LsKind.StrX : LsKind.StrW, X6, X2, 0);
        assembler.MovImm(X0, 1);
        assembler.B(release);
        assembler.Bind(valueFail);
        assembler.Clrex();
        assembler.Bind(valueDiffers);
        assembler.Mov(X0, ZR);
        assembler.Bind(release);
        // release: snap + 2 on success, snap on failure
        assembler.AddImm(X5, X4, 2);
        assembler.CmpImm(X0, 0);
        assembler.Csel(X4, X5, X4, Cond.NE);
        assembler.Stlr(X4, X3);
        if (Memory.DirtyPages.Enabled)
        {
            int clean = assembler.NewLabel();
            assembler.Cbz(X0, clean);
            MarkDirtyReg(X1);
            assembler.Bind(clean);
        }
        assembler.EorImm(X0, X0, 1);                  // status: 0 ok, 1 failed
        assembler.B(done);
        assembler.Bind(lockFail);
        assembler.Clrex();
        assembler.Bind(fail);
        StState(ZR, s_offExValid);                    // any STREX opens the local monitor, also one to another address
        assembler.MovImm(X0, 1);
        assembler.Bind(done);
        int d = Def(x.D, X2);
        if (d != X0)
        {
            assembler.Mov(d, X0);
        }

        Commit(x.D, d);
    }


    // ------------------------------------------------------------------ base + offset accesses (A64Opt.BaseOffset)

    /// <summary><see cref="IrInst.Imm3"/> of a guest access whose A is a <see cref="IrOp.HostAddress"/> pointer and whose
    /// offset from it is <see cref="IrInst.Imm2"/> (<see cref="FoldAddressOffsets"/>).</summary>
    internal const uint FoldedAddress = 1;

    /// <summary>Largest offset folded into an access: below a page, so the host access stays inside the reservation's
    /// slack above guest address 0xFFFFFFFF (<see cref="Memory.GuestMemory.ReserveSize"/>) and a group's dirty mark is
    /// one ADD or SUB immediate from its base.</summary>
    internal const uint MaxFoldedOffset = 4095;

    private int[] _foldUses = new int[256], _foldMemUses = new int[256], _foldFirst = new int[256], _foldCount = new int[256];
    private int[] _foldBase = new int[256];
    private uint[] _foldOffset = new uint[256];
    private readonly Dictionary<int, int> _foldOpen = new();

    private static bool IsFoldableAccess(IrOp op) => op is IrOp.Load8 or IrOp.Load8S or IrOp.Load16 or IrOp.Load16S or IrOp.Load32
        or IrOp.Store8 or IrOp.Store16 or IrOp.Store32 or IrOp.LoadD or IrOp.StoreD;

    private static bool IsStore(IrOp op) => op is IrOp.Store8 or IrOp.Store16 or IrOp.Store32 or IrOp.StoreD;

    private static bool IsFoldedAccess(in IrInst x) => x.Imm3 == FoldedAddress && IsFoldableAccess(x.Op);

    /// <summary>Whether [Xn, #offset] encodes for every lowering of access <paramref name="op"/> (the S and D register
    /// forms of the SIMD register cache scale like the W and X ones).</summary>
    private static bool FoldedOffsetFits(IrOp op, uint offset)
    {
        LsKind kind = op switch
        {
            IrOp.Load8 => LsKind.Ldrb,
            IrOp.Load8S => LsKind.Ldrsb,
            IrOp.Store8 => LsKind.Strb,
            IrOp.Load16 => LsKind.Ldrh,
            IrOp.Load16S => LsKind.Ldrsh,
            IrOp.Store16 => LsKind.Strh,
            IrOp.Load32 => LsKind.LdrW,
            IrOp.Store32 => LsKind.StrW,
            _ => LsKind.LdrX,
        };
        return Arm64Assembler.FitsOffset(kind, (int)offset);
    }

    /// <summary>
    /// <see cref="A64Opt.BaseOffset"/>: in straight-line code, two or more guest accesses whose addresses are one base temp
    /// plus constants of 0..<see cref="MaxFoldedOffset"/> (the frontend's <c>Add</c> of an immediate offset, used only as
    /// those addresses) share one host pointer: the first add becomes <see cref="IrOp.HostAddress"/> of the base (x20 plus
    /// the base zero-extended), the others go away, and each access takes the pointer and its offset in the host
    /// addressing mode. Dynarmic's A32 backend and ARMeilleure compute every 32-bit guest address with its own add before
    /// the fastmem access; the shared pointer is what their A64 guests get for free (an LDM of four registers: 4 accesses
    /// and 1 add instead of 4 and 3). The host address is base + offset without the 32-bit wrap, which stays exact: an
    /// access that crosses 4 GiB lands in the slack above the top page, a view of guest address 0
    /// (<see cref="Memory.GuestMemory.LowAliasBytes"/>; off when a space has none, <see cref="Memory.GuestMemory.TopWraps"/>).
    /// A store keeps the guest base in C for its dirty mark (<see cref="PlanMarks"/>, <see cref="MarkPlanned"/>); with
    /// <paramref name="foldStores"/> false (each store marks its own page: no grouped marks) only loads are folded.
    /// </summary>
    private void FoldAddressOffsets(IrBlock ir, bool foldStores)
    {
        Span<IrInst> insts = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(ir.Insts);
        int n = ir.TempCount;
        if (_foldUses.Length < n)
        {
            int size = Math.Max(n, _foldUses.Length * 2);
            _foldUses = new int[size];
            _foldMemUses = new int[size];
            _foldFirst = new int[size];
            _foldCount = new int[size];
            _foldBase = new int[size];
            _foldOffset = new uint[size];
        }

        Array.Clear(_foldUses, 0, n);
        Array.Clear(_foldMemUses, 0, n);
        Array.Fill(_foldFirst, -1, 0, n);
        Array.Clear(_foldCount, 0, n);
        // uses of every temp, and how many of them are the address of a foldable access
        foreach (ref readonly IrInst x in insts)
        {
            CountFoldUse(x.A);
            CountFoldUse(x.B);
            CountFoldUse(x.C);
            CountFoldUse(x.E);
            if (IsFoldableAccess(x.Op) && x.A >= 0 && !IsFoldedAccess(x) && (foldStores || !IsStore(x.Op)))
            {
                _foldMemUses[x.A]++;
            }
        }

        // candidates (an add of a small constant used only as access addresses, each able to encode it), grouped by base
        // within straight-line code: _foldFirst[t] = the group's first candidate, which becomes the pointer
        _foldOpen.Clear();
        int grouped = 0;
        for (int i = 0; i < insts.Length; i++)
        {
            ref readonly IrInst x = ref insts[i];
            if (x.Op == IrOp.BranchIf && x.Imm is IrBuilder.FaultExitBranch or IrBuilder.GuardBranch)
            {
                // an exit only an abort enters: the code after its label still follows the code before the branch
                i = SkipToLabel(insts, i);
                continue;
            }

            if (x.Op is IrOp.Label or IrOp.CondBranch or IrOp.BranchIf or IrOp.ExitStatic or IrOp.ExitDynamic)
            {
                _foldOpen.Clear();
                continue;
            }

            if (x.Op == IrOp.Add && x.D >= 0 && x.A >= 0 && !IsConst(x.A, out _) && IsConst(x.B, out uint offset)
                && offset <= MaxFoldedOffset && _foldUses[x.D] > 0 && _foldUses[x.D] == _foldMemUses[x.D]
                && AccessesFit(insts, i, x.D, offset))
            {
                _foldOffset[x.D] = offset;
                _foldBase[x.D] = x.A;
                if (_foldOpen.TryGetValue(x.A, out int first))
                {
                    _foldFirst[x.D] = first;
                    _foldCount[first]++;
                    grouped++;
                }
                else
                {
                    _foldOpen[x.A] = x.D;
                    _foldFirst[x.D] = x.D;
                    _foldCount[x.D] = 1;
                }
            }
        }

        if (grouped == 0)
        {
            return;
        }

        foreach (ref IrInst x in insts)
        {
            if (x.Op == IrOp.Add && x.D >= 0 && InFoldGroup(x.D))
            {
                x = x.D == _foldFirst[x.D] ? new IrInst(IrOp.HostAddress) { D = x.D, A = x.A } : new IrInst(IrOp.Nop);
                continue;
            }

            if (IsFoldableAccess(x.Op) && x.A >= 0 && !IsFoldedAccess(x) && InFoldGroup(x.A))
            {
                int address = x.A;
                x.A = _foldFirst[address];
                x.Imm2 = _foldOffset[address];
                x.Imm3 = FoldedAddress;
                if (IsStore(x.Op))
                {
                    x.C = _foldBase[address];
                }
            }
        }
    }

    /// <summary>Whether candidate <paramref name="t"/> belongs to a group of two or more (a lone access keeps its add:
    /// a shared pointer would save nothing, and cost a store's dirty mark an add).</summary>
    private bool InFoldGroup(int t) => _foldFirst[t] >= 0 && _foldCount[_foldFirst[t]] >= 2;

    private void CountFoldUse(int t)
    {
        if (t >= 0)
        {
            _foldUses[t]++;
        }
    }

    /// <summary>Whether every access through address temp <paramref name="t"/> (defined at <paramref name="at"/>) can
    /// encode <paramref name="offset"/>.</summary>
    private bool AccessesFit(Span<IrInst> insts, int at, int t, uint offset)
    {
        int left = _foldMemUses[t];
        for (int i = at + 1; i < insts.Length && left > 0; i++)
        {
            if (IsFoldableAccess(insts[i].Op) && insts[i].A == t)
            {
                if (!FoldedOffsetFits(insts[i].Op, offset))
                {
                    return false;
                }

                left--;
            }
        }
        return true;
    }

    private static int SkipToLabel(Span<IrInst> insts, int i)
    {
        int end = i + 1;
        while (insts[end].Op != IrOp.Label || insts[end].Imm != insts[i].Imm2)
        {
            end++;
        }

        return end;
    }

    /// <summary>The host pointer in temp <paramref name="t"/> (a <see cref="IrOp.HostAddress"/>): its register, or
    /// <paramref name="scratch"/> loaded from its spill slot (all 64 bits).</summary>
    private int UsePointer(int t, int scratch)
    {
        if (InReg(t, out int r))
        {
            return r;
        }

        _assembler.LdrX(scratch, SP, SlotOff(t));
        return scratch;
    }

    /// <summary>The load or store <paramref name="kind"/> of register <paramref name="rt"/> at the guest address of access
    /// <paramref name="x"/>: [x20, wAddr, uxtw], or [xPointer, #offset] for a folded access (address scratch x16).</summary>
    private void GuestAccess(LsKind kind, int rt, in IrInst x)
    {
        if (IsFoldedAccess(x))
        {
            _assembler.LdSt(kind, rt, UsePointer(x.A, X16), (int)x.Imm2);
            return;
        }

        _assembler.LdStReg(kind, rt, MemBase, UseZ(x.A, X16));
    }

    // ------------------------------------------------------------------ dirty pages / store log

    /// <summary>Marks the page of the guest address in temp t as written (after the store); clobbers x0, x16, x17.</summary>
    /// <summary>Index of the IR instruction being lowered.</summary>
    private int _cur;
    /// <summary>Per IR instruction (<see cref="PlanMarks"/>): -1 = a later store of its group marks the page, 0 = marks its
    /// own address, d &gt; 0 = marks its address minus d (the group's lowest address).</summary>
    private int[] _markPlan = new int[256];
    /// <summary>Per IR instruction that marks for its group: the distance from the group's lowest store address to its
    /// highest when both pages are marked (blocks with fault exits), else 0.</summary>
    private int[] _markSpan = new int[256];
    /// <summary>The fault exits of the block: the <see cref="IrBuilder.FaultMark"/> of the instruction and the
    /// <see cref="IrBuilder.FaultExitBranch"/> after its accesses.</summary>
    private readonly List<(int Mark, int Branch)> _faultExits = new();
    /// <summary>The marks a fault exit makes (<see cref="GroupWithFaultExits"/>): its <see cref="IrBuilder.FaultExitBranch"/>,
    /// the group's base temp, the lowest offset and the distance to the highest of the stores made by the instructions
    /// before it (Span -1: none), and the first of its own stores when it makes several (OwnSize 0: not).</summary>
    private readonly List<(int Branch, int Base, uint Low, int Span, uint OwnOffset, uint OwnSize)> _exitMarks = new();
    /// <summary>The stores of the open group (<see cref="PlanMarks"/> with fault exits): IR index, offset from the base, size.</summary>
    private readonly List<(int At, uint Offset, uint Size)> _groupStores = new();

    /// <summary>
    /// <see cref="A64Opt.GroupMarks"/>: stores whose addresses are one temp plus constants (the frontend's base + offset)
    /// spanning less than 4 KB, with no control flow, call, barrier or other store between them, are covered by one mark
    /// of the lowest address after the last store: the sweep treats a marked page's next page as written too
    /// (<see cref="Memory.DirtyPages"/>), and marking after the stores keeps the mark-after-data order. Anything that may
    /// let another thread or the HLE look at the data (calls, exits, barriers, exclusives) ends a group.
    /// <para>
    /// With <paramref name="faultExits"/> the last store marks the pages of the group's lowest and highest address, which
    /// are the pages its stores would mark one by one (also for <see cref="Memory.DirtyPages.MarkedNow"/>, which does not
    /// take the page after a marked one as written), and a fault that leaves the block before that mark goes through an
    /// exit that marks the stores already made (<see cref="GroupWithFaultExits"/>).
    /// </para>
    /// </summary>
    private void PlanMarks(IrBlock ir, bool group, bool faultExits)
    {
        Span<IrInst> insts = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(ir.Insts);
        if (_markPlan.Length < insts.Length)
        {
            _markPlan = new int[Math.Max(insts.Length, _markPlan.Length * 2)];
            _markSpan = new int[_markPlan.Length];
        }

        Array.Clear(_markPlan, 0, insts.Length);
        Array.Clear(_markSpan, 0, insts.Length);
        if (!group || !Memory.DirtyPages.Enabled)
        {
            return;
        }

        int n = ir.TempCount;
        if (_addrBase.Length < n)
        {
            _addrBase = new int[Math.Max(n, _addrBase.Length * 2)];
            _addrOff = new uint[_addrBase.Length];
        }
        Array.Fill(_addrBase, -1, 0, n);
        _groupStores.Clear();
        if (faultExits)
        {
            FindFaultExits(insts);
        }

        int gBase = -1, gLast = -1;
        uint gMin = 0, gEnd = 0, lastOff = 0;
        void Close()
        {
            if (gLast >= 0)
            {
                _markPlan[gLast] = (int)(lastOff - gMin);
                if (faultExits)
                {
                    GroupWithFaultExits(ir, gBase);
                    _groupStores.Clear();
                }
            }

            gBase = gLast = -1;
        }
        for (int i = 0; i < insts.Length; i++)
        {
            ref readonly IrInst x = ref insts[i];
            switch (x.Op)
            {
                case IrOp.BranchIf when faultExits && x.Imm == IrBuilder.FaultExitBranch:
                    i = SkipToLabel(insts, i); // only a fault enters the exit: the code after it follows the code before
                    break;
                case IrOp.Add when x.D >= 0 && x.A >= 0 && !IsConst(x.A, out _) && IsConst(x.B, out uint k) && k < 0x8000_0000:
                {
                    // base + k, folded through chains of constant adds (both kept small: offsets of one access group)
                    int b = x.A;
                    uint off = k;
                    if (_addrBase[b] >= 0 && _addrOff[b] + k < 0x8000_0000)
                    {
                        off = _addrOff[b] + k;
                        b = _addrBase[b];
                    }
                    _addrBase[x.D] = b;
                    _addrOff[x.D] = off;
                    break;
                }
                case IrOp.Store8:
                case IrOp.Store16:
                case IrOp.Store32:
                case IrOp.StoreD:
                {
                    int address = IsFoldedAccess(x) ? x.C : x.A;
                    if (IsConst(address, out _))
                    {
                        Close();
                        break;
                    }
                    int b = _addrBase[address] >= 0 ? _addrBase[address] : address;
                    uint off = _addrBase[address] >= 0 ? _addrOff[address] : 0;
                    if (IsFoldedAccess(x))
                    {
                        off += x.Imm2; // both below 0x8000_0000
                    }
                    uint size = x.Op switch
                    {
                        IrOp.Store8 => 1u,
                        IrOp.Store16 => 2u,
                        IrOp.Store32 => 4u,
                        _ => 8u
                    };
                    uint min = Math.Min(gMin, off), end = Math.Max(gEnd, off + size);
                    if (gBase == b && end - min <= 4096 && off - min < 4096)
                    {
                        _markPlan[gLast] = -1;
                        gMin = min;
                        gEnd = end;
                    }
                    else
                    {
                        Close();
                        gBase = b;
                        gMin = off;
                        gEnd = off + size;
                    }
                    gLast = i;
                    lastOff = off;
                    if (faultExits)
                    {
                        _groupStores.Add((i, off, size));
                    }

                    break;
                }
                case IrOp.Load8:
                case IrOp.Load8S:
                case IrOp.Load16:
                case IrOp.Load16S:
                case IrOp.Load32:
                case IrOp.LoadD:
                case IrOp.Nop:
                case IrOp.HostAddress:
                case IrOp.GetReg:
                case IrOp.GetFlag:
                case IrOp.LoadState:
                case IrOp.SetReg:
                case IrOp.SetFlag:
                case IrOp.StoreState:
                case IrOp.Sub:
                case IrOp.And:
                case IrOp.Or:
                case IrOp.Xor:
                case IrOp.AndNot:
                case IrOp.OrNot:
                case IrOp.Mul:
                case IrOp.Not:
                case IrOp.Neg:
                case IrOp.Shl:
                case IrOp.Shr:
                case IrOp.Sar:
                case IrOp.Ror:
                case IrOp.Add:
                case IrOp.Clz:
                case IrOp.Bswap:
                case IrOp.Rev16:
                case IrOp.RevSh:
                case IrOp.Rbit:
                case IrOp.SExt8:
                case IrOp.SExt16:
                case IrOp.ZExt8:
                case IrOp.ZExt16:
                case IrOp.Bit:
                case IrOp.CmpEq:
                case IrOp.Select:
                case IrOp.AddC:
                case IrOp.SubC:
                case IrOp.TestNZ:
                case IrOp.ShiftReg:
                case IrOp.UMulL:
                case IrOp.SMulL:
                case IrOp.Add64:
                    break;
                default:
                    Close(); // control flow, calls, barriers, exclusives, SIMD (VecLdSt stores, handler paths)
                    break;
            }
        }
        Close();
    }

    private int[] _addrBase = new int[256];
    private uint[] _addrOff = new uint[256];

    /// <summary>Fills <see cref="_faultExits"/>, none of them with marks yet (an IR may be prepared twice).</summary>
    private void FindFaultExits(Span<IrInst> insts)
    {
        _faultExits.Clear();
        _exitMarks.Clear();
        int mark = -1;
        for (int i = 0; i < insts.Length; i++)
        {
            ref IrInst x = ref insts[i];
            if (x.Op == IrOp.Nop && x.Imm == IrBuilder.FaultMark)
            {
                mark = i;
            }
            else if (x.Op == IrOp.BranchIf && x.Imm == IrBuilder.FaultExitBranch)
            {
                x.C = -1;
                _faultExits.Add((mark, i));
                i = SkipToLabel(insts, i);
            }
        }
    }

    /// <summary>
    /// Ends a group (<see cref="_groupStores"/>, addresses from temp <paramref name="baseTemp"/>) in a block with fault
    /// exits. The last store marks both ends. A fault before that mark leaves through the exit of its instruction, which
    /// marks what was written by then, and nothing else (<see cref="_exitMarks"/>): the stores of the instructions before
    /// it and, where the instruction makes several stores itself, its first one when the fault's address is past it: they
    /// go up in memory, so the others made are in that page or in the faulting one, where no store can be made. C of the
    /// exit's branch is the group's base: it stays live up to there.
    /// Groups of two stores (two marks either way), an instruction whose stores do not go up and an exit that already
    /// marks another group keep one mark per store.
    /// </summary>
    private void GroupWithFaultExits(IrBlock ir, int baseTemp)
    {
        Span<IrInst> insts = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(ir.Insts);
        ReadOnlySpan<(int At, uint Offset, uint Size)> stores = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_groupStores);
        int first = stores[0].At, last = stores[^1].At;
        bool grouped = stores.Length > 2;
        foreach ((int mark, int branch) in _faultExits)
        {
            if (branch > first && mark < last && grouped)
            {
                grouped = insts[branch].C < 0 && StoresGoUp(stores, mark, branch);
            }
        }

        if (!grouped)
        {
            foreach ((int at, uint _, uint _) in stores)
            {
                _markPlan[at] = 0;
            }

            return;
        }

        (uint low, uint high) = Ends(stores);
        _markSpan[last] = (int)(high - low);
        foreach ((int mark, int branch) in _faultExits)
        {
            if (branch < first || mark > last)
            {
                continue;
            }

            int before = 0;
            while (before < stores.Length && stores[before].At < mark)
            {
                before++;
            }

            bool severalOwn = before + 1 < stores.Length && stores[before + 1].At < branch;
            if (before == 0 && !severalOwn)
            {
                continue; // the group's first store faulted: nothing was written
            }

            (low, high) = Ends(stores[..before]);
            _exitMarks.Add((branch, baseTemp, low, before > 0 ? (int)(high - low) : -1,
                severalOwn ? stores[before].Offset : 0, severalOwn ? stores[before].Size : 0));
            insts[branch].C = baseTemp;
        }
    }

    /// <summary>Whether the stores between <paramref name="mark"/> and <paramref name="branch"/> are at rising addresses.</summary>
    private static bool StoresGoUp(ReadOnlySpan<(int At, uint Offset, uint Size)> stores, int mark, int branch)
    {
        for (int i = 1; i < stores.Length; i++)
        {
            if (stores[i - 1].At > mark && stores[i].At < branch && stores[i].Offset < stores[i - 1].Offset + stores[i - 1].Size)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The lowest and the highest offset of <paramref name="stores"/>.</summary>
    private static (uint Low, uint High) Ends(ReadOnlySpan<(int At, uint Offset, uint Size)> stores)
    {
        uint low = uint.MaxValue, high = 0;
        foreach ((int _, uint offset, uint _) in stores)
        {
            low = Math.Min(low, offset);
            high = Math.Max(high, offset);
        }

        return (low, high);
    }

    /// <summary>At the start of the fault exit of the branch at IR index <paramref name="at"/>: the marks of the stores made
    /// in a group the fault interrupted (<see cref="GroupWithFaultExits"/>). The guest flags may be in NZCV here: nothing
    /// sets them.</summary>
    private void MarkFaultedGroup(int at)
    {
        if (_ir.Insts[at].C < 0)
        {
            return;
        }

        (int _, int baseTemp, uint low, int span, uint ownOffset, uint ownSize) = _exitMarks.Find(exit => exit.Branch == at);
        if (span >= 0)
        {
            AddressOf(X0, baseTemp, low);
            MarkDirtyReg(X0);
            if (span > 0)
            {
                _assembler.AddImm(X0, X0, (uint)span);
                MarkDirtyReg(X0);
            }
        }

        if (ownSize > 0)
        {
            int none = _assembler.NewLabel();
            AddressOf(X0, baseTemp, ownOffset);
            LdState(X16, s_offAbortAddr);
            _assembler.Sub(X16, X16, X0);
            _assembler.SubImm(X16, X16, ownSize);
            _assembler.Tbnz(X16, 31, none); // the fault is in the instruction's first store
            MarkDirtyReg(X0);
            _assembler.Bind(none);
        }
    }

    /// <summary>w<paramref name="rd"/> = the guest address in temp <paramref name="t"/> + <paramref name="offset"/>; clobbers w16.</summary>
    private void AddressOf(int rd, int t, uint offset)
    {
        LoadTo(rd, t);
        if (offset != 0)
        {
            _assembler.MovImm(X16, offset);
            _assembler.Add(rd, rd, X16);
        }
    }

    /// <summary>The dirty mark of guest store <paramref name="x"/> as planned by <see cref="PlanMarks"/>.</summary>
    private void MarkPlanned(in IrInst x)
    {
        int plan = _markPlan[_cur];
        GuestStores++;
        if (plan < 0 || !Memory.DirtyPages.Enabled)
        {
            return;
        }

        PageMarks++;
        MarkStored(x, plan);
        if (_markSpan[_cur] > 0)
        {
            PageMarks++;
            MarkStored(x, plan - _markSpan[_cur]); // the group's highest address
        }
    }

    /// <summary>Marks the page of the address of store <paramref name="x"/> minus <paramref name="plan"/> bytes.</summary>
    private void MarkStored(in IrInst x, int plan)
    {
        if (IsFoldedAccess(x))
        {
            // the guest base (C) plus the store's offset minus the plan's: the group's lowest address
            int delta = (int)x.Imm2 - plan;
            int guestBase = Use(x.C, X0);
            if (delta == 0)
            {
                MarkDirtyReg(guestBase);
                return;
            }

            if (delta > 0)
            {
                _assembler.AddImm(X16, guestBase, (uint)delta);
            }
            else
            {
                _assembler.SubImm(X16, guestBase, (uint)-delta);
            }

            MarkDirtyReg(X16);
            return;
        }

        if (plan == 0)
        {
            MarkDirty(x.A);
            return;
        }
        int r = Use(x.A, X0);
        if (plan > 0)
        {
            _assembler.SubImm(X16, r, (uint)plan);
        }
        else
        {
            _assembler.AddImm(X16, r, (uint)-plan);
        }

        MarkDirtyReg(X16);
    }

    private void MarkDirty(int t)
    {
        if (!Memory.DirtyPages.Enabled)
        {
            return;
        }

        if (_dirtyReg && !IsConst(t, out _) && InReg(t, out int r))
        {
            MarkDirtyReg(r);
            return;
        }
        LoadTo(X0, t);
        MarkDirtyReg(X0);
    }

    /// <summary>Dirty mark for the guest address in w<paramref name="addr"/> (the byte is only written while clear).</summary>
    private void MarkDirtyReg(int addr)
    {
        Arm64Assembler assembler = _assembler;
        int done = assembler.NewLabel();
        if (!_count)
        {
            // table base pinned in x26; the store of the mark (first write to a page since the last sweep) is out of line
            int cold = assembler.NewLabel();
            assembler.LsrImm(X16, addr, Memory.DirtyPages.PageShift);
            assembler.LdStReg(LsKind.Ldrb, _scratchMark, PinDirty, X16, xIndex: true);
            assembler.Cbz(_scratchMark, cold);
            assembler.Bind(done);
            _coldMarks.Add((cold, done));
            return;
        }
        assembler.LsrImm(X16, addr, Memory.DirtyPages.PageShift);
        assembler.SubImm(X17, MemBase, (uint)Memory.DirtyPages.TableBytes, true);
        assembler.LdStReg(LsKind.Ldrb, _scratchMark, X17, X16, xIndex: true);
        assembler.Cbnz(_scratchMark, done);
        assembler.MovImm(_scratchMark, 1);
        assembler.LdStReg(LsKind.Strb, _scratchMark, X17, X16, xIndex: true);
        assembler.Bind(done);
    }

    /// <summary>The plain stores of the prepared block and the page marks they make (fault exits aside), for the hot block
    /// table of an F8 capture (<see cref="Arm64BlockCost"/>).</summary>
    public int GuestStores { get; private set; }
    /// <inheritdoc cref="GuestStores"/>
    public int PageMarks { get; private set; }

    private static readonly int s_offAbortAddr = StateLayout.Of(nameof(CpuState.AbortAddr));
    private static readonly int s_offStoreLog = StateLayout.Of(nameof(CpuState.StoreLog));
    private static readonly int s_offStoreLogCount = StateLayout.Of(nameof(CpuState.StoreLogCount));

    /// <summary>Appends {address, size, old value} (16-byte entry) to the state's store log.</summary>
    private void EmitStoreLog(IrInst x)
    {
        Arm64Assembler assembler = _assembler;
        int size = x.Op == IrOp.Store8 ? 1 : x.Op == IrOp.Store16 ? 2 : 4;
        LoadTo(X1, x.A);
        LdState(X16, s_offStoreLogCount);
        assembler.LdrX(X17, State, s_offStoreLog);
        assembler.Add(X17, X17, X16, Shift.Lsl, 4, x: true);
        assembler.Str(X1, X17, 0);
        assembler.MovImm(X2, (uint)size);
        assembler.Str(X2, X17, 4);
        assembler.LdStReg(size == 1 ? LsKind.Ldrb : size == 2 ? LsKind.Ldrh : LsKind.LdrW, X2, MemBase, X1);
        assembler.Str(X2, X17, 8);
        assembler.AddImm(X16, X16, 1);
        StState(X16, s_offStoreLogCount);
    }

    // ------------------------------------------------------------------ VFP

    /// <summary>
    /// Scalar VFP operation. Fast path in the Vita's FPSCR mode (DN=1, FZ=1, round to nearest, no short vectors),
    /// which is the guest FPCR mode generated code runs under: AArch64 FP arithmetic, conversions and compares then
    /// produce the ARMv7 results bit for bit (flush-to-zero with tininess before rounding, default NaN, saturating
    /// conversions with NaN -> 0). Any other FPSCR mode runs the interpreter handler.
    /// </summary>
    private void FpOp(IrInst x)
    {
        Arm64Assembler assembler = _assembler;
        var kind = (FpKind)(x.Imm & 0xFF);
        bool dbl = (x.Imm & (uint)FpFlags.Double) != 0;
        Op op = (x.Imm & (uint)FpFlags.OtherOp) != 0 ? Op.Vfp_Other : Op.Vfp_Arith;
        int dOff = s_offD + (int)(x.Imm4 & 0xFF), nOff = s_offD + (int)((x.Imm4 >> 8) & 0xFF), mOff = s_offD + (int)((x.Imm4 >> 16) & 0xFF);
        int slow = assembler.NewLabel(), done = assembler.NewLabel();
        LsKind ld = dbl ? LsKind.LdrD : LsKind.LdrS;
        LsKind st = dbl ? LsKind.StrD : LsKind.StrS;
        bool checkedAtEntry = (x.Imm & (uint)FpFlags.Checked) != 0;

        if (checkedAtEntry)
        {
        } // A64Opt.FpEntryCheck: the block entry checked the mode
        else if (_ir.VectorMode)
        {
            // a short-vector expansion runs with LEN/STRIDE set: its ops are the scalar elements, so the fast path only
            // needs the Vita's DN/FZ/rounding mode (FPSCR[25:22] == DN FZ, RMode 0)
            LdState(X16, s_offFpscr);
            assembler.Ubfx(X16, X16, 22, 4);
            assembler.CmpImm(X16, 0xC);
        }
        else if (_fastFpCheck)
        {
            LdState(X16, s_offFpscr);
            // FPSCR[25:16] == DN FZ, RMode 0, STRIDE 0, LEN 0, and bit 19 (reserved on the Vita) clear; a set bit 19 only
            // takes the handler, which is always exact
            assembler.Ubfx(X16, X16, 16, 10);
            assembler.CmpImm(X16, 0x300);
        }
        else
        {
            LdState(X16, s_offFpscr);
            assembler.MovImm(X17, 0x03F70000);
            assembler.And(X16, X16, X17);
            assembler.MovImm(X17, 0x03000000);
            assembler.Cmp(X16, X17);
        }
        if (!checkedAtEntry)
        {
            assembler.BCond(Cond.NE, slow);
        }

        // operands from the SIMD register cache when the op has no handler path (A64Opt.FpEntryCheck): a D register, or
        // an S register (its own 4-byte entry, the low half of a cached D/Q register, or a lane of one); results are
        // cached too (write-back with A64Opt.LazyVec, like VecOps). Without A64Opt.SingleCache only D registers and
        // even S registers are read from the cache and only double results are cached.
        bool cache = checkedAtEntry && _vcache, resultCached = false;
        bool cacheS = cache && _scache;
        if (cache)
        {
            _vcBusy = 0;
        }

        int Opnd(int scratch, int off)
        {
            int rel = off - s_offD;
            if (cache && dbl)
            {
                return Src(scratch, rel, 8);
            }

            if (cacheS)
            {
                return SrcSingle(scratch, rel);
            }

            if (cache && (rel & 7) == 0)
            {
                return Src(scratch, rel, false);
            }

            VcFlushOverlap(rel, dbl ? 8 : 4);
            assembler.LdSt(ld, scratch, State, off);
            return scratch;
        }
        int ResultReg() => cache && (dbl || cacheS) ? Dst(0) : 0;
        void Result(int r)
        {
            if (cache && (dbl || cacheS))
            {
                Put(dOff - s_offD, r, dbl ? 8 : 4);
                resultCached = true;
            }
            else
            {
                VcFlushOverlap(dOff - s_offD, dbl ? 8 : 4);
                assembler.LdSt(st, r, State, dOff);
            }
        }
        if (_vcAnyDirty && kind is not (FpKind.Add or FpKind.Sub or FpKind.Mul or FpKind.NMul or FpKind.Div or FpKind.Mla
            or FpKind.Mls or FpKind.Nmla or FpKind.Nmls or FpKind.Sqrt or FpKind.Cmp or FpKind.CmpZero))
        {
            // conversions read and write the register file directly
            VcFlushOverlap((int)(x.Imm4 & 0xFF) & ~7, 16);
            VcFlushOverlap((int)((x.Imm4 >> 16) & 0xFF) & ~7, 16);
        }

        switch (kind)
        {
            case FpKind.Add:
            case FpKind.Sub:
            case FpKind.Mul:
            case FpKind.NMul:
            case FpKind.Div:
            {
                int n = Opnd(1, nOff), m = Opnd(2, mOff), r = ResultReg();
                switch (kind)
                {
                    case FpKind.Add:
                        assembler.Fadd(r, n, m, dbl);
                        break;
                    case FpKind.Sub:
                        assembler.Fsub(r, n, m, dbl);
                        break;
                    case FpKind.Mul:
                        assembler.Fmul(r, n, m, dbl);
                        break;
                    case FpKind.NMul:
                        assembler.Fnmul(r, n, m, dbl);
                        break; // -(n*m): a NaN product negates the default NaN, like VNMUL
                    default:
                        assembler.Fdiv(r, n, m, dbl);
                        break;
                }
                Result(r);
                break;
            }
            case FpKind.Mla:
            case FpKind.Mls:
            case FpKind.Nmla:
            case FpKind.Nmls:
            {
                // d = (+/-)d (+/-) round(n * m): the product is rounded on its own (not fused); cached operands are
                // never written in place
                int n = Opnd(1, nOff), m = Opnd(2, mOff), d = Opnd(3, dOff);
                assembler.Fmul(1, n, m, dbl);
                if (kind is FpKind.Nmla or FpKind.Nmls)
                {
                    assembler.Fneg(3, d, dbl);
                    d = 3;
                }
                int r = ResultReg();
                if (kind is FpKind.Mla or FpKind.Nmls)
                {
                    assembler.Fadd(r, d, 1, dbl);
                }
                else
                {
                    assembler.Fsub(r, d, 1, dbl);
                }

                Result(r);
                break;
            }
            case FpKind.Sqrt:
            {
                int m = Opnd(1, mOff), r = ResultReg();
                assembler.Fsqrt(r, m, dbl);
                Result(r);
                break;
            }
            case FpKind.Cmp:
            case FpKind.CmpZero:
            {
                int d = Opnd(0, dOff);
                if (kind == FpKind.CmpZero)
                {
                    assembler.FcmpZero(d, dbl);
                }
                else
                {
                    assembler.Fcmp(d, Opnd(1, mOff), dbl);
                }

                assembler.Mrs(X16, SysReg.Nzcv);              // FCMP's NZCV are VCMP's (unordered 0011, equal 0110, less 1000, greater 0010)
                LdState(X17, s_offFpscr);
                assembler.AndImm(X17, X17, 0x0FFFFFFF);
                assembler.Orr(X17, X17, X16);
                StState(X17, s_offFpscr);
                break;
            }
            case FpKind.CvtToDouble:
                assembler.LdSt(LsKind.LdrS, 1, State, mOff);
                assembler.FcvtSD(0, 1);
                assembler.LdSt(LsKind.StrD, 0, State, dOff);
                break;
            case FpKind.CvtToSingle:
                assembler.LdSt(LsKind.LdrD, 1, State, mOff);
                assembler.FcvtDS(0, 1);
                assembler.LdSt(LsKind.StrS, 0, State, dOff);
                break;
            case FpKind.CvtFromS32:
            case FpKind.CvtFromU32:
                LdState(X16, mOff);
                if (kind == FpKind.CvtFromS32)
                {
                    assembler.Scvtf(0, X16, dbl);
                }
                else
                {
                    assembler.Ucvtf(0, X16, dbl);
                }

                assembler.LdSt(st, 0, State, dOff);
                break;
            case FpKind.CvtToS32:
            case FpKind.CvtToS32R:
            case FpKind.CvtToU32:
            case FpKind.CvtToU32R:
                assembler.LdSt(ld, 1, State, mOff);
                switch (kind)
                {
                    case FpKind.CvtToS32:
                        assembler.Fcvtzs(X16, 1, dbl);
                        break;
                    case FpKind.CvtToS32R:
                        assembler.Fcvtns(X16, 1, dbl);
                        break;   // FPSCR rounding = nearest in this mode
                    case FpKind.CvtToU32:
                        assembler.Fcvtzu(X16, 1, dbl);
                        break;
                    default:
                        assembler.Fcvtnu(X16, 1, dbl);
                        break;
                }
                StState(X16, dOff);
                break;
            case FpKind.CvtToHalf:
                // IEEE half (AHP=0), FZ16=0: half denormals are produced; single inputs are flushed (FZ); NaN -> 0x7E00
                assembler.LdSt(LsKind.LdrS, 1, State, mOff);
                assembler.FcvtSH(0, 1);
                assembler.LdSt(LsKind.StrH, 0, State, dOff);
                break;
            case FpKind.CvtFromHalf:
                assembler.LdSt(LsKind.LdrH, 1, State, mOff);
                assembler.FcvtHS(0, 1);
                assembler.LdSt(LsKind.StrS, 0, State, dOff);
                break;
            case FpKind.CvtToFixed:
            {
                // AArch64's fixed-point FCVTZS/FCVTZU are VCVT's: round towards zero, saturate, NaN -> 0 (FZ flushes a
                // denormal input); a 16-bit size saturates the 32-bit result further; extended into a double register
                Vfp.FixedParams(x.Imm2, out _, out bool unsigned, out int size, out int frac);
                assembler.LdSt(ld, 1, State, dOff);
                if (frac == 0)
                {
                    if (unsigned)
                    {
                        assembler.Fcvtzu(X16, 1, dbl);
                    }
                    else
                    {
                        assembler.Fcvtzs(X16, 1, dbl);
                    }
                }
                else if (unsigned)
                {
                    assembler.FcvtzuFixed(X16, 1, frac, dbl);
                }
                else
                {
                    assembler.FcvtzsFixed(X16, 1, frac, dbl);
                }

                if (size == 16)
                {
                    if (unsigned)
                    {
                        assembler.MovImm(X17, 0xFFFF);
                        assembler.Cmp(X16, X17);
                        assembler.Csel(X16, X16, X17, Cond.LS);
                    }
                    else
                    {
                        assembler.MovImm(X17, 0x7FFF);
                        assembler.Cmp(X16, X17);
                        assembler.Csel(X16, X16, X17, Cond.LE);
                        assembler.MovImm(X17, 0xFFFF8000);
                        assembler.Cmp(X16, X17);
                        assembler.Csel(X16, X16, X17, Cond.GE);
                    }
                }
                if (dbl)
                {
                    if (!unsigned)
                    {
                        assembler.Sxtw(X16, X16); // a W result already has a zero upper half
                    }

                    assembler.StrX(X16, State, dOff);
                }
                else
                {
                    StState(X16, dOff);
                }

                break;
            }
            case FpKind.CvtFromFixed:
            {
                // one rounding (round to nearest in this mode), as the handler's (float)(v / 2^frac); exact for doubles
                Vfp.FixedParams(x.Imm2, out _, out bool unsigned, out int size, out int frac);
                LdState(X16, dOff);
                if (size == 16)
                {
                    if (unsigned)
                    {
                        assembler.Uxth(X16, X16);
                    }
                    else
                    {
                        assembler.Sxth(X16, X16);
                    }
                }
                if (frac == 0)
                {
                    if (unsigned)
                    {
                        assembler.Ucvtf(0, X16, dbl);
                    }
                    else
                    {
                        assembler.Scvtf(0, X16, dbl);
                    }
                }
                else if (unsigned)
                {
                    assembler.UcvtfFixed(0, X16, frac, dbl);
                }
                else
                {
                    assembler.ScvtfFixed(0, X16, frac, dbl);
                }

                assembler.LdSt(st, 0, State, dOff);
                break;
            }
            default:
                if (checkedAtEntry)
                {
                    throw new NotSupportedException($"FpOp {kind} has no inline form"); // FpOp is then not a call site
                }

                assembler.B(slow);
                break;
        }
        // both paths write d (at most 8 bytes at its offset): cached SIMD copies there are stale; the handler path
        // clobbers v16-v31, so it reloads the surviving cached registers from the (current) register file
        if (checkedAtEntry)
        {
            // exactly the bytes written: a dirty cached neighbour of an S result is still the only copy of its value
            bool arith = kind is FpKind.Add or FpKind.Sub or FpKind.Mul or FpKind.NMul or FpKind.Div or FpKind.Mla or FpKind.Mls
                or FpKind.Nmla or FpKind.Nmls or FpKind.Sqrt;
            if (!resultCached && kind is not (FpKind.Cmp or FpKind.CmpZero))
            {
                VcInvalidate((int)(x.Imm4 & 0xFF), arith && !dbl ? 4 : 8);
            }

            return;
        }
        assembler.B(done);
        VcInvalidate((int)(x.Imm4 & 0xFF), 8);
        assembler.Bind(slow);
        CallHandler((uint)op, x.Imm2, x.Imm3, restore: true); // merges with the fast path, which is in the guest mode
        VcReload();
        assembler.Bind(done);
    }

    // ------------------------------------------------------------------ runtime stubs

    /// <summary>
    /// The entry trampoline (x0 = CpuState*, x1 = block entry): saves x19-x30, builds the frame (host FPCR, guest FPCR,
    /// spill slots), loads x19/x20, switches FPCR to the guest mode and jumps to the block. Blocks leave through the
    /// epilogue (returned in <paramref name="epilogueOffset"/>), which restores the host FPCR.
    /// </summary>
    public static byte[] EmitTrampoline(out int epilogueOffset, bool pinnedCounters = false, bool blockCounts = true, bool staticRegs = false, bool nativeFlags = false)
    {
        var a = new Arm64Assembler();
        a.Stp(FP, LR, SP, -SavedRegs, PairMode.Pre);
        a.Stp(19, 20, SP, 16);
        a.Stp(21, 22, SP, 32);
        a.Stp(23, 24, SP, 48);
        a.Stp(25, 26, SP, 64);
        a.Stp(27, 28, SP, 80);
        a.MovSp(FP, SP);
        a.SubImm(SP, SP, FrameSize, true);
        a.MovSp(State, X0);
        a.LdrX(MemBase, State, s_offMemBase); // the state's guest memory base: its process's address space
        if (staticRegs)
        {
            LoadGuestRegisters(a); // x1 (the entry) is not one of them
        }

        // the return stack starts empty at every entry (A64Opt.ReturnStack): the host addresses it holds never outlive
        // the native run that pushed them
        a.MovImm(X16, NativeRuntime.NoKey);
        for (int k = 0; k < CpuState.RsbEntries; k++)
        {
            a.Str(X16, State, s_offRsb + 16 * k);
        }

        if (pinnedCounters)
        {
            // x28 = CycleAcc - CheckWindow (the window is full when it reaches 0), x26/x27 = NBlocks/NInstr
            a.LdrX(PinBudget, State, s_offCycleAcc);
            a.LdrX(X17, State, s_offCheckWindow);
            a.Sub(PinBudget, PinBudget, X17, x: true);
            if (blockCounts)
            {
                a.LdrX(PinBlocks, State, s_offNBlocks);
                a.LdrX(PinInstr, State, s_offNInstr);
            }
            else
            {
                a.SubImm(PinDirty, MemBase, (uint)Memory.DirtyPages.TableBytes, true);
            }
        }
        a.Mrs(X16, SysReg.Fpcr);
        a.StrX(X16, SP, FrameHostFpcr);
        a.MovImm(X17, FpcrGuestMask);
        a.Bic(X16, X16, X17, x: true);
        a.OrrImm(X16, X16, FpcrGuestBits, true);
        a.StrX(X16, SP, FrameGuestFpcr);
        a.Msr(SysReg.Fpcr, X16);
        if (nativeFlags)
        {
            LoadGuestFlags(a); // last: nothing between here and the block's end may write NZCV but guest flags
        }

        a.Br(X1);
        epilogueOffset = a.Count * 4;
        if (nativeFlags)
        {
            StoreGuestFlags(a);
        }

        if (staticRegs)
        {
            StoreGuestRegisters(a); // every return to the dispatcher leaves the whole state in memory
        }

        if (pinnedCounters)
        {
            a.LdrX(X17, State, s_offCheckWindow);
            a.Add(X16, PinBudget, X17, x: true);
            a.StrX(X16, State, s_offCycleAcc);
            if (blockCounts)
            {
                a.StrX(PinBlocks, State, s_offNBlocks);
                a.StrX(PinInstr, State, s_offNInstr);
            }
        }
        a.LdrX(X16, SP, FrameHostFpcr);
        a.Msr(SysReg.Fpcr, X16);
        a.AddImm(SP, SP, FrameSize, true);
        a.Ldp(27, 28, SP, 80);
        a.Ldp(25, 26, SP, 64);
        a.Ldp(23, 24, SP, 48);
        a.Ldp(21, 22, SP, 32);
        a.Ldp(19, 20, SP, 16);
        a.Ldp(FP, LR, SP, SavedRegs, PairMode.Post);
        a.Ret();
        return a.Finish();
    }

    /// <summary>
    /// An entry that continues at the state's pc through the dispatch table, like an indirect exit (no block accounting):
    /// the dispatcher enters here after an HLE call instead of looking the return address up in managed code. A miss
    /// returns to the dispatcher with no exit slot, which then looks the block up as usual.
    /// </summary>
    /// <param name="twoWayCodeBase">Nonzero: the table is two-way with packed entries (<see cref="A64Opt.AssocDispatch"/>)
    /// and this is the code arena's start.</param>
    public static byte[] EmitDispatchEntry(ulong epilogue, ulong twoWayCodeBase = 0, bool staticRegs = false, bool nativeFlags = false)
    {
        var a = new Arm64Assembler();
        int target = staticRegs ? X16 : X5, entry = staticRegs ? X17 : X6; // x5-x15 hold guest registers (StaticRegs)
        int miss = a.NewLabel();
        a.Ldr(X0, State, s_offR + 60);
        a.Ldr(X1, State, s_offThumb);
        a.Orr(X1, X0, X1);                                   // key = pc | thumb
        if (twoWayCodeBase != 0)
        {
            int hit = a.NewLabel();
            a.Ubfx(X2, X0, 2, NativeRuntime.DispatchBits - 1);
            a.LdrX(X3, State, s_offDispatchTable);
            a.Add(X3, X3, X2, Shift.Lsl, 5, x: true);
            a.LdrX(X4, X3, 0);
            BranchCompare(a, nativeFlags, X4, X1, ifEqual: true, hit, X2);
            a.LdrX(X4, X3, 16);
            BranchCompare(a, nativeFlags, X4, X1, ifEqual: false, miss, X2);
            a.Bind(hit);
            a.LdrLit(target, twoWayCodeBase);
            a.Add(target, target, X4, Shift.Lsr, 32, x: true);
            a.Br(target);
            a.Bind(miss);
            a.StrX(ZR, State, s_offLastExitSlot);
            a.LdrLit(X16, epilogue);
            a.Br(X16);
            return a.Finish();
        }
        a.Ubfx(X2, X0, 1, NativeRuntime.DispatchBits);
        a.LdrX(X3, State, s_offDispatchTable);
        a.Add(X3, X3, X2, Shift.Lsl, 4, x: true);            // 16-byte entries
        a.Ldar(X4, X3);
        BranchCompare(a, nativeFlags, X4, X1, ifEqual: false, miss, X2);
        a.AddImm(target, X3, 8, true);
        a.Ldar(entry, target, true);
        a.Ldr(X4, X3, 0);
        BranchCompare(a, nativeFlags, X4, X1, ifEqual: false, miss, X2);
        a.Br(entry);
        a.Bind(miss);
        a.StrX(ZR, State, s_offLastExitSlot);
        a.LdrLit(X16, epilogue);
        a.Br(X16);
        return a.Finish();
    }

    /// <summary>
    /// Instruction-cache maintenance for code written through another mapping (x0 = start, x1 = length): clean the
    /// data cache to the point of unification and invalidate the instruction cache line by line (line sizes from
    /// CTR_EL0, which Linux lets user space read), then synchronize. This is what __clear_cache does; Linux and Android
    /// export no libc function for it, so the backend generates it.
    /// </summary>
    public static byte[] EmitCacheFlush()
    {
        var a = new Arm64Assembler();
        int dLoop = a.NewLabel(), iLoop = a.NewLabel(), dDone = a.NewLabel(), iDone = a.NewLabel();
        a.Mrs(X3, SysReg.CtrEl0);
        a.MovImm(X5, 4);
        a.Ubfx(X4, X3, 16, 4, true);        // DminLine: log2 words
        a.Lslv(X4, X5, X4, true);           // data line bytes
        a.AndImm(X6, X3, 0xF, true);        // IminLine
        a.Lslv(X6, X5, X6, true);           // instruction line bytes
        a.Add(X1, X0, X1, x: true);         // end
        a.SubImm(X7, X4, 1, true);
        a.Bic(X2, X0, X7, x: true);
        a.Bind(dLoop);
        a.Cmp(X2, X1, true);
        a.BCond(Cond.HS, dDone);
        a.DcCvau(X2);
        a.Add(X2, X2, X4, x: true);
        a.B(dLoop);
        a.Bind(dDone);
        a.DsbIsh();
        a.SubImm(X7, X6, 1, true);
        a.Bic(X2, X0, X7, x: true);
        a.Bind(iLoop);
        a.Cmp(X2, X1, true);
        a.BCond(Cond.HS, iDone);
        a.IcIvau(X2);
        a.Add(X2, X2, X6, x: true);
        a.B(iLoop);
        a.Bind(iDone);
        a.DsbIsh();
        a.Isb();
        a.Ret();
        return a.Finish();
    }
}

public sealed unsafe partial class Arm64Emitter
{
    /// <summary>
    /// Windows on ARM: the guest-memory lazy-commit vectored exception handler (the ARM64 twin of the hand-assembled
    /// x64 one in <see cref="Memory.HostVirtualMemory.InstallLazyCommitHandler"/>). x0 = EXCEPTION_POINTERS*; an access
    /// violation whose address (ExceptionInformation[1], at the same offset as on x64) lies in [base, base + size)
    /// commits that page with VirtualAlloc and returns EXCEPTION_CONTINUE_EXECUTION (-1), anything else returns
    /// EXCEPTION_CONTINUE_SEARCH (0). Pure machine code: it never re-enters the CLR.
    /// </summary>
    public static byte[] EmitLazyCommitHandler(ulong memBase, ulong size, ulong virtualAlloc)
    {
        var a = new Arm64Assembler();
        int notOurs = a.NewLabel();
        a.Stp(FP, LR, SP, -16, PairMode.Pre);
        a.MovSp(FP, SP);
        a.LdrX(X1, X0, 0);                   // ExceptionRecord
        a.Ldr(X2, X1, 0);                    // ExceptionCode
        a.MovImm(X3, 0xC0000005);
        a.Cmp(X2, X3);
        a.BCond(Cond.NE, notOurs);
        a.LdrX(X4, X1, 0x28);                // faulting address
        a.LdrLit(X5, memBase);
        a.Sub(X4, X4, X5, x: true);
        a.LdrLit(X6, size);
        a.Cmp(X4, X6, true);
        a.BCond(Cond.HS, notOurs);
        a.LdrX(X0, X1, 0x28);
        a.AndImm(X0, X0, ~0xFFFUL, true);    // page
        a.MovImm(X1, 0x1000);                // size
        a.MovImm(X2, 0x1000);                // MEM_COMMIT
        a.MovImm(X3, 4);                     // PAGE_READWRITE
        a.LdrLit(X16, virtualAlloc);
        a.Blr(X16);
        a.Cbz(X0, notOurs, true);
        a.Movn(X0, 0);                       // -1: EXCEPTION_CONTINUE_EXECUTION
        a.Ldp(FP, LR, SP, 16, PairMode.Post);
        a.Ret();
        a.Bind(notOurs);
        a.Mov(X0, ZR);                       // 0: EXCEPTION_CONTINUE_SEARCH
        a.Ldp(FP, LR, SP, 16, PairMode.Post);
        a.Ret();
        return a.Finish();
    }
}

/// <summary>Debug view of generated ARM64 code (no disassembler is bundled: one hex word per instruction).</summary>
public static unsafe class Arm64Dump
{
    public static string Dump(nint code, int length)
    {
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i + 4 <= length; i += 4)
        {
            sb.Append($"{i,5:X}: {*(uint*)(code + i):X8}\n");
        }

        return sb.ToString();
    }
}
