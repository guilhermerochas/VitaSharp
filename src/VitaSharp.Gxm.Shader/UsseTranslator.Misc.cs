using System.Numerics;

namespace VitaSharp.Core.Gxm.Shader;

public sealed partial class UsseTranslator
{
    // ===================================================================== tests

    private static readonly VOp[] s_testF16 = [VOp.Invalid, VOp.Invalid, VOp.VAdd, VOp.VFrc, VOp.VRcp, VOp.VRsq, VOp.VLog, VOp.VExp, VOp.VDp, VOp.VMin, VOp.VMax, VOp.VDsx, VOp.VDsy, VOp.VMul, VOp.VSub, VOp.Invalid];

    private (VOp op, DataType dt, bool isSub) DecodeTest(uint aluSel, uint aluOp, uint prec)
    {
        if (aluSel == 0)
        {
            return (s_testF16[aluOp], prec == 0 ? DataType.F16 : DataType.F32, aluOp == 14);
        }

        switch (aluSel)
        {
            case 1:
                return aluOp switch
                {
                    6 => (VOp.VAdd, DataType.Int16, false),
                    7 => (VOp.VSub, DataType.Int16, true),
                    8 => (VOp.VMul, DataType.Int16, false),
                    9 => (VOp.VAdd, DataType.UInt16, false),
                    10 => (VOp.VSub, DataType.UInt16, true),
                    11 => (VOp.VMul, DataType.UInt16, false),
                    12 => (VOp.VAdd, DataType.Int32, false),
                    13 => (VOp.VAdd, DataType.UInt32, false),
                    14 => (VOp.VSub, DataType.Int32, true),
                    15 => (VOp.VSub, DataType.UInt32, true),
                    _ => (VOp.Invalid, DataType.Unk, false),
                };
            case 2:
                return aluOp switch
                {
                    0 => (VOp.VAdd, DataType.UInt8, false),
                    1 => (VOp.VSub, DataType.UInt8, true),
                    2 => (VOp.VAdd, DataType.UInt8, false),
                    3 => (VOp.VSub, DataType.UInt8, true),
                    4 => (VOp.VMul, DataType.UInt8, false),
                    5 => (VOp.VMul, DataType.UInt8, false),
                    6 => (VOp.VMul, DataType.UInt8, false),
                    7 => (VOp.VAdd, DataType.UInt8, false),
                    8 => (VOp.VSub, DataType.UInt8, true),
                    _ => (VOp.Invalid, DataType.Unk, false),
                };
            default:
                return aluOp switch
                {
                    0 => (VOp.And, DataType.UInt32, false),
                    1 => (VOp.Or, DataType.UInt32, false),
                    2 => (VOp.Xor, DataType.UInt32, false),
                    3 => (VOp.Shl, DataType.UInt32, false),
                    4 => (VOp.Shr, DataType.UInt32, false),
                    5 => (VOp.Rol, DataType.UInt32, false),
                    7 => (VOp.Asr, DataType.UInt32, false),
                    _ => (VOp.Invalid, DataType.Unk, false),
                };
        }
    }

    /// <summary>Returns a bool/bvec expression for a test (port of vtst_impl); <paramref name="alu"/> is the ALU result the test
    /// compares with zero (the difference for the subtract forms).</summary>
    private Val TestImpl(VOp op, bool isSub, Operand src1, Operand src2, int zeroTest, int signTest, int loadMask) => TestImpl(op, isSub, src1, src2, zeroTest, signTest, loadMask, out _);

    private Val TestImpl(VOp op, bool isSub, Operand src1, Operand src2, int zeroTest, int signTest, int loadMask, out Val alu)
    {
        bool has4 = BitOperations.PopCount((uint)loadMask) == 4;
        Val lhs, rhs;
        DataType dt = src1.Type;
        if (isSub)
        {
            lhs = Load(src1, loadMask);
            rhs = Load(src2, loadMask);
        }
        else
        {
            lhs = op switch
            {
                VOp.VRcp => _emitter.Apply(ShaderOp.Reciprocal, 'f', BitOperations.PopCount((uint)loadMask), Load(src1, loadMask)),
                VOp.VRsq => _emitter.Apply(ShaderOp.InverseSqrt, 'f', BitOperations.PopCount((uint)loadMask), Load(src1, loadMask)),
                VOp.VLog => _emitter.Apply(ShaderOp.Log2, 'f', BitOperations.PopCount((uint)loadMask), Load(src1, loadMask)),
                VOp.VExp => _emitter.Apply(ShaderOp.Exp2, 'f', BitOperations.PopCount((uint)loadMask), Load(src1, loadMask)),
                // A dot-product test reduces the whole vector (the compiler's "w = dot(pos, row3); if (w == 0)" guard
                // before 1/w): loading only the tested channel made it src1.x * src2.x (a wrong clip w and fog).
                _ => DoAluOp(op, src1, src2, op == VOp.VDp ? 0b1111 : loadMask, has4 ? 0b1111 : 0b1),
            };
            rhs = _emitter.Splat(Zero(lhs.K), lhs.N);
        }
        lhs = Bind(lhs);
        if (lhs.K != rhs.K)
        {
            // align kinds (integer tests on float-loaded data)
            rhs = lhs.K == 'f' ? rhs : _emitter.Convert(rhs, lhs.K);
        }
        alu = isSub ? _emitter.Apply(ShaderOp.Subtract, lhs.K, lhs.N, lhs, rhs) : lhs;
        bool eq = zeroTest == 1;
        if (signTest == 3)
        {
            return _emitter.Constant("true", 'b', 1);
        }

        ShaderOp comparison = signTest switch
        {
            0 => eq ? ShaderOp.Equal : ShaderOp.NotEqual,
            1 => eq ? ShaderOp.LessOrEqual : ShaderOp.Less,
            _ => eq ? ShaderOp.GreaterOrEqual : ShaderOp.Greater,
        };
        return Compare(comparison, lhs, rhs);
    }

    /// <summary>A comparison of two values, by component.</summary>
    private Val Compare(ShaderOp comparison, Val left, Val right)
    {
        Val test = _emitter.Apply(comparison, 'b', left.N, left, right);
        return left.N == 1 ? test.As($"({test})") : test;
    }

    private void Vtst(UsseInst i)
    {
        // "01001ppps-oydrceavttiizzmhhhnnbbkkffgggggggwlluuuujjjjjjjqqqqqqq"
        (VOp op, DataType dt, bool isSub) = DecodeTest(i['l'], i['u'], i['a']);
        if (op == VOp.Invalid)
        {
            Unsupported($"vtst op {i['l']}:{i['u']}");
            return;
        }
        uint chan = i['h'];
        if (chan >= 4)
        {
            Warnings.Add("vtst chan_cc");
            return;
        }
        int loadMask = 1 << (int)chan;
        bool dbl = i['l'] == 0;
        int bits = dbl ? 8 : 7;
        Operand src1 = DecodeSrc12(1, i['j'], i['k'], i.Bit('c'), dbl, bits);
        Operand src2 = DecodeSrc12(2, i['q'], i['f'], i.Bit('e'), dbl, bits);
        src1.Type = src2.Type = dt;
        src2.Swizzle = i.Bit('v') && i['l'] == 0 ? S4("XXXX") : (Sw[])s_default4.Clone();
        if (i.Bit('r'))
        {
            src1.Flags |= OpFlags.Neg;
        }

        var pred = Operand.Make(3);
        pred.Bank = Bank.Predicate;
        pred.Num = (int)i['n'];
        Val res = TestImpl(op, isSub, src1, src2, (int)i['z'], (int)i['i'], loadMask, out Val alu);
        Store(pred, res.N == 1 ? res : new Val($"any({res})", 'b', 1), 1);
        // test_wben: the ALU result the test was made on is also written to the destination register (channel chan_cc),
        // in the test's data type. Vita3K ignores this; Skullgirls' sprite programs depend on it: VTST.F16
        // "i0.x * 8.0 < 0" with writeback to r0.x, then FRC/floor of r0.x (as F16) pick the palette ramp column. Without
        // the writeback r0 still held the F32 texel and its low half was read as an F16 (a near constant column).
        if (i.Bit('w'))
        {
            Operand dest = DecodeDest(3, i['g'], i['b'], i.Bit('d'), dbl, bits);
            dest.Type = dt;
            Store(dest, alu, loadMask);
        }
    }

    private void Vtstmsk(UsseInst i)
    {
        // "01111ppps-oydtrcevuuiizzm-aa--bbnnkkfffffffwllgggghhhhhhhjjjjjjj"
        (VOp op, DataType dt, bool isSub) = DecodeTest(i['l'], i['g'], i['e']);
        if (op == VOp.Invalid)
        {
            Unsupported("vtstmsk op");
            return;
        }
        uint maskType = i['a'];
        if (maskType == 3)
        {
            return;
        }

        bool dbl = i['l'] == 0;
        int bits = dbl ? 8 : 7;
        Operand src1 = DecodeSrc12(1, i['h'], i['n'], i.Bit('r'), dbl, bits);
        Operand src2 = DecodeSrc12(2, i['j'], i['k'], i.Bit('c'), dbl, bits);
        Operand dest = DecodeDest(3, i['f'], i['b'], i.Bit('d'), dbl, bits);
        src1.Type = src2.Type = dest.Type = dt;
        src2.Swizzle = i['l'] == 0 && i.Bit('v') ? S4("XXXX") : (Sw[])s_default4.Clone();
        if (i.Bit('t'))
        {
            src1.Flags |= OpFlags.Neg;
        }

        if (!i.Bit('w'))
        {
            Warnings.Add("vtstmsk without write");
            return;
        }
        bool isVdp = op == VOp.VDp;
        bool out4 = i['l'] == 0 && maskType == 2;
        Val res = Bind(TestImpl(op, isSub, src1, src2, (int)i['z'], (int)i['i'], (isVdp || out4) ? 0b1111 : 0b1));
        (Val one, Val zero) = dt switch
        {
            DataType.F16 or DataType.F32 => (Literal(1f), Literal(0f)),
            DataType.Int8 => (Literal(0x7F), Literal(0)),
            DataType.Int16 => (Literal(0x7FFF), Literal(0)),
            DataType.Int32 => (Literal(0x7FFFFFFF), Literal(0)),
            DataType.UInt8 => (Literal(0xFFu), Literal(0u)),
            DataType.UInt16 => (Literal(0xFFFFu), Literal(0u)),
            _ => (Literal(0xFFFFFFFFu), Literal(0u)),
        };
        Val outV = _emitter.Apply(ShaderOp.Select, one.K, res.N, res, _emitter.Splat(one, res.N), _emitter.Splat(zero, res.N));
        Store(dest, outV, out4 ? 0b1111 : 0b1);
    }

    // ===================================================================== bitwise

    private void Vbw(UsseInst i)
    {
        // "01ooopppsnrydecxaaaaittttthhbwkkffggjjjjjjjlllllllmmmmmmmqqqqqqq"
        uint op1 = i['o'];
        bool op2 = i.Bit('b');
        VOp op = op1 switch
        {
            0b010 => op2 ? VOp.Or : VOp.And,
            0b011 => VOp.Xor,
            0b100 => op2 ? VOp.Rol : VOp.Shl,
            0b101 => op2 ? VOp.Asr : VOp.Shr,
            _ => VOp.Invalid,
        };
        if (op == VOp.Invalid)
        {
            Unsupported($"vbw op1 {op1}");
            return;
        }
        Operand src1 = DecodeSrc12(1, i['m'], i['f'], i.Bit('c'), false, 7);
        Operand src2 = DecodeSrc12(2, i['q'], i['g'], i.Bit('x'), false, 7);
        Operand dest = DecodeDest(3, i['j'], i['k'], i.Bit('d'), false, 7);
        DataType dt = i.Bit('w') ? DataType.UInt16 : DataType.UInt32;
        src1.Type = src2.Type = dest.Type = dt;
        SetRepeatMultiplier(1, 1, 1, 1);
        int repeats = (int)i['a'] + 1;
        uint rot = i['t'];
        for (int r = 0; r < repeats; r++)
        {
            Val s2;
            bool immediate = i.Bit('x') && src2.Bank == Bank.Immediate;
            bool copy = false; // OR/XOR with 0 / AND with ~0 on a 32-bit word: a plain move
            if (immediate)
            {
                uint value = i['q'] | (i['l'] << 7) | (i['h'] << 14);
                if (rot > 0)
                {
                    if (dt == DataType.UInt16)
                    {
                        uint rr = rot & 15;
                        ushort t = (ushort)value;
                        value = (ushort)((t << (int)rr) | (t >> (16 - (int)rr)));
                    }
                    else
                    {
                        value = BitOperations.RotateLeft(value, (int)rot);
                    }
                }
                if (i.Bit('i'))
                {
                    value = ~value;
                }

                if (dt == DataType.UInt16)
                {
                    value &= 0xFFFF;
                }

                s2 = Literal(value);
                copy = dt == DataType.UInt32 && (op is VOp.Or or VOp.Xor ? value == 0 : op == VOp.And && value == uint.MaxValue);
            }
            else
            {
                s2 = Bind(Load(src2, 1, RepeatOffset(src2, r, RepeatMode.Slmsi)));
                if (rot != 0)
                {
                    uint rr = dt == DataType.UInt16 ? rot & 15 : rot;
                    uint right = dt == DataType.UInt16 ? 16 - rr : 32 - rr;
                    s2 = Bitwise(ShaderOp.Or, Bitwise(ShaderOp.ShiftLeft, s2, Literal(rr)), Bitwise(ShaderOp.ShiftRight, s2, Literal(right)));
                    if (dt == DataType.UInt16)
                    {
                        s2 = LowHalf(s2);
                    }
                }
                if (i.Bit('i'))
                {
                    Val inverted = Bitwise(ShaderOp.Complement, s2);
                    s2 = dt == DataType.UInt16 ? LowHalf(inverted) : inverted.As($"({inverted})");
                }
            }
            Val a = Load(src1, 1, RepeatOffset(src1, r, RepeatMode.Slmsi));
            Val result = op switch
            {
                VOp.And => Bitwise(ShaderOp.And, a, s2),
                VOp.Or => Bitwise(ShaderOp.Or, a, s2),
                VOp.Xor => Bitwise(ShaderOp.Xor, a, s2),
                VOp.Shl => Bitwise(ShaderOp.ShiftLeft, a, s2),
                VOp.Shr => Bitwise(ShaderOp.ShiftRight, a, s2),
                VOp.Asr => _emitter.Convert(_emitter.Apply(ShaderOp.SignedShiftRight, 'i', 1, a, s2), 'u').As($"uint(int({a}) >> int({s2}))"),
                _ => RotateLeft(a, Bitwise(ShaderOp.And, s2, Literal(31u))),
            };
            int destOff = RepeatOffset(dest, r, RepeatMode.Slmsi);
            Store(dest, result, 1, destOff);
            // keep track of copied SA words (texture state moved to temporaries for SMP, see Smp)
            if (copy && src1.Bank is not (Bank.Indexed1 or Bank.Indexed2))
            {
                SetSaCopy(dest.Bank, dest.Num + destOff, SaWordOf(src1.Bank, src1.Num + RepeatOffset(src1, r, RepeatMode.Slmsi)));
            }
        }
        ResetRepeatMultiplier();
    }

    private Val Bitwise(ShaderOp op, params ReadOnlySpan<Val> args) => _emitter.Apply(op, 'u', 1, args);

    private Val LowHalf(Val value) => Bitwise(ShaderOp.And, value, _emitter.Constant("0xFFFFu", 'u', 0xFFFF));

    /// <param name="count">0 to 31</param>
    private Val RotateLeft(Val value, Val count)
    {
        Val right = Bitwise(ShaderOp.And, Bitwise(ShaderOp.Subtract, Literal(32u), count), Literal(31u));
        return Bitwise(ShaderOp.Or, Bitwise(ShaderOp.ShiftLeft, value, count), Bitwise(ShaderOp.ShiftRight, value, right));
    }

    // ===================================================================== SOP (colour combine)

    private static string BlendOp(int op, string l, string r) => op switch
    {
        0 => $"({l} + {r})",
        1 => $"({l} - {r})",
        2 => $"min({l}, {r})",
        _ => $"max({l}, {r})",
    };

    private void Sop2(UsseInst i)
    {
        // "10000ppcsnaaderbmooofllggghhhittkkjjqqqqqqquvvwwxyzzzzzzzAAAAAAA"
        Operand src1 = DecodeSrc12(1, i['z'], i['k'], i.Bit('r'), false, 7);
        Operand src2 = DecodeSrc12(2, i['A'], i['j'], i.Bit('b'), false, 7);
        Operand dest = DecodeDest(3, i['q'], i['t'], i.Bit('d'), false, 7);
        ColourOperandFormat(ref src1);
        ColourOperandFormat(ref src2);
        ColourOperandFormat(ref dest);
        uint csel1 = i['g'], csel2 = i['h'], asel1 = i['a'], asel2 = i['l'];
        if (csel1 > 4 || csel2 > 4 || asel1 > 2 || asel2 > 2)
        {
            Warnings.Add("sop2 selector");
            return;
        }
        int cop = (int)i['v'], aop = (int)i['w'];
        int repeats = (int)i['o'] + 1;
        for (int r = 0; r < repeats; r++)
        {
            int o1 = RepeatOffset(src1, r, RepeatMode.Slmsi), o2 = RepeatOffset(src2, r, RepeatMode.Slmsi);
            Val c1 = Bind(ToFloat(Load(src1, 0b0111, o1), src1.Type, true));
            Val c2 = Bind(ToFloat(Load(src2, 0b0111, o2), src2.Type, true));
            Val a1 = Bind(ToFloat(Load(src1, 0b1000, o1), src1.Type, true));
            Val a2 = Bind(ToFloat(Load(src2, 0b1000, o2), src2.Type, true));
            string sc1 = c1.E, sa1 = a1.E;
            if (i.Bit('u'))
            {
                sc1 = $"(vec3(1.0) - {c1})";
                sa1 = $"(1.0 - {a1})";
            }
            string CSel(uint s) => s switch
            {
                0 => "vec3(0.0)",
                1 => sc1,
                2 => c2.E,
                3 => $"vec3({sa1})",
                _ => $"vec3({a2})"
            };
            string ASel(uint s) => s switch
            {
                0 => "0.0",
                1 => sa1,
                _ => a2.E
            };
            string fl = CSel(csel1), fr = CSel(csel2), al = ASel(asel1), ar = ASel(asel2);
            if (i.Bit('c'))
            {
                fl = $"(vec3(1.0) - {fl})";
            }

            if (i.Bit('m'))
            {
                fr = $"(vec3(1.0) - {fr})";
            }

            if (i.Bit('f'))
            {
                al = $"(1.0 - {al})";
            }

            if (i.Bit('i'))
            {
                ar = $"(1.0 - {ar})";
            }

            string color = BlendOp(cop, $"({fl} * {sc1})", $"({fr} * {c2})");
            string alpha = BlendOp(aop, $"({al} * {sa1})", $"({ar} * {a2})");
            StoreColour(dest, new Val(color, 'f', 3), 0b0111, RepeatOffset(dest, r, RepeatMode.Slmsi));
            StoreColour(dest, new Val(alpha, 'f', 1), 0b1000, RepeatOffset(dest, r, RepeatMode.Slmsi));
        }
    }

    private void Sop2m(UsseInst i)
    {
        // "10010ppmsnccderbowwwwaalllfff-ttkkgguuuuuuu-------hhhhhhhiiiiiii"
        Operand src1 = DecodeSrc12(1, i['h'], i['k'], i.Bit('r'), false, 7);
        Operand src2 = DecodeSrc12(2, i['i'], i['g'], i.Bit('b'), false, 7);
        Operand dest = DecodeDest(3, i['u'], i['t'], i.Bit('d'), false, 7);
        ColourOperandFormat(ref src1);
        ColourOperandFormat(ref src2);
        ColourOperandFormat(ref dest);
        uint sel1 = i['l'], sel2 = i['f'];
        static string? Sel(uint s, string a, string b) => s switch
        {
            0 => "vec4(0.0)",
            2 => a,
            3 => $"{a}.wwww",
            6 => b,
            7 => $"{b}.wwww",
            _ => null
        };
        Val s1 = Bind(ToFloat(Load(src1, 0b1111), src1.Type, true));
        Val s2 = Bind(ToFloat(Load(src2, 0b1111), src2.Type, true));
        string? op1 = Sel(sel1, s1.E, s2.E);
        string? op2 = Sel(sel2, s1.E, s2.E);
        if (op1 == null || op2 == null)
        {
            Warnings.Add("sop2m selector");
            return;
        }
        if (i.Bit('m'))
        {
            op1 = $"(vec4(1.0) - {op1})";
        }

        if (i.Bit('o'))
        {
            op2 = $"(vec4(1.0) - {op2})";
        }

        string t1 = Bind(new Val($"({op1} * {s1})", 'f', 4)).E, t2 = Bind(new Val($"({op2} * {s2})", 'f', 4)).E;
        int cop = (int)i['c'], aop = (int)i['a'];
        string res = Bind(new Val(BlendOp(cop, t1, t2), 'f', 4)).E;
        int wmask = (int)i['w'];
        wmask = ((wmask & 0b1110) >> 1) | ((wmask & 1) << 3);
        if ((wmask & 0b1000) != 0)
        {
            Line($"{res}.w = {BlendOp(aop, $"{t1}.w", $"{t2}.w")};");
        }

        // Store takes the value's components in order for the written ones: a mask with a gap or without x passes only
        // those (the text program of Front Wars writes alpha alone; with the whole vector its alpha got the red result).
        // A mask from x on (x, xy, xyz, xyzw: the RGB-only SOP2M of other titles) takes the same components either way.
        Val written = new(res, 'f', 4);
        bool fromX = (wmask & (wmask + 1)) == 0;
        if (wmask != 0 && !fromX)
        {
            var parts = new List<string>();
            for (int c = 0; c < 4; c++)
            {
                if ((wmask & (1 << c)) != 0)
                {
                    parts.Add($"{res}.{"xyzw"[c]}");
                }
            }

            written = parts.Count == 1 ? new Val(parts[0], 'f', 1) : new Val($"vec{parts.Count}({string.Join(", ", parts)})", 'f', parts.Count);
        }

        StoreColour(dest, written, wmask);
    }

    private void Sop3(UsseInst i)
    {
        // "10001ppcsnooderbmallfgghhhiiikttjjqquuuuuuuvvvvvvvwwwwwwwxxxxxxx"
        Operand src0 = DecodeSrc0(0, i['v'], i['k'], false, false, 7);
        Operand src1 = DecodeSrc12(1, i['w'], i['j'], i.Bit('r'), false, 7);
        Operand src2 = DecodeSrc12(2, i['x'], i['q'], i.Bit('b'), false, 7);
        Operand dest = DecodeDest(3, i['u'], i['t'], i.Bit('d'), false, 7);
        ColourOperandFormat(ref src0);
        ColourOperandFormat(ref src1);
        ColourOperandFormat(ref src2);
        ColourOperandFormat(ref dest);
        if (i.Bit('f'))
        {
            Warnings.Add("sop3 dmod");
            return;
        }
        uint csel1 = i['h'], csel2 = i['i'], asel1 = i['l'];
        Val c0 = Bind(ToFloat(Load(src0, 0b0111), src0.Type, true));
        Val c1 = Bind(ToFloat(Load(src1, 0b0111), src1.Type, true));
        Val c2 = Bind(ToFloat(Load(src2, 0b0111), src2.Type, true));
        Val a0 = Bind(ToFloat(Load(src0, 0b1000), src0.Type, true));
        Val a1 = Bind(ToFloat(Load(src1, 0b1000), src1.Type, true));
        Val a2 = Bind(ToFloat(Load(src2, 0b1000), src2.Type, true));
        string? CSel(uint s) => s switch
        {
            0 => "vec3(0.0)",
            2 => c1.E,
            3 => $"vec3({a1})",
            4 => c0.E,
            5 => $"vec3({a0})",
            6 => c2.E,
            7 => $"vec3({a2})",
            _ => null
        };
        string ASel1(uint s) => s switch
        {
            0 => "0.0",
            1 => a0.E,
            2 => a1.E,
            _ => a2.E
        };
        string? ASel2(uint s) => s switch
        {
            0 => "0.0",
            2 or 3 => a1.E,
            4 or 5 => a0.E,
            6 or 7 => a2.E,
            _ => null
        };
        string? fl = CSel(csel1);
        string? fr = CSel(csel2);
        string al = ASel1(asel1);
        string? ar = ASel2(csel2);
        if (fl == null || fr == null || ar == null)
        {
            Warnings.Add("sop3 selector");
            return;
        }
        if (i.Bit('c'))
        {
            fl = $"(vec3(1.0) - {fl})";
        }

        if (i.Bit('m'))
        {
            fr = $"(vec3(1.0) - {fr})";
            ar = $"(1.0 - {ar})";
        }
        if (i.Bit('a'))
        {
            al = $"(1.0 - {al})";
        }

        int cop = (int)i['o'], aop = (int)i['g'];
        string color = cop == 0 ? $"(({fl} * {c1}) + ({fr} * {c2}))" : $"(({fl} * {c1}) - ({fr} * {c2}))";
        string alpha = aop == 0 ? $"(({al} * {a1}) + ({ar} * {a2}))" : $"(({al} * {a1}) - ({ar} * {a2}))";
        StoreColour(dest, new Val(color, 'f', 3), 0b0111);
        StoreColour(dest, new Val(alpha, 'f', 1), 0b1000);
    }

    // ===================================================================== integer multiply-add

    private void I8mad(UsseInst i)
    {
        // "10011ppcsneedarbmtttuolfghijkqvvwwxxyyyyyyyzzzzzzzAAAAAAABBBBBBB"
        Operand src0 = DecodeSrc0(0, i['z'], i['q'], false, false, 7);
        Operand src1 = DecodeSrc12(1, i['A'], i['w'], i.Bit('r'), false, 7);
        Operand src2 = DecodeSrc12(2, i['B'], i['x'], i.Bit('b'), false, 7);
        Operand dest = DecodeDest(3, i['y'], i['v'], i.Bit('d'), false, 7);
        src0.Type = src1.Type = src2.Type = dest.Type = DataType.UInt8;
        if (i.Bit('i'))
        {
            src1.Swizzle = S4("WWWW");
        }

        if (i.Bit('j'))
        {
            src2.Swizzle = S4("WWWW");
        }

        int repeats = (int)i['t'] + 1;
        for (int r = 0; r < repeats; r++)
        {
            Val m1 = Load(src1, 0b1111, RepeatOffset(src1, r, RepeatMode.Slmsi));
            Val m2 = Load(src2, 0b1111, RepeatOffset(src2, r, RepeatMode.Slmsi));
            Val add = Load(src0, 0b1111, RepeatOffset(src0, r, RepeatMode.Slmsi));
            Val product = _emitter.Apply(ShaderOp.Multiply, 'u', 4, m1, m2);
            Val result = i.Bit('k')
                ? _emitter.Apply(ShaderOp.Subtract, 'u', 4, product, add).As($"({m1} * {m2} - {add})")
                : _emitter.Apply(ShaderOp.MultiplyAdd, 'u', 4, m1, m2, add);
            Store(dest, result, 0b1111, RepeatOffset(dest, r, RepeatMode.Slmsi));
        }
    }

    private void I16mad(UsseInst i)
    {
        // "10100ppasnredbck-tttmmffoolhhgiijjqquuuuuuuvvvvvvvwwwwwwwxxxxxxx"
        uint mode = i['m'];
        DataType dt = mode <= 1 ? DataType.UInt16 : DataType.Int16;
        bool signed = mode >= 2;
        Operand dest = DecodeDest(3, i['u'], i['i'], i.Bit('d'), false, 7);
        Operand src0 = DecodeSrc0(0, i['v'], i['g'], false, false, 7);
        Operand src1 = DecodeSrc12(1, i['w'], i['j'], i.Bit('c'), false, 7);
        Operand src2 = DecodeSrc12(2, i['x'], i['q'], i.Bit('k'), false, 7);
        dest.Type = src0.Type = src1.Type = src2.Type = dt;
        int m1 = 1, m2 = 1;
        if (i['o'] != 0)
        {
            if (i['o'] == 1)
            {
                src1.Type = signed ? DataType.Int8 : DataType.UInt8;
            }

            if (i.Bit('e'))
            {
                m1 = 0b10;
            }
        }
        if (i['f'] != 0)
        {
            if (i['f'] == 1)
            {
                src2.Type = signed ? DataType.Int8 : DataType.UInt8;
            }

            if (i.Bit('l'))
            {
                m2 = 0b10;
            }
        }
        int repeats = (int)i['t'] + 1;
        for (int r = 0; r < repeats; r++)
        {
            Val a = Load(src0, 1, RepeatOffset(src0, r, RepeatMode.Slmsi));
            Val b = Load(src1, m1, RepeatOffset(src1, r, RepeatMode.Slmsi));
            Val c = Load(src2, m2, RepeatOffset(src2, r, RepeatMode.Slmsi));
            Store(dest, MultiplyAddIntegers(a, b, c, signed), 1, RepeatOffset(dest, r, RepeatMode.Slmsi));
        }
    }

    private void I32mad(UsseInst i)
    {
        // "10101pps-nrcdeba0tttif00yy000kgghhjjlllllllmmmmmmmoooooooqqqqqqq"
        bool signed = i.Bit('i');
        Operand dest = DecodeDest(3, i['l'], i['g'], i.Bit('d'), false, 7);
        Operand src0 = DecodeSrc0(0, i['m'], i['k'], false, false, 7);
        Operand src1 = DecodeSrc12(1, i['o'], i['h'], i.Bit('b'), false, 7);
        Operand src2 = DecodeSrc12(2, i['q'], i['j'], i.Bit('a'), false, 7);
        DataType dt32 = signed ? DataType.Int32 : DataType.UInt32;
        DataType dt16 = signed ? DataType.Int16 : DataType.UInt16;
        dest.Type = dt32;
        src0.Type = dt16;
        src1.Type = dt16;
        src2.Type = i['y'] == 2 ? dt32 : dt16;
        int m0 = i.Bit('s') ? 0b10 : 1, m1 = i.Bit('r') ? 0b10 : 1, m2 = i['y'] != 2 && i.Bit('c') ? 0b10 : 1;
        SetRepeatMultiplier(1, 1, 1, 1);
        int repeats = (int)i['t'] + 1;
        for (int r = 0; r < repeats; r++)
        {
            Val a = Load(src0, m0, RepeatOffset(src0, r, RepeatMode.Slmsi));
            Val b = Load(src1, m1, RepeatOffset(src1, r, RepeatMode.Slmsi));
            Val c = Load(src2, m2, RepeatOffset(src2, r, RepeatMode.Slmsi));
            Store(dest, MultiplyAddIntegers(a, b, c, signed), 1, RepeatOffset(dest, r, RepeatMode.Slmsi));
        }
        ResetRepeatMultiplier();
    }

    /// <summary>a * b + c in 32 bits, what is past them dropped.</summary>
    private Val MultiplyAddIntegers(Val a, Val b, Val c, bool signed)
    {
        char kind = signed ? 'i' : 'u';
        return _emitter.Apply(ShaderOp.MultiplyAdd, kind, 1, _emitter.Convert(a, kind), _emitter.Convert(b, kind), _emitter.Convert(c, kind));
    }

    private void I32mad2(UsseInst i)
    {
        // "11010ppp-nssdercbooo00iga0000kttffhhjjjjjjjlllllllmmmmmmmqqqqqqq"
        bool signed = i.Bit('i');
        Operand dest = DecodeDest(3, i['j'], i['t'], i.Bit('d'), false, 7);
        Operand src0 = DecodeSrc0(0, i['l'], i['k'], i.Bit('b'), false, 7);
        Operand src1 = DecodeSrc12(1, i['m'], i['f'], i.Bit('r'), false, 7);
        Operand src2 = DecodeSrc12(2, i['q'], i['h'], i.Bit('c'), false, 7);
        DataType dt = signed ? DataType.Int32 : DataType.UInt32;
        dest.Type = src0.Type = src1.Type = src2.Type = dt;
        if (i.Bit('g'))
        {
            src1.Flags |= OpFlags.Neg;
        }

        if (i.Bit('a'))
        {
            src2.Flags |= OpFlags.Neg;
        }

        SetRepeatMultiplier(1, 1, 1, 1);
        int repeats = (int)i['o'] + 1;
        for (int r = 0; r < repeats; r++)
        {
            Val a = Load(src0, 1, RepeatOffset(src0, r, RepeatMode.Slmsi));
            Val b = Load(src1, 1, RepeatOffset(src1, r, RepeatMode.Slmsi));
            Val c = Load(src2, 1, RepeatOffset(src2, r, RepeatMode.Slmsi));
            // 32-bit x 16-bit + 32-bit: only the low half of src1 takes part. Shaders pack 16-bit coordinates into
            // registers whose upper half still holds unrelated bits and use them directly as src1 (row index * stride),
            // while src0 carries full 32-bit values (pixel index * bytes per pixel).
            Val b16 = signed ? _emitter.Apply(ShaderOp.ExtractBits, 'i', 1, _emitter.Convert(b, 'i'), Literal(0), Literal(16)) : LowHalf(b);
            Val res = i['s'] == 0 ? _emitter.Apply(ShaderOp.MultiplyAdd, a.K, 1, a, b16, c) : c;
            Store(dest, res, 1, RepeatOffset(dest, r, RepeatMode.Slmsi));
        }
        ResetRepeatMultiplier();
    }

    // ===================================================================== special

    private void Depthf(UsseInst i)
    {
        // "11111011s-11recb----npp---tffa--kkddggggggghhhhhhhiiiiiiijjjjjjj"
        Operand src0 = DecodeSrc0(0, i['h'], i['a'], i.Bit('r'), true, 7);
        // the depth feedback goes to the pixel's depth test: a vertex program has no fragment depth, nothing happens
        if (_program.IsVertex)
        {
            Warnings.Add("DEPTHF in a vertex program (ignored)");
            return;
        }
        UsesFragDepth = true;
        _emitter.Assign(_emitter.BuiltIn(ShaderBuiltIn.FragDepth), Load(src0, 1));
    }

    private void Smlsi(UsseInst i)
    {
        // "11111010--01-n--ttttppppssssdrcieeeeeeeeaaaaaaaabbbbbbbbffffffff"
        void Parse(int idx, bool mode, uint value)
        {
            if (mode)
            {
                for (int k = 0; k < 4; k++)
                {
                    _repeatIncrease[idx, k] = (int)((value >> (2 * k)) & 3);
                }
            }
            else
            {
                for (int k = 0; k < 17; k++)
                {
                    _repeatIncrease[idx, k] = k * (sbyte)(byte)value;
                }
            }
        }
        Parse(3, i.Bit('d'), i['e']);
        Parse(0, i.Bit('r'), i['a']);
        Parse(1, i.Bit('c'), i['b']);
        Parse(2, i.Bit('i'), i['f']);
    }

    private void Smbo(UsseInst i)
    {
        // "11111011--01-n--ddddddddddddssssssssssssrrrrrrrrrrrrcccccccccccc"
        void Parse(int idx, uint off)
        {
            for (int k = 0; k < 17; k++)
            {
                _repeatIncrease[idx, k] = k + (int)off;
            }
        }
        Parse(3, i['d']);
        Parse(0, i['s']);
        Parse(1, i['r']);
        Parse(2, i['c']);
    }
}
