using System.Numerics;

namespace VitaSharp.Core.Cpu;

/// <summary>
/// VFP arithmetic as the ARM ARM defines it (DDI 0406C, A2.7: FPUnpack, FPRound, FPProcessNaNs): every FPSCR.RMode,
/// flush to zero on the unrounded exponent, NaN propagation with and without default NaN, and the cumulative exception
/// flags (IOC, DZC, OFC, UFC, IXC, IDC), which it ORs into the fpscr it is given. Integer arithmetic only, so the
/// host's rounding mode does not matter. The handlers (<see cref="Vfp"/>) run the host's floating point in round to
/// nearest, where it gives the same result, and this in the other rounding modes, which the host's operators do not
/// have. They do not keep the flags yet: the FPSCR's cumulative flags are not modelled.
/// </summary>
internal static class VfpExact
{
    public const uint InvalidOperation = 1, DivisionByZero = 1 << 1, Overflow = 1 << 2, Underflow = 1 << 3, Inexact = 1 << 4, InputDenormal = 1 << 7;
    public const uint CumulativeFlags = InvalidOperation | DivisionByZero | Overflow | Underflow | Inexact | InputDenormal;

    /// <summary>FPSCR.RMode (bits 23:22): 0 nearest, 1 toward +infinity, 2 toward -infinity, 3 toward zero.</summary>
    public const uint RoundingMask = 3u << 22;
    private const uint DefaultNan = 1u << 25, FlushToZero = 1u << 24;
    private const int Nearest = 0, TowardPlusInfinity = 1, TowardMinusInfinity = 2;

    /// <summary>The bits of a guarded quotient or sum: more than any result needs, with room for a carry.</summary>
    private const int WorkingBits = 126;

    /// <summary>An IEEE 754 format: exponent and fraction sizes.</summary>
    public readonly record struct Format(int ExponentBits, int FractionBits)
    {
        public static readonly Format Half = new(5, 10), Single = new(8, 23), Double = new(11, 52);

        public int Bias => (1 << (ExponentBits - 1)) - 1;
        public int MaxExponent => (1 << ExponentBits) - 1;
        public ulong SignBit => 1ul << (ExponentBits + FractionBits);
        public ulong QuietBit => 1ul << (FractionBits - 1);
        public ulong Infinity => (ulong)MaxExponent << FractionBits;
        public ulong NanDefault => Infinity | QuietBit;
    }

    private enum Kind
    {
        Zero,
        Finite,
        Infinity,
        QuietNan,
        SignalingNan,
    }

    /// <summary>An unpacked operand: (-1)^Negative * Mantissa * 2^Exponent.</summary>
    private readonly record struct Operand(Kind Kind, bool Negative, ulong Mantissa, int Exponent, ulong Bits)
    {
        public bool IsNan => Kind is Kind.QuietNan or Kind.SignalingNan;
    }

    private static Operand Unpack(Format format, ulong bits, ref uint fpscr)
    {
        bool negative = (bits & format.SignBit) != 0;
        int exponent = (int)(bits >> format.FractionBits) & format.MaxExponent;
        ulong fraction = bits & ((1ul << format.FractionBits) - 1);
        if (exponent == format.MaxExponent)
        {
            Kind special = fraction == 0 ? Kind.Infinity : (fraction & format.QuietBit) != 0 ? Kind.QuietNan : Kind.SignalingNan;
            return new Operand(special, negative, 0, 0, bits);
        }

        int scale = 1 - format.Bias - format.FractionBits;
        if (exponent != 0)
        {
            return new Operand(Kind.Finite, negative, fraction | (1ul << format.FractionBits), exponent - 1 + scale, bits);
        }

        if (fraction != 0 && ((fpscr & FlushToZero) == 0 || format == Format.Half))
        {
            return new Operand(Kind.Finite, negative, fraction, scale, bits);
        }

        if (fraction != 0)
        {
            fpscr |= InputDenormal;
        }

        return new Operand(Kind.Zero, negative, 0, 0, bits);
    }

    private static ulong Zero(Format format, bool negative) => negative ? format.SignBit : 0;

    private static ulong Infinity(Format format, bool negative) => format.Infinity | Zero(format, negative);

    private static ulong Invalid(Format format, ref uint fpscr)
    {
        fpscr |= InvalidOperation;
        return format.NanDefault;
    }

    private static ulong ProcessNan(Format format, Operand operand, ref uint fpscr)
    {
        if (operand.Kind == Kind.SignalingNan)
        {
            fpscr |= InvalidOperation;
        }

        return (fpscr & DefaultNan) != 0 ? format.NanDefault : operand.Bits | format.QuietBit;
    }

    /// <summary>The NaN result of two operands, at least one a NaN: the first signaling one, else the first quiet one.</summary>
    private static ulong ProcessNans(Format format, Operand a, Operand b, ref uint fpscr)
    {
        bool first = a.Kind == Kind.SignalingNan || (b.Kind != Kind.SignalingNan && a.IsNan);
        return ProcessNan(format, first ? a : b, ref fpscr);
    }

    private static int BitLength(UInt128 value) => 128 - (int)UInt128.LeadingZeroCount(value);

    /// <summary>(-1)^negative * (mantissa + a fraction below 1 when <paramref name="sticky"/>) * 2^exponent, rounded.</summary>
    private static ulong Round(Format format, bool negative, UInt128 mantissa, int exponent, bool sticky, int mode, ref uint fpscr)
    {
        int valueExponent = exponent + BitLength(mantissa) - 1;
        int minExponent = 1 - format.Bias;
        bool tiny = valueExponent < minExponent;
        if (tiny && (fpscr & FlushToZero) != 0 && format != Format.Half)
        {
            fpscr |= Underflow; // the exponent before rounding decides, and a flushed result is not inexact
            return Zero(format, negative);
        }

        int shift = Math.Max(valueExponent, minExponent) - format.FractionBits - exponent;
        ulong kept;
        int remainder = 0; // the discarded part against half a unit: 0 none, 1 below, 2 half, 3 above
        if (shift <= 0)
        {
            kept = (ulong)(mantissa << -shift);
        }
        else if (shift >= 128)
        {
            kept = 0;
            remainder = 1;
        }
        else
        {
            kept = (ulong)(mantissa >> shift);
            UInt128 discarded = mantissa - ((UInt128)kept << shift);
            UInt128 half = UInt128.One << (shift - 1);
            remainder = discarded > half || (discarded == half && sticky) ? 3 : discarded == half ? 2 : discarded != 0 || sticky ? 1 : 0;
        }

        if (remainder != 0)
        {
            fpscr |= tiny ? Underflow | Inexact : Inexact;
        }

        bool up = mode switch
        {
            Nearest => remainder == 3 || (remainder == 2 && (kept & 1) != 0),
            TowardPlusInfinity => remainder != 0 && !negative,
            TowardMinusInfinity => remainder != 0 && negative,
            _ => false,
        };
        // the hidden bit and a rounding carry both add into the exponent field
        ulong result = ((ulong)(tiny ? 0 : valueExponent + format.Bias - 1) << format.FractionBits) + kept + (up ? 1ul : 0);
        if (valueExponent > format.Bias || result >= format.Infinity)
        {
            fpscr |= Overflow | Inexact;
            bool toInfinity = mode == Nearest || mode == (negative ? TowardMinusInfinity : TowardPlusInfinity);
            result = toInfinity ? format.Infinity : format.Infinity - 1;
        }

        return result | Zero(format, negative);
    }

    private static int Mode(uint fpscr) => (int)(fpscr >> 22) & 3;

    public static ulong Add(Format format, ulong left, ulong right, ref uint fpscr)
    {
        Operand a = Unpack(format, left, ref fpscr), b = Unpack(format, right, ref fpscr);
        if (a.IsNan || b.IsNan)
        {
            return ProcessNans(format, a, b, ref fpscr);
        }

        if (a.Kind == Kind.Infinity || b.Kind == Kind.Infinity)
        {
            return a.Kind == b.Kind && a.Negative != b.Negative
                ? Invalid(format, ref fpscr)
                : Infinity(format, a.Kind == Kind.Infinity ? a.Negative : b.Negative);
        }

        int mode = Mode(fpscr);
        if (a.Kind == Kind.Zero && b.Kind == Kind.Zero)
        {
            return Zero(format, a.Negative == b.Negative ? a.Negative : mode == TowardMinusInfinity);
        }

        if (a.Kind == Kind.Zero || b.Kind == Kind.Zero)
        {
            Operand other = a.Kind == Kind.Zero ? b : a;
            return Round(format, other.Negative, other.Mantissa, other.Exponent, false, mode, ref fpscr);
        }

        Operand high = a.Exponent >= b.Exponent ? a : b, low = a.Exponent >= b.Exponent ? b : a;
        int align = Math.Min(high.Exponent - low.Exponent, 64);
        int lost = high.Exponent - low.Exponent - align; // bits of the low operand below the working precision
        UInt128 highMantissa = (UInt128)high.Mantissa << align;
        ulong lowMantissa = lost >= 64 ? 0 : low.Mantissa >> lost;
        bool sticky = lost > 0 && (lost >= 64 || lowMantissa << lost != low.Mantissa);
        int exponent = high.Exponent - align;
        if (high.Negative == low.Negative)
        {
            return Round(format, high.Negative, highMantissa + lowMantissa, exponent, sticky, mode, ref fpscr);
        }

        if (highMantissa == lowMantissa && !sticky)
        {
            return Zero(format, mode == TowardMinusInfinity);
        }

        if (highMantissa < lowMantissa)
        {
            return Round(format, low.Negative, lowMantissa - highMantissa, exponent, false, mode, ref fpscr);
        }

        // a lost part of the subtracted operand leaves the difference between this value and the next one
        return Round(format, high.Negative, highMantissa - lowMantissa - (sticky ? 1u : 0u), exponent, sticky, mode, ref fpscr);
    }

    public static ulong Multiply(Format format, ulong left, ulong right, ref uint fpscr)
    {
        Operand a = Unpack(format, left, ref fpscr), b = Unpack(format, right, ref fpscr);
        if (a.IsNan || b.IsNan)
        {
            return ProcessNans(format, a, b, ref fpscr);
        }

        bool negative = a.Negative != b.Negative;
        if (a.Kind == Kind.Infinity || b.Kind == Kind.Infinity)
        {
            return a.Kind == Kind.Zero || b.Kind == Kind.Zero ? Invalid(format, ref fpscr) : Infinity(format, negative);
        }

        return a.Kind == Kind.Zero || b.Kind == Kind.Zero
            ? Zero(format, negative)
            : Round(format, negative, (UInt128)a.Mantissa * b.Mantissa, a.Exponent + b.Exponent, false, Mode(fpscr), ref fpscr);
    }

    public static ulong Divide(Format format, ulong left, ulong right, ref uint fpscr)
    {
        Operand a = Unpack(format, left, ref fpscr), b = Unpack(format, right, ref fpscr);
        if (a.IsNan || b.IsNan)
        {
            return ProcessNans(format, a, b, ref fpscr);
        }

        bool negative = a.Negative != b.Negative;
        if (a.Kind == b.Kind && a.Kind != Kind.Finite)
        {
            return Invalid(format, ref fpscr); // 0 / 0, infinity / infinity
        }

        if (a.Kind == Kind.Infinity || b.Kind == Kind.Zero)
        {
            fpscr |= a.Kind == Kind.Infinity ? 0 : DivisionByZero;
            return Infinity(format, negative);
        }

        if (a.Kind == Kind.Zero || b.Kind == Kind.Infinity)
        {
            return Zero(format, negative);
        }

        int shift = WorkingBits - BitLength(a.Mantissa);
        (UInt128 quotient, UInt128 rest) = UInt128.DivRem((UInt128)a.Mantissa << shift, b.Mantissa);
        return Round(format, negative, quotient, a.Exponent - b.Exponent - shift, rest != 0, Mode(fpscr), ref fpscr);
    }

    public static ulong SquareRoot(Format format, ulong value, ref uint fpscr)
    {
        Operand operand = Unpack(format, value, ref fpscr);
        if (operand.IsNan)
        {
            return ProcessNan(format, operand, ref fpscr);
        }

        if (operand.Kind == Kind.Zero)
        {
            return Zero(format, operand.Negative);
        }

        if (operand.Negative)
        {
            return Invalid(format, ref fpscr);
        }

        if (operand.Kind == Kind.Infinity)
        {
            return format.Infinity;
        }

        int shift = 112 - BitLength(operand.Mantissa);
        shift -= (operand.Exponent - shift) & 1; // the root's exponent is half of an even one
        UInt128 radicand = (UInt128)operand.Mantissa << shift;
        ulong root = (ulong)Math.Sqrt((double)radicand);
        while ((UInt128)root * root > radicand)
        {
            root--;
        }

        while ((UInt128)(root + 1) * (root + 1) <= radicand)
        {
            root++;
        }

        return Round(format, false, root, (operand.Exponent - shift) / 2, (UInt128)root * root != radicand, Mode(fpscr), ref fpscr);
    }

    /// <summary>VMLA, VMLS, VNMLS, VNMLA, VMUL, VNMUL, VADD, VSUB and VDIV (opc1 and op as in the instruction).</summary>
    public static ulong Arithmetic(Format format, uint opc1, bool op, ulong accumulator, ulong left, ulong right, ref uint fpscr)
    {
        switch (opc1)
        {
            case 0:
            case 1:
            {
                ulong product = Multiply(format, left, right, ref fpscr) ^ Zero(format, op);
                return Add(format, accumulator ^ Zero(format, opc1 == 1), product, ref fpscr);
            }
            case 2:
                return Multiply(format, left, right, ref fpscr) ^ Zero(format, op);
            case 3:
                return op ? Subtract(format, left, right, ref fpscr) : Add(format, left, right, ref fpscr);
            default:
                return Divide(format, left, right, ref fpscr);
        }
    }

    /// <summary>left - right: the addition of -right, except that a NaN keeps its sign.</summary>
    private static ulong Subtract(Format format, ulong left, ulong right, ref uint fpscr)
    {
        bool nan = (right & (format.SignBit - 1)) > format.Infinity;
        return Add(format, left, nan ? right : right ^ format.SignBit, ref fpscr);
    }

    /// <summary>VCVT between floating-point formats.</summary>
    public static ulong Convert(Format from, Format to, ulong value, ref uint fpscr)
    {
        Operand operand = Unpack(from, value, ref fpscr);
        if (operand.IsNan)
        {
            ulong nan = ProcessNan(from, operand, ref fpscr);
            ulong fraction = nan & ((1ul << from.FractionBits) - 1);
            int widen = to.FractionBits - from.FractionBits;
            return to.Infinity | (widen >= 0 ? fraction << widen : fraction >> -widen) | Zero(to, (nan & from.SignBit) != 0);
        }

        return operand.Kind switch
        {
            Kind.Infinity => Infinity(to, operand.Negative),
            Kind.Zero => Zero(to, operand.Negative),
            _ => Round(to, operand.Negative, operand.Mantissa, operand.Exponent, false, Mode(fpscr), ref fpscr),
        };
    }

    /// <summary>
    /// VCVT from an integer (fraction bits: 0) or a fixed-point number, rounded by FPSCR.RMode (the VFP's FixedToFP is
    /// FPSCR-controlled; the Cortex-A9 reference rounds both by the mode).
    /// </summary>
    public static ulong FromFixed(Format format, long value, int fractionBits, ref uint fpscr)
    {
        return value == 0
            ? 0
            : Round(format, value < 0, (ulong)Math.Abs(value), -fractionBits, false, Mode(fpscr), ref fpscr);
    }
}
