namespace VitaSharp.Core.Cpu.Native;

/// <summary>
/// Emits IR and caches guest state in temps. Reads of a register/flag reuse the temp that last defined it; writes only
/// update the cache and are stored at flush points: before conditional regions, callouts and exits. Superseded flag
/// values therefore never reach memory and their computations are removed by <see cref="IrPasses.DeadCode"/> (lazy
/// flags). Constant folding happens here too (PC-relative values, immediates).
/// <para>
/// Conditional instructions become regions: the state is flushed, a branch skips the region when the condition
/// fails, and after the region's label the cache keeps only values valid on both paths (those defined before the
/// region and not written inside it).
/// </para>
/// </summary>
public sealed unsafe class IrBuilder
{
    public readonly IrBlock Block = new();

    // cached guest state: 0..15 = R0..R15, 16..19 = N Z C V, 20 = Thumb
    public const int SlotThumb = 20, SlotFlag0 = 16, Slots = 21;
    private readonly int[] _val = new int[Slots];
    private readonly bool[] _dirty = new bool[Slots];

    // conditional region
    private int _regionLabel = -1;
    private readonly int[] _snapshot = new int[Slots];
    private readonly bool[] _written = new bool[Slots];
    // deferred region (BeginCond with defer): the dirty bits before it and the index of its CondBranch
    private readonly bool[] _dirtySnapshot = new bool[Slots];
    private int _deferBranch = -1;

    private static readonly uint s_thumbOffset = (uint)StateLayout.Of(nameof(CpuState.Thumb));
    private static readonly uint s_svcPcOffset = (uint)StateLayout.Of(nameof(CpuState.SvcPc));
    private static readonly uint s_exitOffset = (uint)StateLayout.Of(nameof(CpuState.Exit));
    private static readonly uint s_abortAddrOffset = (uint)StateLayout.Of(nameof(CpuState.AbortAddr));
    private static readonly uint s_abortStatusOffset = (uint)StateLayout.Of(nameof(CpuState.AbortStatus));

    /// <summary>
    /// Data aborts are armed (<see cref="DataAborts"/>): every guest access gets a guard (<see cref="Guard"/>). Set
    /// by the frontend for each translation; off, the IR is exactly what it always was.
    /// </summary>
    public bool AbortGuards;

    /// <summary>
    /// With <see cref="AbortGuards"/>: the host's memory protection finds the aborting accesses instead of a test per
    /// access (<see cref="HostFaultAborts"/>). An instruction with accesses gets no guard; its data abort exit is
    /// emitted after it as a region the code never branches into (<see cref="FaultExitBranch"/>), which the emitter
    /// lays out of line, and a <see cref="FaultMark"/> before its first access starts the host code range whose faults
    /// enter that exit. The access's address and kind come from the host fault.
    /// </summary>
    public bool FaultExits;

    /// <summary><see cref="IrOp.BranchIf"/> Imm of a fault exit: A is the constant 1, so the branch is always taken
    /// (every pass sees an ordinary region); the body runs only when a host fault enters it.</summary>
    public const uint FaultExitBranch = 2;

    /// <summary><see cref="IrOp.Nop"/> Imm marking where the host code range of the next fault exit starts.</summary>
    public const uint FaultMark = 1;

    /// <summary><see cref="IrOp.BranchIf"/> Imm of a data abort guard: branches over the abort exit when A (the page's
    /// mapping-table byte) is not zero, as Imm 1 does; emitters that know it lay the exit out of line, after the block,
    /// so the common path is the byte load and a branch not taken (ARM64: <c>cbz</c> to the exit).</summary>
    public const uint GuardBranch = 3;
    // the cache at the start of the instruction being translated (MarkInstruction): what a data abort exit stores
    private readonly int[] _instVal = new int[Slots];
    private readonly bool[] _instDirty = new bool[Slots];
    private uint _instPc;
    // the instruction's guest accesses so far, and where the last one is (FinishInstruction guards it)
    private int _instAccesses, _instLastAt, _instLastAddr;
    private bool _instLastWrite;
    // FinishInstruction's move of the second guard (reused: it ran for every multi-access instruction)
    private IrInst[] _guardMove = new IrInst[16];

    public IrBuilder(uint startPc, bool thumb) => Reset(startPc, thumb);

    /// <summary>Starts a new block in this builder, reusing its buffers (the previous <see cref="Block"/> is overwritten).</summary>
    public void Reset(uint startPc, bool thumb)
    {
        Block.Reset();
        Array.Fill(_val, -1);
        Array.Clear(_dirty);
        Array.Clear(_written);
        _regionLabel = -1;
        _deferBranch = -1;
        Block.StartPc = startPc;
        Block.Thumb = thumb;
        // at block entry R15 is the block address (the dispatcher looked the block up by it) and Thumb its state
        _val[15] = Const(startPc);
        _val[SlotThumb] = Const(thumb ? 1u : 0u);
    }

    public bool InRegion => _regionLabel >= 0;

    /// <summary>Indirect exits carry the target pc (A) and Thumb state (B) temps when cached (ARM64 backend).</summary>
    public bool DynamicExitOperands;

    private int Emit(IrInst i)
    {
        Block.Insts.Add(i);
        return Block.Insts.Count - 1;
    }

    public int Const(uint v) => Block.NewConst(v);
    public bool IsConst(int t, out uint v) => Block.TryConst(t, out v);
    public bool IsConst(int t, uint value) => Block.TryConst(t, out uint v) && v == value;

    // ------------------------------------------------------------------ guest state

    public int Reg(int r) => Read(r);
    public void SetReg(int r, int v) => Write(r, v);
    public int Flag(IrFlag irFlag) => Read(SlotFlag0 + (int)irFlag);
    public void SetFlag(IrFlag irFlag, int v)
    {
        if (v >= 0)
        {
            Write(SlotFlag0 + (int)irFlag, v);
        }
    }
    public int Thumb() => Read(SlotThumb);
    public void SetThumb(int v) => Write(SlotThumb, v);

    /// <summary>True when the cached value of a slot is a known constant (R15 after a direct branch).</summary>
    public bool KnownConst(int slot, out uint v)
    {
        v = 0;
        return _val[slot] >= 0 && IsConst(_val[slot], out v);
    }

    private int Read(int slot)
    {
        if (_val[slot] >= 0)
        {
            return _val[slot];
        }

        int t = Block.NewTemp();
        IrInst i = slot switch
        {
            < 16 => new IrInst(IrOp.GetReg) { D = t, Imm = (uint)slot },
            SlotThumb => new IrInst(IrOp.LoadState) { D = t, Imm = s_thumbOffset },
            _ => new IrInst(IrOp.GetFlag) { D = t, Imm = (uint)(slot - SlotFlag0) },
        };
        Emit(i);
        _val[slot] = t;
        _dirty[slot] = false;
        return t;
    }

    private void Write(int slot, int v)
    {
        _val[slot] = v;
        _dirty[slot] = true;
        if (InRegion)
        {
            _written[slot] = true;
        }
    }

    /// <summary>Stores every dirty slot (values stay cached, now clean).</summary>
    public void Flush()
    {
        // inside a deferred region (a callout or an exit): the values from before it are stored before its branch
        // instead, on both paths, as without deferral
        if (_deferBranch >= 0)
        {
            for (int s = 0; s < Slots; s++)
            {
                if (_dirtySnapshot[s] && !_written[s])
                {
                    Block.Insts.Insert(_deferBranch++, Store(s, _snapshot[s]));
                    _dirtySnapshot[s] = _dirty[s] = false;
                }
            }
        }

        for (int s = 0; s < Slots; s++)
        {
            if (!_dirty[s])
            {
                continue;
            }

            _dirty[s] = false;
            Emit(Store(s, _val[s]));
        }
    }

    /// <summary>Forgets the cache (after code that may have changed any state behind its back). Flush first.</summary>
    public void Invalidate()
    {
        for (int s = 0; s < Slots; s++)
        {
            if (_dirty[s])
            {
                throw new InvalidOperationException("invalidate with dirty state");
            }

            _val[s] = -1;
            if (InRegion)
            {
                _written[s] = true;
            }
        }
    }

    // ------------------------------------------------------------------ regions

    public int NewLabel() => Block.Labels++;

    /// <summary>
    /// Starts a region that runs only when ARM condition <paramref name="cond"/> holds. <paramref name="defer"/>: the
    /// dirty state is not flushed before the branch; slots the region leaves alone stay dirty on both paths (so a flag
    /// value a later instruction supersedes never reaches memory), and only slots the region writes are stored on the
    /// skip path, inserted before the branch by <see cref="EndRegion"/>. For regions that fall through only (the
    /// stores of a terminating region would be duplicated on both exits).
    /// </summary>
    public void BeginCond(uint cond, bool defer = false, bool staticRegs = false, bool nativeFlags = false)
    {
        if (InRegion)
        {
            throw new InvalidOperationException("nested region");
        }
        // condition inputs are read (and possibly loaded) before the flush and the branch
        int n = -1, z = -1, c = -1, v = -1;
        switch (cond >> 1)
        {
            case 0:
                z = Flag(IrFlag.Z);
                break;
            case 1:
                c = Flag(IrFlag.C);
                break;
            case 2:
                n = Flag(IrFlag.N);
                break;
            case 3:
                v = Flag(IrFlag.V);
                break;
            case 4:
                c = Flag(IrFlag.C);
                z = Flag(IrFlag.Z);
                break;
            case 5:
                n = Flag(IrFlag.N);
                v = Flag(IrFlag.V);
                break;
            case 6:
                n = Flag(IrFlag.N);
                v = Flag(IrFlag.V);
                z = Flag(IrFlag.Z);
                break;
        }
        if (!defer)
        {
            Flush();
        }
        else
        {
            // the registers the ARM64 code keeps in host registers, and the flags it keeps in NZCV: a store is a move
            // (often none), which deferring repeats on the region path and on the skip path and keeps the value's temp
            // alive across the region
            for (int s = 0; s < SlotFlag0 + 4; s++)
            {
                bool onHost = s < 15 ? staticRegs && Arm64Emitter.GuestHostRegister(s) >= 0 : nativeFlags && s >= SlotFlag0;
                if (_dirty[s] && onHost)
                {
                    _dirty[s] = false;
                    Emit(Store(s, _val[s]));
                }
            }
        }

        int label = NewLabel();
        int at = Emit(new IrInst(IrOp.CondBranch) { A = n, B = z, C = c, E = v, Imm = cond, Imm2 = (uint)label });
        Enter(label);
        if (defer)
        {
            _deferBranch = at;
            Array.Copy(_dirty, _dirtySnapshot, Slots);
        }
    }

    /// <summary>Starts a region that runs only when <c>(value != 0) == runIfNonZero</c>.</summary>
    public void BeginIf(int value, bool runIfNonZero)
    {
        if (InRegion)
        {
            throw new InvalidOperationException("nested region");
        }

        Flush();
        int label = NewLabel();
        Emit(new IrInst(IrOp.BranchIf) { A = value, Imm = runIfNonZero ? 0u : 1u, Imm2 = (uint)label });
        Enter(label);
    }

    private void Enter(int label)
    {
        _regionLabel = label;
        Array.Copy(_val, _snapshot, Slots);
        Array.Clear(_written);
    }

    /// <summary>
    /// Closes the region. <paramref name="terminated"/>: the region's path ended in an exit, so only the skip path
    /// reaches the label and the cache is exactly the one from before the region.
    /// </summary>
    public void EndRegion(bool terminated)
    {
        if (!InRegion)
        {
            throw new InvalidOperationException("no region");
        }

        if (_deferBranch >= 0)
        {
            EndDeferred(terminated);
            return;
        }
        if (!terminated)
        {
            Flush();
        }

        int label = _regionLabel;
        _regionLabel = -1;
        for (int s = 0; s < Slots; s++)
        {
            _val[s] = terminated || !_written[s] ? _snapshot[s] : -1;
            _dirty[s] = false; // everything was flushed before the region (and inside it when it falls through)
        }
        Emit(new IrInst(IrOp.Label) { Imm = (uint)label });
    }

    /// <summary>Closes a deferred region (<see cref="BeginCond"/> with defer).</summary>
    private void EndDeferred(bool terminated)
    {
        int label = _regionLabel, branch = _deferBranch;
        _regionLabel = -1;
        _deferBranch = -1;
        if (!terminated)
        {
            // region path: store what the region wrote; skip path: the old values of those slots, if dirty before
            for (int s = 0; s < Slots; s++)
            {
                if (_written[s] && _dirty[s])
                {
                    Emit(Store(s, _val[s]));
                }
            }

            int k = branch;
            for (int s = 0; s < Slots; s++)
            {
                if (_written[s] && _dirtySnapshot[s])
                {
                    Block.Insts.Insert(k++, Store(s, _snapshot[s]));
                }
            }
        }
        for (int s = 0; s < Slots; s++)
        {
            // a terminating region ended in an exit (which flushed): only the skip path reaches the label
            bool keep = terminated || !_written[s];
            _val[s] = keep ? _snapshot[s] : -1;
            _dirty[s] = keep && _dirtySnapshot[s];
        }
        Emit(new IrInst(IrOp.Label) { Imm = (uint)label });
    }

    private static IrInst Store(int s, int v) => s switch
    {
        < 16 => new IrInst(IrOp.SetReg) { A = v, Imm = (uint)s },
        SlotThumb => new IrInst(IrOp.StoreState) { A = v, Imm = s_thumbOffset },
        _ => new IrInst(IrOp.SetFlag) { A = v, Imm = (uint)(s - SlotFlag0) },
    };

    // ------------------------------------------------------------------ exits / callouts

    /// <summary>Leaves the block with the current state: a linkable static exit when PC and Thumb are known.</summary>
    /// <param name="callReturnKey">The exit is a guest call (BL/BLX imm) returning to this key (address | Thumb).</param>
    /// <param name="isReturn">The exit is a guest return (BX LR, POP {pc}).</param>
    public void Exit(bool neverLink = false, uint callReturnKey = 0, bool isReturn = false)
    {
        if (!neverLink && KnownConst(15, out uint pc) && KnownConst(SlotThumb, out uint t))
        {
            Flush();
            Emit(new IrInst(IrOp.ExitStatic) { Imm = pc, Imm2 = t, Imm5 = callReturnKey });
            return;
        }
        Flush();
        uint hint = isReturn && !neverLink ? 1u : 0u;
        // the target pc and Thumb state as temps (also in the state now): the dispatch-table lookup needs no reload
        Emit(DynamicExitOperands
            ? new IrInst(IrOp.ExitDynamic) { Imm = neverLink ? 1u : 0u, A = _val[15], B = _val[SlotThumb], Imm5 = hint }
            : new IrInst(IrOp.ExitDynamic) { Imm = neverLink ? 1u : 0u, Imm5 = hint });
    }

    /// <summary>
    /// Runs the interpreter handler for one instruction. <paramref name="touchesCore"/> = false for SIMD data
    /// operations that only use the D registers and FPSCR: the core-register cache then stays valid across the call.
    /// </summary>
    public void Callout(Op op, uint ins, uint pc, bool touchesCore)
    {
        if (touchesCore)
        {
            Flush();
        }

        Emit(new IrInst(IrOp.Callout) { Imm = (uint)op, Imm2 = ins, Imm3 = pc });
        if (touchesCore)
        {
            Invalidate();
        }

        Block.Callouts++;
    }

    /// <summary>
    /// Scalar VFP operation on the register file in the state (offsets relative to D0). Like a SIMD-only callout it
    /// never touches the cached core state.
    /// </summary>
    public void FpOp(FpKind kind, FpFlags flags, uint dOff, uint nOff, uint mOff, uint ins, uint pc)
    {
        Emit(new IrInst(IrOp.FpOp) { Imm = (uint)kind | (uint)flags, Imm4 = dOff | (nOff << 8) | (mOff << 16), Imm2 = ins, Imm3 = pc });
        Block.Callouts++;
    }

    public void StoreState(uint offset, int v) => Emit(new IrInst(IrOp.StoreState) { A = v, Imm = offset });
    public int LoadState(uint offset)
    {
        int t = Block.NewTemp();
        Emit(new IrInst(IrOp.LoadState) { D = t, Imm = offset });
        return t;
    }
    public void Fence() => Emit(new IrInst(IrOp.Fence));

    // ------------------------------------------------------------------ ALU with folding

    private int Op2(IrOp op, int a, int b)
    {
        if (IsConst(a, out uint x) && IsConst(b, out uint y))
        {
            switch (op)
            {
                case IrOp.Add:
                    return Const(x + y);
                case IrOp.Sub:
                    return Const(x - y);
                case IrOp.And:
                    return Const(x & y);
                case IrOp.Or:
                    return Const(x | y);
                case IrOp.Xor:
                    return Const(x ^ y);
                case IrOp.AndNot:
                    return Const(x & ~y);
                case IrOp.OrNot:
                    return Const(x | ~y);
                case IrOp.Mul:
                    return Const(x * y);
                case IrOp.Shl:
                    return Const(x << (int)(y & 31));
                case IrOp.Shr:
                    return Const(x >> (int)(y & 31));
                case IrOp.Sar:
                    return Const((uint)((int)x >> (int)(y & 31)));
                case IrOp.Ror:
                    return Const(System.Numerics.BitOperations.RotateRight(x, (int)(y & 31)));
                case IrOp.CmpEq:
                    return Const(x == y ? 1u : 0u);
            }
        }
        if (IsConst(b, out uint k))
        {
            if (k == 0 && op is IrOp.Add or IrOp.Sub or IrOp.Or or IrOp.Xor or IrOp.Shl or IrOp.Shr or IrOp.Sar or IrOp.Ror or IrOp.AndNot)
            {
                return a;
            }

            if (k == 0xFFFFFFFF && op == IrOp.And)
            {
                return a;
            }
        }
        if (IsConst(a, 0) && op is IrOp.Add or IrOp.Or or IrOp.Xor)
        {
            return b;
        }

        int t = Block.NewTemp();
        Emit(new IrInst(op) { D = t, A = a, B = b });
        return t;
    }

    private int Op1(IrOp op, int a, uint imm = 0)
    {
        if (IsConst(a, out uint x))
        {
            switch (op)
            {
                case IrOp.Not:
                    return Const(~x);
                case IrOp.Neg:
                    return Const(0 - x);
                case IrOp.SExt8:
                    return Const((uint)(sbyte)x);
                case IrOp.SExt16:
                    return Const((uint)(short)x);
                case IrOp.ZExt8:
                    return Const(x & 0xFF);
                case IrOp.ZExt16:
                    return Const(x & 0xFFFF);
                case IrOp.Bit:
                    return Const((x >> (int)imm) & 1);
                case IrOp.Clz:
                    return Const((uint)System.Numerics.BitOperations.LeadingZeroCount(x));
                case IrOp.Bswap:
                    return Const(System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(x));
            }
        }
        int t = Block.NewTemp();
        Emit(new IrInst(op) { D = t, A = a, Imm = imm });
        return t;
    }

    public int Add(int a, int b) => Op2(IrOp.Add, a, b);
    public int AddK(int a, uint k) => Op2(IrOp.Add, a, Const(k));
    public int Sub(int a, int b) => Op2(IrOp.Sub, a, b);
    public int SubK(int a, uint k) => Op2(IrOp.Sub, a, Const(k));
    public int And(int a, int b) => Op2(IrOp.And, a, b);
    public int AndK(int a, uint k) => Op2(IrOp.And, a, Const(k));
    public int Or(int a, int b) => Op2(IrOp.Or, a, b);
    public int Xor(int a, int b) => Op2(IrOp.Xor, a, b);
    public int AndNot(int a, int b) => Op2(IrOp.AndNot, a, b);
    public int OrNot(int a, int b) => Op2(IrOp.OrNot, a, b);
    public int Mul(int a, int b) => Op2(IrOp.Mul, a, b);
    public int Shl(int a, int n) => Op2(IrOp.Shl, a, Const((uint)n));
    public int Shr(int a, int n) => Op2(IrOp.Shr, a, Const((uint)n));
    public int Sar(int a, int n) => Op2(IrOp.Sar, a, Const((uint)n));
    public int Ror(int a, int n) => Op2(IrOp.Ror, a, Const((uint)n));
    public int CmpEq(int a, int b) => Op2(IrOp.CmpEq, a, b);
    public int Not(int a) => Op1(IrOp.Not, a);
    public int SExt8(int a) => Op1(IrOp.SExt8, a);
    public int SExt16(int a) => Op1(IrOp.SExt16, a);
    public int ZExt8(int a) => Op1(IrOp.ZExt8, a);
    public int ZExt16(int a) => Op1(IrOp.ZExt16, a);
    public int Bit(int a, int n) => Op1(IrOp.Bit, a, (uint)n);
    public int Clz(int a) => Op1(IrOp.Clz, a);
    public int Bswap(int a) => Op1(IrOp.Bswap, a);
    public int Rev16(int a) => Op1(IrOp.Rev16, a);
    public int RevSh(int a) => Op1(IrOp.RevSh, a);
    public int Rbit(int a) => Op1(IrOp.Rbit, a);
    public int UDiv(int a, int b) => Op2(IrOp.UDiv, a, b);
    public int SDiv(int a, int b) => Op2(IrOp.SDiv, a, b);

    public int Select(int cond, int ifTrue, int ifFalse)
    {
        if (IsConst(cond, out uint c))
        {
            return c != 0 ? ifTrue : ifFalse;
        }

        int t = Block.NewTemp();
        Emit(new IrInst(IrOp.Select) { D = t, A = ifTrue, B = ifFalse, C = cond });
        return t;
    }

    /// <summary>ARM AddWithCarry(a, b, carryIn) (carryIn = -1 means 0). Returns the result and the NZCV temps.</summary>
    public (int R, int N, int Z, int C, int V) AddC(int a, int b, int carryIn)
    {
        var i = new IrInst(IrOp.AddC) { A = a, B = b, C = carryIn, D = Block.NewTemp(), Fn = Block.NewTemp(), Fz = Block.NewTemp(), Fc = Block.NewTemp(), Fv = Block.NewTemp() };
        Emit(i);
        return (i.D, i.Fn, i.Fz, i.Fc, i.Fv);
    }

    /// <summary>ARM AddWithCarry(a, NOT b, carryIn) (carryIn = -1 means 1, i.e. a plain subtraction).</summary>
    public (int R, int N, int Z, int C, int V) SubC(int a, int b, int carryIn)
    {
        var i = new IrInst(IrOp.SubC) { A = a, B = b, C = carryIn, D = Block.NewTemp(), Fn = Block.NewTemp(), Fz = Block.NewTemp(), Fc = Block.NewTemp(), Fv = Block.NewTemp() };
        Emit(i);
        return (i.D, i.Fn, i.Fz, i.Fc, i.Fv);
    }

    public (int N, int Z) TestNZ(int a)
    {
        if (IsConst(a, out uint x))
        {
            return (Const(x >> 31), Const(x == 0 ? 1u : 0u));
        }

        var i = new IrInst(IrOp.TestNZ) { A = a, Fn = Block.NewTemp(), Fz = Block.NewTemp() };
        Emit(i);
        return (i.Fn, i.Fz);
    }

    /// <summary>ARM register-controlled shift (amount = low byte of <paramref name="rs"/>) with carry-out.</summary>
    public (int R, int C) ShiftReg(uint type, int v, int rs, int carryIn)
    {
        var i = new IrInst(IrOp.ShiftReg) { Imm = type, A = v, B = rs, C = carryIn, D = Block.NewTemp(), Fc = Block.NewTemp() };
        Emit(i);
        return (i.D, i.Fc);
    }

    public (int Lo, int Hi) MulLong(int a, int b, bool signed)
    {
        var i = new IrInst(signed ? IrOp.SMulL : IrOp.UMulL) { A = a, B = b, D = Block.NewTemp(), D2 = Block.NewTemp() };
        Emit(i);
        return (i.D, i.D2);
    }

    public (int Lo, int Hi) Add64(int lo1, int hi1, int lo2, int hi2)
    {
        var i = new IrInst(IrOp.Add64) { A = lo1, B = hi1, C = lo2, E = hi2, D = Block.NewTemp(), D2 = Block.NewTemp() };
        Emit(i);
        return (i.D, i.D2);
    }

    // ------------------------------------------------------------------ data aborts

    /// <summary>
    /// The instruction at <paramref name="pc"/> starts (after its condition region opened): with
    /// <see cref="AbortGuards"/>, remembers the cache, which holds the guest state as it was before the instruction.
    /// </summary>
    public void MarkInstruction(uint pc)
    {
        if (!AbortGuards)
        {
            return;
        }

        Array.Copy(_val, _instVal, Slots);
        Array.Copy(_dirty, _instDirty, Slots);
        _instPc = pc;
        _instAccesses = 0;
    }

    /// <summary>
    /// The instruction marked last is translated. One with several accesses (LDM/STM, VLDM/VSTM, LDRD/STRD, VLDn/VSTn)
    /// had only its first access guarded: its accesses span less than a page from the first one, so a second guard on
    /// the last access, put right before it, covers the only other page they can touch. Its exit reports the start of
    /// that page, the first address there an ascending access sequence touches.
    /// </summary>
    public void FinishInstruction()
    {
        if (AbortGuards && FaultExits)
        {
            if (_instAccesses > 0)
            {
                EmitFaultExit();
            }

            return;
        }

        if (!AbortGuards || _instAccesses < 2)
        {
            return;
        }

        List<IrInst> insts = Block.Insts;
        int end = insts.Count;
        int pageStart = Block.NewTemp();
        Emit(new IrInst(IrOp.And) { D = pageStart, A = _instLastAddr, B = Const(~0xFFFu) });
        EmitGuard(_instLastAddr, pageStart, _instLastWrite);
        int count = insts.Count - end;
        // move the new ops from the end to just before the last access, through a buffer the builder keeps (GetRange +
        // ToArray allocated two arrays per instruction: on the x64 backend, which guards inline, 195 MB of the 875 MB
        // the Dead Space boot allocated on the PC)
        if (_guardMove.Length < count)
        {
            _guardMove = new IrInst[Math.Max(count, 2 * _guardMove.Length)];
        }

        Span<IrInst> guard = _guardMove.AsSpan(0, count);
        System.Runtime.InteropServices.CollectionsMarshal.AsSpan(insts).Slice(end, count).CopyTo(guard);
        insts.RemoveRange(end, count);
        insts.InsertRange(_instLastAt, (ReadOnlySpan<IrInst>)guard);
    }

    /// <summary>
    /// With <see cref="AbortGuards"/>: before an access at <paramref name="addr"/>, tests the page's mapping-table
    /// byte and, when it is zero, leaves the block with <see cref="ExitReason.DataAbort"/> at the instruction and the
    /// guest state as it was before it (the slots dirty then are stored on that path only: the cache of the path that
    /// goes on is untouched). The common path costs the byte load and a branch.
    /// </summary>
    private void Guard(int addr, bool write)
    {
        if (!AbortGuards || _instAccesses++ > 0)
        {
            return; // a later access of the same instruction: FinishInstruction guards the last one
        }

        if (FaultExits)
        {
            Emit(new IrInst(IrOp.Nop) { Imm = FaultMark }); // the instruction's faults start here
            return;
        }

        EmitGuard(addr, addr, write);
    }

    /// <summary>Records the IR position of an access the instruction just emitted (<see cref="FinishInstruction"/>).</summary>
    private void Accessed(int addr, bool write)
    {
        if (AbortGuards)
        {
            _instLastAt = Block.Insts.Count - 1;
            _instLastAddr = addr;
            _instLastWrite = write;
        }
    }

    /// <summary>
    /// <see cref="FaultExits"/>: after an instruction with accesses, its data abort exit as a region the code never
    /// branches into (the branch over it is always taken): the state of the instruction's start, R15/SvcPc and the
    /// exit; the host fault handler that enters it has stored the fault's address and status. Placed after the
    /// instruction, the exit keeps the values it stores live through every access the instruction makes.
    /// </summary>
    private void EmitFaultExit()
    {
        int skip = NewLabel();
        Emit(new IrInst(IrOp.BranchIf) { A = Const(1), Imm = FaultExitBranch, Imm2 = (uint)skip });
        for (int s = 0; s < Slots; s++)
        {
            if (s != 15 && _instDirty[s])
            {
                Emit(Store(s, _instVal[s]));
            }
        }

        int pc = Const(_instPc);
        Emit(Store(15, pc));
        Emit(new IrInst(IrOp.StoreState) { A = pc, Imm = s_svcPcOffset });
        Emit(new IrInst(IrOp.StoreState) { A = Const((uint)ExitReason.DataAbort), Imm = s_exitOffset });
        Emit(DynamicExitOperands
            ? new IrInst(IrOp.ExitDynamic) { Imm = 1, A = pc, B = Const(Block.Thumb ? 1u : 0u) }
            : new IrInst(IrOp.ExitDynamic) { Imm = 1 });
        Emit(new IrInst(IrOp.Label) { Imm = (uint)skip });
    }

    /// <summary>The guard of an access at <paramref name="addr"/>: <paramref name="reported"/> is the fault address its
    /// exit stores.</summary>
    private void EmitGuard(int addr, int reported, bool write)
    {
        int mapped = Block.NewTemp();
        Emit(new IrInst(IrOp.PageMapped) { D = mapped, A = addr });
        int ok = NewLabel();
        Emit(new IrInst(IrOp.BranchIf) { A = mapped, Imm = GuardBranch, Imm2 = (uint)ok });
        for (int s = 0; s < Slots; s++)
        {
            if (s != 15 && _instDirty[s])
            {
                Emit(Store(s, _instVal[s]));
            }
        }

        int pc = Const(_instPc);
        Emit(Store(15, pc));
        Emit(new IrInst(IrOp.StoreState) { A = pc, Imm = s_svcPcOffset });
        Emit(new IrInst(IrOp.StoreState) { A = reported, Imm = s_abortAddrOffset });
        Emit(new IrInst(IrOp.StoreState) { A = Const(DataAborts.TranslationFault | (write ? DataAborts.WriteNotRead : 0)), Imm = s_abortStatusOffset });
        Emit(new IrInst(IrOp.StoreState) { A = Const((uint)ExitReason.DataAbort), Imm = s_exitOffset });
        Emit(DynamicExitOperands
            ? new IrInst(IrOp.ExitDynamic) { Imm = 1, A = pc, B = Const(Block.Thumb ? 1u : 0u) }
            : new IrInst(IrOp.ExitDynamic) { Imm = 1 });
        Emit(new IrInst(IrOp.Label) { Imm = (uint)ok });
    }

    // ------------------------------------------------------------------ memory

    public int Load(IrOp op, int addr)
    {
        Guard(addr, write: false);
        int t = Block.NewTemp();
        Emit(new IrInst(op) { D = t, A = addr });
        Accessed(addr, write: false);
        return t;
    }

    public void Store(IrOp op, int addr, int value)
    {
        Guard(addr, write: true);
        Emit(new IrInst(op) { A = addr, B = value });
        Accessed(addr, write: true);
    }

    public void VecOp(VecKind kind, bool q, uint size, uint dOff, uint nOff, uint mOff, VecFlags flags = 0, uint aux = 0, uint ins = 0)
        => Emit(new IrInst(IrOp.VecOp)
        {
            Imm = (uint)kind | (q ? (uint)VecFlags.Q : 0) | ((size & 3) << 9) | (uint)flags,
            Imm2 = aux,
            Imm3 = ins,
            Imm4 = dOff | (nOff << 8) | (mOff << 16),
        });

    public void VecLdSt(int addr, uint layout, uint vd, bool write)
    {
        Guard(addr, write);
        Emit(new IrInst(IrOp.VecLdSt) { A = addr, Imm = layout, Imm4 = vd });
        Accessed(addr, write);
    }

    public void LoadD(int addr, uint stateOff)
    {
        Guard(addr, write: false);
        Emit(new IrInst(IrOp.LoadD) { A = addr, Imm = stateOff });
        Accessed(addr, write: false);
    }

    public void StoreD(int addr, uint stateOff)
    {
        Guard(addr, write: true);
        Emit(new IrInst(IrOp.StoreD) { A = addr, Imm = stateOff });
        Accessed(addr, write: true);
    }

    /// <summary>
    /// <see cref="LoadD"/> of a doubleword that is only word aligned (VLDR/VLDM): its second word can be the first of the
    /// next page, so the instruction's last guard is the one of that word, as when the words are loaded one by one.
    /// </summary>
    public void LoadWordPair(int addr, uint stateOff)
    {
        int second = SecondWord(addr);
        LoadD(addr, stateOff);
        GuardSecondWord(second);
    }

    /// <summary><see cref="StoreD"/> of a doubleword that is only word aligned (see <see cref="LoadWordPair"/>).</summary>
    public void StoreWordPair(int addr, uint stateOff)
    {
        int second = SecondWord(addr);
        StoreD(addr, stateOff);
        GuardSecondWord(second);
    }

    /// <summary>The address of a doubleword's second word where <see cref="FinishInstruction"/> guards it, else -1.</summary>
    private int SecondWord(int addr) => AbortGuards && !FaultExits ? AddK(addr, 4) : -1;

    private void GuardSecondWord(int second)
    {
        if (second >= 0)
        {
            _instAccesses++;
            _instLastAddr = second;
        }
    }

    public int LoadExclusive(int addr)
    {
        Guard(addr, write: false);
        int t = Block.NewTemp();
        Emit(new IrInst(IrOp.LdrEx) { D = t, A = addr });
        return t;
    }
    public int StoreExclusive(int addr, int value)
    {
        Guard(addr, write: true);
        int t = Block.NewTemp();
        Emit(new IrInst(IrOp.StrEx) { D = t, A = addr, B = value });
        return t;
    }

    /// <summary>LDREXD: D = low word, D2 = high word (Imm = 1 selects the doubleword form).</summary>
    public (int Lo, int Hi) LoadExclusiveDual(int addr)
    {
        Guard(addr, write: false);
        int lo = Block.NewTemp(), hi = Block.NewTemp();
        Emit(new IrInst(IrOp.LdrEx) { D = lo, D2 = hi, A = addr, Imm = 1 });
        return (lo, hi);
    }

    /// <summary>STREXD of B (low) and C (high); D = 0 on success, 1 on failure.</summary>
    public int StoreExclusiveDual(int addr, int lo, int hi)
    {
        Guard(addr, write: true);
        int t = Block.NewTemp();
        Emit(new IrInst(IrOp.StrEx) { D = t, A = addr, B = lo, C = hi, Imm = 1 });
        return t;
    }
}
