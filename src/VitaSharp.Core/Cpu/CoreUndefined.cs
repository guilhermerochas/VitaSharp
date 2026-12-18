namespace VitaSharp.Core.Cpu;

/// <summary>
/// The integer (A32, T32) and VFP encodings that are UNDEFINED in every version of the architecture, from the encoding
/// tables and the "UNDEFINED" lines of the ARM ARM ARMv7-A/R (DDI 0406C.d): the Vita's Cortex-A9 takes the undefined
/// instruction exception. The NEON ones are in <see cref="NeonUndefined"/>.
/// <para>
/// Not here, so they keep running: what a later CPU defines (SDIV and UDIV, VFMA, VFNMA, VRINT, VJCVT, the
/// double-precision VCVTB) and what the manual calls UNPREDICTABLE, which a Cortex-A9 may execute (an SPSR access in user
/// mode, LDRD with P = 0 and W = 1, an empty VLDM list), and the privileged registers of VMRS and VMSR.
/// </para>
/// </summary>
internal static class CoreUndefined
{
    private static uint Bit(uint value, int position) => (value >> position) & 1;

    private static uint Bits(uint value, int high, int low) => (value >> low) & ((1u << (high - low + 1)) - 1);

    /// <summary>Whether <paramref name="encoding"/>, which the decoder calls <paramref name="op"/>, is undefined. A 32-bit
    /// Thumb encoding has its first halfword in the high bits; the VFP ones are the same in both instruction sets.</summary>
    public static bool IsUndefined(Op op, uint encoding) => op switch
    {
        Op.A32_Multiply => Bits(encoding, 23, 20) is 5 or 7, // A5.2.5
        Op.A32_SignedMultiplyMedia => SignedMultiplyMedia(Bits(encoding, 22, 20), Bits(encoding, 7, 5)),
        Op.T32_DPModImm => ReservedOpcode(encoding) || Bits(encoding, 24, 21) == 6,
        Op.T32_DPPlainImm => PlainImmediate(Bits(encoding, 24, 20)),
        Op.T32_DPShiftReg => ReservedOpcode(encoding) || ReservedPkh(encoding),
        Op.T32_ShiftReg => NoOnesField(encoding),
        Op.T32_Extend => NoOnesField(encoding) || Bits(encoding, 22, 20) >= 6, // A6.3.12
        Op.T32_Parallel => NoOnesField(encoding) || Bits(encoding, 22, 20) is 3 or 7 || Bits(encoding, 5, 4) == 3, // A6.3.13, A6.3.14
        Op.T32_Misc => NoOnesField(encoding) || (Bits(encoding, 21, 20) >= 2 && Bits(encoding, 5, 4) != 0), // A6.3.15
        Op.T32_Mul => Multiply(encoding),
        Op.T32_LongMul => LongMultiply(Bits(encoding, 22, 20), Bits(encoding, 7, 4)),
        Op.T32_LdSt => LoadStore(encoding),
        Op.Vfp_Arith => Bit(encoding, 23) != 0 && Bits(encoding, 21, 20) == 0 && Bit(encoding, 6) != 0, // VDIV with opc3 = x1 (A7.5)
        Op.Vfp_Other => Bits(encoding, 19, 16) == 9 && (encoding & 0x180) != 0x180, // opc2 = 1001 (A7.5), but VJCVT of ARMv8.3
        Op.Vfp_LdmStm => Bit(encoding, 24) == Bit(encoding, 23) && Bit(encoding, 21) != 0, // VLDM, VSTM: "P == U && W == '1'"
        Op.Vfp_Mov64 => (encoding & 0xD0) != 0x10, // A7.9
        Op.Vfp_MovCoreScalar => ReservedScalar(encoding),
        Op.Vfp_MovScalarCore => ReservedScalar(encoding) || (encoding & 0x00C0_0060) == 0x0080_0000, // no unsigned form of a word
        Op.Vfp_VdupCore => DuplicateCore(encoding),
        _ => false,
    };

    /// <summary>A5.4.4.</summary>
    private static bool SignedMultiplyMedia(uint op1, uint op2) => op1 switch
    {
        0 or 4 => op2 > 3,
        1 or 3 => op2 != 0, // SDIV, UDIV
        5 => op2 is >= 2 and <= 5,
        _ => true,
    };

    /// <summary>The opcodes the Thumb data-processing instructions lack (A6.3.1, A6.3.11); 6 is PKH, with registers only.</summary>
    private static bool ReservedOpcode(uint encoding) => Bits(encoding, 24, 21) is 5 or 7 or 9 or 12 or 15;

    /// <summary>PKHBT and PKHTB: "if S == '1' || T == '1' then UNDEFINED".</summary>
    private static bool ReservedPkh(uint encoding) => Bits(encoding, 24, 21) == 6 && (Bit(encoding, 20) != 0 || Bit(encoding, 4) != 0);

    /// <summary>A6.3.3.</summary>
    private static bool PlainImmediate(uint opcode) =>
        opcode is not (0x00 or 0x04 or 0x0A or 0x0C or 0x10 or 0x12 or 0x14 or 0x16 or 0x18 or 0x1A or 0x1C);

    /// <summary>"If, in the second halfword of the instruction, bits[15:12] != 0b1111, the instruction is UNDEFINED"
    /// (A6.3.12 to A6.3.15).</summary>
    private static bool NoOnesField(uint encoding) => Bits(encoding, 15, 12) != 15;

    /// <summary>A6.3.16.</summary>
    private static bool Multiply(uint encoding)
    {
        uint operation = Bits(encoding, 5, 4);
        return Bits(encoding, 7, 6) != 0 || Bits(encoding, 22, 20) switch
        {
            1 => false, // SMLABB and the others: every combination
            7 => operation != 0, // USADA8
            _ => operation > 1,
        };
    }

    /// <summary>A6.3.17.</summary>
    private static bool LongMultiply(uint op1, uint op2) => op1 switch
    {
        0 or 2 => op2 != 0,
        1 or 3 => op2 != 15, // SDIV, UDIV
        4 => op2 is not (0 or (>= 8 and <= 13)),
        5 => op2 is not (12 or 13),
        6 => op2 is not (0 or 6),
        _ => true,
    };

    /// <summary>A6.3.7 to A6.3.10. A byte or halfword load into the PC is a memory hint, which the decoder takes first;
    /// a store based on the PC keeps running: the reference executes it, though A8.8 calls it UNDEFINED.</summary>
    private static bool LoadStore(uint encoding)
    {
        uint size = Bits(encoding, 22, 21);
        bool literal = Bits(encoding, 19, 16) == 15;
        if (size == 3 || (Bit(encoding, 24) != 0 && size == 2))
        {
            return true;
        }

        if (literal || Bit(encoding, 23) != 0) // a 12-bit offset
        {
            return false;
        }

        return Bit(encoding, 11) != 0
            ? Bit(encoding, 10) == 0 && Bit(encoding, 8) == 0 // P = 0 and W = 0
            : Bits(encoding, 10, 6) != 0; // a register offset
    }

    /// <summary>VMOV between a core register and a scalar, opc1 = 0x and opc2 = 10: neither a byte, a halfword nor a word.</summary>
    private static bool ReservedScalar(uint encoding) => (encoding & 0x0040_0060) == 0x0000_0040;

    /// <summary>VDUP from a core register: B:E = 11, or a Q register named by an odd D register; bit 6 is zero (A7.8).</summary>
    private static bool DuplicateCore(uint encoding) =>
        (encoding & 0x0040_0020) == 0x0040_0020 || (encoding & 0x0021_0000) == 0x0021_0000 || Bit(encoding, 6) != 0;
}
