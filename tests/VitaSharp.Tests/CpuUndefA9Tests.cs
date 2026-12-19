using System.Runtime.InteropServices;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Backends;
using VitaSharp.Core.Cpu.Native;
using VitaSharp.Core.Memory;
using Xunit.Abstractions;

namespace VitaSharp.Tests;

/// <summary>
/// The Vita's CPU is a Cortex-A9: ARMv7-A with VFPv3 and NEON. User code that runs an encoding it leaves undefined takes
/// the undefined instruction exception. Two kinds, from the encodings cpu-reference-known.txt lists as "undefined on the
/// Cortex-A9":
/// - reserved in every version of the architecture (integer, VFP and NEON opcodes and sizes, a Q register named by an odd
///   D register; ARM ARM ARMv7-A/R, DDI 0406C, A5 to A7 and the "UNDEFINED" lines of A8.8): no compiler emits them, and
///   they exit Undefined at their own address in the interpreter, the IL code, the x64 code and the ARM64 code;
/// - instructions of later CPUs (SDIV/UDIV, VFMA, ARMv8's): code built for another target can have them, and VitaSharp
///   keeps running them although the Cortex-A9 does not.
/// Each case runs one instruction, followed by an SVC, in every backend, from the same state. ARM64 runs natively on
/// ARM64 hosts and in the sandbox elsewhere.
/// </summary>
[Collection("guest")]
public sealed unsafe class CpuUndefA9Tests(GuestMemoryFixture fx, ITestOutputHelper output)
{
    private const uint CodeBase = 0x0010_0000;
    private const uint DataBase = 0x0020_0000;
    private const uint ArmSvc = 0xEF000000;
    private const ushort ThumbSvc = 0xDF00;

    /// <summary>Instruction set ("arm" or "thumb"), the encoding (a 32-bit Thumb one with its first halfword in the
    /// high bits), and what it is.</summary>
    public static readonly TheoryData<string, uint, string> ReservedInEveryArchitecture = new()
    {
        { "arm", 0xF2201840, "vadd.i32 q with an odd Vd (Q = 1 needs even D registers)" },
        { "arm", 0xF2300000, "vhadd.s64 d0, d0, d0 (no 64-bit elements)" },
        { "arm", 0xF3100910, "vmul.p16 d0, d0, d0 (polynomials have 8 bits)" },
        { "arm", 0xF2000B00, "vqdmulh.s8 d0, d0, d0 (16 and 32 bits only)" },
        { "arm", 0xF3300D10, "vmul.f32 with bits 21 and 20 set" },
        { "arm", 0xF2200E10, "three registers, A = 1110, B = 1, U = 0" },
        { "arm", 0xF2801F00, "three registers of different lengths, A = 1111" },
        { "arm", 0xF2800040, "vmla.i8 d0, d0, d0[0] (no 8-bit scalars)" },
        { "arm", 0xF2880B10, "two registers and a shift, A = 1011" },
        { "arm", 0xF2880410, "vsri with U = 0" },
        { "arm", 0xF3BC0000, "vrev64.64 d0, d0" },
        { "arm", 0xF3BA0100, "vuzp.32 d0, d0 (Q registers only)" },
        { "arm", 0xF3BC0400, "vcls.s64 d0, d0" },
        { "arm", 0xF2800F30, "vmov.i with op = 1 and cmode = 1111" },
        { "arm", 0xF3B00C00, "vdup with imm4 = 0000" },
        { "arm", 0xF4200B0F, "vld with type = 1011" },
        { "arm", 0xF42008CF, "vld2.64 {d0, d1}, [r0]" },
        { "arm", 0xF4800C0F, "store to all lanes" },
        { "thumb", 0xEF201840, "vadd.i32 q with an odd Vd (T32)" },
        { "thumb", 0xEF300000, "vhadd.s64 d0, d0, d0 (T32)" },
        { "thumb", 0xFFBC0000, "vrev64.64 d0, d0 (T32)" },
        { "thumb", 0xF9200B0F, "vld with type = 1011 (T32)" },
        { "arm", 0xE0500291, "multiply, op = 0101" },
        { "arm", 0xE0700291, "multiply, op = 0111" },
        { "arm", 0xE7000291, "signed multiply, op1 = 000, op2 = 100" },
        { "arm", 0xE710F231, "signed multiply, op1 = 001, op2 = 001 (next to SDIV)" },
        { "arm", 0xE7200211, "signed multiply, op1 = 010" },
        { "arm", 0xE7500251, "signed multiply, op1 = 101, op2 = 010 (next to SMMLA)" },
        { "thumb", 0xF0A10001, "modified immediate, op = 0101" },
        { "thumb", 0xF0C10001, "modified immediate, op = 0110 (PKH has registers only)" },
        { "thumb", 0xF1E10001, "modified immediate, op = 1111" },
        { "thumb", 0xF2100001, "plain immediate, op = 00001 (ADDW with S)" },
        { "thumb", 0xF3E00001, "plain immediate, op = 11110" },
        { "thumb", 0xEAA10002, "shifted register, op = 0101" },
        { "thumb", 0xEAD10002, "pkhbt with S = 1" },
        { "thumb", 0xEAC10012, "pkhbt with T = 1" },
        { "thumb", 0xFA010002, "lsl.w with bits 15:12 = 0000" },
        { "thumb", 0xFA61F082, "extend, op1 = 0110" },
        { "thumb", 0xFAB1F002, "parallel, op1 = 011" },
        { "thumb", 0xFA91F032, "sadd16's group, op2 = 11" },
        { "thumb", 0xFAA1F092, "miscellaneous, op1 = 10, op2 = 01 (next to SEL)" },
        { "thumb", 0xFB010022, "multiply, op1 = 000, op2 = 10 (next to MLS)" },
        { "thumb", 0xFB01F042, "mul with bits 7:6 = 01" },
        { "thumb", 0xFB810112, "long multiply, op1 = 000, op2 = 0001 (next to SMULL)" },
        { "thumb", 0xFB91F0E2, "long multiply, op1 = 001, op2 = 1110 (next to SDIV)" },
        { "thumb", 0xFBF10102, "long multiply, op1 = 111" },
        { "thumb", 0xF8410840, "str with P = 0 and W = 0" },
        { "thumb", 0xF8510042, "ldr with bit 6 of the register form" },
        { "thumb", 0xF8610002, "store of size 11" },
        { "thumb", 0xF9510002, "load word with the signed bit" },
        { "arm", 0xEE800A40, "vdiv.f32's opcode with bit 6 set" },
        { "arm", 0xEEB90A40, "vcvt's group, opc2 = 1001" },
        { "arm", 0xEC210B02, "vstmia r1!'s bits with P = U = 0 and W = 1" },
        { "arm", 0xEDB10B02, "vldmdb r1!'s bits with P = U = 1 and W = 1" },
        { "arm", 0xEC410B50, "vmov d0, r0, r1 with bits 7:6 = 01" },
        { "arm", 0xEE000B50, "vmov to a scalar, opc1 = 00, opc2 = 10" },
        { "arm", 0xEE900B10, "vmov.u32 r0, d0[0] (a word has no unsigned form)" },
        { "arm", 0xEEC00B30, "vdup with B:E = 11" },
        { "arm", 0xEEA10B10, "vdup.32 q with an odd Vd" },
        { "thumb", 0xEE800A40, "vdiv.f32's opcode with bit 6 set (T32)" },
        { "thumb", 0xEEC00B30, "vdup with B:E = 11 (T32)" },
    };

    /// <summary>What the Cortex-A9 lacks and a later CPU has: a homebrew built for one can carry it, so VitaSharp runs it.</summary>
    public static readonly TheoryData<string, uint, string> DefinedOnALaterCpu = new()
    {
        { "arm", 0xE710F211, "sdiv r0, r1, r2 (A32, divide extension)" },
        { "arm", 0xE730F211, "udiv r0, r1, r2 (A32, divide extension)" },
        { "arm", 0xEEA00A00, "vfma.f32 s0, s0, s0 (VFPv4)" },
        { "arm", 0xF2000C10, "vfma.f32 d0, d0, d0 (Advanced SIMDv2)" },
        { "arm", 0xF3000F10, "vmaxnm.f32 d0, d0, d0 (ARMv8)" },
        { "thumb", 0xFB91F0F2, "sdiv r0, r1, r2 (T32, divide extension)" },
        { "thumb", 0xFBB1F0F2, "udiv r0, r1, r2 (T32, divide extension)" },
        { "arm", 0xEE900A00, "vfnms.f32 s0, s0, s0 (VFPv4)" },
        { "arm", 0xEEB60A40, "vrintr.f32 s0, s0 (ARMv8)" },
        { "arm", 0xEEB70A40, "vrintx.f32 s0, s0 (ARMv8)" },
    };

    /// <summary>The defined neighbours: the same decoder groups, which keep running.</summary>
    public static readonly TheoryData<string, uint, string> DefinedOnTheA9 = new()
    {
        { "arm", 0xE0000291, "mul r0, r1, r2" },
        { "arm", 0xE0C10392, "smull r0, r1, r2, r3" },
        { "arm", 0xE700F211, "smuad r0, r1, r2 (the SDIV group's neighbour)" },
        { "arm", 0xEE000A00, "vmla.f32 s0, s0, s0 (VFPv3)" },
        { "arm", 0xF2000D10, "vmla.f32 d0, d0, d0 (Advanced SIMD)" },
        { "arm", 0xF2200840, "vadd.i32 q0, q0, q0" },
        { "arm", 0xF2300010, "vqadd.s64 d0, d0, d0 (64-bit elements are valid here)" },
        { "arm", 0xF2300800, "vadd.i64 d0, d0, d0" },
        { "arm", 0xF3300440, "vshl.u64 q0, q0, q0 (by a register: every size)" },
        { "arm", 0xF3000540, "vrshl.u8 q0, q0, q0" },
        { "arm", 0xF3200F00, "vpmin.f32 d0, d0, d0 (D registers only)" },
        { "arm", 0xF3000910, "vmul.p8 d0, d0, d0" },
        { "arm", 0xF3BA0140, "vuzp.32 q0, q0" },
        { "arm", 0xF3B60600, "vcvt.f16.f32 d0, q0 (the half-precision extension the A9 has)" },
        { "arm", 0xF3BB0400, "vrecpe.u32 d0, d0" },
        { "arm", 0xF2800E30, "vmov.i64 d0, #0" },
        { "thumb", 0xFB01F002, "mul r0, r1, r2 (T32)" },
        { "thumb", 0xFB820103, "smull r0, r1, r2, r3 (T32)" },
        { "arm", 0xE0410392, "umaal r0, r1, r2, r3 (next to op = 0101)" },
        { "arm", 0xE0610392, "mls r1, r2, r3, r0 (next to op = 0111)" },
        { "arm", 0xE7410312, "smlald r0, r1, r2, r3" },
        { "arm", 0xE75031D2, "smmls r0, r2, r1, r3" },
        { "thumb", 0xEAC10002, "pkhbt r0, r1, r2" },
        { "thumb", 0xEAC10022, "pkhtb r0, r1, r2, asr #32" },
        { "thumb", 0xF2010001, "addw r0, r1, #1" },
        { "thumb", 0xF3C10007, "ubfx r0, r1, #0, #8" },
        { "thumb", 0xFA51F082, "uxtab r0, r1, r2" },
        { "thumb", 0xFAD1F002, "ssub16 r0, r1, r2" },
        { "thumb", 0xFAB1F081, "clz r0, r1" },
        { "thumb", 0xFB113032, "smlatt r0, r1, r2, r3" },
        { "thumb", 0xFBC201D3, "smlaldx r0, r1, r2, r3" },
        { "thumb", 0xFBE20163, "umaal r0, r1, r2, r3 (T32)" },
        { "thumb", 0xF85D0B04, "ldr r0, [sp], #4 (P = 0, W = 1)" },
        { "thumb", 0xF85D0C04, "ldr r0, [sp, #-4] (P = 1, W = 0)" },
        { "arm", 0xEE800A00, "vdiv.f32 s0, s0, s0" },
        { "arm", 0xEEB80A40, "vcvt.f32.u32 s0, s0" },
        { "arm", 0xED2D0B02, "vpush {d0}" },
        { "arm", 0xECBD0B02, "vpop {d0}" },
        { "arm", 0xEC410B10, "vmov d0, r0, r1" },
        { "arm", 0xEE000B10, "vmov.32 d0[0], r0" },
        { "arm", 0xEEC00B10, "vdup.8 d0, r0" },
        { "thumb", 0xEEE01B10, "vdup.8 q0, r1 (an odd core register)" },
        { "arm", 0xEEA00B10, "vdup.32 q0, r0" },
    };

    [Theory]
    [MemberData(nameof(ReservedInEveryArchitecture))]
    public void ReservedEncodingExitsUndefinedInEveryBackend(string set, uint encoding, string what)
    {
        List<string> failures = RunEverywhere(set == "thumb", encoding, expectUndefined: true);
        Assert.True(failures.Count == 0, $"{what} ({encoding:X8}): {string.Join("; ", failures)}");
    }

    [Theory]
    [MemberData(nameof(DefinedOnTheA9))]
    [MemberData(nameof(DefinedOnALaterCpu))]
    public void DefinedInstructionStillRunsInEveryBackend(string set, uint encoding, string what)
    {
        List<string> failures = RunEverywhere(set == "thumb", encoding, expectUndefined: false);
        Assert.True(failures.Count == 0, $"{what} ({encoding:X8}): {string.Join("; ", failures)}");
    }

    /// <summary>The reference Cortex-A9 (Unicorn) agrees with the cases: the undefined ones are undefined there, the
    /// neighbours are not.</summary>
    [NativeFact(unicorn: true)]
    public void TheReferenceCortexA9AgreesWithTheCases()
    {
        using var reference = new CortexA9Reference();
        var failures = new List<string>();
        foreach ((TheoryData<string, uint, string> cases, bool undefined) in new[]
        {
            (ReservedInEveryArchitecture, true), (DefinedOnALaterCpu, true), (DefinedOnTheA9, false),
        })
        {
            foreach (object[] row in cases)
            {
                bool thumb = (string)row[0] == "thumb";
                uint encoding = (uint)row[1];
                CortexA9Reference.Outcome outcome = RunReference(reference, thumb, encoding);
                if ((outcome == CortexA9Reference.Outcome.Undefined) != undefined)
                {
                    failures.Add($"{row[2]} ({encoding:X8}): reference {outcome}");
                }
            }
        }

        Assert.True(failures.Count == 0, string.Join("; ", failures));
    }

    /// <summary>No encoding the Cortex-A9 runs is refused: over the NEON space (every operation bit, random registers, ARM
    /// and Thumb), what the decoder calls undefined is undefined in the reference too.</summary>
    [NativeFact(unicorn: true)]
    public void EveryNeonEncodingTheDecoderRefusesIsUndefinedInTheReference()
    {
        using var reference = new CortexA9Reference();
        var random = new Random(4321);
        var failures = new SortedDictionary<string, string>(StringComparer.Ordinal); // one example per operation
        int refused = 0;
        foreach (uint encoding in NeonEncodings(random))
        {
            bool loadStore = (encoding >> 24) == 0xF4;
            bool thumb = random.Next(2) != 0;
            uint word = !thumb ? encoding : loadStore ? (encoding & 0x00FF_FFFF) | 0xF900_0000
                : 0xEF00_0000 | ((encoding & 0x0100_0000) << 4) | (encoding & 0x00FF_FFFF);
            DecodedInst inst = thumb ? Decoder.DecodeThumb32(word, 0, false, 14) : Decoder.DecodeArm(word, 0);
            if (inst.Op is not (Op.A32_Udf or Op.T32_Udf))
            {
                continue;
            }

            refused++;
            Assert.True(inst.EndsBlock, $"{word:X8}: an undefined instruction ends its block");
            CortexA9Reference.Outcome outcome = RunReference(reference, thumb, word);
            if (outcome != CortexA9Reference.Outcome.Undefined)
            {
                uint group = encoding & (loadStore ? 0x00A0_0F00u : 0x0180_0F10u);
                failures.TryAdd($"operation {group:X8}", $"{(thumb ? "thumb" : "arm")} {word:X8}: reference {outcome}");
            }
        }

        output.WriteLine($"{refused} refused encodings");
        Assert.True(failures.Count == 0, string.Join("; ", failures.Values));
        Assert.True(refused > 10_000, $"only {refused} encodings refused: the reserved ones are not recognised");
    }

    /// <summary>The same in the integer and VFP spaces, A32, T32 and T16: every operation bit, random registers, also with the
    /// fields some encodings need all ones. NEON has its own test, and other coprocessors depend on the system.</summary>
    [NativeFact(unicorn: true)]
    public void EveryIntegerAndVfpEncodingTheDecoderRefusesIsUndefinedInTheReference()
    {
        using var reference = new CortexA9Reference();
        var failures = new SortedDictionary<string, string>(StringComparer.Ordinal); // one example per operation
        var refused = new SortedDictionary<ArmSet, int>();
        foreach ((ArmSet set, uint word) in IntegerAndVfpEncodings(new Random(8765)))
        {
            DecodedInst inst = ArmForms.Decode(set, word, 0);
            if (inst.Op is not (Op.A32_Udf or Op.T32_Udf or Op.T16_Udf))
            {
                continue;
            }

            refused[set] = refused.GetValueOrDefault(set) + 1;
            Assert.True(inst.EndsBlock, $"{word:X8}: an undefined instruction ends its block");
            uint encoding = set == ArmSet.Thumb16 ? word << 16 : word; // the first halfword is the high one
            CortexA9Reference.Outcome outcome = RunReference(reference, set != ArmSet.Arm, encoding);
            if (outcome != CortexA9Reference.Outcome.Undefined)
            {
                uint operation = set == ArmSet.Thumb16 ? word & 0xFF00 : word & 0xFFF0_0000;
                failures.TryAdd($"{set} {operation:X8}", $"{set} {word:X8}: reference {outcome}");
            }
        }

        output.WriteLine(string.Join(", ", refused.Select(count => $"{count.Value} refused {count.Key}")));
        foreach (string failure in failures.Values)
        {
            output.WriteLine(failure);
        }

        Assert.True(failures.Count == 0, $"{failures.Count} operations: {string.Join("; ", failures.Values.Take(20))}");
        Assert.True(refused.GetValueOrDefault(ArmSet.Arm) > 10_000 && refused.GetValueOrDefault(ArmSet.Thumb32) > 10_000, "the reserved encodings are not recognised");
    }

    private static IEnumerable<(ArmSet Set, uint Word)> IntegerAndVfpEncodings(Random random)
    {
        for (uint halfword = 0; halfword < 0xE800; halfword++)
        {
            yield return (ArmSet.Thumb16, halfword);
        }

        // bits 27:16 (ARM) or the first halfword (Thumb) and bits 11:4; 15:12 random and all ones
        for (uint operation = 0; operation < 0x10_0000 + 0x18_0000; operation++)
        {
            bool thumb = operation >= 0x10_0000;
            uint high = thumb ? 0xE800 + ((operation - 0x10_0000) >> 8) : 0xE000 + (operation >> 8);
            uint word = (high << 16) | ((operation & 0xFF) << 4) | (uint)random.Next(16);
            bool coprocessor = (word & 0x0C00_0000) == 0x0C00_0000 && (!thumb || (word >> 28) != 0xF || (word & 0x0F00_0000) >= 0x0C00_0000);
            bool neon = thumb && ((word & 0xEF00_0000) == 0xEF00_0000 || (word & 0xFF10_0000) == 0xF900_0000);
            if (neon || (coprocessor && (word & 0x0000_0E00) != 0x0000_0A00))
            {
                continue;
            }

            ArmSet set = thumb ? ArmSet.Thumb32 : ArmSet.Arm;
            yield return (set, word | ((uint)random.Next(16) << 12));
            yield return (set, word | 0xF000);
        }
    }

    /// <summary>The ARM form of the NEON space: data processing (bits 24:16 and 11:4) and loads and stores (bits 23, 22,
    /// 21 and 11:4, base R1, no write-back), the register fields random.</summary>
    private static IEnumerable<uint> NeonEncodings(Random random)
    {
        for (uint operation = 0; operation < 0x2_0000; operation++)
        {
            uint registers = (uint)random.Next(0x100);
            yield return 0xF200_0000 | ((operation >> 8) << 16) | ((registers >> 4) << 12) | ((operation & 0xFF) << 4) | (registers & 0xF);
        }

        for (uint operation = 0; operation < 0x800; operation++)
        {
            uint vd = (uint)random.Next(0x10);
            yield return 0xF401_000F | ((operation >> 8) << 21) | (vd << 12) | ((operation & 0xFF) << 4);
        }
    }

    private static CortexA9Reference.Outcome RunReference(CortexA9Reference reference, bool thumb, uint encoding)
    {
        const uint CodeAddress = CortexA9Reference.CodeBase + 0x4000;
        byte[] code = thumb ? BitConverter.GetBytes((encoding << 16) | (encoding >> 16)) : BitConverter.GetBytes(encoding);
        reference.WriteCode(CodeAddress, code);
        for (int r = 0; r < 15; r++)
        {
            reference.Core[r] = CortexA9Reference.DataBase + 0x100;
        }

        reference.Cpsr = 0x10 | (thumb ? 0x20u : 0);
        reference.Fpscr = 0x0300_0000;
        return reference.Run(CodeAddress, thumb, 1);
    }

    private void MapCode(bool thumb, uint encoding)
    {
        if (fx.Memory.FindBlock(CodeBase) == null)
        {
            fx.Memory.MapFixed(CodeBase, 0x1000, "undefined on the A9 code");
        }

        if (fx.Memory.FindBlock(DataBase) == null)
        {
            fx.Memory.MapFixed(DataBase, 0x10000, "undefined on the A9 data");
        }

        Span<byte> code = GuestMemory.Span(CodeBase, 8);
        if (thumb)
        {
            BitConverter.TryWriteBytes(code, (ushort)(encoding >> 16));
            BitConverter.TryWriteBytes(code[2..], (ushort)encoding);
            BitConverter.TryWriteBytes(code[4..], ThumbSvc);
        }
        else
        {
            BitConverter.TryWriteBytes(code, encoding);
            BitConverter.TryWriteBytes(code[4..], ArmSvc);
        }
    }

    private static void Init(CpuState* state, bool thumb)
    {
        *state = default;
        state->MemBase = GuestMemory.Base;
        for (int r = 0; r < 13; r++)
        {
            state->R[r] = (uint)(3 + r * 7);
        }

        state->R[13] = DataBase + 0x100;
        state->R[15] = CodeBase;
        state->Thumb = thumb ? 1u : 0;
        state->Cpsr = 0x10;
        state->Fpscr = 0x0300_0000;
        state->CheckWindow = 0;
        state->LinkBreak = 1;
    }

    /// <summary>The backends whose exit differs from the expected one (Undefined at the instruction, or the SVC after it).</summary>
    private List<string> RunEverywhere(bool thumb, uint encoding, bool expectUndefined)
    {
        MapCode(thumb, encoding);
        var failures = new List<string>();
        CpuState* state = CpuState.Allocate();
        try
        {
            Block block = BlockBuilder.Build(CodeBase, thumb);
            output.WriteLine($"decoded: {string.Join(" ", block.Insts.Select(i => $"{i.Raw:X8}:{i.Op}"))}");
            Init(state, thumb);
            Check("interpreter", Guard(() => CpuCore.Interpret(state, block)), state, expectUndefined, failures);

            CompiledBlock? il = IlJitCompiler.Instance.Compile(BlockBuilder.Build(CodeBase, thumb));
            if (il?.Managed == null)
            {
                failures.Add("IL: the backend rejected the block");
            }
            else
            {
                Init(state, thumb);
                Check("IL", Guard(() => il.Managed(state)), state, expectUndefined, failures);
            }

            if (RuntimeInformation.ProcessArchitecture == Architecture.X64 && ExecutableMemory.UnsupportedReason == null)
            {
                CompiledBlock? x64 = NativeX64Compiler.Instance.Compile(BlockBuilder.Build(CodeBase, thumb));
                if (x64 == null)
                {
                    failures.Add("x64: the backend rejected the block");
                }
                else
                {
                    Init(state, thumb);
                    Check("x64", Guard(() => NativeRuntime.Instance.Run(state, x64.NativeEntry)), state, expectUndefined, failures);
                }
            }
            else
            {
                output.WriteLine("x64: not this host");
            }

            if (Arm64Runner.SkipReason is { } skip)
            {
                output.WriteLine($"ARM64: not run ({skip})");
            }
            else
            {
                using IArm64Runner runner = Arm64Runner.Create();
                CompiledBlock? arm64 = NativeArm64Compiler.Instance.Compile(BlockBuilder.Build(CodeBase, thumb), runner.Stubs);
                if (arm64 == null)
                {
                    failures.Add("ARM64: the backend rejected the block");
                }
                else
                {
                    Init(state, thumb);
                    Check("ARM64", Guard(() => RunArm64(runner, state, arm64.NativeEntry)), state, expectUndefined, failures);
                }
            }
        }
        finally
        {
            CpuState.Free(state);
        }

        return failures;
    }

    private static void RunArm64(IArm64Runner runner, CpuState* state, nint entry)
    {
        runner.Run(state, entry);
        if (state->CalloutFault != 0)
        {
            NativeRuntime.ThrowPendingFault(state);
        }

        // the block found FPSCR outside the Vita mode at its entry: the dispatcher interprets it
        if (state->TierUpRequest == 2)
        {
            state->TierUpRequest = 0;
            CpuCore.Interpret(state, BlockBuilder.Build(state->R[15], state->Thumb != 0));
        }
    }

    private static string? Guard(Action run)
    {
        try
        {
            run();
            return null;
        }
        catch (Exception e)
        {
            return $"{e.GetType().Name}: {e.Message}";
        }
    }

    private static void Check(string backend, string? error, CpuState* state, bool expectUndefined, List<string> failures)
    {
        if (error != null)
        {
            failures.Add($"{backend}: {error}");
            return;
        }

        if (expectUndefined)
        {
            if (state->Exit != ExitReason.Undefined || state->SvcPc != CodeBase)
            {
                failures.Add($"{backend}: exit {state->Exit} at {state->SvcPc:X8}, expected Undefined at {CodeBase:X8} (the instruction ran)");
            }
        }
        else if (state->Exit != ExitReason.Svc)
        {
            failures.Add($"{backend}: exit {state->Exit} at {state->SvcPc:X8}, expected the SVC after the instruction");
        }
    }
}
