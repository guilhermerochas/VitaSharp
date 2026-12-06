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
    private const uint NegInfinity = 0xFF80_0000;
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
    /// The NaN fix changes nothing else: 12 forms x 4 FPSCR modes x 2000 operand sets of edge values (zeros, denormals,
    /// the smallest normal, infinities, the products FZ rounds) and random non-NaN bits, run in the interpreter, the IL
    /// code and the x64 code. The three agree on every case; every result is hashed bit by bit, NaNs included, and the
    /// digest is the one the code gave BEFORE the fix (release/20261129 cd334606, same cases). The only exceptions are
    /// the samples in <see cref="s_productNaNSamples"/>: each must be an infinity * zero product without a NaN operand
    /// and give the ARM default NaN now; the digest takes the old value for them, so any other changed bit fails.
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
        var wrongProductNaNs = new List<string>();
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
                        if (s_productNaNSamples.Contains(sampleIndex))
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

        output.WriteLine($"digest 0x{digest:X16}, {productNaNs} product NaNs");
        Assert.True(disagreements.Count == 0, "backends disagree: " + string.Join("; ", disagreements));
        Assert.True(wrongProductNaNs.Count == 0, "not the ARM default NaN of an infinity * zero product: " + string.Join("; ", wrongProductNaNs));
        Assert.Equal(s_productNaNSamples.Count, productNaNs);
        Assert.True(digest == DigestBeforeTheFix, $"digest 0x{digest:X16}, before the fix 0x{DigestBeforeTheFix:X16}");
    }
}
