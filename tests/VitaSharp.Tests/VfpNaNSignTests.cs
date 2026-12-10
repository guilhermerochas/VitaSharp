using System.Runtime.InteropServices;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Backends;
using VitaSharp.Core.Cpu.Native;
using VitaSharp.Core.Memory;
using Xunit;
using Xunit.Abstractions;

namespace VitaSharp.Tests;

/// <summary>
/// The NaN a VFP multiply-accumulate returns, sign included, in every backend. The ARM ARM (A8.8.337 VMLA/VMLS,
/// A8.8.346 VNMLA/VNMLS/VNMUL) negates before it adds: VMLS = FPAdd(d, FPNeg(n*m)), VNMLS = FPAdd(FPNeg(d), n*m),
/// VNMLA = FPAdd(FPNeg(d), FPNeg(n*m)), VNMUL = FPNeg(n*m); FPNeg flips the sign of a NaN too, and FPProcessNaNs picks
/// the first signalling NaN, else the first quiet one, in operand order. The handler wrote "-acc + product": in the IL
/// backend's DynamicMethod (the instruction a constant, the handler inlined and optimized) RyuJIT turns "-a + b" into
/// "b - a", and x86's subss returns the NaN operand as it is, so vnmls.f32 s31, s29, s27 with d = 0xFFC450B4 gave
/// 0xFFC450B4 instead of 0x7FC450B4 (NativeJitTests.EveryFormMatchesTheReferenceInEveryFpMode, Arm EE5EFAAD [ieee] il).
/// The interpreter did the same once tiered compilation optimized the handler, so the reference test failed only when
/// the interpreter was still at tier 0 (6 of 8 runs). Each case runs in the interpreter, the IL code and the x64 code.
/// </summary>
[Collection("guest")]
public sealed unsafe class VfpNaNSignTests(GuestMemoryFixture fx, ITestOutputHelper output)
{
    private const uint CodeBase = 0x0010_0000;
    private const uint Svc = 0xEF000000;
    private const uint Ieee = 0x0000_0000;
    private const uint DefaultNaN = 0x0200_0000;
    private const uint FlushToZero = 0x0100_0000;
    private const uint One = 0x3F80_0000;
    private const uint Infinity = 0x7F80_0000;
    private const uint NegInfinity = 0xFF80_0000;
    private const ulong InfinityD = 0x7FF0_0000_0000_0000;
    private const ulong NegInfinityD = 0xFFF0_0000_0000_0000;
    private const uint QuietA = 0x7FC4_50B4;
    private const uint NegQuietA = 0xFFC4_50B4;
    private const uint SignallingA = 0x7F84_50B4;
    private const uint QuietB = 0x7FC1_1111;
    private const uint NegQuietB = 0xFFC1_1111;
    private const ulong OneD = 0x3FF0_0000_0000_0000;
    private const ulong QuietAD = 0x7FF8_450B_4C9B_B1C8;
    private const ulong NegQuietAD = 0xFFF8_450B_4C9B_B1C8;
    private const ulong QuietBD = 0x7FF8_1111_1111_1111;
    private const ulong NegQuietBD = 0xFFF8_1111_1111_1111;

    /// <summary>Instruction (s2, s0, s1), FPSCR, s0, s1, s2, expected s2 (s0 and s1 are D0, s2 the low half of D1).</summary>
    public static readonly TheoryData<uint, uint, uint, uint, uint, uint, string> SingleCases = new()
    {
        { 0xEE101A20, Ieee, One, One, NegQuietA, QuietA, "vnmls: -(-NaN) + 1 (the reference test's case)" },
        { 0xEE101A20, Ieee, One, One, QuietA, NegQuietA, "vnmls: -NaN + 1" },
        { 0xEE101A20, Ieee, One, One, SignallingA, NegQuietA, "vnmls: -sNaN + 1, quieted" },
        { 0xEE101A20, Ieee, QuietB, One, QuietA, NegQuietA, "vnmls: -NaN + NaN, the accumulator first" },
        { 0xEE101A20, Ieee, QuietB, One, One, QuietB, "vnmls: -1 + NaN" },
        { 0xEE101A20, FlushToZero, One, One, NegQuietA, QuietA, "vnmls under FZ: -(-NaN) + 1" },
        { 0xEE101A20, DefaultNaN, One, One, NegQuietA, 0x7FC00000, "vnmls under DN: the default NaN" },
        { 0xEE101A60, Ieee, One, One, NegQuietA, QuietA, "vnmla: -(-NaN) - 1" },
        { 0xEE101A60, Ieee, QuietB, One, One, NegQuietB, "vnmla: -1 - NaN" },
        { 0xEE101A60, Ieee, QuietB, One, QuietA, NegQuietA, "vnmla: -NaN - NaN, the accumulator first" },
        { 0xEE001A60, Ieee, QuietB, One, One, NegQuietB, "vmls: 1 - NaN negates the product's NaN" },
        { 0xEE001A60, Ieee, QuietB, One, QuietA, QuietA, "vmls: NaN - NaN, the accumulator first" },
        { 0xEE001A20, Ieee, QuietB, One, One, QuietB, "vmla: 1 + NaN" },
        { 0xEE001A20, Ieee, QuietB, One, QuietA, QuietA, "vmla: NaN + NaN, the accumulator first" },
        { 0xEE001A20, Ieee, One, One, SignallingA, QuietA, "vmla: sNaN + 1, quieted" },
        { 0xEE201A60, Ieee, QuietB, One, One, NegQuietB, "vnmul: -(NaN * 1)" },
        { 0xEE201A60, DefaultNaN, QuietB, One, One, 0xFFC00000, "vnmul under DN: the negated default NaN" },
        { 0xEE201A20, Ieee, QuietB, QuietA, One, QuietB, "vmul: NaN * NaN, the first operand" },
        { 0xEE301A60, Ieee, One, QuietB, One, QuietB, "vsub: 1 - NaN keeps the NaN's sign" },
        { 0xEE301A60, Ieee, QuietA, QuietB, One, QuietA, "vsub: NaN - NaN, the first operand" },
        { 0xEE301A20, Ieee, QuietA, QuietB, One, QuietA, "vadd: NaN + NaN, the first operand" },
        { 0xEEB11A40, Ieee, QuietA, One, One, NegQuietA, "vneg: -NaN flips the sign bit (VNEG is FPNeg)" },
        { 0xEE001A20, Ieee, NegInfinity, 0, One, 0x7FC00000, "vmla: 1 + (-inf * 0), the product's default NaN" },
        { 0xEE001A60, Ieee, NegInfinity, 0, One, 0xFFC00000, "vmls: 1 - (-inf * 0) negates the default NaN" },
        { 0xEE101A20, Ieee, NegInfinity, 0, One, 0x7FC00000, "vnmls: -1 + (-inf * 0), the product's default NaN" },
        { 0xEE101A60, Ieee, NegInfinity, 0, One, 0xFFC00000, "vnmla: -1 - (-inf * 0) (the reference test's EE14CAC6)" },
        { 0xEE101A60, FlushToZero, 0, NegInfinity, One, 0xFFC00000, "vnmla under FZ: -1 - (0 * -inf)" },
        { 0xEE001A20, DefaultNaN, NegInfinity, 0, One, 0x7FC00000, "vmla under DN: the default NaN" },
        { 0xEE201A20, Ieee, NegInfinity, 0, One, 0x7FC00000, "vmul: -inf * 0, the default NaN" },
        { 0xEE201A20, FlushToZero, 0x00000001, NegInfinity, One, 0x7FC00000, "vmul under FZ: denormal (flushed) * -inf" },
        { 0xEE201A60, Ieee, NegInfinity, 0, One, 0xFFC00000, "vnmul: -(-inf * 0) negates the default NaN" },
        { 0xEE201A20, DefaultNaN, NegInfinity, 0, One, 0x7FC00000, "vmul under DN: the default NaN" },
        { 0xEE301A20, Ieee, Infinity, NegInfinity, One, 0x7FC00000, "vadd: inf + -inf, the default NaN (FPAdd)" },
        { 0xEE301A60, Ieee, Infinity, Infinity, One, 0x7FC00000, "vsub: inf - inf, the default NaN (FPSub)" },
        { 0xEE301A60, FlushToZero, NegInfinity, NegInfinity, One, 0x7FC00000, "vsub under FZ: -inf - -inf" },
        { 0xEE001A20, Ieee, Infinity, One, NegInfinity, 0x7FC00000, "vmla: -inf + inf * 1, the sum's default NaN" },
        { 0xEE001A60, Ieee, Infinity, One, Infinity, 0x7FC00000, "vmls: inf - inf * 1, the sum's default NaN" },
        { 0xEE101A20, Ieee, Infinity, One, Infinity, 0x7FC00000, "vnmls: -inf + inf * 1, the sum's default NaN" },
        { 0xEE101A60, Ieee, Infinity, One, NegInfinity, 0x7FC00000, "vnmla: inf - inf * 1, the sum's default NaN" },
        { 0xEE001A20, Ieee, 0x7F000000, 0x7F000000, NegInfinity, 0x7FC00000, "vmla: -inf + an overflowing product" },
    };

    /// <summary>Instruction (d2, d0, d1), FPSCR, d0, d1, d2, expected d2.</summary>
    public static readonly TheoryData<uint, uint, ulong, ulong, ulong, ulong, string> DoubleCases = new()
    {
        { 0xEE102B01, Ieee, OneD, OneD, NegQuietAD, QuietAD, "vnmls.f64: -(-NaN) + 1" },
        { 0xEE102B01, Ieee, QuietBD, OneD, OneD, QuietBD, "vnmls.f64: -1 + NaN" },
        { 0xEE102B41, Ieee, OneD, OneD, NegQuietAD, QuietAD, "vnmla.f64: -(-NaN) - 1" },
        { 0xEE102B41, Ieee, QuietBD, OneD, OneD, NegQuietBD, "vnmla.f64: -1 - NaN" },
        { 0xEE002B41, Ieee, QuietBD, OneD, OneD, NegQuietBD, "vmls.f64: 1 - NaN negates the product's NaN" },
        { 0xEE002B41, Ieee, QuietBD, OneD, QuietAD, QuietAD, "vmls.f64: NaN - NaN, the accumulator first" },
        { 0xEE002B01, Ieee, QuietBD, OneD, QuietAD, QuietAD, "vmla.f64: NaN + NaN, the accumulator first" },
        { 0xEE202B41, Ieee, QuietBD, OneD, OneD, NegQuietBD, "vnmul.f64: -(NaN * 1)" },
        { 0xEE302B41, Ieee, OneD, QuietBD, OneD, QuietBD, "vsub.f64: 1 - NaN keeps the NaN's sign" },
        { 0xEE002B01, Ieee, NegInfinityD, 0, OneD, 0x7FF8000000000000, "vmla.f64: 1 + (-inf * 0), the product's default NaN" },
        { 0xEE002B41, Ieee, NegInfinityD, 0, OneD, 0xFFF8000000000000, "vmls.f64: 1 - (-inf * 0) negates the default NaN" },
        { 0xEE102B01, Ieee, NegInfinityD, 0, OneD, 0x7FF8000000000000, "vnmls.f64: -1 + (-inf * 0), the product's default NaN" },
        { 0xEE102B41, Ieee, NegInfinityD, 0, OneD, 0xFFF8000000000000, "vnmla.f64: -1 - (-inf * 0)" },
        { 0xEE202B01, Ieee, NegInfinityD, 0, OneD, 0x7FF8000000000000, "vmul.f64: -inf * 0, the default NaN" },
        { 0xEE202B41, Ieee, NegInfinityD, 0, OneD, 0xFFF8000000000000, "vnmul.f64: -(-inf * 0) negates the default NaN" },
        { 0xEE302B01, Ieee, InfinityD, NegInfinityD, OneD, 0x7FF8000000000000, "vadd.f64: inf + -inf, the default NaN" },
        { 0xEE302B41, Ieee, InfinityD, InfinityD, OneD, 0x7FF8000000000000, "vsub.f64: inf - inf, the default NaN" },
        { 0xEE002B01, Ieee, InfinityD, OneD, NegInfinityD, 0x7FF8000000000000, "vmla.f64: -inf + inf * 1, the sum's default NaN" },
        { 0xEE102B41, Ieee, InfinityD, OneD, NegInfinityD, 0x7FF8000000000000, "vnmla.f64: inf - inf * 1, the sum's default NaN" },
    };

    /// <summary>
    /// VDIV and VSQRT, f32 (s2 = s0 / s1, s2 = sqrt(s0)): FPDiv and FPSqrt return FPDefaultNaN() 0x7FC00000 on an
    /// invalid operation without a NaN operand (0 / 0, infinity / infinity, the square root of a number below -0; ARM ARM
    /// DDI 0406C, A2.7), x86 generates 0xFFC00000. The neighbours keep their result: a NaN operand, x / 0, sqrt(-0).
    /// </summary>
    public static readonly TheoryData<uint, uint, uint, uint, uint, uint, string> DivisionAndSquareRootSingleCases = new()
    {
        { 0xEE801A20, Ieee, 0, 0, One, 0x7FC00000, "vdiv: 0 / 0, the default NaN" },
        { 0xEE801A20, Ieee, 0x80000000, 0, One, 0x7FC00000, "vdiv: -0 / 0, the default NaN" },
        { 0xEE801A20, Ieee, NegInfinity, Infinity, One, 0x7FC00000, "vdiv: -inf / inf, the default NaN" },
        { 0xEE801A20, Ieee, Infinity, Infinity, One, 0x7FC00000, "vdiv: inf / inf, the default NaN" },
        { 0xEE801A20, FlushToZero, 0x00000001, 0x80000000, One, 0x7FC00000, "vdiv under FZ: denormal (flushed) / -0" },
        { 0xEE801A20, DefaultNaN, 0, 0, One, 0x7FC00000, "vdiv under DN: the default NaN" },
        { 0xEE801A20, DefaultNaN | FlushToZero, NegInfinity, Infinity, One, 0x7FC00000, "vdiv in the Vita's DN + FZ mode (inline native code)" },
        { 0xEE801A20, Ieee, 0xBF800000, 0, One, NegInfinity, "vdiv: -1 / 0 stays -inf" },
        { 0xEE801A20, Ieee, One, 0x80000000, One, NegInfinity, "vdiv: 1 / -0 stays -inf" },
        { 0xEE801A20, Ieee, One, Infinity, One, 0, "vdiv: 1 / inf stays 0" },
        { 0xEE801A20, Ieee, NegQuietB, 0, One, NegQuietB, "vdiv: -NaN / 0 keeps the NaN operand, sign included" },
        { 0xEE801A20, Ieee, One, QuietA, One, QuietA, "vdiv: 1 / NaN keeps the NaN operand" },
        { 0xEE801A20, Ieee, QuietA, QuietB, One, QuietA, "vdiv: NaN / NaN, the first operand" },
        { 0xEEB11AC0, Ieee, 0xBF800000, 0, One, 0x7FC00000, "vsqrt: sqrt(-1), the default NaN (EEB1FAC8's case)" },
        { 0xEEB11AC0, Ieee, NegInfinity, 0, One, 0x7FC00000, "vsqrt: sqrt(-inf), the default NaN" },
        { 0xEEB11AC0, Ieee, 0x80000001, 0, One, 0x7FC00000, "vsqrt: sqrt(-denormal), the default NaN" },
        { 0xEEB11AC0, DefaultNaN, 0xBF800000, 0, One, 0x7FC00000, "vsqrt under DN: the default NaN" },
        { 0xEEB11AC0, DefaultNaN | FlushToZero, NegInfinity, 0, One, 0x7FC00000, "vsqrt in the Vita's DN + FZ mode (inline native code)" },
        { 0xEEB11AC0, DefaultNaN | FlushToZero, 0x40800000, 0, One, 0x40000000, "vsqrt in the Vita's DN + FZ mode: sqrt(4) stays 2" },
        { 0xEEB11AC0, FlushToZero, 0x80000001, 0, One, 0x80000000, "vsqrt under FZ: sqrt(-denormal) = sqrt(-0) = -0" },
        { 0xEEB11AC0, Ieee, 0x80000000, 0, One, 0x80000000, "vsqrt: sqrt(-0) stays -0" },
        { 0xEEB11AC0, Ieee, 0x40800000, 0, One, 0x40000000, "vsqrt: sqrt(4) stays 2" },
        { 0xEEB11AC0, Ieee, Infinity, 0, One, Infinity, "vsqrt: sqrt(inf) stays inf" },
        { 0xEEB11AC0, Ieee, NegQuietA, 0, One, NegQuietA, "vsqrt: sqrt(-NaN) keeps the NaN operand" },
    };

    /// <summary>VDIV and VSQRT, f64 (d2 = d0 / d1, d2 = sqrt(d0)): the default NaN 0x7FF8000000000000.</summary>
    public static readonly TheoryData<uint, uint, ulong, ulong, ulong, ulong, string> DivisionAndSquareRootDoubleCases = new()
    {
        { 0xEE802B01, Ieee, 0, 0, OneD, 0x7FF8000000000000, "vdiv.f64: 0 / 0, the default NaN" },
        { 0xEE802B01, Ieee, InfinityD, NegInfinityD, OneD, 0x7FF8000000000000, "vdiv.f64: inf / -inf, the default NaN" },
        { 0xEE802B01, FlushToZero, 0x0000000000000001, 0, OneD, 0x7FF8000000000000, "vdiv.f64 under FZ: denormal (flushed) / 0" },
        { 0xEE802B01, DefaultNaN, 0, 0, OneD, 0x7FF8000000000000, "vdiv.f64 under DN: the default NaN" },
        { 0xEE802B01, Ieee, OneD, 0, OneD, InfinityD, "vdiv.f64: 1 / 0 stays inf" },
        { 0xEE802B01, Ieee, NegQuietBD, 0, OneD, NegQuietBD, "vdiv.f64: -NaN / 0 keeps the NaN operand, sign included" },
        { 0xEEB12BC0, Ieee, 0xBFF0000000000000, 0, OneD, 0x7FF8000000000000, "vsqrt.f64: sqrt(-1), the default NaN" },
        { 0xEEB12BC0, Ieee, NegInfinityD, 0, OneD, 0x7FF8000000000000, "vsqrt.f64: sqrt(-inf), the default NaN" },
        { 0xEEB12BC0, DefaultNaN, NegInfinityD, 0, OneD, 0x7FF8000000000000, "vsqrt.f64 under DN: the default NaN" },
        { 0xEEB12BC0, DefaultNaN | FlushToZero, 0xBFF0000000000000, 0, OneD, 0x7FF8000000000000, "vsqrt.f64 in the Vita's DN + FZ mode" },
        { 0xEE802B01, DefaultNaN | FlushToZero, 0, 0, OneD, 0x7FF8000000000000, "vdiv.f64 in the Vita's DN + FZ mode" },
        { 0xEEB12BC0, Ieee, 0x8000000000000000, 0, OneD, 0x8000000000000000, "vsqrt.f64: sqrt(-0) stays -0" },
        { 0xEEB12BC0, Ieee, 0x4010000000000000, 0, OneD, 0x4000000000000000, "vsqrt.f64: sqrt(4) stays 2" },
        { 0xEEB12BC0, Ieee, NegQuietAD, 0, OneD, NegQuietAD, "vsqrt.f64: sqrt(-NaN) keeps the NaN operand" },
    };

    private void MapCode(uint ins)
    {
        if (fx.Memory.FindBlock(CodeBase) == null)
        {
            fx.Memory.MapFixed(CodeBase, 0x1000, "vfp nan code");
        }

        BitConverter.GetBytes(ins).CopyTo(GuestMemory.Span(CodeBase, 4));
        BitConverter.GetBytes(Svc).CopyTo(GuestMemory.Span(CodeBase + 4, 4));
    }

    private static void Init(CpuState* state, uint fpscr, ulong d0, ulong d1, ulong d2)
    {
        *state = default;
        state->MemBase = GuestMemory.Base;
        state->D[0] = d0;
        state->D[1] = d1;
        state->D[2] = d2;
        state->R[15] = CodeBase;
        state->Cpsr = 0x10;
        state->Fpscr = fpscr;
        state->CheckWindow = 0;
        state->LinkBreak = 1;
    }

    /// <summary>Runs the instruction in all three backends from the same registers; the differences, or "".</summary>
    private string RunEverywhere(uint ins, uint fpscr, ulong d0, ulong d1, ulong d2, int resultRegister, Func<ulong, bool> isExpected, Func<ulong, string> describe)
    {
        MapCode(ins);
        CpuState* state = CpuState.Allocate();
        var failures = new List<string>();
        try
        {
            Init(state, fpscr, d0, d1, d2);
            if ((ins & 0x00B0_0000) == 0x00B0_0000)
            {
                Vfp.Other(state, ins, CodeBase); // opc1 = 1x11: VNEG and the other two-register forms
            }
            else
            {
                Vfp.Arith(state, ins, CodeBase);
            }

            if (!isExpected(state->D[resultRegister]))
            {
                failures.Add($"interpreter {describe(state->D[resultRegister])}");
            }

            Block block = BlockBuilder.Build(CodeBase, false);
            CompiledBlock il = IlJitCompiler.Instance.Compile(block)!;
            Init(state, fpscr, d0, d1, d2);
            il.Managed!(state);
            if (!isExpected(state->D[resultRegister]))
            {
                failures.Add($"IL code {describe(state->D[resultRegister])}");
            }

            if (RuntimeInformation.ProcessArchitecture == Architecture.X64 && ExecutableMemory.UnsupportedReason == null)
            {
                CompiledBlock native = NativeX64Compiler.Instance.Compile(BlockBuilder.Build(CodeBase, false))!;
                Init(state, fpscr, d0, d1, d2);
                NativeRuntime.Instance.Run(state, native.NativeEntry);
                if (!isExpected(state->D[resultRegister]))
                {
                    failures.Add($"x64 code {describe(state->D[resultRegister])}");
                }
            }
        }
        finally
        {
            CpuState.Free(state);
        }

        return string.Join(", ", failures);
    }

    [Theory]
    [MemberData(nameof(SingleCases))]
    public void SingleNaNSignMatchesTheArmArm(uint ins, uint fpscr, uint s0, uint s1, uint s2, uint expected, string what)
    {
        string failures = RunEverywhere(ins, fpscr, s0 | ((ulong)s1 << 32), s2, 0, 1,
            d2 => (uint)d2 == expected,
            d2 => $"0x{(uint)d2:X8}");
        Assert.True(failures.Length == 0, $"{what}: {failures}, expected 0x{expected:X8}");
    }

    [Theory]
    [MemberData(nameof(DoubleCases))]
    public void DoubleNaNSignMatchesTheArmArm(uint ins, uint fpscr, ulong d0, ulong d1, ulong d2, ulong expected, string what)
    {
        string failures = RunEverywhere(ins, fpscr, d0, d1, d2, 2,
            result => result == expected,
            result => $"0x{result:X16}");
        Assert.True(failures.Length == 0, $"{what}: {failures}, expected 0x{expected:X16}");
    }

    [Theory]
    [MemberData(nameof(DivisionAndSquareRootSingleCases))]
    public void SingleDivisionAndSquareRootNaNIsTheArmDefault(uint ins, uint fpscr, uint s0, uint s1, uint s2, uint expected, string what)
    {
        SingleNaNSignMatchesTheArmArm(ins, fpscr, s0, s1, s2, expected, what);
    }

    [Theory]
    [MemberData(nameof(DivisionAndSquareRootDoubleCases))]
    public void DoubleDivisionAndSquareRootNaNIsTheArmDefault(uint ins, uint fpscr, ulong d0, ulong d1, ulong d2, ulong expected, string what)
    {
        DoubleNaNSignMatchesTheArmArm(ins, fpscr, d0, d1, d2, expected, what);
    }

    /// <summary>
    /// The same VDIV/VSQRT cases in the ARM64 backend's code (natively on an ARM64 host, in the sandbox elsewhere). Outside
    /// the Vita's DN + FZ mode the block returns at its entry and the dispatcher interprets it (A64Opt.FpEntryCheck), as
    /// the runtime does.
    /// </summary>
    [Arm64SandboxTheory]
    [MemberData(nameof(DivisionAndSquareRootSingleCases))]
    public void Arm64SingleDivisionAndSquareRootNaNIsTheArmDefault(uint ins, uint fpscr, uint s0, uint s1, uint s2, uint expected, string what)
    {
        ulong result = RunArm64(ins, fpscr, s0 | ((ulong)s1 << 32), s2, 0, 1);
        Assert.True((uint)result == expected, $"{what}: ARM64 code 0x{(uint)result:X8}, expected 0x{expected:X8}");
    }

    [Arm64SandboxTheory]
    [MemberData(nameof(DivisionAndSquareRootDoubleCases))]
    public void Arm64DoubleDivisionAndSquareRootNaNIsTheArmDefault(uint ins, uint fpscr, ulong d0, ulong d1, ulong d2, ulong expected, string what)
    {
        ulong result = RunArm64(ins, fpscr, d0, d1, d2, 2);
        Assert.True(result == expected, $"{what}: ARM64 code 0x{result:X16}, expected 0x{expected:X16}");
    }

    /// <summary>Runs the instruction in the ARM64 backend's code; the result register.</summary>
    private ulong RunArm64(uint ins, uint fpscr, ulong d0, ulong d1, ulong d2, int resultRegister)
    {
        MapCode(ins);
        using IArm64Runner runner = Arm64Runner.Create();
        CpuState* state = CpuState.Allocate();
        try
        {
            CompiledBlock native = NativeArm64Compiler.Instance.Compile(BlockBuilder.Build(CodeBase, false), runner.Stubs)!;
            Init(state, fpscr, d0, d1, d2);
            runner.Run(state, native.NativeEntry);
            if (state->TierUpRequest == 2)
            {
                state->TierUpRequest = 0;
                CpuCore.Interpret(state, BlockBuilder.Build(state->R[15], state->Thumb != 0));
            }

            return state->D[resultRegister];
        }
        finally
        {
            CpuState.Free(state);
        }
    }

    /// <summary>VMLA, VMLS, VNMLS, VNMLA, VMUL, VNMUL, VADD, VSUB on s2, s0, s1 and the f64 multiply-accumulates on d2, d0, d1.</summary>
    private static readonly uint[] s_digestForms =
    [
        0xEE001A20, 0xEE001A60, 0xEE101A20, 0xEE101A60, 0xEE201A20, 0xEE201A60, 0xEE301A20, 0xEE301A60,
        0xEE002B01, 0xEE002B41, 0xEE102B01, 0xEE102B41,
    ];

    /// <summary>IEEE, FZ, DN and the Vita runtime's DN + FZ.</summary>
    private static readonly uint[] s_digestModes = [Ieee, FlushToZero, DefaultNaN, DefaultNaN | FlushToZero];

    private static readonly uint[] s_singleEdges =
    [
        0x00000000, 0x80000000, One, 0xBF800000, 0x3F000000, 0x00000001, 0x80000001, 0x007FFFFF, 0x00800000, 0x00800001,
        0x80800000, 0x7F7FFFFF, 0xFF7FFFFF, 0x7F800000, 0xFF800000, 0x20000000, 0x1FFFFFFF, 0x01000000, 0x81000000,
    ];

    private static readonly ulong[] s_doubleEdges =
    [
        0, 0x8000000000000000, OneD, 0xBFF0000000000000, 0x0000000000000001, 0x000FFFFFFFFFFFFF, 0x0010000000000000,
        0x8010000000000000, 0x7FEFFFFFFFFFFFFF, 0x7FF0000000000000, 0xFFF0000000000000, 0x2000000000000000,
    ];

    private static uint RandomSingle(Random random)
    {
        if (random.Next(3) == 0)
        {
            return s_singleEdges[random.Next(s_singleEdges.Length)];
        }

        uint bits = (uint)random.NextInt64(0x1_0000_0000);
        return float.IsNaN(BitConverter.UInt32BitsToSingle(bits)) ? bits & 0xFF7FFFFF : bits; // no NaN operand
    }

    private static ulong RandomDouble(Random random)
    {
        if (random.Next(3) == 0)
        {
            return s_doubleEdges[random.Next(s_doubleEdges.Length)];
        }

        ulong bits = (ulong)random.NextInt64() ^ ((ulong)random.Next(2) << 63);
        return double.IsNaN(BitConverter.UInt64BitsToDouble(bits)) ? bits & 0xFFEFFFFFFFFFFFFF : bits;
    }

    /// <summary>
    /// The samples (in run order: form, then FPSCR mode, then sample) whose result the fix changes: 166 of 96000, all
    /// under IEEE or FZ with infinity * zero (zero after FZ) and no NaN operand. The ARM ARM (DDI 0406C, A2.7 pseudocode
    /// FPMul, used by VMUL/VNMUL and the multiply-accumulates) returns FPDefaultNaN() (0x7FC00000 / 0x7FF8000000000000)
    /// for that invalid operation, and FPNeg flips its sign in VNMUL; the code before the fix kept x86's NaN of the
    /// opposite sign.
    /// VMLA/VNMLS f32 and f64 (124: 0xFFC00000 -> 0x7FC00000), VMUL (21: 0xFFC00000 -> 0x7FC00000), VNMUL
    /// (21: 0x7FC00000 -> 0xFFC00000). Listed one by one from the results of release/20261129 cd334606.
    /// </summary>
    private static readonly HashSet<int> s_productNaNSamples =
    [
        1032, 1326, 1409, 1575, 2064, 2417, 2497, 3114, 3369, 3371, 3539, 3549, 3795, 16293, 16351, 16712, 16842, 17337,
        17401, 17784, 18006, 18008, 18417, 18510, 18608, 18856, 18881, 18945, 18983, 19012, 19080, 19126, 19164, 19450,
        19567, 19636, 19729, 19761, 19819, 32034, 32589, 32650, 33141, 33368, 33635, 34039, 34144, 34256, 34652, 34800,
        35054, 35088, 35134, 35246, 35265, 35487, 35572, 35671, 35711, 35878, 40192, 40389, 40437, 41532, 41822, 41886,
        41990, 42025, 42179, 42190, 42265, 42278, 42533, 42559, 42600, 42930, 43036, 43039, 43251, 43852, 43948, 64022,
        64442, 64583, 64900, 64906, 64936, 65850, 66123, 66178, 66179, 66258, 66372, 66456, 66465, 66481, 66665, 66702,
        66705, 66725, 66751, 66819, 66869, 66870, 66899, 67091, 67126, 67203, 67287, 67315, 67343, 67735, 67818, 67829,
        67843, 80094, 80112, 80136, 80235, 80583, 80633, 80740, 80761, 80972, 81161, 81858, 82099, 82207, 82278, 82302,
        82335, 82366, 82497, 82550, 82635, 82637, 82656, 82771, 82813, 82925, 82952, 82995, 83143, 83164, 83206, 83208,
        83234, 83238, 83372, 83400, 83435, 83496, 83550, 83560, 83586, 83609, 83689, 83736, 83754, 83764, 83787, 83809,
        83811, 83828, 83901, 83999,
    ];

    /// <summary>
    /// The samples whose sum generates a NaN: all under IEEE or FZ, an addition of opposite infinities in VADD/VSUB or
    /// in the sum of VMLA/VMLS/VNMLA/VNMLS (the product rounded, so an overflowing product counts), no NaN operand.
    /// FPAdd/FPSub return FPDefaultNaN() (0x7FC00000 / 0x7FF8000000000000) for that invalid operation (ARM ARM DDI
    /// 0406C, A2.7); the handler kept the host's NaN, 0xFFC00000 / 0xFFF8000000000000 on x86 and the ARM default NaN on
    /// an ARM64 host, so the digest depended on the host (CI 9668d29d: macOS arm64 0x8FED2D3569F7373B). 136 of 96000:
    /// VMLA/VMLS/VNMLS/VNMLA f32 35, f64 99, VADD 1, VSUB 1, listed one by one from the results of 9668d29d on x64.
    /// </summary>
    private static readonly HashSet<int> s_sumNaNSamples =
    [
        354, 968, 1242, 2076, 2220, 2235, 2511, 3281, 8075, 8511, 8841, 9209, 9276, 9699, 10295, 10927, 11245,
        11366, 11387, 16471, 16720, 16901, 17446, 18253, 18554, 19899, 19980, 24376, 24708, 25363, 25667, 26969,
        27175, 27445, 27531, 49512, 57805, 64227, 64346, 64377, 64429, 64688, 64948, 65067, 65234, 65375, 65855,
        65917, 66025, 66071, 66314, 66325, 66381, 66419, 66663, 66740, 67164, 67276, 67346, 67490, 67953, 72019,
        72092, 72104, 72640, 72773, 72791, 72981, 73032, 73189, 73345, 73501, 73590, 73632, 74120, 74780, 75149,
        75197, 75466, 75570, 75902, 75914, 75970, 80041, 80165, 80230, 80507, 80821, 80996, 81032, 81074, 81251,
        81298, 81654, 81759, 81889, 82041, 82290, 82423, 82491, 82547, 82714, 82717, 82818, 82854, 82974, 83059,
        83342, 83416, 83436, 83648, 83813, 83965, 88235, 88262, 88270, 88515, 88840, 89157, 89492, 89614, 89618,
        89672, 89945, 89997, 90037, 90104, 90196, 90291, 90305, 90361, 90488, 90677, 91203, 91840, 91982,
    ];

    /// <summary>An operand as the instruction reads it: a denormal is a signed zero under FZ.</summary>
    private static double Operand(bool single, uint mode, ulong v)
    {
        bool flush = (mode & FlushToZero) != 0;
        if (single)
        {
            uint bits = (uint)v;
            if (flush && (bits & 0x7F800000) == 0)
            {
                bits &= 0x80000000;
            }

            return BitConverter.UInt32BitsToSingle(bits);
        }

        if (flush && (v & 0x7FF0000000000000) == 0)
        {
            v &= 0x8000000000000000;
        }

        return BitConverter.UInt64BitsToDouble(v);
    }

    /// <summary>
    /// True when the sample's sum (VADD/VSUB, or the sum of a multiply-accumulate with its product rounded to the
    /// instruction's precision) adds opposite infinities. d0 = n (s0) and m (s1), d1 = acc (s2) for the single forms;
    /// d0 = n, d1 = m, d2 = acc for the double forms. The samples have no NaN operand.
    /// </summary>
    private static bool IsSumOfOppositeInfinities(uint ins, uint mode, ulong d0, ulong d1, ulong d2)
    {
        bool single = (ins & 0x100) == 0;
        ulong n = single ? (uint)d0 : d0, m = single ? d0 >> 32 : d1, acc = single ? (uint)d1 : d2;
        double a = Operand(single, mode, n), b = Operand(single, mode, m), d = Operand(single, mode, acc);
        uint opc1 = ((ins >> 21) & 4) | ((ins >> 20) & 3);
        bool op = (ins & 0x40) != 0;
        double x, y;
        if (opc1 == 3)
        {
            x = a;
            y = op ? -b : b;
        }
        else if (opc1 <= 1)
        {
            double product = single ? (float)((float)a * (float)b) : a * b;
            x = opc1 == 1 ? -d : d;
            y = op ? -product : product;
        }
        else
        {
            return false;
        }

        return double.IsInfinity(x) && double.IsInfinity(y) && Math.Sign(x) != Math.Sign(y);
    }

    /// <summary>True when the multiply of the sample is infinity * zero (zero after FZ) and no operand is a NaN.</summary>
    private static bool IsInfinityTimesZeroWithoutNaN(bool single, uint mode, ulong d0, ulong d1, ulong d2)
    {
        bool flush = (mode & FlushToZero) != 0;
        if (single)
        {
            uint n = (uint)d0, m = (uint)(d0 >> 32), acc = (uint)d1;
            static string Kind(uint v, bool flushed) => (v & 0x7F800000) == 0x7F800000 ? ((v & 0x007FFFFF) != 0 ? "nan" : "inf")
                : (v & 0x7F800000) == 0 && ((v & 0x007FFFFF) == 0 || flushed) ? "zero" : "number";
            string kindN = Kind(n, flush), kindM = Kind(m, flush);
            return ((kindN == "inf" && kindM == "zero") || (kindN == "zero" && kindM == "inf")) && Kind(acc, flush) != "nan";
        }

        static string KindD(ulong v, bool flushed) => (v & 0x7FF0000000000000) == 0x7FF0000000000000 ? ((v & 0x000FFFFFFFFFFFFF) != 0 ? "nan" : "inf")
            : (v & 0x7FF0000000000000) == 0 && ((v & 0x000FFFFFFFFFFFFF) == 0 || flushed) ? "zero" : "number";
        string kindDn = KindD(d0, flush), kindDm = KindD(d1, flush);
        return ((kindDn == "inf" && kindDm == "zero") || (kindDn == "zero" && kindDm == "inf")) && KindD(d2, flush) != "nan";
    }

    /// <summary>
    /// The NaN fixes change nothing else: 12 forms x 4 FPSCR modes x 2000 operand sets of edge values (zeros, denormals,
    /// the smallest normal, infinities, the products FZ rounds) and random non-NaN bits, run in the interpreter, the IL
    /// code and the x64 code. The three agree on every case; every result is hashed bit by bit, NaNs included, and the
    /// digest is the one the code gave BEFORE the fix on x64 (release/20261129 cd334606, same cases). The only exceptions
    /// are the samples in <see cref="s_productNaNSamples"/> (an infinity * zero product) and
    /// <see cref="s_sumNaNSamples"/> (a sum of opposite infinities), none with a NaN operand: each must give the ARM
    /// default NaN now; the digest takes x86's old NaN for them, so any other changed bit fails, and the digest is the
    /// same on an x64 and an ARM64 host (the generated NaN no longer comes from the host).
    /// </summary>
    [Fact]
    public void ResultsWithoutNaNOperandsAreTheSameAsBeforeTheFix()
    {
        const ulong DigestBeforeTheFix = 0x6C6B5828EAB60E3B;
        const int Samples = 2000;
        var random = new Random(20261205);
        bool nativeX64 = RuntimeInformation.ProcessArchitecture == Architecture.X64 && ExecutableMemory.UnsupportedReason == null;
        ulong digest = 0xCBF29CE484222325;
        int sampleIndex = 0;
        int productNaNs = 0;
        int sumNaNs = 0;
        var wrongProductNaNs = new List<string>();
        var wrongSumNaNs = new List<string>();
        var disagreements = new List<string>();
        CpuState* state = CpuState.Allocate();
        try
        {
            foreach (uint ins in s_digestForms)
            {
                MapCode(ins);
                bool single = (ins & 0x100) == 0;
                CompiledBlock il = IlJitCompiler.Instance.Compile(BlockBuilder.Build(CodeBase, false))!;
                CompiledBlock? native = nativeX64 ? NativeX64Compiler.Instance.Compile(BlockBuilder.Build(CodeBase, false)) : null;
                foreach (uint mode in s_digestModes)
                {
                    for (int sample = 0; sample < Samples; sample++)
                    {
                        ulong d0, d1, d2;
                        if (single)
                        {
                            d0 = RandomSingle(random) | ((ulong)RandomSingle(random) << 32);
                            d1 = RandomSingle(random);
                            d2 = 0;
                        }
                        else
                        {
                            d0 = RandomDouble(random);
                            d1 = RandomDouble(random);
                            d2 = RandomDouble(random);
                        }

                        int resultRegister = single ? 1 : 2;
                        ulong mask = single ? 0xFFFF_FFFFul : ulong.MaxValue;
                        Init(state, mode, d0, d1, d2);
                        Vfp.Arith(state, ins, CodeBase);
                        ulong interpreted = state->D[resultRegister] & mask;
                        Init(state, mode, d0, d1, d2);
                        il.Managed!(state);
                        ulong compiled = state->D[resultRegister] & mask;
                        ulong nativeResult = interpreted;
                        if (native != null)
                        {
                            Init(state, mode, d0, d1, d2);
                            NativeRuntime.Instance.Run(state, native.NativeEntry);
                            nativeResult = state->D[resultRegister] & mask;
                        }

                        if ((compiled != interpreted || nativeResult != interpreted) && disagreements.Count < 10)
                        {
                            disagreements.Add($"{ins:X8} fpscr {mode:X8} d0 {d0:X16} d1 {d1:X16} d2 {d2:X16}: interpreter {interpreted:X}, IL {compiled:X}, x64 {nativeResult:X}");
                        }

                        ulong hashed = interpreted;
                        if (s_sumNaNSamples.Contains(sampleIndex))
                        {
                            // the sum's generated NaN: the ARM default NaN now, x86's NaN of the opposite sign before
                            ulong sign = single ? 0x80000000ul : 0x8000000000000000ul;
                            ulong armDefaultNaN = single ? 0x7FC00000ul : 0x7FF8000000000000ul;
                            if (interpreted != armDefaultNaN || !IsSumOfOppositeInfinities(ins, mode, d0, d1, d2))
                            {
                                wrongSumNaNs.Add($"sample {sampleIndex} {ins:X8} fpscr {mode:X8}: 0x{interpreted:X}");
                            }

                            hashed = interpreted ^ sign;
                            sumNaNs++;
                        }
                        else if (s_productNaNSamples.Contains(sampleIndex))
                        {
                            // the product's generated NaN: the ARM default NaN now (negated by VNMUL, FPNeg), x86's
                            // NaN of the opposite sign before the fix
                            ulong sign = single ? 0x80000000ul : 0x8000000000000000ul;
                            ulong armDefaultNaN = single ? 0x7FC00000ul : 0x7FF8000000000000ul;
                            ulong expected = ins == 0xEE201A60 ? armDefaultNaN | sign : armDefaultNaN;
                            if (interpreted != expected || !IsInfinityTimesZeroWithoutNaN(single, mode, d0, d1, d2))
                            {
                                wrongProductNaNs.Add($"sample {sampleIndex} {ins:X8} fpscr {mode:X8}: 0x{interpreted:X}");
                            }

                            hashed = interpreted ^ sign;
                            productNaNs++;
                        }

                        for (int b = 0; b < 8; b++)
                        {
                            digest = (digest ^ ((hashed >> (b * 8)) & 0xFF)) * 0x100000001B3;
                        }

                        sampleIndex++;
                    }
                }
            }
        }
        finally
        {
            CpuState.Free(state);
        }

        output.WriteLine($"digest 0x{digest:X16}, {productNaNs} product NaNs, {sumNaNs} sum NaNs");
        Assert.True(disagreements.Count == 0, "backends disagree: " + string.Join("; ", disagreements));
        Assert.True(wrongProductNaNs.Count == 0, "not the ARM default NaN of an infinity * zero product: " + string.Join("; ", wrongProductNaNs));
        Assert.True(wrongSumNaNs.Count == 0, "not the ARM default NaN of a sum of opposite infinities: " + string.Join("; ", wrongSumNaNs));
        Assert.Equal(s_productNaNSamples.Count, productNaNs);
        Assert.Equal(s_sumNaNSamples.Count, sumNaNs);
        Assert.True(digest == DigestBeforeTheFix, $"digest 0x{digest:X16}, before the fix 0x{DigestBeforeTheFix:X16}");
    }

    /// <summary>VDIV and VSQRT f32/f64 and VADD/VSUB.f64 (s2 = s0 op s1, d2 = d0 op d1; VSQRT reads s0 / d0).</summary>
    private static readonly uint[] s_divideSqrtForms = [0xEE801A20, 0xEE802B01, 0xEEB11AC0, 0xEEB12BC0, 0xEE302B01, 0xEE302B41];

    /// <summary>
    /// True when the sample is an invalid division or square root without a NaN operand (0 / 0, infinity / infinity,
    /// the square root of a number below -0, zeros and denormals as FZ reads them), or an f64 sum of opposite
    /// infinities: the operations whose result is the ARM default NaN.
    /// </summary>
    private static bool IsInvalidDivisionSquareRootOrSum(uint ins, uint mode, ulong d0, ulong d1)
    {
        bool single = (ins & 0x100) == 0;
        ulong n = single ? (uint)d0 : d0, m = single ? d0 >> 32 : d1;
        double a = Operand(single, mode, n), b = Operand(single, mode, m);
        if ((ins & 0x00B0_0000) == 0x00B0_0000)
        {
            return a < 0; // VSQRT: -0 is not below 0
        }

        if ((ins & 0x00B0_0000) == 0x0080_0000)
        {
            return (a == 0 && b == 0) || (double.IsInfinity(a) && double.IsInfinity(b));
        }

        double y = (ins & 0x40) != 0 ? -b : b;
        return double.IsInfinity(a) && double.IsInfinity(y) && Math.Sign(a) != Math.Sign(y);
    }

    /// <summary>
    /// The VDIV/VSQRT fix changes nothing else: VDIV and VSQRT f32/f64 (and VADD/VSUB.f64) x 4 FPSCR modes x 2000 operand
    /// sets of edge values and random non-NaN bits, in the interpreter, the IL code and the x64 code. The three agree;
    /// every result is hashed bit by bit, and the digest is the one the code gave BEFORE the fix (release/20261129
    /// 70254d75f, same cases). The only exceptions are the invalid operations without a NaN operand, which must give the
    /// ARM default NaN now and are hashed as a fixed value, so the digest is the same on an x64 and an ARM64 host.
    /// </summary>
    [Fact]
    public void DivisionsAndSquareRootsWithoutNaNOperandsAreTheSameAsBeforeTheFix()
    {
        const ulong DigestBeforeTheFix = 0x6A6D5F8120D1F9D0;
        const int Samples = 2000;
        const ulong InvalidMarker = 0x1D1D1D1D1D1D1D1D;
        var random = new Random(20261210);
        bool nativeX64 = RuntimeInformation.ProcessArchitecture == Architecture.X64 && ExecutableMemory.UnsupportedReason == null;
        ulong digest = 0xCBF29CE484222325;
        int invalid = 0;
        var wrong = new List<string>();
        var disagreements = new List<string>();
        CpuState* state = CpuState.Allocate();
        try
        {
            foreach (uint ins in s_divideSqrtForms)
            {
                MapCode(ins);
                bool single = (ins & 0x100) == 0;
                bool other = (ins & 0x00B0_0000) == 0x00B0_0000;
                CompiledBlock il = IlJitCompiler.Instance.Compile(BlockBuilder.Build(CodeBase, false))!;
                CompiledBlock? native = nativeX64 ? NativeX64Compiler.Instance.Compile(BlockBuilder.Build(CodeBase, false)) : null;
                foreach (uint mode in s_digestModes)
                {
                    for (int sample = 0; sample < Samples; sample++)
                    {
                        ulong d0, d1;
                        if (single)
                        {
                            d0 = RandomSingle(random) | ((ulong)RandomSingle(random) << 32);
                            d1 = 0;
                        }
                        else
                        {
                            d0 = RandomDouble(random);
                            d1 = RandomDouble(random);
                        }

                        int resultRegister = single ? 1 : 2;
                        ulong mask = single ? 0xFFFF_FFFFul : ulong.MaxValue;
                        Init(state, mode, d0, d1, 0);
                        if (other)
                        {
                            Vfp.Other(state, ins, CodeBase);
                        }
                        else
                        {
                            Vfp.Arith(state, ins, CodeBase);
                        }

                        ulong interpreted = state->D[resultRegister] & mask;
                        Init(state, mode, d0, d1, 0);
                        il.Managed!(state);
                        ulong compiled = state->D[resultRegister] & mask;
                        ulong nativeResult = interpreted;
                        if (native != null)
                        {
                            Init(state, mode, d0, d1, 0);
                            NativeRuntime.Instance.Run(state, native.NativeEntry);
                            nativeResult = state->D[resultRegister] & mask;
                        }

                        if ((compiled != interpreted || nativeResult != interpreted) && disagreements.Count < 10)
                        {
                            disagreements.Add($"{ins:X8} fpscr {mode:X8} d0 {d0:X16} d1 {d1:X16}: interpreter {interpreted:X}, IL {compiled:X}, x64 {nativeResult:X}");
                        }

                        ulong hashed = interpreted;
                        if (IsInvalidDivisionSquareRootOrSum(ins, mode, d0, d1))
                        {
                            ulong armDefaultNaN = single ? 0x7FC00000ul : 0x7FF8000000000000ul;
                            if (interpreted != armDefaultNaN && wrong.Count < 10)
                            {
                                wrong.Add($"{ins:X8} fpscr {mode:X8} d0 {d0:X16} d1 {d1:X16}: 0x{interpreted:X}");
                            }

                            hashed = InvalidMarker;
                            invalid++;
                        }

                        for (int b = 0; b < 8; b++)
                        {
                            digest = (digest ^ ((hashed >> (b * 8)) & 0xFF)) * 0x100000001B3;
                        }
                    }
                }
            }
        }
        finally
        {
            CpuState.Free(state);
        }

        output.WriteLine($"digest 0x{digest:X16}, {invalid} invalid operations");
        Assert.True(disagreements.Count == 0, "backends disagree: " + string.Join("; ", disagreements));
        Assert.True(wrong.Count == 0, "not the ARM default NaN of an invalid operation without a NaN operand: " + string.Join("; ", wrong));
        Assert.True(invalid > 0, "no invalid operation among the samples");
        Assert.True(digest == DigestBeforeTheFix, $"digest 0x{digest:X16}, before the fix 0x{DigestBeforeTheFix:X16}");
    }
}
