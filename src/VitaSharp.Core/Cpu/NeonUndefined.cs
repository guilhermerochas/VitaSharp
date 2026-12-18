namespace VitaSharp.Core.Cpu;

/// <summary>
/// The Advanced SIMD encodings that are UNDEFINED in every version of the 32-bit architecture (ARM ARM ARMv7-A/R, DDI
/// 0406C, A7.4, A7.7 and the "UNDEFINED" lines of each instruction in A8.8; the same ones in ARMv8, DDI 0487, F6.1):
/// reserved sizes and opcodes, and a quadword register named by an odd D register. No assembler or compiler emits them,
/// for any target, and the Vita's Cortex-A9 takes the undefined instruction exception.
/// <para>
/// The instructions a later architecture gave to encodings the Cortex-A9 leaves undefined (VFMA and VFMS of VFPv4, the
/// AES and SHA instructions, VMAXNM, VRINT, VCVTA and the others of ARMv8, the half-precision ones of ARMv8.2) are NOT
/// here: code built for another CPU can have them. SDIV and UDIV are kept for the same reason.
/// </para>
/// </summary>
internal static class NeonUndefined
{
    private static uint Bit(uint value, int position) => (value >> position) & 1;

    private static uint Bits(uint value, int high, int low) => (value >> low) & ((1u << (high - low + 1)) - 1);

    private static bool OddVd(uint encoding) => Bit(encoding, 12) != 0;

    private static bool OddVn(uint encoding) => Bit(encoding, 16) != 0;

    private static bool OddVm(uint encoding) => Bit(encoding, 0) != 0;

    /// <summary>Whether <paramref name="encoding"/> (ARM form), which the decoder calls <paramref name="op"/>, is undefined.</summary>
    public static bool IsUndefined(Op op, uint encoding) => op switch
    {
        Op.Neon_ThreeSame => ThreeSame(encoding),
        Op.Neon_ThreeDiff => ThreeDifferent(encoding),
        Op.Neon_Scalar => ByScalar(encoding),
        Op.Neon_Shift => Shift(encoding),
        Op.Neon_Misc => Misc(encoding),
        Op.Neon_Imm => ModifiedImmediate(encoding),
        Op.Neon_VdupScalar => Bits(encoding, 18, 16) == 0 || (Bit(encoding, 6) != 0 && OddVd(encoding)),
        Op.Neon_LoadStore => LoadStore(encoding),
        _ => false,
    };

    private static bool ThreeSame(uint encoding)
    {
        bool quad = Bit(encoding, 6) != 0;
        if (quad && (OddVd(encoding) || OddVn(encoding) || OddVm(encoding)))
        {
            return true;
        }

        uint size = Bits(encoding, 21, 20);
        bool unsigned = Bit(encoding, 24) != 0;
        bool second = Bit(encoding, 4) != 0;
        bool subtract = size >= 2; // bit 21: the operation of the floating-point forms, whose size is bit 20
        switch (Bits(encoding, 11, 8))
        {
            case 0x0: // VHADD; VQADD takes every size
            case 0x1: // VRHADD; the bitwise operations use the size as their opcode
            case 0x2: // VHSUB; VQSUB takes every size
                return !second && size == 3;
            case 0x4: // VSHL, VQSHL by a register
            case 0x5: // VRSHL, VQRSHL: every size
                return false;
            case 0x3: // VCGT, VCGE
            case 0x6: // VMAX, VMIN
            case 0x7: // VABD, VABA
                return size == 3;
            case 0x8: // VTST, VCEQ; VADD and VSUB take every size
                return second && size == 3;
            case 0x9: // VMLA, VMLS, VMUL; the polynomial VMUL has 8 bits only
                return size == 3 || (second && unsigned && size != 0);
            case 0xA: // VPMAX, VPMIN
                return size == 3 || quad;
            case 0xB:
                if (second && !unsigned) // VPADD
                {
                    return size == 3 || quad;
                }

                return size is 0 or 3; // VQDMULH, VQRDMULH; VQRDMLAH (ARMv8.1)
            case 0xC:
                if (!second) // SHA1 and SHA256 (ARMv8)
                {
                    return !quad || (unsigned && size == 3);
                }

                return unsigned && size is 0 or 3; // VQRDMLSH (ARMv8.1); VFMA, VFMS (VFPv4)
            case 0xD:
                // VPADD; VMUL with bits 21 and 20 set (with bit 21 alone the reference Cortex-A9 runs it); the rest is defined
                return unsigned && (second ? size == 3 : !subtract && quad);
            case 0xE:
                return second ? !unsigned : !unsigned && subtract; // VACGE, VACGT; VCEQ, VCGE, VCGT
            default:
                return !second && unsigned && quad; // VPMAX, VPMIN; VMAX, VMIN, VRECPS, VRSQRTS, VMAXNM (ARMv8)
        }
    }

    private static bool ThreeDifferent(uint encoding)
    {
        uint size = Bits(encoding, 21, 20);
        bool unsigned = Bit(encoding, 24) != 0;
        switch (Bits(encoding, 11, 8))
        {
            case 0x0: // VADDL
            case 0x2: // VSUBL
            case 0x5: // VABAL
            case 0x7: // VABDL
            case 0x8: // VMLAL
            case 0xA: // VMLSL
            case 0xC: // VMULL
                return OddVd(encoding);
            case 0x1: // VADDW
            case 0x3: // VSUBW
                return OddVd(encoding) || OddVn(encoding);
            case 0x4: // VADDHN, VRADDHN
            case 0x6: // VSUBHN, VRSUBHN
                return OddVn(encoding) || OddVm(encoding);
            case 0x9: // VQDMLAL
            case 0xB: // VQDMLSL
                return unsigned || size == 0 || OddVd(encoding);
            case 0xD: // VQDMULL, which the reference Cortex-A9 also runs with U = 1
                return size == 0 || OddVd(encoding);
            case 0xE: // VMULL of polynomials: 8 bits, 64 bits in ARMv8
                return unsigned || size == 1 || OddVd(encoding);
            default:
                return true;
        }
    }

    private static bool ByScalar(uint encoding)
    {
        if (Bits(encoding, 21, 20) == 0)
        {
            return true;
        }

        bool bit24 = Bit(encoding, 24) != 0; // Q, or U in the long operations
        switch (Bits(encoding, 11, 8))
        {
            case 0x2: // VMLAL
            case 0x6: // VMLSL
            case 0xA: // VMULL
                return OddVd(encoding);
            case 0x3: // VQDMLAL
            case 0x7: // VQDMLSL
            case 0xB: // VQDMULL
                return bit24 || OddVd(encoding);
            default:
                return bit24 && (OddVd(encoding) || OddVn(encoding));
        }
    }

    private static bool Shift(uint encoding)
    {
        uint immediate = Bits(encoding, 21, 16);
        bool unsigned = Bit(encoding, 24) != 0;
        bool is64 = Bit(encoding, 7) != 0;
        bool quad = Bit(encoding, 6) != 0;
        bool oddQuad = quad && (OddVd(encoding) || OddVm(encoding));
        switch (Bits(encoding, 11, 8))
        {
            case 0x0: // VSHR
            case 0x1: // VSRA
            case 0x2: // VRSHR
            case 0x3: // VRSRA
            case 0x5: // VSHL, VSLI
            case 0x7: // VQSHL
                return oddQuad;
            case 0x4: // VSRI
            case 0x6: // VQSHLU
                return !unsigned || oddQuad;
            case 0x8: // VSHRN, VRSHRN, VQSHRUN, VQRSHRUN
            case 0x9: // VQSHRN, VQRSHRN
                return is64 || OddVm(encoding);
            case 0xA: // VSHLL, VMOVL
                return is64 || quad || OddVd(encoding);
            case 0xB:
                return true;
            case 0xC: // VCVT between fixed-point and half precision (ARMv8.2)
            case 0xD:
                return is64 || immediate < 48 || oddQuad;
            default: // VCVT between fixed-point and single precision
                return is64 || immediate < 32 || oddQuad;
        }
    }

    private static bool Misc(uint encoding)
    {
        uint size = Bits(encoding, 19, 18);
        uint operation = Bits(encoding, 10, 7);
        bool quad = Bit(encoding, 6) != 0;
        bool oddVd = OddVd(encoding);
        bool oddVm = OddVm(encoding);
        bool oddQuad = quad && (oddVd || oddVm);
        switch (Bits(encoding, 17, 16))
        {
            case 0:
                return operation switch
                {
                    0 or 1 or 2 => operation + size >= 3 || oddQuad, // VREV64, VREV32, VREV16
                    3 => true,
                    6 or 7 => size != 0 || oddVd || oddVm,           // AES (ARMv8)
                    0xA or 0xB => size != 0 || oddQuad,              // VCNT, VMVN
                    _ => size == 3 || oddQuad,                       // VPADDL, VCLS, VCLZ, VPADAL, VQABS, VQNEG
                };
            case 1:
                if (operation == 5) // SHA1H (ARMv8)
                {
                    return size != 2 || !quad || oddQuad;
                }

                if (operation == 0xD)
                {
                    return true;
                }

                // compares with zero, VABS, VNEG: integer or single precision (half precision in ARMv8.2)
                return oddQuad || (operation < 8 ? size == 3 : size is 0 or 3);
            case 2:
                return Permute(operation, size, quad, oddVd, oddVm);
            default:
                // VRECPE and VRSQRTE of integers; the conversions and estimates (half precision in ARMv8.2)
                return oddQuad || (operation is 8 or 9 ? size != 2 : size is 0 or 3);
        }
    }

    /// <summary>The two registers group with bits 17:16 = 10: swaps, narrowing and widening moves, VRINT.</summary>
    private static bool Permute(uint operation, uint size, bool quad, bool oddVd, bool oddVm)
    {
        bool oddQuad = quad && (oddVd || oddVm);
        switch (operation)
        {
            case 0: // VSWP
                return size != 0 || oddQuad;
            case 1: // VTRN
                return size == 3 || oddQuad;
            case 2: // VUZP
            case 3: // VZIP
                return size == 3 || (!quad && size == 2) || oddQuad;
            case 4: // VMOVN, VQMOVUN
            case 5: // VQMOVN
                return size == 3 || oddVm;
            case 6: // VSHLL by the element size
                return quad || size == 3 || oddVd;
            case 7: // SHA1SU1, SHA256SU0 (ARMv8)
                return size != 2 || oddVd || oddVm;
            case 0xC: // VCVT.F16.F32
                return quad || size != 1 || oddVm;
            case 0xE: // VCVT.F32.F16
                return quad || size != 1 || oddVd;
            default: // VRINT (ARMv8; half precision in ARMv8.2)
                return size is 0 or 3 || oddQuad;
        }
    }

    private static bool ModifiedImmediate(uint encoding)
    {
        bool reservedOpcode = Bits(encoding, 11, 8) == 0xF && Bit(encoding, 5) != 0;
        return reservedOpcode || (Bit(encoding, 6) != 0 && OddVd(encoding));
    }

    private static bool LoadStore(uint encoding)
    {
        bool load = Bit(encoding, 21) != 0;
        if (Bit(encoding, 23) == 0)
        {
            return Bits(encoding, 11, 8) switch
            {
                2 or 6 or 7 or 0xA => false,             // VLD1, VST1
                <= 9 => Bits(encoding, 7, 6) == 3,       // VLD2 to VLD4, VST2 to VST4: no 64-bit elements
                _ => true,
            };
        }

        if (Bits(encoding, 11, 10) != 3)
        {
            return false; // one lane
        }

        // to all lanes: loads only, without 64-bit elements (VLD4 has size 3 for 32 bits aligned to 128)
        return !load || (Bits(encoding, 7, 6) == 3 && (Bits(encoding, 9, 8) != 3 || Bit(encoding, 4) == 0));
    }
}
