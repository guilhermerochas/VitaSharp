using System.Numerics;

namespace VitaSharp.Core.Gxm.Shader;

public sealed partial class UsseTranslator
{
    private enum VOp { VMul, VAdd, VFrc, VDsx, VDsy, VMin, VMax, VDp, VRcp, VRsq, VLog, VExp, VSub, And, Or, Xor, Shl, Shr, Asr, Rol, ISub, Invalid }

    private static string Splat(float f, int n) => n == 1 ? F(f) : $"vec{n}({F(f)})";

    /// <summary>A scalar in each of <paramref name="count"/> components (0: the program writes none of them).</summary>
    private Val Spread(Val scalar, int count) => count == 0 ? new Val($"vec0({scalar})", 'f', 0) : _emitter.Splat(scalar, count);

    public bool Translate(UsseInst usseInst)
    {
        switch (usseInst.Op)
        {
            case UsseOp.VMAD:
                Vmad(usseInst);
                return true;
            case UsseOp.VMAD2:
                Vmad2(usseInst);
                return true;
            case UsseOp.VDP:
                Vdp(usseInst);
                return true;
            case UsseOp.V32NMAD:
            case UsseOp.V16NMAD:
                Vnmad(usseInst);
                return true;
            case UsseOp.VCOMP:
                Vcomp(usseInst);
                return true;
            case UsseOp.VDUAL:
                Vdual(usseInst);
                return true;
            case UsseOp.VMOV:
                Vmov(usseInst);
                return true;
            case UsseOp.VPCK:
                Vpck(usseInst);
                return true;
            case UsseOp.VTST:
                Vtst(usseInst);
                return true;
            case UsseOp.VTSTMSK:
                Vtstmsk(usseInst);
                return true;
            case UsseOp.VBW:
                Vbw(usseInst);
                return true;
            case UsseOp.SOP2:
                Sop2(usseInst);
                return true;
            case UsseOp.SOP2M:
                Sop2m(usseInst);
                return true;
            case UsseOp.SOP3:
                Sop3(usseInst);
                return true;
            case UsseOp.I8MAD:
                I8mad(usseInst);
                return true;
            case UsseOp.I16MAD:
                I16mad(usseInst);
                return true;
            case UsseOp.I32MAD:
                I32mad(usseInst);
                return true;
            case UsseOp.I32MAD2:
                I32mad2(usseInst);
                return true;
            case UsseOp.SMP:
                Smp(usseInst);
                return true;
            case UsseOp.VLDST:
                Vldst(usseInst);
                return true;
            case UsseOp.LIMM:
                Limm(usseInst);
                return true;
            case UsseOp.KILL:
                UsesDiscard = true;
                _emitter.Discard();
                return true;
            case UsseOp.DEPTHF:
                Depthf(usseInst);
                return true;
            case UsseOp.SMLSI:
                Smlsi(usseInst);
                return true;
            case UsseOp.SMBO:
                Smbo(usseInst);
                return true;
            case UsseOp.SPEC:
                SetFormatControl(usseInst);
                return true;
            case UsseOp.NOP:
            case UsseOp.PHAS:
            case UsseOp.I8MAD2:
            case UsseOp.BR:
                return true;
            default:
                Unsupported($"unhandled USSE op {usseInst.Op} ({usseInst.Raw:X16})");
                return false;
        }
    }

    // ===================================================================== vector multiply-add

    private void Vmad(UsseInst i)
    {
        // "00011pppsg1oderaaittnwwwwcbfhzkkjjllmmmmmmqqqquuuuvvxyAAAABBBBBB"
        int type = i['o'] == 0 ? 1 : 2;
        Operand src1 = DecodeSrc12(1, i['B'], i['j'], i.Bit('r'), true, 7);
        Operand dest = DecodeDest(3, i['m'], i['k'], i.Bit('d'), true, 7);
        var src0 = Operand.Make(0);
        src0.Bank = Bank.FpInternal;
        src0.Flags = OpFlags.Gpi;
        src0.Num = (int)i['l'];
        var src2 = Operand.Make(2);
        src2.Bank = Bank.FpInternal;
        src2.Flags = OpFlags.Gpi;
        src2.Num = (int)i['v'];
        if (type == 1)
        {
            dest.Swizzle[3] = Sw.X;
        }

        src1.Swizzle = DecodeVec34Swizzle(i['A'], i.Bit('y'), type);
        src0.Swizzle = DecodeVec34Swizzle(i['q'], i.Bit('z'), type);
        src2.Swizzle = DecodeVec34Swizzle(i['u'], i.Bit('g'), type);
        if (i.Bit('b'))
        {
            src1.Flags |= OpFlags.Abs;
        }

        if (i.Bit('c'))
        {
            src1.Flags |= OpFlags.Neg;
        }

        if (i.Bit('i'))
        {
            src0.Flags |= OpFlags.Abs;
        }

        if (i.Bit('x'))
        {
            src0.Flags |= OpFlags.Neg;
        }

        if (i.Bit('h'))
        {
            src2.Flags |= OpFlags.Abs;
        }

        if (i.Bit('f'))
        {
            src2.Flags |= OpFlags.Neg;
        }

        int mask = (int)i['w'];
        var mode = (RepeatMode)i['a'];
        SetRepeatMultiplier(2, 2, 2, 4);
        int repeats = (int)i['t'] + 1;
        for (int r = 0; r < repeats; r++)
        {
            Val a = Load(src0, mask, RepeatOffset(src0, r, mode));
            Val b = Load(src1, mask, RepeatOffset(src1, r, mode));
            Val c = Load(src2, mask, RepeatOffset(src2, r, mode));
            Store(dest, _emitter.Apply(ShaderOp.FusedMultiplyAdd, 'f', a.N, a, b, c) with { Sources = CombineSources(a.Sources, b.Sources, c.Sources, true) }, mask, RepeatOffset(dest, r, mode));
        }
        ResetRepeatMultiplier();
    }

    private static readonly Sw[][] s_vmad2Src0 = [S4("XXXX"), S4("YYYY"), S4("ZZZZ"), S4("WWWW"), S4("XYZW"), S4("YZXW"), S4("XYWW"), S4("ZWXY")];
    private static readonly Sw[][] s_vmad2Src1 = [S4("XXXX"), S4("YYYY"), S4("ZZZZ"), S4("WWWW"), S4("XYZW"), S4("XYYZ"), S4("YYWW"), S4("WYZW")];
    private static readonly Sw[][] s_vmad2Src2 = [S4("XXXX"), S4("YYYY"), S4("ZZZZ"), S4("WWWW"), S4("XYZW"), S4("XZWW"), S4("XXYZ"), S4("XYZZ")];

    private void Vmad2(UsseInst i)
    {
        // "00000dpps-ry-cbawwwineeeemmookttffgghhhhhhzzjjllllllqqqqqquuuuuu"
        bool f16 = i.Bit('d');
        DataType dt = f16 ? DataType.F16 : DataType.F32;
        Operand dest = DecodeDest(3, i['h'], i['t'], false, true, 7);
        Operand src0 = DecodeSrc0(0, i['l'], i['k'], false, true, 7);
        Operand src1 = DecodeSrc12(1, i['q'], i['f'], i.Bit('b'), true, 7);
        Operand src2 = DecodeSrc12(2, i['u'], i['g'], i.Bit('a'), true, 7);
        int mask = DecodeWriteMask(dest.Bank, (int)i['e'], f16);
        dest.Type = src0.Type = src1.Type = src2.Type = dt;
        src0.Swizzle = s_vmad2Src0[i['j'] | (i['r'] << 2)];
        src1.Swizzle = s_vmad2Src1[i['z'] | (i['i'] << 2)];
        src2.Swizzle = s_vmad2Src2[i['w']];
        if (i.Bit('c'))
        {
            src0.Flags |= OpFlags.Abs;
        }

        src1.Flags = DecodeModifier(i['m']);
        src2.Flags = DecodeModifier(i['o']);
        Val a = Load(src0, mask);
        Val b = Load(src1, mask);
        Val c = Load(src2, mask);
        Store(dest, _emitter.Apply(ShaderOp.FusedMultiplyAdd, 'f', a.N, a, b, c) with { Sources = CombineSources(a.Sources, b.Sources, c.Sources, true) }, mask);
    }

    private void Vdp(UsseInst i)
    {
        // "00011pppsc0oderaagttnwwwwbflllkkhhiijjjjjjzzzzmmmqqqyyyxxxuuuuuu"
        int type = i['o'] == 0 ? 1 : 2;
        Operand src1 = DecodeSrc12(1, i['u'], i['h'], i.Bit('r'), true, 7);
        Operand dest = DecodeDest(3, i['j'], i['k'], i.Bit('d'), true, 7);
        var src2 = Operand.Make(2);
        src2.Bank = Bank.FpInternal;
        src2.Flags = OpFlags.Gpi;
        src2.Num = (int)i['i'];
        src2.Swizzle = DecodeVec34Swizzle(i['z'], false, type);
        static Sw Dec(uint v) => v < 8 ? (Sw)v : Sw.Undef;
        src1.Swizzle = [Dec(i['x']), Dec(i['y']), Dec(i['q']), Dec(i['m'])];
        if (i.Bit('b'))
        {
            src1.Flags |= OpFlags.Neg;
        }

        if (i.Bit('f'))
        {
            src1.Flags |= OpFlags.Abs;
        }

        if (i.Bit('g'))
        {
            src2.Flags |= OpFlags.Abs;
        }

        int writeMask = (int)i['w'];
        var mode = (RepeatMode)i['a'];
        int repeats = (int)i['t'] + 1;
        int lm = type == 1 ? 0b0111 : 0b1111;
        for (int r = 0; r < repeats; r++)
        {
            Val lhs = Load(src1, lm, RepeatOffset(src1, r, mode));
            Val rhs = Load(src2, lm, RepeatOffset(src2, r, mode));
            int n = BitOperations.PopCount((uint)writeMask);
            Store(dest, Spread(_emitter.Apply(ShaderOp.Dot, 'f', 1, lhs, rhs), n), writeMask);
            writeMask = ((writeMask << 1) | (writeMask >> 3)) & 0xF;
        }
    }

    private Val DoAluOp(VOp op, Operand s1, Operand s2, int srcMask, int possibleDestMask)
    {
        Val a = Load(s1, srcMask);
        Val b = Load(s2, srcMask);
        switch (op)
        {
            case VOp.And:
                return _emitter.Apply(ShaderOp.And, a.K, a.N, a, b);
            case VOp.Or:
                return _emitter.Apply(ShaderOp.Or, a.K, a.N, a, b);
            case VOp.Xor:
                return _emitter.Apply(ShaderOp.Xor, a.K, a.N, a, b);
            case VOp.Shl:
                return _emitter.Apply(ShaderOp.ShiftLeft, a.K, a.N, a, b);
            case VOp.Shr:
                return _emitter.Apply(ShaderOp.ShiftRight, a.K, a.N, a, b);
            case VOp.Asr:
                return _emitter.Apply(ShaderOp.SignedShiftRight, 'i', a.N, a, b);
            // the USSE takes derivatives across the 2x2 pixel quad; a vertex program has no quad (the shader compiler
            // never emits them there) and the GLSL built-ins exist only in fragment shaders: no change across it, 0
            case VOp.VDsx or VOp.VDsy when _program.IsVertex:
                return SplatLiteral(0f, a.N);
            case VOp.VDsx:
                return _emitter.Apply(ShaderOp.DerivativeX, 'f', a.N, a);
            case VOp.VDsy:
                return _emitter.Apply(ShaderOp.DerivativeY, 'f', a.N, a);
            case VOp.VAdd:
                return _emitter.Apply(ShaderOp.Add, a.K, a.N, a, b);
            case VOp.VSub:
                return _emitter.Apply(ShaderOp.Subtract, a.K, a.N, a, b);
            case VOp.VMul:
                return _emitter.Apply(ShaderOp.Multiply, a.K, a.N, a, b);
            case VOp.VMin:
                return _emitter.Apply(ShaderOp.Min, a.K, a.N, a, b);
            case VOp.VMax:
                return _emitter.Apply(ShaderOp.Max, a.K, a.N, a, b);
            case VOp.VFrc:
                return s1.IsSame(s2, srcMask) ? _emitter.Apply(ShaderOp.Fract, 'f', a.N, a) : _emitter.Apply(ShaderOp.SubtractFloor, 'f', a.N, a, b);
            case VOp.VDp:
            {
                Val product = _emitter.Apply(a.N > 1 ? ShaderOp.Dot : ShaderOp.Multiply, 'f', 1, a, b);
                return Spread(product, BitOperations.PopCount((uint)possibleDestMask));
            }
            case VOp.ISub:
                return _emitter.Apply(ShaderOp.SignedSubtract, 'i', a.N, a, b);
            default:
                Unsupported($"alu op {op} not supported");
                return new Val(Splat(0f, a.N), 'f', a.N);
        }
    }

    private static readonly VOp[] s_nmadOps = [VOp.VMul, VOp.VAdd, VOp.VFrc, VOp.VDsx, VOp.VDsy, VOp.VMin, VOp.VMax, VOp.VDp];

    private void Vnmad(UsseInst i)
    {
        // "0000Xpppsrrydcbawwwwneeeemmoiittkkllffffffzzzzzzzggghhhhhhjjjjjj"
        bool is32 = ((i.Raw >> 59) & 1) != 0;
        VOp op = s_nmadOps[i['g']];
        Operand dest = DecodeDest(3, i['f'], i['t'], i.Bit('d'), true, 7);
        Operand src1 = DecodeSrc12(1, i['h'], i['k'], i.Bit('b'), true, 7);
        src1.Flags = DecodeModifier(i['m']);
        Operand src2 = DecodeSrc12(2, i['j'], i['l'], i.Bit('a'), true, 7);
        if (i['o'] == 1)
        {
            src2.Flags = OpFlags.Abs;
        }

        DataType dt = is32 ? DataType.F32 : DataType.F16;
        dest.Type = src1.Type = src2.Type = dt;
        uint swz = i['z'] | (i['i'] << 7) | (i['c'] << 9) | (i['r'] << 10);
        src1.Swizzle = DecodeSwizzle4(swz);
        src2.Swizzle = DecodeVec34Swizzle(i['w'], false, 2);
        int destMask = (int)i['e'];
        int srcMask = op == VOp.VDp ? 0b1111 : destMask;
        Val r = DoAluOp(op, src1, src2, srcMask, destMask);
        if (is32)
        {
            r = r with { Sources = LinearSources(op, src1, src2, destMask) };
        }

        Store(dest, r, destMask);
    }

    /// <summary>
    /// The known values of an F32 multiply or add (per component): sums of attribute words times constants or uniform
    /// words stay known (<see cref="ValueSource.Multiply"/>, <see cref="ValueSource.Add"/>). A clip-space quad is often
    /// moved to the output position through <c>V32NMAD pos * 1.0</c>, or placed by a uniform matrix (VMADs of the
    /// attribute by the matrix rows); any other operation gives no known value.
    /// </summary>
    private ValueSource?[]? LinearSources(VOp op, Operand src1, Operand src2, int mask)
    {
        if (op is not (VOp.VMul or VOp.VAdd))
        {
            return null;
        }

        // loads only build expressions: reading the operands again emits no code
        Val first = Load(src1, mask);
        Val second = Load(src2, mask);
        return CombineSources(first.Sources, second.Sources, null, op == VOp.VMul);
    }

    /// <summary>
    /// Per component, the known value of <c>first * second (+ addend)</c> (<paramref name="multiply"/>) or
    /// <c>first + second</c>; a component is unknown when an operand is, or when two attribute words meet. Null when no
    /// component is known.
    /// </summary>
    private static ValueSource?[]? CombineSources(ValueSource?[]? first, ValueSource?[]? second, ValueSource?[]? addend, bool multiply)
    {
        if (first is not { Length: > 0 } || second is not { Length: > 0 } || (addend != null && addend.Length == 0))
        {
            return null;
        }

        int count = Math.Max(first.Length, second.Length);
        var combined = new ValueSource?[count];
        bool any = false;
        for (int i = 0; i < count; i++)
        {
            ValueSource? a = first[Math.Min(i, first.Length - 1)];
            ValueSource? b = second[Math.Min(i, second.Length - 1)];
            if (a is not { } left || b is not { } right)
            {
                continue;
            }

            ValueSource? result = multiply ? ValueSource.Multiply(left, right) : ValueSource.Add(left, right);
            if (result is { } product && addend != null)
            {
                result = addend[Math.Min(i, addend.Length - 1)] is { } add ? ValueSource.Add(product, add) : null;
            }

            combined[i] = result;
            any |= result != null;
        }

        return any ? combined : null;
    }

    private static readonly VOp[] s_vcompOps = [VOp.VRcp, VOp.VRsq, VOp.VLog, VOp.VExp];
    private static readonly DataType[] s_vcompTypes = [DataType.F32, DataType.F16, DataType.C10, DataType.Unk];

    private void Vcomp(UsseInst i)
    {
        // "00110pppsddyenr-aaaaobbccmmff-ttkk--ggggggg-------hhhhhhh---wwww"
        Operand dest = DecodeDest(3, i['g'], i['t'], i.Bit('e'), true, 8);
        Operand src1 = DecodeSrc12(1, i['h'], i['k'], i.Bit('r'), true, 8);
        src1.Flags = DecodeModifier(i['m']);
        VOp op = s_vcompOps[i['b']];
        src1.Type = s_vcompTypes[i['c']];
        dest.Type = s_vcompTypes[i['d']];
        int srcMask = 1 << (int)i['f'];
        int writeMask = (int)i['w'];
        int nb = 32 - BitOperations.LeadingZeroCount((uint)writeMask);
        int repeats = (int)i['a'] + 1;
        for (int r = 0; r < repeats; r++)
        {
            Val v = Load(src1, srcMask, RepeatOffset(src1, r, RepeatMode.Slmsi));
            ShaderOp function = op switch
            {
                VOp.VRcp => ShaderOp.Reciprocal,
                VOp.VRsq => ShaderOp.InverseSqrt,
                VOp.VLog => ShaderOp.Log2,
                _ => ShaderOp.Exp2OrOne,
            };
            Val res = _emitter.Splat(_emitter.Apply(function, 'f', 1, v), Math.Max(nb, 1));
            Store(dest, res, writeMask, RepeatOffset(dest, r, RepeatMode.Slmsi));
        }
    }

    // ===================================================================== dual issue

    private enum DualSrc { I0, I1, I2, U, None }

    private static DualSrc[]? DualOp1Layout(int count, uint cfg) => count switch
    {
        1 => cfg switch { 0 => [DualSrc.U], 1 => [DualSrc.I0], 2 => [DualSrc.I1], 3 => [DualSrc.I2], _ => null },
        2 => cfg switch { 0 => [DualSrc.U, DualSrc.I1], 1 => [DualSrc.I0, DualSrc.U], 2 => [DualSrc.I0, DualSrc.I1], _ => null },
        3 => cfg switch
        {
            0 => [DualSrc.U, DualSrc.I1, DualSrc.I2],
            1 => [DualSrc.I0, DualSrc.U, DualSrc.I2],
            2 => [DualSrc.I0, DualSrc.I1, DualSrc.U],
            3 => [DualSrc.I0, DualSrc.I1, DualSrc.I2],
            _ => null,
        },
        _ => null,
    };

    private static DualSrc[]? DualOp2Layout(int c1, int c2, uint cfg) => (c1, c2) switch
    {
        (1, 1) => cfg == 0 ? [DualSrc.I0] : [DualSrc.U],
        (1, 2) => cfg switch { 0 => [DualSrc.I0, DualSrc.I1], 1 => [DualSrc.U, DualSrc.I1], 2 => [DualSrc.I0, DualSrc.U], _ => [DualSrc.I1, DualSrc.U] },
        (1, 3) => cfg switch
        {
            0 => [DualSrc.I0, DualSrc.I1, DualSrc.I2],
            1 => [DualSrc.U, DualSrc.I1, DualSrc.I2],
            2 => [DualSrc.I0, DualSrc.U, DualSrc.I2],
            _ => [DualSrc.I0, DualSrc.U, DualSrc.I1],
        },
        (2, 1) => cfg switch { 0 => [DualSrc.I0], 1 => [DualSrc.I1], 2 => [DualSrc.U], _ => null },
        (2, 2) => cfg switch { 0 => [DualSrc.I0, DualSrc.I2], 1 => [DualSrc.I1, DualSrc.I2], 2 => [DualSrc.I2, DualSrc.U], _ => null },
        (3, 1) => cfg switch { 0 => [DualSrc.I0], 1 => [DualSrc.I1], 2 => [DualSrc.I2], _ => [DualSrc.U] },
        _ => null,
    };

    private enum DOp { VMad, VDp, VSsq, VMul, VAdd, VMov, FRsq, FRcp, FMad, FAdd, FMul, FSubFlr, FExp, FLog, Invalid }

    private static readonly DOp[] s_dualOp1Codes = [DOp.VMad, DOp.VDp, DOp.VSsq, DOp.VMul, DOp.VAdd, DOp.VMov, DOp.FRsq, DOp.FRcp, DOp.FMad, DOp.FAdd, DOp.FMul, DOp.FSubFlr, DOp.FExp, DOp.FLog, DOp.Invalid, DOp.Invalid];
    private static readonly DOp[] s_dualOp2Codes = [DOp.Invalid, DOp.VDp, DOp.VSsq, DOp.VMul, DOp.VAdd, DOp.VMov, DOp.FRsq, DOp.FRcp, DOp.FMad, DOp.FAdd, DOp.FMul, DOp.FSubFlr, DOp.FExp, DOp.FLog, DOp.Invalid, DOp.Invalid];

    private static (int srcCount, bool vecLoad, bool vecStore) DualInfo(DOp op) => op switch
    {
        DOp.VMad => (3, true, true),
        DOp.VDp => (2, true, false),
        DOp.VSsq => (1, true, false),
        DOp.VMul => (2, true, true),
        DOp.VAdd => (2, true, true),
        DOp.VMov => (1, true, true),
        DOp.FRsq => (1, false, false),
        DOp.FRcp => (1, false, false),
        DOp.FMad => (3, false, false),
        DOp.FAdd => (2, false, false),
        DOp.FMul => (2, false, false),
        DOp.FSubFlr => (2, false, false),
        DOp.FExp => (1, false, false),
        DOp.FLog => (1, false, false),
        _ => (0, false, false),
    };

    private void Vdual(UsseInst i)
    {
        // "0010cgsskdtpuuuunaaalriiiiwwwwmmffeebbbbbbbooohhjqvvxxyyyzzzzzzz"
        bool compCountType = i.Bit('c');
        bool hasW = i.Bit('d');
        bool f16 = i.Bit('t');
        bool primUstore = i.Bit('r');
        DOp op1 = s_dualOp1Codes[((!compCountType && hasW) ? 8 : 0) | (int)i['a']];
        DOp op2 = s_dualOp2Codes[(i['l'] << 3) | i['o']];
        if (op1 == DOp.Invalid || op2 == DOp.Invalid)
        {
            Warnings.Add("invalid vdual");
            return;
        }
        (int srcCount, bool vecLoad, bool vecStore) info1 = DualInfo(op1);
        (int srcCount, bool vecLoad, bool vecStore) info2 = DualInfo(op2);
        bool unifiedVec = (primUstore && info1.vecStore) || (!primUstore && info2.vecStore);
        Operand unifiedDest = DecodeDest(3, i['b'], i['m'], false, unifiedVec, unifiedVec ? 8 : 7);
        unifiedDest.Type = f16 ? DataType.F16 : DataType.F32;
        var internalDest = Operand.Make(3);
        internalDest.Bank = Bank.FpInternal;
        internalDest.Num = (int)i['e'];
        Operand dest1 = primUstore ? unifiedDest : internalDest;
        Operand dest2 = primUstore ? internalDest : unifiedDest;
        DualSrc[]? l1 = DualOp1Layout(info1.srcCount, i['h']);
        DualSrc[]? l2 = DualOp2Layout(info1.srcCount, info2.srcCount, i['h']);
        if (l1 == null || l2 == null)
        {
            Warnings.Add("vdual layout");
            return;
        }
        int fixedMask = (int)i['y'] | ((compCountType && hasW) ? 8 : 0);
        int MaskFor((int, bool, bool vecStore) info, bool destInternal)
        {
            if (destInternal)
            {
                return compCountType ? 0b1111 : 0b0111;
            }

            if (info.vecStore)
            {
                return f16 ? 0b1111 : 0b0011;
            }

            return f16 ? 0b0011 : 0b0001;
        }
        int mask1 = primUstore ? MaskFor(info1, dest1.Bank == Bank.FpInternal) : fixedMask;
        int mask2 = primUstore ? fixedMask : MaskFor(info2, dest2.Bank == Bank.FpInternal);
        int op1Count = info1.srcCount;

        List<Operand> Srcs(DualSrc[] layout, (int, bool vecLoad, bool) info)
        {
            var list = new List<Operand>();
            foreach (DualSrc id in layout)
            {
                Operand op;
                switch (id)
                {
                    case DualSrc.U:
                        op = DecodeSrc12(0, i['z'], i['f'], false, info.vecLoad, info.vecLoad ? 8 : 7);
                        op.Swizzle = DecodeDualSwizzle(i['u'], op1Count < 2 && i.Bit('j'), compCountType);
                        if (op1Count < 2 && i.Bit('q'))
                        {
                            op.Flags |= OpFlags.Abs;
                        }

                        if (i.Bit('n'))
                        {
                            op.Flags |= OpFlags.Neg;
                        }

                        break;
                    case DualSrc.I0:
                        op = Operand.Make(0);
                        op.Bank = Bank.FpInternal;
                        op.Num = (int)i['x'];
                        op.Swizzle = DecodeDualSwizzle(i['i'], false, compCountType);
                        break;
                    case DualSrc.I1:
                        op = Operand.Make(1);
                        op.Bank = Bank.FpInternal;
                        op.Num = (int)i['v'];
                        op.Swizzle = DecodeDualSwizzle(i['w'], i.Bit('p'), compCountType);
                        if (i.Bit('g'))
                        {
                            op.Flags |= OpFlags.Neg;
                        }

                        break;
                    default:
                        op = Operand.Make(2);
                        op.Bank = Bank.FpInternal;
                        op.Num = op1Count >= 2 ? (int)((i['j'] << 1) | i['q']) : 2;
                        op.Swizzle = S4("XYZW");
                        break;
                }
                op.Type = f16 ? DataType.F16 : DataType.F32;
                list.Add(op);
            }
            return list;
        }

        Val DoOp(DOp code, List<Operand> operands, int destMask, (int, bool vecLoad, bool) info)
        {
            bool isVdp = code is DOp.VDp or DOp.VSsq;
            int srcMask = info.vecLoad ? (isVdp ? (0b1111 >> (compCountType ? 0 : 1)) : destMask) : 0b0001;
            switch (code)
            {
                case DOp.VMov:
                    return Load(operands[0], srcMask);
                case DOp.FAdd:
                case DOp.VAdd:
                {
                    Val a = Load(operands[0], srcMask);
                    Val b = Load(operands[1], srcMask);
                    return _emitter.Apply(ShaderOp.Add, 'f', a.N, a, b) with { Sources = CombineSources(a.Sources, b.Sources, null, false) };
                }
                case DOp.FMul:
                case DOp.VMul:
                {
                    Val a = Load(operands[0], srcMask);
                    Val b = Load(operands[1], srcMask);
                    return _emitter.Apply(ShaderOp.Multiply, 'f', a.N, a, b) with { Sources = CombineSources(a.Sources, b.Sources, null, true) };
                }
                case DOp.FRcp:
                {
                    Val a = Load(operands[0], srcMask);
                    return _emitter.Apply(ShaderOp.Reciprocal, 'f', a.N, a);
                }
                case DOp.FRsq:
                {
                    Val a = Load(operands[0], srcMask);
                    return _emitter.Apply(ShaderOp.InverseSqrt, 'f', a.N, a);
                }
                case DOp.VDp:
                {
                    Val a = Load(operands[0], srcMask);
                    Val b = Load(operands[1], srcMask);
                    return _emitter.Apply(a.N > 1 ? ShaderOp.Dot : ShaderOp.Multiply, 'f', 1, a, b);
                }
                case DOp.FExp:
                {
                    Val a = Bind(Load(operands[0], srcMask));
                    return _emitter.Apply(ShaderOp.Exp2OrOneByComponent, 'f', a.N, a, SplatLiteral(1f, a.N));
                }
                case DOp.FLog:
                {
                    Val a = Load(operands[0], srcMask);
                    return _emitter.Apply(ShaderOp.Log2, 'f', a.N, a);
                }
                case DOp.VSsq:
                {
                    Val a = Bind(Load(operands[0], srcMask));
                    return _emitter.Apply(a.N > 1 ? ShaderOp.Dot : ShaderOp.Multiply, 'f', 1, a, a);
                }
                case DOp.FMad:
                case DOp.VMad:
                {
                    Val a = Load(operands[0], srcMask);
                    Val b = Load(operands[1], srcMask);
                    Val c = Load(operands[2], srcMask);
                    return _emitter.Apply(ShaderOp.MultiplyAdd, 'f', a.N, a, b, c) with { Sources = CombineSources(a.Sources, b.Sources, c.Sources, true) };
                }
                case DOp.FSubFlr:
                {
                    Val a = Load(operands[0], srcMask);
                    if (operands[0].IsSame(operands[1], srcMask))
                    {
                        return _emitter.Apply(ShaderOp.Fract, 'f', a.N, a);
                    }

                    Val b = Load(operands[1], srcMask);
                    return _emitter.Apply(ShaderOp.SubtractFloor, 'f', a.N, a, b);
                }
            }
            return new Val("0.0", 'f', 1);
        }

        Val r1 = Bind(DoOp(op1, Srcs(l1, info1), mask1, info1));
        Val r2 = Bind(DoOp(op2, Srcs(l2, info2), mask2, info2));
        Store(dest1, r1, mask1);
        Store(dest2, r2, mask2);
    }

    // ===================================================================== moves / packs

    private static readonly DataType[] s_movTypes = [DataType.Int8, DataType.Int16, DataType.Int32, DataType.C10, DataType.F16, DataType.F32, DataType.UInt8, DataType.UInt16, DataType.UInt32, DataType.O8];

    private void Vmov(UsseInst i)
    {
        // "00111pppstrydecbmmaanoooiwwwwkllffgghhhhjjjjjjqqqqqquuuuuuvvvvvv"
        uint moveType = i['m'];
        if (moveType == 3)
        {
            Warnings.Add("vmov invalid move type");
            return;
        }
        DataType dt = i['o'] < s_movTypes.Length ? s_movTypes[i['o']] : DataType.Unk;
        bool dbl = dt is DataType.C10 or DataType.F16 or DataType.F32;
        bool conditional = moveType != 0;
        bool u8cond = moveType == 2;
        int regBits = dbl ? 7 : 6;
        Operand dest = DecodeDest(3, i['j'], i['l'], i.Bit('d'), dbl, regBits);
        Operand src1 = DecodeSrc12(1, i['u'], i['f'], i.Bit('c'), dbl, regBits);
        int mask = (int)i['h'];
        if (dt is DataType.F16 or DataType.F32)
        {
            mask = DecodeWriteMask(dest.Bank, mask, dt == DataType.F16);
        }
        else if (!dbl)
        {
            mask = 1;
        }

        src1.Swizzle = dbl ? DecodeVec34Swizzle(i['w'], false, 2) : (Sw[])s_default4.Clone();
        src1.Type = dest.Type = dt;
        DataType testType = u8cond ? DataType.UInt8 : dt;
        Operand src0 = default, src2 = default;
        int cmp = 0;
        if (conditional)
        {
            cmp = (int)((i['t'] << 1) | i['i']);
            src0 = DecodeSrc0(0, i['q'], i['k'], i.Bit('e'), dbl, regBits);
            src0.Type = testType;
            src2 = DecodeSrc12(2, i['v'], i['g'], i.Bit('b'), dbl, regBits);
            src2.Type = dt;
            if (i.Bit('r'))
            {
                src0.Swizzle = (Sw[])src1.Swizzle.Clone();
            }

            src2.Swizzle = (Sw[])src1.Swizzle.Clone();
        }
        if (dest.Bank == Bank.Special || src1.Bank == Bank.Special || (conditional && (src0.Bank == Bank.Special || src2.Bank == Bank.Special)))
        {
            Warnings.Add("vmov special regs");
            return;
        }
        if (dt is DataType.F16 or DataType.F32)
        {
            SetRepeatMultiplier(2, 2, 2, 2);
        }
        else
        {
            SetRepeatMultiplier(1, 1, 1, 1);
        }
        // an unconditional F16 move copies register bits: move the halves as U16 so that packed integer data (VPCK'd
        // RGBA8 words, the framebuffer colour of native-colour programs) survives. Through unpackHalf2x16/packHalf2x16
        // the words whose halves are NaN/Inf/denormal patterns were canonicalised or flushed (Tearaway's programmable
        // blending moves its packed U8x4 result to o0 this way: noisy, wrongly coloured menu). Not for the internal
        // registers (F16 held as F32 per component) or constants/swizzle constants (values, not bits).
        if (!conditional && dt == DataType.F16 && IsBitRegister(dest.Bank) && IsBitRegister(src1.Bank))
        {
            bool constSwizzle = false;
            for (int k = 0; k < 4; k++)
            {
                if ((mask & (1 << k)) != 0 && src1.Swizzle[k] >= Sw.Zero)
                {
                    constSwizzle = true;
                }
            }

            if (!constSwizzle)
            {
                src1.Type = dest.Type = DataType.UInt16;
            }
        }
        // bit copies (raw F16 moves above, unconditional F32 moves) carry the source words' data types
        bool bitCopy = !conditional && dest.Type is DataType.UInt16 or DataType.F32 && IsBitRegister(dest.Bank) && IsBitRegister(src1.Bank);
        int repeats = (int)i['a'] + 1;
        for (int r = 0; r < repeats; r++)
        {
            // source word types, read before the store (source and destination may overlap)
            List<(int Dest, DataType? Type)>? copied = null;
            if (bitCopy)
            {
                copied = new();
                int dOff = RepeatOffset(dest, r, RepeatMode.Slmsi), sOff = RepeatOffset(src1, r, RepeatMode.Slmsi);
                int per = dest.Type == DataType.UInt16 ? 2 : 1;
                for (int k = 0; k < 4; k++)
                {
                    if ((mask & (1 << k)) != 0)
                    {
                        copied.Add((dest.Num + dOff + k / per, src1.Bank is Bank.Indexed1 or Bank.Indexed2 || src1.Swizzle[k] >= Sw.Zero ? null : WordType(src1.Bank, src1.Num + sOff + (int)src1.Swizzle[k] / per)));
                    }
                }
            }
            Val s1 = Load(src1, mask, RepeatOffset(src1, r, RepeatMode.Slmsi));
            Val result;
            if (conditional)
            {
                Val c = Bind(Load(src0, mask, RepeatOffset(src0, r, RepeatMode.Slmsi)));
                Val s2 = Load(src2, mask, RepeatOffset(src2, r, RepeatMode.Slmsi));
                string zero = c.K switch { 'f' => c.N == 1 ? "0.0" : $"vec{c.N}(0.0)", 'i' => c.N == 1 ? "0" : $"ivec{c.N}(0)", _ => c.N == 1 ? "0u" : $"uvec{c.N}(0u)" };
                string cond;
                if (c.N == 1)
                {
                    cond = cmp switch { 0 => $"({c} == {zero})", 1 => $"({c} != {zero})", 2 => $"({c} < {zero})", _ => $"({c} <= {zero})" };
                }
                else
                {
                    cond = cmp switch { 0 => $"equal({c}, {zero})", 1 => $"notEqual({c}, {zero})", 2 => $"lessThan({c}, {zero})", _ => $"lessThanEqual({c}, {zero})" };
                }
                // select(cond ? src1 : src2) — component-wise via mix for vectors
                if (s1.N == 1)
                {
                    result = new Val($"({cond} ? {s1} : {s2})", s1.K, 1);
                }
                else
                {
                    result = new Val($"mix({s2}, {s1}, {(c.N == s1.N ? cond : $"bvec{s1.N}({cond})")})", s1.K, s1.N);
                }
            }
            else
            {
                result = s1;
            }

            Store(dest, result, mask, RepeatOffset(dest, r, RepeatMode.Slmsi));
            if (copied != null)
            {
                foreach ((int w, DataType? dataType) in copied)
                {
                    SetWordType(dest.Bank, w, dataType ?? dt);
                }
            }
        }
        ResetRepeatMultiplier();
    }

    private static readonly DataType[] s_pckTypes = [DataType.UInt8, DataType.Int8, DataType.O8, DataType.UInt16, DataType.Int16, DataType.F16, DataType.F32, DataType.C10];

    private void Vpck(UsseInst i)
    {
        // "01000pppsnuydercaaaaffftttmmmmbbkkllgggggggoohiijjqqqqqqvwwwwwwx"
        DataType destType = s_pckTypes[i['t']];
        DataType srcType = s_pckTypes[i['f']];
        Operand dest = DecodeDest(3, i['g'], i['b'], i.Bit('d'), false, 7);
        dest.Type = destType;
        uint src1n = i['q'];
        bool src1Dreg = true;
        if (!GxpProgram.IsFloat(srcType))
        {
            src1n = i['v'] | (src1n << 1);
            src1Dreg = false;
        }
        Operand src1 = DecodeSrc12(1, src1n, i['k'], i.Bit('r'), src1Dreg, 7);
        src1.Type = srcType;
        Operand src2 = DecodeSrc12(2, i['w'], i['l'], i.Bit('c'), true, 7);
        if (dest.Bank == Bank.Special || src1.Bank == Bank.Special || src2.Bank == Bank.Special)
        {
            Warnings.Add("vpck special");
            return;
        }
        uint cs0 = i['x'] | (srcType == DataType.F32 ? (i['v'] & 1) << 1 : (i['w'] & 1) << 1);
        src1.Swizzle = [(Sw)cs0, (Sw)i['i'], (Sw)i['j'], (Sw)i['o']];
        int mask = (int)i['m'];
        bool scale = i.Bit('h');
        bool noCycle = (GxpProgram.IsFloat(srcType) && GxpProgram.IsFloat(destType)) || (scale && (srcType == DataType.UInt8 || destType == DataType.UInt8));
        bool useSrc2 = false;
        if (srcType == DataType.F32 && src2.Bank != Bank.Immediate)
        {
            bool same = src1.Num == src2.Num && src1.Bank == src2.Bank;
            bool contiguous = mask is 0b1 or 0b11 or 0b111 or 0b1111;
            bool isDefault = true;
            int cnt = BitOperations.PopCount((uint)mask);
            for (int k = 0; k < cnt; k++)
            {
                if (src1.Swizzle[k] != (Sw)k)
                {
                    isDefault = false;
                }
            }

            if (!isDefault || !same || !contiguous)
            {
                useSrc2 = true;
            }
        }
        if (!noCycle)
        {
            var tmp = (Sw[])src1.Swizzle.Clone();
            bool onlyTwo = srcType == DataType.UInt8 || destType == DataType.UInt8;
            int taken = 0;
            for (int k = 0; k < 4; k++)
            {
                if ((mask & (1 << k)) != 0)
                {
                    src1.Swizzle[k] = onlyTwo && mask == 0b1111 ? tmp[k % 2] : tmp[taken++];
                }
            }
        }
        if (GxpProgram.IsFloat(srcType))
        {
            SetRepeatMultiplier(1, 2, 2, 1);
        }
        else
        {
            SetRepeatMultiplier(1, 1, 1, 1);
        }

        int repeats = (int)i['a'] + 1;
        for (int r = 0; r < repeats; r++)
        {
            int o1 = RepeatOffset(src1, r, RepeatMode.Slmsi);
            Val source;
            if (useSrc2)
            {
                Operand a = src1;
                a.Swizzle = (Sw[])s_default4.Clone();
                Operand b = src2;
                b.Swizzle = (Sw[])s_default4.Clone();
                Val s1 = Bind(Load(a, 0b11, o1));
                Val s2 = Bind(Load(b, 0b11, RepeatOffset(src2, r, RepeatMode.Slmsi)));
                var comps = new List<Val>();
                // an F32 to F32 pack only moves words: their known values follow (a uniform row copied to a register)
                List<ValueSource?>? known = destType == DataType.F32 && s1.Sources is { Length: 2 } && s2.Sources is { Length: 2 } ? [] : null;
                for (int k = 0; k < 4; k++)
                {
                    if ((mask & (1 << k)) == 0)
                    {
                        continue;
                    }

                    Sw sw = src1.Swizzle[k];
                    comps.Add(sw < Sw.Zero ? Comp(sw < Sw.Z ? s1 : s2, (int)sw & 1) : ConstOf(sw, 'f'));
                    known?.Add(sw switch
                    {
                        Sw.X => s1.Sources![0],
                        Sw.Y => s1.Sources![1],
                        Sw.Z => s2.Sources![0],
                        Sw.W => s2.Sources![1],
                        _ => ValueSource.Const(SwizzleConstant(sw)),
                    });
                }
                source = _emitter.Compose(comps, 'f');
                if (known != null)
                {
                    source = source with { Sources = known.ToArray() };
                }
            }
            else
            {
                source = Load(src1, mask, o1);
            }

            if (GxpProgram.IsFloat(destType) && !GxpProgram.IsFloat(srcType))
            {
                source = ToFloat(source, srcType, scale);
            }

            if (!GxpProgram.IsFloat(destType) && GxpProgram.IsFloat(srcType))
            {
                source = ToInt(source, destType, scale);
            }

            Store(dest, source, mask, RepeatOffset(dest, r, RepeatMode.Slmsi));
        }
        ResetRepeatMultiplier();
    }

    /// <summary>Banks whose registers hold raw 32-bit words (a typed move between them is a bit copy).</summary>
    private static bool IsBitRegister(Bank bank) => bank is Bank.Temp or Bank.PrimAttr or Bank.SecAttr or Bank.Output or Bank.Indexed1 or Bank.Indexed2;

    private void Limm(UsseInst i)
    {
        // "11111100sn10deiiiiiipppmmmmm--tt----uuuuuuuvvvvvvvvvvvvvvvvvvvvv"
        uint imm = i['v'] | (i['m'] << 21) | (i['i'] << 26);
        Operand dest = DecodeDest(3, i['u'], i['t'], i.Bit('d'), false, 7);
        dest.Type = DataType.UInt32;
        Store(dest, Literal(imm), 1);
    }
}
