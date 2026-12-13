using static VitaSharp.Core.Cpu.Native.Arm64Assembler;

namespace VitaSharp.Core.Cpu.Native;

/// <summary>
/// Guest flags in the host flags (<see cref="NativeFlags"/>): between linked blocks the guest's N Z C V are the host's
/// NZCV, so a compare at the end of a block leaves them where the next block's condition reads them, without a CSET per
/// flag and the stores of the state words. FEX keeps the x86 flags in NZCV the same way, and Box64's NATIVEFLAGS does it
/// inside a block.
/// <para>
/// The contract: NZCV holds the guest flags when a block is entered and at each of its ways out (linked exit, tails,
/// epilogue). The trampoline loads them from the state and the epilogue stores them there, so the dispatcher, the HLE,
/// save states and the interpreter always find them in <see cref="CpuState"/>. Inside a block each flag may be in several
/// places at once (<see cref="FlagPlaces"/>): the host flags, <see cref="SavedFlags"/> (a copy of NZCV, made only when an
/// instruction is about to overwrite host flags that are still needed), the state (after a callout that uses them), or
/// known to be 0 or 1. Every lowering that writes NZCV is listed in <see cref="ClobbersHostFlags"/>; with
/// <see cref="VerifyAllocation"/> the emitted words of every other one are checked (<see cref="AuditHostFlags"/>).
/// </para>
/// </summary>
public sealed unsafe partial class Arm64Emitter
{
    /// <summary>
    /// Guest flags in the host flags (<see cref="Util.EnvVars.JitNativeFlags"/>; on by default on Android, off elsewhere), for runtimes built with
    /// it (<see cref="Runtime.NativeFlags"/>, pinned counters only); tests may change it before building a runtime.
    /// </summary>
    public static bool NativeFlags = OnByDefault(Environment.GetEnvironmentVariable(Util.EnvVars.JitNativeFlags), OperatingSystem.IsAndroid());

    /// <summary>The register with the saved copy of NZCV (bits 31-28): callee-saved, so it survives the callouts.</summary>
    private const int SavedFlags = 25;

    private static readonly int[] s_calleeSavedPinnedFlags = [21, 22, 23, 24], s_calleeSavedBudgetOnlyFlags = [21, 22, 23, 24, 27];

    /// <summary>All four flags in the masks of this file: N 8, Z 4, C 2, V 1, as in NZCV's top bits.</summary>
    private const int AllFlags = 15;

    /// <summary>The words a TBZ reaches. A longer block is lowered again with the long form of the budget check
    /// (<see cref="Prepare"/>), so no jump of it can be out of range. Tests may change it.</summary>
    internal static int s_maxShortBranchWords = (1 << 13) - 1;

    /// <summary>Blocks lowered twice for it (tests).</summary>
    internal static long s_farExitBlocks;

    /// <summary>Where the guest flags are at a point of the block (masks: a flag may be in several places), and which flag
    /// temps the host flags hold (-1: none) without their own register having the value yet.</summary>
    private struct FlagPlaces
    {
        public int Host, Saved, Memory, Zero, One;
        public int TempN, TempZ, TempC, TempV;
        /// <summary>The temps above whose value is in their register too.</summary>
        public int InRegister;
        /// <summary>Set at a label some branch jumps to.</summary>
        public bool Known;
    }

    /// <summary><see cref="Runtime.NativeFlags"/> for the block being compiled.</summary>
    private bool _nativeFlags;
    /// <summary>The second pass over a block longer than <see cref="s_maxShortBranchWords"/>.</summary>
    private bool _farExits;
    private FlagPlaces _places;
    /// <summary>The code before this point can fall through to it (false after an exit, until the next label).</summary>
    private bool _reached;
    /// <summary>Guest flags read later, after each IR instruction.</summary>
    private int[] _flagsLive = new int[256];
    /// <summary>The last IR instruction that reads each temp.</summary>
    private int[] _flagTempLast = new int[256];
    private int[] _labelAt = new int[16], _labelLive = new int[16];
    private FlagPlaces[] _labelPlaces = new FlagPlaces[16];
    /// <summary>Labels whose two paths meet with the flags in <see cref="SavedFlags"/>.</summary>
    private bool[] _labelSaved = new bool[16];
    private int _abortFlagsSaved, _abortFlagsInState, _abortReloadInState;
    private bool _abortFlagsInStateUsed, _abortReloadInStateUsed;
    /// <summary>The last label a branch seen so far jumps to: until there a temp may be in its register on one path only.</summary>
    private int _regionEnd;
    /// <summary>The handler about to be called finds the flags in <see cref="SavedFlags"/> if it stops the block.</summary>
    private bool _abortFromCopy;
    private int _auditFrom;
    private IrOp _auditOp;
    private bool _auditAllowed;

    /// <summary>The callee-saved temps without <see cref="SavedFlags"/>.</summary>
    private int[] FlagsCalleeSaved() => _count ? s_calleeSavedPinnedFlags : s_calleeSavedBudgetOnlyFlags;

    private static int FlagMask(uint flag) => 8 >> (int)flag;

    /// <summary>The bit of NZCV of a one-flag mask.</summary>
    private static int FlagShift(int mask) => 28 + System.Numerics.BitOperations.TrailingZeroCount(mask);

    /// <summary>IR instructions whose lowering may write NZCV. A new lowering with a compare must be added here: the audit
    /// of the tests (<see cref="AuditHostFlags"/>) fails otherwise.</summary>
    private static bool ClobbersHostFlags(in IrInst x)
    {
        switch (x.Op)
        {
            case IrOp.AddC:
            case IrOp.SubC:
            case IrOp.TestNZ:
            case IrOp.CmpEq:
            case IrOp.Select:
            case IrOp.ShiftReg:
            case IrOp.Add64:
            case IrOp.StrEx:
            case IrOp.Callout:
                return true;
            case IrOp.FpOp:
                return LinearScan.IsCallSite(x) || (FpKind)(x.Imm & 0xFF) is FpKind.Cmp or FpKind.CmpZero or FpKind.CvtToFixed;
            case IrOp.VecOp:
                return LinearScan.IsCallSite(x);
            default:
                return false;
        }
    }

    /// <summary>A callout whose handler uses only the D registers and FPSCR (<see cref="ArmFrontend.IsSimdDataOnly"/>).</summary>
    private static bool IsSimdDataCallout(in IrInst x) => x.Op == IrOp.Callout && x.Imm < (uint)Op.Count && ArmFrontend.IsSimdDataOnly((Op)x.Imm);

    /// <summary>Whether running <paramref name="x"/> leaves the guest flags somewhere else than before it.</summary>
    private static bool MovesFlags(in IrInst x) => x.Op == IrOp.SetFlag || ClobbersHostFlags(x);

    // ------------------------------------------------------------------ plan

    /// <summary>Before lowering: which guest flags are read later at each point, each temp's last use and each label's
    /// position. The IR is forward only, so one pass backwards is exact.</summary>
    private void PlanNativeFlags(IrBlock ir)
    {
        Span<IrInst> insts = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(ir.Insts);
        if (_flagsLive.Length < insts.Length)
        {
            _flagsLive = new int[Math.Max(insts.Length, _flagsLive.Length * 2)];
        }

        if (_flagTempLast.Length < ir.TempCount)
        {
            _flagTempLast = new int[Math.Max(ir.TempCount, _flagTempLast.Length * 2)];
        }

        if (_labelAt.Length < ir.Labels)
        {
            int size = Math.Max(ir.Labels, _labelAt.Length * 2);
            _labelAt = new int[size];
            _labelLive = new int[size];
            _labelPlaces = new FlagPlaces[size];
            _labelSaved = new bool[size];
        }

        Array.Fill(_flagTempLast, -1, 0, ir.TempCount);
        Array.Clear(_labelPlaces, 0, ir.Labels);
        Array.Clear(_labelSaved, 0, ir.Labels);
        int live = AllFlags;
        for (int i = insts.Length - 1; i >= 0; i--)
        {
            ref readonly IrInst x = ref insts[i];
            _flagsLive[i] = live;
            foreach (int temp in (ReadOnlySpan<int>)[x.A, x.B, x.C, x.E])
            {
                if (temp >= 0 && _flagTempLast[temp] < 0)
                {
                    _flagTempLast[temp] = i;
                }
            }

            switch (x.Op)
            {
                case IrOp.ExitStatic:
                    live = AllFlags & ~DeadFlags(x);
                    break;
                case IrOp.ExitDynamic:
                    live = AllFlags;
                    break;
                case IrOp.Label:
                    _labelAt[x.Imm] = i;
                    _labelLive[x.Imm] = live;
                    break;
                case IrOp.CondBranch:
                case IrOp.BranchIf:
                    live |= _labelLive[x.Imm2];
                    break;
                case IrOp.GetFlag:
                    live |= FlagMask(x.Imm);
                    break;
                case IrOp.SetFlag:
                    live &= ~FlagMask(x.Imm);
                    break;
                default:
                    if (LinearScan.IsCallSite(x))
                    {
                        live = AllFlags; // the handler reads them, or stops the block with them in the state
                    }

                    break;
            }
        }

        _places = new FlagPlaces { Host = AllFlags, TempN = -1, TempZ = -1, TempC = -1, TempV = -1 };
        _reached = true;
        s_farExitBlocks += _farExits ? 1 : 0;
        _abortFlagsInStateUsed = false;
        _regionEnd = -1;
        _auditFrom = 0;
        _auditAllowed = false;
        _auditOp = IrOp.Nop;
    }

    /// <summary>The flags the target of static exit <paramref name="x"/> overwrites before reading them
    /// (<see cref="StateLiveness.DeadFlagsShift"/>).</summary>
    private static int DeadFlags(in IrInst x)
    {
        uint dead = x.Imm3 >> StateLiveness.DeadFlagsShift;
        int mask = 0;
        for (uint flag = 0; flag < 4; flag++)
        {
            if ((dead >> (int)flag & 1) != 0)
            {
                mask |= FlagMask(flag);
            }
        }

        return mask;
    }

    // ------------------------------------------------------------------ moving flags between their places

    /// <summary>The flag temp the host flag of a one-flag mask holds.</summary>
    private ref int HostTemp(int mask)
    {
        switch (mask)
        {
            case 8:
                return ref _hfN;
            case 4:
                return ref _hfZ;
            case 2:
                return ref _hfC;
            default:
                return ref _hfV;
        }
    }

    private static Cond SetCondition(int mask) => mask switch
    {
        8 => Cond.MI,
        4 => Cond.EQ,
        2 => Cond.HS,
        _ => Cond.VS,
    };

    /// <summary>Puts flag temp <paramref name="t"/> in its register if only the host flags have it so far.</summary>
    private void NeedFlagTemp(int t)
    {
        if (t < 0)
        {
            return;
        }

        for (int mask = 8; mask != 0; mask >>= 1)
        {
            if (HostTemp(mask) == t && (_places.InRegister & mask) == 0)
            {
                SetFlagOut(t, SetCondition(mask));
                _places.InRegister |= mask;
            }
        }
    }

    /// <summary>Puts every flag temp read after IR instruction <paramref name="after"/> in its register.</summary>
    private void NeedFlagTempsAfter(int after)
    {
        for (int mask = 8; mask != 0; mask >>= 1)
        {
            int t = HostTemp(mask);
            if (t >= 0 && _flagTempLast[t] > after)
            {
                NeedFlagTemp(t);
            }
        }
    }

    private bool HasPendingFlagTemps()
    {
        for (int mask = 8; mask != 0; mask >>= 1)
        {
            int t = HostTemp(mask);
            if (t >= 0 && (_places.InRegister & mask) == 0 && _flagTempLast[t] >= _cur)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The next run of adjacent flags in <paramref name="mask"/>, removed from it: its lowest NZCV bit and width.</summary>
    private static (int Shift, int Width, int Run) TakeRun(ref int mask)
    {
        int low = System.Numerics.BitOperations.TrailingZeroCount(mask);
        int width = System.Numerics.BitOperations.TrailingZeroCount(~(mask >> low));
        int run = ((1 << width) - 1) << low;
        mask &= ~run;
        return (28 + low, width, run);
    }

    /// <summary>Makes <see cref="SavedFlags"/> hold the guest flags of <paramref name="mask"/> (no host flag changes);
    /// clobbers x0-x3, x16, x17.</summary>
    private void SaveFlags(int mask)
    {
        Arm64Assembler assembler = _assembler;
        int keep = (mask | _flagsLive[_cur]) & _places.Saved;
        int need = mask & ~_places.Saved;
        int host = need & _places.Host;
        if (host != 0)
        {
            if ((keep & ~_places.Host) == 0)
            {
                assembler.Mrs(SavedFlags, SysReg.Nzcv);
                _places.Saved = _places.Host;
            }
            else
            {
                assembler.Mrs(X16, SysReg.Nzcv);
                int left = host;
                while (left != 0)
                {
                    (int shift, int width, _) = TakeRun(ref left);
                    assembler.Ubfx(X17, X16, shift, width);
                    assembler.Bfi(SavedFlags, X17, shift, width);
                }

                _places.Saved |= host;
            }

            keep = (mask | _flagsLive[_cur]) & _places.Saved;
        }

        need = mask & ~_places.Saved;
        int memory = need & _places.Memory & ~(_places.Zero | _places.One);
        int known = need & (_places.Zero | _places.One);
        if (known != 0 && keep == 0)
        {
            assembler.MovImm(SavedFlags, (uint)(known & _places.One) << 28);
            _places.Saved = known;
        }
        else if (known != 0)
        {
            int zeros = known & _places.Zero, ones = known & _places.One;
            while (zeros != 0)
            {
                (_, _, int run) = TakeRun(ref zeros);
                assembler.AndImm(SavedFlags, SavedFlags, ~((uint)run << 28));
            }

            while (ones != 0)
            {
                (_, _, int run) = TakeRun(ref ones);
                assembler.OrrImm(SavedFlags, SavedFlags, (uint)run << 28);
            }

            _places.Saved |= known;
        }

        if (memory == AllFlags)
        {
            StateFlagsTo(assembler, SavedFlags);
            _places.Saved = AllFlags;
            return;
        }

        for (int flag = 0; flag < 4; flag++)
        {
            int bit = FlagMask((uint)flag);
            if ((memory & bit) != 0)
            {
                LdState(X16, s_offN + 4 * flag);
                assembler.Bfi(SavedFlags, X16, FlagShift(bit), 1);
                _places.Saved |= bit;
            }
        }
    }

    /// <summary>w<paramref name="rd"/> = the state's N Z C V words (0 or 1) as NZCV; clobbers x0-x3.</summary>
    private static void StateFlagsTo(Arm64Assembler assembler, int rd)
    {
        assembler.LdpW(X0, X1, State, s_offN);
        assembler.LdpW(X2, X3, State, s_offN + 8);
        assembler.Bfi(X1, X0, 1, 1);
        assembler.Bfi(X3, X2, 1, 1);
        assembler.Bfi(X3, X1, 2, 2);
        assembler.LslImm(rd, X3, 28);
    }

    /// <summary>Makes the host flags hold the guest flags of <paramref name="mask"/>, before a way out of the block.</summary>
    private void FlagsToHost(int mask)
    {
        if ((mask & ~_places.Host) == 0)
        {
            return;
        }

        if ((mask & ~(_places.Zero | _places.One)) == 0)
        {
            _assembler.MovImm(X16, (uint)(mask & _places.One) << 28);
            _assembler.Msr(SysReg.Nzcv, X16);
            _places.Host = mask;
        }
        else
        {
            SaveFlags(mask);
            _assembler.Msr(SysReg.Nzcv, SavedFlags);
            _places.Host = _places.Saved;
        }

        ForgetHostFlags();
    }

    /// <summary>Stores the guest flags the state does not have yet, before a handler that uses them.</summary>
    private void FlagsToState()
    {
        Arm64Assembler assembler = _assembler;
        int missing = AllFlags & ~_places.Memory;
        if (missing == 0)
        {
            return;
        }

        SaveFlags(missing & ~(_places.Zero | _places.One));
        for (int flag = 0; flag < 4; flag += 2)
        {
            int first = FlagMask((uint)flag), second = FlagMask((uint)flag + 1);
            int a = (missing & first) != 0 ? FlagValue(first, X0) : -1;
            int b = (missing & second) != 0 ? FlagValue(second, X1) : -1;
            if (a >= 0 && b >= 0)
            {
                assembler.StpW(a, b, State, s_offN + 4 * flag);
            }
            else if (a >= 0)
            {
                StState(a, s_offN + 4 * flag);
            }
            else if (b >= 0)
            {
                StState(b, s_offN + 4 * flag + 4);
            }
        }

        _places.Memory = AllFlags;
    }

    /// <summary>A register with a known or saved flag as 0 or 1.</summary>
    private int FlagValue(int mask, int scratch)
    {
        if ((_places.Zero & mask) != 0)
        {
            return ZR;
        }

        if ((_places.One & mask) != 0)
        {
            _assembler.MovImm(scratch, 1);
            return scratch;
        }

        _assembler.Ubfx(scratch, SavedFlags, FlagShift(mask), 1);
        return scratch;
    }

    private void FlagIsNowhere(int mask)
    {
        _places.Host &= ~mask;
        _places.Saved &= ~mask;
        _places.Memory &= ~mask;
        _places.Zero &= ~mask;
        _places.One &= ~mask;
    }

    // ------------------------------------------------------------------ lowering hooks

    /// <summary>
    /// Before lowering <paramref name="x"/>: its flag-temp operands get their registers, ways out get the guest flags in
    /// NZCV, handlers get them in the state, and what an instruction about to write NZCV would lose is saved.
    /// </summary>
    private void PrepareFlags(in IrInst x)
    {
        AuditHostFlags(x);
        if (x.Op == IrOp.Label)
        {
            JoinFlags((int)x.Imm);
            return;
        }

        bool carryOnHost = CarryOnHost(x);
        if (x.Op != IrOp.SetFlag && !(x.Op == IrOp.CondBranch && HostFlagsMatch(x)))
        {
            NeedFlagTemp(x.A);
            NeedFlagTemp(x.B);
            NeedFlagTemp(x.E);
            if (!carryOnHost)
            {
                NeedFlagTemp(x.C);
            }
        }

        switch (x.Op)
        {
            case IrOp.CondBranch:
            case IrOp.BranchIf:
                BranchFlags((int)x.Imm2);
                return;
            case IrOp.ExitStatic:
                FlagsToHost(AllFlags & ~DeadFlags(x));
                _reached = false;
                return;
            case IrOp.ExitDynamic:
                FlagsToHost(AllFlags);
                _reached = false;
                return;
        }

        if (!ClobbersHostFlags(x))
        {
            return;
        }

        NeedFlagTempsAfter(_cur);
        if (x.Op == IrOp.Callout && !IsSimdDataCallout(x))
        {
            FlagsToState();
            _abortFromCopy = false;
            _places = new FlagPlaces { Memory = AllFlags }; // where the handler leaves them
            ForgetHostFlags();
            return;
        }

        // a SIMD handler neither reads nor writes the flags, but it may stop the block: all four are saved, unless the state
        // has them
        bool callSite = LinearScan.IsCallSite(x);
        _abortFromCopy = callSite && _places.Memory != AllFlags;
        SaveFlags(_abortFromCopy ? AllFlags : _flagsLive[_cur] & ~(_places.Saved | _places.Memory | _places.Zero | _places.One));
        _places.Host = 0;
        if (!carryOnHost)
        {
            ForgetHostFlags();
        }
    }

    /// <summary>The carry-in of <paramref name="x"/> is in the host's C already (<see cref="ArithFlags"/>).</summary>
    private bool CarryOnHost(in IrInst x) => _nativeFlags && x.Op is IrOp.AddC or IrOp.SubC && x.C >= 0 && x.C == _hfC;

    /// <summary>
    /// A branch to <paramref name="label"/>: when the code it skips moves the flags and falls through to the label, both
    /// paths arrive with them in <see cref="SavedFlags"/>; otherwise the label goes on with them where they are here.
    /// </summary>
    private void BranchFlags(int label)
    {
        Span<IrInst> insts = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_ir.Insts);
        int at = _labelAt[label];
        bool moves = false;
        if (insts[at - 1].Op is not (IrOp.ExitStatic or IrOp.ExitDynamic))
        {
            for (int i = _cur + 1; i < at && !moves; i++)
            {
                moves = MovesFlags(insts[i]);
            }
        }

        if (moves)
        {
            NeedFlagTempsAfter(at);
            SaveFlags(_labelLive[label]);
            _labelSaved[label] = true;
        }

        _regionEnd = Math.Max(_regionEnd, at);
        _labelPlaces[label] = CurrentPlaces();
    }

    private FlagPlaces CurrentPlaces()
    {
        FlagPlaces places = _places;
        places.TempN = _hfN;
        places.TempZ = _hfZ;
        places.TempC = _hfC;
        places.TempV = _hfV;
        places.Known = true;
        return places;
    }

    private void SetPlaces(in FlagPlaces places)
    {
        _places = places;
        _hfN = places.TempN;
        _hfZ = places.TempZ;
        _hfC = places.TempC;
        _hfV = places.TempV;
        _reached = true;
    }

    /// <summary>At a label: only what holds on both paths goes on.</summary>
    private void JoinFlags(int label)
    {
        FlagPlaces branch = _labelPlaces[label];
        if (!branch.Known)
        {
            return; // a guard's label (ColdGuard): its exit is elsewhere
        }

        if (!_reached)
        {
            SetPlaces(branch);
            return;
        }

        if (_labelSaved[label])
        {
            SaveFlags(_labelLive[label]);
        }

        _places.Host &= branch.Host;
        _places.Saved &= branch.Saved;
        _places.Memory &= branch.Memory;
        _places.Zero &= branch.Zero;
        _places.One &= branch.One;
        _places.InRegister &= branch.InRegister;
        _hfN = _hfN == branch.TempN ? _hfN : -1;
        _hfZ = _hfZ == branch.TempZ ? _hfZ : -1;
        _hfC = _hfC == branch.TempC ? _hfC : -1;
        _hfV = _hfV == branch.TempV ? _hfV : -1;
    }

    /// <summary>
    /// An instruction whose faults enter a data abort exit starts at IR index <paramref name="mark"/>: the fault leaves the
    /// host flags and <see cref="SavedFlags"/> as they are at the faulting access, so the exit finds the flags where this
    /// returns; when the instruction itself writes NZCV they are saved first.
    /// </summary>
    private FlagPlaces FaultFlags(int mark)
    {
        Span<IrInst> insts = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_ir.Insts);
        bool moves = false;
        for (int i = mark + 1; i < insts.Length && !(insts[i].Op == IrOp.BranchIf && insts[i].Imm == IrBuilder.FaultExitBranch); i++)
        {
            moves |= MovesFlags(insts[i]);
        }

        if (!moves)
        {
            return CurrentPlaces();
        }

        NeedFlagTempsAfter(mark);
        SaveFlags(_flagsLive[mark]);
        FlagPlaces places = _places;
        places.Host = 0;
        places.InRegister = 0;
        places.TempN = places.TempZ = places.TempC = places.TempV = -1;
        return places;
    }

    private void LowerGetFlag(in IrInst x)
    {
        int mask = FlagMask(x.Imm);
        if (x.D < 0)
        {
            return;
        }

        bool known = ((_places.Zero | _places.One) & mask) != 0;
        if (!known && (_places.Host & mask) == 0 && (_places.Saved & mask) != 0 && !HasPendingFlagTemps()
            && (_places.Host & _flagsLive[_cur] & ~_places.Saved) == 0)
        {
            // the copy goes back to NZCV: a condition on these flags is one B.cond again
            _assembler.Msr(SysReg.Nzcv, SavedFlags);
            _places.Host = _places.Saved;
            ForgetHostFlags();
        }

        if (!known && (_places.Host & mask) != 0)
        {
            ref int temp = ref HostTemp(mask);
            if (temp < 0 || _flagTempLast[temp] < _cur || ((_places.InRegister & mask) != 0 && _cur > _regionEnd))
            {
                temp = x.D;
                _places.InRegister &= ~mask;
                return;
            }

            SetFlagOut(x.D, SetCondition(mask));
            return;
        }

        int d = Def(x.D, X0);
        if (known)
        {
            _assembler.MovImm(d, (_places.One & mask) != 0 ? 1u : 0u);
        }
        else if ((_places.Saved & mask) != 0)
        {
            _assembler.Ubfx(d, SavedFlags, FlagShift(mask), 1);
        }
        else if ((_places.Memory & mask) != 0)
        {
            LdState(d, s_offN + 4 * (int)x.Imm);
        }
        else
        {
            throw new InvalidOperationException($"guest flag {(IrFlag)x.Imm} is nowhere at IR {_cur}\n{_ir}");
        }

        Commit(x.D, d);
    }

    private void LowerSetFlag(in IrInst x)
    {
        int mask = FlagMask(x.Imm);
        if ((_flagsLive[_cur] & mask) == 0)
        {
            FlagIsNowhere(mask); // overwritten before any read
            return;
        }

        if (IsConst(x.A, out uint value))
        {
            FlagIsNowhere(mask);
            if (value != 0)
            {
                _places.One |= mask;
            }
            else
            {
                _places.Zero |= mask;
            }

            return;
        }

        if (HostTemp(mask) == x.A)
        {
            FlagIsNowhere(mask);
            _places.Host |= mask;
            return;
        }

        NeedFlagTemp(x.A);
        int r = Use(x.A, X17);
        _assembler.Bfi(SavedFlags, r, FlagShift(mask), 1);
        FlagIsNowhere(mask);
        _places.Saved |= mask;
    }

    /// <summary>The block's budget is used up (<see cref="EmitAccounting"/>: x28 reached 0): leaves NZCV alone.</summary>
    private void BranchIfBudgetSpent(int ret)
    {
        if (!_nativeFlags)
        {
            _assembler.BCond(Cond.GE, ret);
            return;
        }

        if (!_farExits)
        {
            _assembler.Tbz(PinBudget, 63, ret);
            return;
        }

        int left = _assembler.NewLabel();
        _assembler.Tbnz(PinBudget, 63, left);
        _assembler.B(ret);
        _assembler.Bind(left);
    }

    /// <summary>Branches to <paramref name="target"/> when the low words of two registers are equal (or differ), without NZCV
    /// with <see cref="NativeFlags"/> (<paramref name="scratch"/> is then clobbered).</summary>
    private static void BranchCompare(Arm64Assembler assembler, bool nativeFlags, int n, int m, bool ifEqual, int target, int scratch)
    {
        if (!nativeFlags)
        {
            assembler.Cmp(n, m);
            assembler.BCond(ifEqual ? Cond.EQ : Cond.NE, target);
            return;
        }

        assembler.Eor(scratch, n, m);
        if (ifEqual)
        {
            assembler.Cbz(scratch, target);
        }
        else
        {
            assembler.Cbnz(scratch, target);
        }
    }

    /// <summary>The paths of handlers that stopped the block: the guest flags go to NZCV for the epilogue, from the copy
    /// (SIMD handlers) or from the state (handlers that use them), then the common abort path follows.</summary>
    private void EmitAbortFlags()
    {
        if (_abortFlagsInStateUsed)
        {
            int common = _assembler.NewLabel();
            _assembler.B(common);
            _assembler.Bind(_abortFlagsInState);
            StateFlagsTo(_assembler, SavedFlags);
            _assembler.Bind(common);
        }

        _assembler.Bind(_abortFlagsSaved);
        _assembler.Msr(SysReg.Nzcv, SavedFlags);
    }

    /// <summary>Where a handler's nonzero result stops the block with static registers: its paths load the guest registers
    /// too (<see cref="_abortReload"/>).</summary>
    private int AbortReloadLabel()
    {
        if (_abortFromCopy)
        {
            return _abortReload;
        }

        _abortReloadInStateUsed = true;
        return _abortReloadInState;
    }

    /// <summary>Where a handler's nonzero result stops the block.</summary>
    private int AbortFlagsLabel()
    {
        if (_abortFromCopy)
        {
            return _abortFlagsSaved;
        }

        _abortFlagsInStateUsed = true;
        return _abortFlagsInState;
    }

    // ------------------------------------------------------------------ trampoline

    /// <summary>The trampoline's part: NZCV = the state's flags (any nonzero word is a set flag); clobbers x2-x4, x16.</summary>
    private static void LoadGuestFlags(Arm64Assembler assembler)
    {
        ReadOnlySpan<int> registers = [X2, X3, X4, X16];
        assembler.LdpW(X2, X3, State, s_offN);
        assembler.LdpW(X4, X16, State, s_offN + 8);
        foreach (int r in registers)
        {
            assembler.CmpImm(r, 0);
            assembler.Cset(r, Cond.NE);
        }

        assembler.Bfi(X3, X2, 1, 1);
        assembler.Bfi(X16, X4, 1, 1);
        assembler.Bfi(X16, X3, 2, 2);
        assembler.LslImm(X16, X16, 28);
        assembler.Msr(SysReg.Nzcv, X16);
    }

    /// <summary>The epilogue's part: the state's flags = NZCV; clobbers x2-x4, x16.</summary>
    private static void StoreGuestFlags(Arm64Assembler assembler)
    {
        assembler.Mrs(X16, SysReg.Nzcv);
        assembler.Ubfx(X2, X16, 31, 1);
        assembler.Ubfx(X3, X16, 30, 1);
        assembler.StpW(X2, X3, State, s_offN);
        assembler.Ubfx(X4, X16, 29, 1);
        assembler.Ubfx(X16, X16, 28, 1);
        assembler.StpW(X4, X16, State, s_offN + 8);
    }

    // ------------------------------------------------------------------ audit

    /// <summary>With <see cref="VerifyAllocation"/> (tests): the words emitted for the previous IR instruction may write
    /// NZCV only if <see cref="ClobbersHostFlags"/> says so.</summary>
    private void AuditHostFlags(in IrInst next)
    {
        if (!VerifyAllocation)
        {
            return;
        }

        IReadOnlyList<uint> words = _assembler.Words;
        for (int i = _auditFrom; i < words.Count && !_auditAllowed; i++)
        {
            if (WritesHostFlags(words[i]))
            {
                throw new InvalidOperationException($"the lowering of {_auditOp} writes NZCV (word {words[i]:X8})");
            }
        }

        _auditFrom = words.Count;
        _auditOp = next.Op;
        _auditAllowed = ClobbersHostFlags(next);
    }

    /// <summary>Whether an ARM64 instruction of this emitter sets NZCV: ADDS, SUBS, ANDS, BICS, ADCS, SBCS, CCMP, FCMP. The
    /// MSR of a whole guest NZCV is not counted: only the moves of this file emit it.</summary>
    public static bool WritesHostFlags(uint word) =>
        (word & 0x3F000000) is 0x31000000 or 0x2B000000
        || (word & 0x7F000000) == 0x6A000000
        || (word & 0x7F800000) == 0x72000000
        || (word & 0x3FE00000) is 0x3A000000 or 0x3A400000
        || (word & 0xFF20FC07) == 0x1E202000;

    /// <summary>Whether an ARM64 instruction is a CSET (what a flag costs when it has to be a value).</summary>
    public static bool IsCset(uint word) => (word & 0x7FFF0FE0) == 0x1A9F07E0;
}
