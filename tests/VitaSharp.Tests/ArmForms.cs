using VitaSharp.Core.Cpu;
using Decoder = VitaSharp.Core.Cpu.Decoder;

namespace VitaSharp.Tests;

/// <summary>The instruction set an encoding belongs to (a 16-bit Thumb instruction sets no flags inside an IT block, so
/// it is another form there).</summary>
internal enum ArmSet : byte
{
    Arm, Thumb16, Thumb16InIt, Thumb32
}

/// <summary>An instruction form: what the decoder calls it plus the bits that choose the operation or mode.</summary>
internal readonly record struct ArmForm(ArmSet Set, Op Op, uint Selector)
{
    public override string ToString() => $"{Set} {Op} {Selector:X8}";
}

/// <summary>
/// Every instruction form the emulator's decoder recognises, found by decoding the whole opcode space (not a written
/// list): a new Op or a new combination of operation bits appears here by itself.
/// </summary>
internal static class ArmForms
{
    /// <summary>The bits of an encoding that name registers, immediates or offsets vary inside a form; these are the
    /// others. Throws for an Op it does not know, so an Op added to the decoder has to be described here.</summary>
    public static uint SelectorMask(Op op, uint raw) => op switch
    {
        Op.A32_DPImm or Op.A32_LdStImm or Op.A32_LdmStm or Op.A32_LdmStmUser => 0x01F0_0000,
        Op.A32_DPRegImm or Op.A32_DPRegReg or Op.A32_LdStReg or Op.A32_LdStExtra or Op.A32_DPExceptionReturn => 0x01F0_0060,
        Op.A32_Multiply => 0x00F0_0000,
        Op.A32_HalfMultiply => 0x0060_0060,
        Op.A32_SignedMultiplyMedia or Op.A32_Parallel => 0x0070_00E0,
        Op.A32_SatAddSub => 0x0060_0000,
        Op.A32_Pkh => 0x0000_0040,
        Op.A32_Sat => 0x0040_0040,
        Op.A32_Sat16 or Op.A32_Bfx or Op.A32_Mrs => 0x0040_0000,
        Op.A32_Extend => 0x0070_0000,
        Op.A32_Reverse => 0x0040_0080,
        Op.A32_Exclusive => 0x0070_0000,
        Op.A32_Swp => 0x0040_0000,
        Op.A32_MsrImm or Op.A32_MsrReg => 0x004F_0000,
        Op.A32_Cps => 0x000E_01C0,
        Op.A32_Srs or Op.A32_Rfe => 0x01A0_0000,
        Op.A32_Barrier => 0x0000_00F0,
        Op.A32_Bl or Op.A32_B or Op.A32_BlxImm or Op.A32_BlxReg or Op.A32_Bx or Op.A32_Clz or Op.A32_MovW or Op.A32_MovT or Op.A32_Sel
            or Op.A32_Usad8 or Op.A32_Bfi or Op.A32_Nop or Op.A32_Yield or Op.A32_Svc or Op.A32_Bkpt or Op.A32_Clrex
            or Op.A32_Mrc or Op.A32_Mcr => 0,
        Op.T16_ShiftImm or Op.T16_Imm8 => 0x1800,
        Op.T16_AddSub3 => 0x0600,
        Op.T16_DataProc => 0x03C0,
        Op.T16_LdStReg => 0x0E00,
        Op.T16_LdStImm => 0x1800,
        Op.T16_LdStH or Op.T16_LdStSp or Op.T16_Cbz => 0x0800,
        Op.T16_Extend or Op.T16_Rev => 0x00C0,
        Op.T16_BxBlx or Op.T16_AdjSp => 0x0080,
        Op.T16_Push or Op.T16_Pop => 0x0100,
        Op.T16_Cps => 0x0017,
        Op.T16_BCond => 0x0F00,
        Op.T16_AddHi or Op.T16_CmpHi or Op.T16_MovHi or Op.T16_LdrLit or Op.T16_Adr or Op.T16_AddSpImm or Op.T16_Stm or Op.T16_Ldm
            or Op.T16_B or Op.T16_Svc or Op.T16_Bkpt or Op.T16_Yield or Op.T16_Nop or Op.Thumb_It => 0,
        Op.T32_DPModImm or Op.T32_DPPlainImm => 0x01F0_0000,
        Op.T32_DPShiftReg => 0x01F0_0030,
        Op.T32_ShiftReg or Op.T32_Extend => 0x0070_0000,
        Op.T32_Parallel => 0x0070_0070,
        Op.T32_Misc or Op.T32_Mul => 0x0070_0030,
        Op.T32_LongMul => 0x0070_00F0,
        Op.T32_Msr => 0x0010_0F00,
        Op.T32_Mrs or Op.T32_BxjOrSubsPcLr or Op.T32_ExclusiveWord => 0x0010_0000,
        Op.T32_Tbb => 0x0000_0010,
        Op.T32_LdmStm or Op.T32_LdStDual or Op.T32_Srs or Op.T32_Rfe => 0x01B0_0000,
        Op.T32_ExclusiveOther => 0x0010_00F0,
        // imm12 forms, and the literal forms (Rn = PC), have no P/U/W bits
        Op.T32_LdSt => (raw & 0x0080_0000) != 0 || (raw & 0x000F_0000) == 0x000F_0000 ? 0x01F0_0000u : (raw & 0x800) != 0 ? 0x01F0_0F00u : 0x01F0_0800u,
        Op.T32_Cps => 0x0000_07E0,
        Op.T32_Barrier => 0x0000_00F0,
        Op.T32_BCondW => 0x03C0_0000,
        Op.T32_BW or Op.T32_Bl or Op.T32_BlxImm or Op.T32_Clrex or Op.T32_Nop or Op.T32_Yield or Op.T32_Mrc or Op.T32_Mcr => 0,
        Op.Vfp_Arith => 0x00B0_0140,
        Op.Vfp_MovImm => 0x0000_0100,
        Op.Vfp_Other => 0x000F_0180,
        Op.Vfp_MovCoreSingle => 0x0010_0000,
        Op.Vfp_Vmrs or Op.Vfp_Vmsr => 0x000F_0000,
        Op.Vfp_MovCoreScalar or Op.Vfp_MovScalarCore => 0x00E0_0060,
        Op.Vfp_VdupCore => 0x0060_0020,
        Op.Vfp_Mov64 => 0x0010_0100,
        Op.Vfp_LdrStrArm or Op.Vfp_LdrStrThumb => 0x0090_0100,
        Op.Vfp_LdmStm => 0x01B0_0100,
        Op.Neon_ThreeSame => 0x0130_0F50,
        Op.Neon_ThreeDiff or Op.Neon_Scalar => 0x0130_0F00,
        Op.Neon_Shift => 0x0138_0FC0,
        Op.Neon_Misc => 0x000F_07C0,
        Op.Neon_Imm => 0x0000_0F60,
        Op.Neon_Vext => 0x0000_0040,
        Op.Neon_Vtbl => 0x0000_0340,
        Op.Neon_VdupScalar => 0x000F_0040,
        Op.Neon_LoadStore => (raw & 0x0080_0000) == 0 ? 0x00A0_0FC0u : 0x00A0_0F00u,
        _ => throw new InvalidOperationException($"{op}: describe which bits choose its operation in ArmForms.SelectorMask, so that it is compared with the reference"),
    };

    /// <summary>Gives the should-be-zero / should-be-one fields of <paramref name="encoding"/> the value the architecture
    /// asks for: with any other value the encoding is UNPREDICTABLE.</summary>
    public static uint WithFixedFields(Op op, uint encoding)
    {
        uint opcode = (encoding >> 21) & 0xF;
        return op switch
        {
            Op.A32_Bx or Op.A32_BlxReg => encoding | 0x000F_FF00,
            Op.A32_Clz or Op.A32_Reverse => encoding | 0x000F_0F00,
            Op.A32_Sat16 or Op.A32_Sel or Op.A32_Parallel => encoding | 0x0000_0F00,
            Op.A32_Usad8 when (encoding & 1) != 0 => encoding | 0x0000_F000,
            Op.A32_Extend => encoding & ~0x0000_0300u,
            Op.A32_SatAddSub => encoding & ~0x0000_0F00u,
            Op.A32_DPImm or Op.A32_DPRegImm or Op.A32_DPRegReg when opcode is >= 8 and <= 11 => encoding & ~0x0000_F000u,
            Op.A32_DPImm or Op.A32_DPRegImm or Op.A32_DPRegReg when opcode is 13 or 15 => encoding & ~0x000F_0000u,
            Op.A32_Mrs => (encoding & ~0x0000_0FFFu) | 0x000F_0000,
            Op.A32_MsrImm => encoding | 0x0000_F000,
            Op.A32_MsrReg => (encoding & ~0x0000_0FF0u) | 0x0000_F000,
            Op.A32_Yield => (encoding & ~0x0000_0F00u) | 0x0000_F000,
            Op.A32_Nop when (encoding >> 28) == 0xE => 0xE320_F000,
            Op.A32_Nop => 0xF5D0_F000 | (encoding & 0x000F_0FFF), // PLD
            Op.A32_Barrier => (encoding & ~0x0000_00FFu) | (((encoding >> 4) & 3) + 4) << 4 | 0xF,
            Op.A32_Clrex => 0xF57F_F01F,
            Op.A32_Cps => encoding & ~0x0000_FE3Fu & ((encoding & 0x0002_0000) != 0 ? ~0u : ~0x1Fu) | ((encoding & 0x0002_0000) != 0 ? 0x10u : 0),
            Op.A32_HalfMultiply when ((encoding >> 21) & 3) == 3 || (((encoding >> 21) & 3) == 1 && (encoding & 0x20) != 0) => encoding & ~0x0000_F000u,
            Op.A32_Multiply when ((encoding >> 21) & 7) == 0 => encoding & ~0x0000_F000u,
            Op.A32_LdStExtra when (encoding & 0x0040_0000) == 0 => encoding & ~0x0000_0F00u,
            Op.Vfp_Vmrs or Op.Vfp_Vmsr => encoding & ~0x0000_00EFu,
            Op.Vfp_MovCoreSingle => encoding & ~0x0000_006Fu,
            Op.Vfp_MovCoreScalar or Op.Vfp_MovScalarCore => encoding & ~0x0000_000Fu,
            Op.Vfp_VdupCore => encoding & ~0x0000_004Fu,
            Op.T32_DPShiftReg => encoding & ~0x0000_8000u,
            Op.T32_Mul => encoding & ~0x0000_00C0u,
            Op.T32_Msr => (encoding & ~0x0000_70FFu) | 0x0000_8000,
            Op.T32_Mrs => (encoding & ~0x0000_70FFu) | 0x000F_8000,
            Op.T32_Nop => 0xF3AF_8000,
            Op.T32_Yield => 0xF3AF_8001,
            Op.T32_Clrex => 0xF3BF_8F2F,
            Op.T32_Barrier => 0xF3BF_8F0F | (((encoding >> 4) & 3) + 4) << 4,
            Op.T32_Cps => (encoding & ~0x000F_F800u) | 0x000F_8000,
            Op.T16_BxBlx => encoding & ~7u,
            _ => encoding,
        };
    }

    /// <summary>The decoded instruction at <paramref name="address"/>.</summary>
    public static DecodedInst Decode(ArmSet set, uint encoding, uint address) => set switch
    {
        ArmSet.Arm => Decoder.DecodeArm(encoding, address),
        ArmSet.Thumb32 => Decoder.DecodeThumb32(encoding, address, false, 14),
        _ => Decoder.DecodeThumb16(encoding, address, set == ArmSet.Thumb16InIt, 14),
    };

    /// <summary>
    /// Every form of <paramref name="set"/> with up to <paramref name="perForm"/> encodings of each, the register and
    /// immediate bits random. Undefined encodings (the decoder's Udf) are no form.
    /// </summary>
    public static Dictionary<ArmForm, List<uint>> Enumerate(ArmSet set, int perForm, int seed)
    {
        var random = new Random(seed);
        var forms = new Dictionary<ArmForm, List<uint>>();
        var seen = new Dictionary<ArmForm, int>();
        foreach (uint word in Encodings(set, random))
        {
            uint encoding = word;
            DecodedInst inst = Decode(set, encoding, 0);
            encoding = WithFixedFields(inst.Op, word);
            if (encoding != word)
            {
                inst = Decode(set, encoding, 0);
            }

            if (inst.Op is Op.A32_Udf or Op.T16_Udf or Op.T32_Udf)
            {
                continue;
            }

            var form = new ArmForm(set, inst.Op, inst.Raw & SelectorMask(inst.Op, inst.Raw) & 0x7FFF_FFFF);
            if (!forms.TryGetValue(form, out List<uint>? encodings))
            {
                forms.Add(form, encodings = []);
            }

            // reservoir sampling: each encoding of the form has the same chance to be kept
            int count = seen[form] = seen.GetValueOrDefault(form) + 1;
            if (encodings.Count < perForm)
            {
                encodings.Add(encoding);
            }
            else if (random.Next(count) is int slot && slot < perForm)
            {
                encodings[slot] = encoding;
            }
        }

        return forms;
    }

    private static IEnumerable<uint> Encodings(ArmSet set, Random random)
    {
        if (set is ArmSet.Thumb16 or ArmSet.Thumb16InIt)
        {
            for (uint halfword = 0; halfword < 0xE800; halfword++)
            {
                yield return halfword;
            }

            yield break;
        }

        // the operation bits (27:16 and 11:4) exhaustively, with the other fields random and at the fixed values that
        // some encodings require (15:12 = 1111, 3:0 = 1111)
        uint first = set == ArmSet.Arm ? 0u : 0xE800_0000u >> 16;
        uint last = set == ArmSet.Arm ? 0x1FFFu : 0xFFFFu;
        for (uint high = first; high <= last; high++)
        {
            for (uint middle = 0; middle < 0x100; middle++)
            {
                uint low = (uint)random.Next(0x10000);
                uint rest = (middle << 4) | (low & 0xF);
                // ARM: bit 12 of the counter chooses between cond = AL and the unconditional space
                uint top = set == ArmSet.Arm ? ((high & 0x1000) != 0 ? 0xF000u : 0xE000u) | (high & 0xFFF) : high;
                yield return (top << 16) | rest | (low & 0xF000);
                yield return (top << 16) | rest | 0xF000;
                // even registers (a quadword operand with an odd one is undefined)
                yield return (top << 16) | (rest & ~1u) | 0x8000 | (low & 0x6000);
            }
        }
    }
}
