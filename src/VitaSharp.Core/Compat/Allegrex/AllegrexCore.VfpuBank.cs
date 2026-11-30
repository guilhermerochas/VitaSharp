using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace VitaSharp.Core.Compat.Allegrex;

/// <summary>
/// vadd/vsub/vmul/vdot with the prefixes at rest straight on the VFPU register bank, four lanes in one SIMD operation
/// (as PPSSPP's IR compiles a VFPU op of a whole vector into one Vec4 op and its x64 backend into one SSE instruction).
/// A column vector's lanes are contiguous in the bank and load as one vector; any other lane order gathers. The result
/// is the one <see cref="AllegrexVfpuMath"/> gives lane by lane: the inputs' denormals are zeros in the vector too, and
/// a lane whose result is a NaN or a nonzero value at or below FLT_MIN (the two cases the VFPU's rules change) sends
/// the whole instruction to the lane-by-lane code. The IL tier calls these with the decoded fields as constants, so
/// after inlining only the loads, the operation and the check of that one vector are left.
/// </summary>
public sealed partial class AllegrexCore
{
    private const uint VfpuExponentMask = 0x7F800000;
    private const uint VfpuSignMask = 0x80000000;
    private const uint VfpuMagnitudeMask = 0x7FFFFFFF;

    // vadd/vsub/vmul the vector check sent lane by lane (a NaN or a tiny result): the F8 capture's il tier line
    private long _vfpuLaneByLaneInstructions;

    /// <summary>vadd/vsub/vmul whose result the vector check sent lane by lane (a NaN, or a nonzero result at or below
    /// FLT_MIN), in compiled code and in the block cache.</summary>
    public long VfpuLaneByLaneInstructions => _vfpuLaneByLaneInstructions;

    /// <summary>vadd (0), vsub (1) or vmul (8) of <paramref name="size"/> lanes on the register bank.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void VfpuLanesInBank(uint operation, int size, uint lanesS, uint lanesT, uint lanesD)
    {
        ref uint registers = ref MemoryMarshal.GetArrayDataReference(_vfpr);
        Vector128<uint> s = GatherLanes(ref registers, lanesS, size);
        Vector128<uint> t = GatherLanes(ref registers, lanesT, size);
        Vector128<float> left = FlushDenormalLanes(s).AsSingle();
        Vector128<float> right = FlushDenormalLanes(t).AsSingle();
        Vector128<float> result;
        switch (operation)
        {
            case 0:
                result = left + right;
                break;
            case 1:
                result = left - right;
                break;
            default:
                result = left * right;
                break;
        }

        // lanes past the size hold 0 op 0 = +0, which never asks for the lane-by-lane code
        Vector128<int> magnitude = (result.AsUInt32() & Vector128.Create(VfpuMagnitudeMask)).AsInt32();
        var nan = Vector128.GreaterThan(magnitude, Vector128.Create((int)VfpuExponentMask));
        Vector128<int> tiny = Vector128.GreaterThan(magnitude, Vector128<int>.Zero)
            & Vector128.LessThan(magnitude, Vector128.Create(0x00800001));
        if ((nan | tiny) != Vector128<int>.Zero)
        {
            _vfpuLaneByLaneInstructions++;
            VfpuLanesByLane(ref registers, operation, size, lanesS, lanesT, lanesD);
            return;
        }

        ScatterLanes(ref registers, lanesD, size, result.AsUInt32());
    }

    /// <summary>vdot of <paramref name="size"/> lanes on the register bank into the register at
    /// <paramref name="indexD"/> (lanes past the size are 0).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void VfpuDotInBank(int size, uint lanesS, uint lanesT, uint indexD)
    {
        ref uint registers = ref MemoryMarshal.GetArrayDataReference(_vfpr);
        uint s0 = Lane(ref registers, lanesS, 0);
        uint t0 = Lane(ref registers, lanesT, 0);
        uint s1 = size > 1 ? Lane(ref registers, lanesS, 1) : 0;
        uint t1 = size > 1 ? Lane(ref registers, lanesT, 1) : 0;
        uint s2 = size > 2 ? Lane(ref registers, lanesS, 2) : 0;
        uint t2 = size > 2 ? Lane(ref registers, lanesT, 2) : 0;
        uint s3 = size > 3 ? Lane(ref registers, lanesS, 3) : 0;
        uint t3 = size > 3 ? Lane(ref registers, lanesT, 3) : 0;
        Unsafe.Add(ref registers, (int)(indexD & 0x7F)) = VfpuDot4(s0, s1, s2, s3, t0, t1, t2, t3);
    }

    /// <summary>The lanes of a decoded vector (0 past the size): one load when they are a whole column in order.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<uint> GatherLanes(ref uint registers, uint lanes, int size)
    {
        if (size == 4 && IsWholeColumn(lanes))
        {
            return Vector128.LoadUnsafe(ref registers, lanes & 0x7F);
        }

        uint lane0 = Lane(ref registers, lanes, 0);
        uint lane1 = size > 1 ? Lane(ref registers, lanes, 1) : 0;
        uint lane2 = size > 2 ? Lane(ref registers, lanes, 2) : 0;
        uint lane3 = size > 3 ? Lane(ref registers, lanes, 3) : 0;
        return Vector128.Create(lane0, lane1, lane2, lane3);
    }

    /// <summary>The first <paramref name="size"/> lanes of <paramref name="value"/> into the decoded vector.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ScatterLanes(ref uint registers, uint lanes, int size, Vector128<uint> value)
    {
        if (size == 4 && IsWholeColumn(lanes))
        {
            value.StoreUnsafe(ref registers, lanes & 0x7F);
            return;
        }

        SetLane(ref registers, lanes, 0, value.GetElement(0));
        if (size > 1)
        {
            SetLane(ref registers, lanes, 1, value.GetElement(1));
        }

        if (size > 2)
        {
            SetLane(ref registers, lanes, 2, value.GetElement(2));
        }

        if (size > 3)
        {
            SetLane(ref registers, lanes, 3, value.GetElement(3));
        }
    }

    /// <summary>Four lanes n, n + 1, n + 2, n + 3 with n a multiple of 4: a column vector from its first lane.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsWholeColumn(uint lanes)
    {
        uint first = lanes & 0x7F;
        return (first & 3) == 0 && lanes == (first * 0x01010101u) + 0x03020100u;
    }

    /// <summary><see cref="AllegrexVfpuMath.FlushDenormal"/> of every lane.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<uint> FlushDenormalLanes(Vector128<uint> bits)
    {
        var denormal = Vector128.Equals(bits & Vector128.Create(VfpuExponentMask), Vector128<uint>.Zero);
        return Vector128.ConditionalSelect(denormal, bits & Vector128.Create(VfpuSignMask), bits);
    }

    /// <summary>vadd/vsub/vmul lane by lane (every lane read before any is written: the vectors may overlap), for the
    /// results the vector check sent here.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void VfpuLanesByLane(ref uint v, uint operation, int size, uint lanesS, uint lanesT, uint lanesD)
    {
        uint d0 = LaneResult(operation, Lane(ref v, lanesS, 0), Lane(ref v, lanesT, 0));
        uint d1 = size > 1 ? LaneResult(operation, Lane(ref v, lanesS, 1), Lane(ref v, lanesT, 1)) : 0;
        uint d2 = size > 2 ? LaneResult(operation, Lane(ref v, lanesS, 2), Lane(ref v, lanesT, 2)) : 0;
        uint d3 = size > 3 ? LaneResult(operation, Lane(ref v, lanesS, 3), Lane(ref v, lanesT, 3)) : 0;
        SetLane(ref v, lanesD, 0, d0);
        if (size > 1)
        {
            SetLane(ref v, lanesD, 1, d1);
        }

        if (size > 2)
        {
            SetLane(ref v, lanesD, 2, d2);
        }

        if (size > 3)
        {
            SetLane(ref v, lanesD, 3, d3);
        }
    }
}
