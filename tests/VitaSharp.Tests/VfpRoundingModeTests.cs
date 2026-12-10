using System.Runtime.InteropServices;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Backends;
using VitaSharp.Core.Cpu.Native;
using VitaSharp.Core.Memory;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// FPSCR.RMode (bits 23:22) rounds every VFP operation that can be inexact: 00 to nearest, 01 toward +infinity, 10
/// toward -infinity, 11 toward zero (ARM ARM DDI 0406C, A2.7.4 FPRound; VADD, VSUB, VMUL, VNMUL, VDIV, VMLA and the
/// other multiply-accumulates, VSQRT, VCVT between formats, VCVTB/VCVTT to half precision and VCVT from an integer
/// or a fixed-point number).
/// The handlers rounded every one of them to nearest, whatever the mode, so the last bit differed after a VMSR that
/// changed it (NativeJitTests.EveryFormMatchesTheReferenceInEveryFpMode, EE71AAA2 with RMode = 01). The compiled code
/// runs only RMode 00 itself and calls the handler for the other modes, so each case runs in the interpreter, the IL
/// code and the x64 code from the same registers. Each case also runs in RMode 00, which must not change. The expected
/// values are the exact results rounded by hand (a rational computation, not the host's floating point).
/// </summary>
[Collection("guest")]
public sealed unsafe class VfpRoundingModeTests(GuestMemoryFixture fx)
{
    private const uint CodeBase = 0x0010_0000;
    private const uint Svc = 0xEF000000;
    private const uint Nearest = 0u << 22;
    private const uint TowardPlusInfinity = 1u << 22;
    private const uint TowardMinusInfinity = 2u << 22;
    private const uint TowardZero = 3u << 22;
    private const uint One = 0x3F80_0000;
    private const uint Three = 0x4040_0000;
    private const uint TwoToMinus24 = 0x3380_0000;
    private const uint OnePlusUlp = 0x3F80_0001;
    private const uint Two = 0x4000_0000;
    private const uint MaxSingle = 0x7F7F_FFFF;
    private const ulong OneD = 0x3FF0_0000_0000_0000;
    private const ulong ThreeD = 0x4008_0000_0000_0000;
    private const ulong TwoD = 0x4000_0000_0000_0000;
    private const ulong TwoToMinus53D = 0x3CA0_0000_0000_0000;
    private const uint OneThirdLow = 0x5555_5555;
    private const uint OneThirdHigh = 0x3FD5_5555;

    /// <summary>
    /// Instruction (s2 from s0 and s1, or s2 from d0), s0, s1, s2 before, the result in RMode 00, 01, 10 and 11 (s0 and
    /// s1 are D0, s2 the low half of D1).
    /// </summary>
    public static readonly TheoryData<uint, uint, uint, uint, uint, uint, uint, uint, string> SingleCases = new()
    {
        { 0xEE801A20, One, Three, 0, 0x3EAAAAAB, 0x3EAAAAAB, 0x3EAAAAAA, 0x3EAAAAAA, "vdiv.f32 1 / 3" },
        { 0xEE301A20, One, TwoToMinus24, 0, One, 0x3F800001, One, One, "vadd.f32 1 + 2^-24 (half an ulp)" },
        { 0xEE301A20, One | 0x80000000, TwoToMinus24 | 0x80000000, 0, 0xBF800000, 0xBF800000, 0xBF800001, 0xBF800000, "vadd.f32 -1 - 2^-24" },
        { 0xEE301A60, One, One, One, 0, 0, 0x80000000, 0, "vsub.f32 1 - 1: an exact zero is -0 toward -infinity" },
        { 0xEE201A20, OnePlusUlp, OnePlusUlp, 0, 0x3F800002, 0x3F800003, 0x3F800002, 0x3F800002, "vmul.f32 (1 + 2^-23)^2" },
        { 0xEE201A20, MaxSingle, MaxSingle, 0, 0x7F800000, 0x7F800000, MaxSingle, MaxSingle, "vmul.f32 overflow: infinity or the largest finite" },
        { 0xEE201A60, OnePlusUlp, OnePlusUlp, 0, 0xBF800002, 0xBF800003, 0xBF800002, 0xBF800002, "vnmul.f32 -(1 + 2^-23)^2: the product rounds, then its sign flips" },
        { 0xEE001A20, TwoToMinus24, One, One, One, 0x3F800001, One, One, "vmla.f32 1 + 2^-24 * 1" },
        { 0xEEB11AC0, Two, 0, 0, 0x3FB504F3, 0x3FB504F4, 0x3FB504F3, 0x3FB504F3, "vsqrt.f32 2" },
        { 0xEEB81AC0, 0x01000001, 0, 0, 0x4B800000, 0x4B800001, 0x4B800000, 0x4B800000, "vcvt.f32.s32 16777217" },
        { 0xEEBA1AEF, 0, 0, 0x02000001, 0x4B800000, 0x4B800001, 0x4B800000, 0x4B800000, "vcvt.f32.s32 s2, s2, #1: 16777216.5 (fixed-point)" },
        { 0xEEB71BC0, OneThirdLow, OneThirdHigh, 0, 0x3EAAAAAB, 0x3EAAAAAB, 0x3EAAAAAA, 0x3EAAAAAA, "vcvt.f32.f64 1 / 3" },
        { 0xEEB31A40, 0x3EAAAAAB, 0, 0, 0x3555, 0x3556, 0x3555, 0x3555, "vcvtb.f16.f32 1 / 3 (the low half of s2)" },
    };

    /// <summary>Instruction (d2 from d0 and d1), d0, d1, the result in RMode 00, 01, 10 and 11.</summary>
    public static readonly TheoryData<uint, ulong, ulong, ulong, ulong, ulong, ulong, string> DoubleCases = new()
    {
        { 0xEE802B01, OneD, ThreeD, 0x3FD5555555555555, 0x3FD5555555555556, 0x3FD5555555555555, 0x3FD5555555555555, "vdiv.f64 1 / 3" },
        { 0xEE302B01, OneD, TwoToMinus53D, OneD, 0x3FF0000000000001, OneD, OneD, "vadd.f64 1 + 2^-53 (half an ulp)" },
        { 0xEEB12BC0, TwoD, 0, 0x3FF6A09E667F3BCD, 0x3FF6A09E667F3BCD, 0x3FF6A09E667F3BCC, 0x3FF6A09E667F3BCC, "vsqrt.f64 2" },
    };

    private void MapCode(uint ins)
    {
        if (fx.Memory.FindBlock(CodeBase) == null)
        {
            fx.Memory.MapFixed(CodeBase, 0x1000, "vfp rounding code");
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

    /// <summary>Runs the instruction in all three backends from the same registers; the results that differ, or "".</summary>
    private string RunEverywhere(uint ins, uint fpscr, ulong d0, ulong d1, ulong d2, int resultRegister, ulong expected)
    {
        MapCode(ins);
        CpuState* state = CpuState.Allocate();
        var failures = new List<string>();
        try
        {
            Init(state, fpscr, d0, d1, d2);
            if ((ins & 0x00B0_0000) == 0x00B0_0000)
            {
                Vfp.Other(state, ins, CodeBase);
            }
            else
            {
                Vfp.Arith(state, ins, CodeBase);
            }

            if (state->D[resultRegister] != expected)
            {
                failures.Add($"interpreter 0x{state->D[resultRegister]:X}");
            }

            CompiledBlock il = IlJitCompiler.Instance.Compile(BlockBuilder.Build(CodeBase, false))!;
            Init(state, fpscr, d0, d1, d2);
            il.Managed!(state);
            if (state->D[resultRegister] != expected)
            {
                failures.Add($"IL code 0x{state->D[resultRegister]:X}");
            }

            if (RuntimeInformation.ProcessArchitecture == Architecture.X64 && ExecutableMemory.UnsupportedReason == null)
            {
                CompiledBlock native = NativeX64Compiler.Instance.Compile(BlockBuilder.Build(CodeBase, false))!;
                Init(state, fpscr, d0, d1, d2);
                NativeRuntime.Instance.Run(state, native.NativeEntry);
                if (state->D[resultRegister] != expected)
                {
                    failures.Add($"x64 code 0x{state->D[resultRegister]:X}");
                }
            }
        }
        finally
        {
            CpuState.Free(state);
        }

        return string.Join(", ", failures);
    }

    private static readonly (uint Mode, string Name)[] s_modes =
    [
        (Nearest, "to nearest"),
        (TowardPlusInfinity, "toward +infinity"),
        (TowardMinusInfinity, "toward -infinity"),
        (TowardZero, "toward zero"),
    ];

    [Theory]
    [MemberData(nameof(SingleCases))]
    public void SingleRoundsByTheFpscrMode(uint ins, uint s0, uint s1, uint s2, uint nearest, uint up, uint down, uint towardZero, string what)
    {
        uint[] expected = [nearest, up, down, towardZero];
        var failures = new List<string>();
        for (int mode = 0; mode < s_modes.Length; mode++)
        {
            // s3 (the high half of D1) is not written and stays 0
            string failure = RunEverywhere(ins, s_modes[mode].Mode, s0 | ((ulong)s1 << 32), s2, 0, 1, expected[mode]);
            if (failure.Length != 0)
            {
                failures.Add($"{s_modes[mode].Name}: {failure}, expected 0x{expected[mode]:X8}");
            }
        }

        Assert.True(failures.Count == 0, $"{what}: {string.Join("; ", failures)}");
    }

    [Theory]
    [MemberData(nameof(DoubleCases))]
    public void DoubleRoundsByTheFpscrMode(uint ins, ulong d0, ulong d1, ulong nearest, ulong up, ulong down, ulong towardZero, string what)
    {
        ulong[] expected = [nearest, up, down, towardZero];
        var failures = new List<string>();
        for (int mode = 0; mode < s_modes.Length; mode++)
        {
            string failure = RunEverywhere(ins, s_modes[mode].Mode, d0, d1, 0, 2, expected[mode]);
            if (failure.Length != 0)
            {
                failures.Add($"{s_modes[mode].Name}: {failure}, expected 0x{expected[mode]:X16}");
            }
        }

        Assert.True(failures.Count == 0, $"{what}: {string.Join("; ", failures)}");
    }
}
