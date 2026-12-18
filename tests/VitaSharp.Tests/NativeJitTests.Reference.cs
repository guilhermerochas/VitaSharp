using System.Text;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Backends;
using VitaSharp.Core.Memory;

namespace VitaSharp.Tests;

/// <summary>
/// Every instruction form the decoder recognises (<see cref="ArmForms"/>), one instruction at a time: the reference
/// Cortex-A9 against the interpreter, the IL backend and the native backend from the same state. Registers, CPSR, FPSCR,
/// D registers, memory and the exception taken must be the same.
/// </summary>
public sealed unsafe partial class NativeJitTests
{
    private const uint ReferenceCode = CortexA9Reference.CodeBase, ReferenceData = CortexA9Reference.DataBase;
    private const int ReferenceDataSize = (int)CortexA9Reference.DataSize, LiteralWindow = 0x1100;

    /// <summary>FPSCR modes: the Vita's (flush to zero, default NaN, nearest) and the others user code can select.</summary>
    private static readonly (string Name, uint Fpscr)[] s_fpModes =
    [
        ("vita", 0x0300_0000), ("ieee", 0), ("toward +inf", 0x0340_0000), ("toward -inf", 0x0380_0000), ("toward 0", 0x03C0_0000),
    ];

    /// <summary>FPSCR.IOC, DZC, OFC, UFC, IXC and IDC: no backend sets the cumulative exception flags.</summary>
    private const uint CumulativeFlags = 0x9F;

    private sealed class ReferenceReport
    {
        public int Forms, Compared, Samples;
        /// <summary>"form [FPSCR mode]" (and the backend, when it is not the interpreter) to the first difference.</summary>
        public readonly SortedDictionary<string, string> Differences = new(StringComparer.Ordinal);
        /// <summary>The forms without a comparison, counted by cause and Op.</summary>
        public readonly SortedDictionary<string, (int Count, string Example)> NotCompared = new(StringComparer.Ordinal);
    }

    /// <summary>
    /// A form without a comparison, or different from the reference, fails unless cpu-reference-known.txt lists it with
    /// the cause (each cause is tracked separately).
    /// </summary>
    [NativeTheory(unicorn: true)]
    [InlineData("Arm", 1, 1)]
    [InlineData("Thumb16", 4, 4)]
    [InlineData("Thumb16InIt", 4, 4)]
    [InlineData("Thumb32", 1, 1)]
    public void EveryFormMatchesTheReference(string set, int encodings, int states) => CheckForms(set, encodings, states, allFpModes: false);

    [NativeTheory(unicorn: true)]
    [InlineData("Arm", 2, 10)]
    [InlineData("Thumb32", 2, 10)]
    [Trait("Category", "Slow")]
    public void EveryFormMatchesTheReferenceInEveryFpMode(string set, int encodings, int states) => CheckForms(set, encodings, states, allFpModes: true);

    private void CheckForms(string set, int encodings, int states, bool allFpModes)
    {
        var known = File.ReadAllLines(Path.Combine(TestRepoRoot.Get(), "tests", "VitaSharp.Tests", "cpu-reference-known.txt"))
            .Where(line => line.Length > 0 && line[0] != '#').ToHashSet(StringComparer.Ordinal);
        ReferenceReport report = CompareForms(Enum.Parse<ArmSet>(set), encodings, states, allFpModes);
        output.WriteLine($"{set}: {report.Forms} forms, {report.Compared} compared, {report.Forms - report.Compared} not, {report.Samples} samples, {report.Differences.Count} differences");
        int unexpected = 0;
        foreach ((string key, string example) in report.Differences.Concat(
            report.NotCompared.Select(group => KeyValuePair.Create($"{group.Key} x{group.Value.Count}", group.Value.Example))))
        {
            if (!known.Contains(key))
            {
                unexpected++;
                output.WriteLine($"NEW|{key}|{example}");
            }
        }

        Assert.True(unexpected == 0, $"{unexpected} forms without a comparison or different from the reference (see output)");
    }

    private ReferenceReport CompareForms(ArmSet set, int encodingsPerForm, int states, bool allFpModes)
    {
        using var arena = new ArenaScope();
        EnsureGuestPages();
        fx.Memory.MapFixed(ReferenceCode, CortexA9Reference.CodeSize, "reference code");

        using var reference = new CortexA9Reference();
        reference.Read(ReferenceCode, GuestMemory.Span(ReferenceCode, 0x1000));
        var report = new ReferenceReport();
        var random = new Random(1234);
        CpuState* state = CpuState.Allocate();
        uint address = ReferenceCode + 0x2000;
        try
        {
            foreach ((ArmForm form, List<uint> encodings) in ArmForms.Enumerate(set, 24, 99))
            {
                report.Forms++;
                int done = 0;
                string reason = "unpredictable";
                IReadOnlyList<uint> candidates = encodings;
                int wanted = encodingsPerForm;
                if (ChosenEncodings(form) is { } systemRegisters)
                {
                    candidates = systemRegisters;
                    wanted = systemRegisters.Length;
                }

                foreach (uint encoding in candidates)
                {
                    DecodedInst inst = ArmForms.Decode(set, encoding, address);
                    if (CpuFuzzTests.IsUnpredictable(inst, set != ArmSet.Arm) || ReadsPcUnpredictably(inst))
                    {
                        continue;
                    }

                    address += 16;
                    if (CompareEncoding(reference, state, random, form, encoding, address, states, allFpModes, report, ref reason) && ++done == wanted)
                    {
                        break;
                    }
                }

                if (done > 0)
                {
                    report.Compared++;
                }
                else
                {
                    string group = $"not compared, {reason}: {form.Set} {form.Op}";
                    report.NotCompared[group] = report.NotCompared.TryGetValue(group, out (int Count, string Example) old)
                        ? (old.Count + 1, old.Example)
                        : (1, $"{encodings[0]:X8}");
                }
            }
        }
        finally
        {
            CpuState.Free(state);
            fx.Memory.Free(ReferenceCode); // the other tests of the process see no extra block
        }

        return report;
    }

    /// <summary>The PC as an operand, or an index register LDRD loads, where the ARM ARM says UNPREDICTABLE, beyond <see cref="CpuFuzzTests.IsUnpredictable"/>.</summary>
    private static bool ReadsPcUnpredictably(DecodedInst inst)
    {
        uint raw = inst.Raw;
        uint field12 = (raw >> 12) & 0xF;
        uint field0 = raw & 0xF;
        return inst.Op switch
        {
            Op.A32_Multiply => field12 == 15,
            Op.A32_LdStExtra => field12 == 15 || (field12 == 14 && (raw & 0x0010_0040) == 0x40) || // LDRD/STRD of R14 and the PC
                                ((raw & 0x0040_0000) == 0 && field0 == 15) ||
                                ((raw & 0x0050_00F0) == 0xD0 && (field0 & ~1u) == field12), // LDRD: "m == t || m == t2"
            Op.A32_SignedMultiplyMedia => field12 == 15 && ((raw >> 20) & 7) is 4 or 5,
            Op.A32_Bx or Op.A32_BlxReg => field0 == 15 && (raw & 0xF0) != 0x10, // BX PC is defined, BXJ/BLX PC are not
            Op.T32_LongMul => field12 is 13 or 15,
            _ => false,
        };
    }

    /// <summary>MRC/MCR name one of 2^14 system registers; these are the ones the Cortex-A9 lets user code use:
    /// TPIDRURO (read only), TPIDRURW and the CP15 barriers. Other encodings random bits rarely hit are named here too.</summary>
    private static uint[]? ChosenEncodings(ArmForm form) => form.Op switch
    {
        Op.A32_Mrc or Op.T32_Mrc => [0xEE1D3F70, 0xEE1D4F50],
        Op.A32_Bx => [0xE12FFF11, 0xE12FFF1F], // BX PC reads the address plus 8
        Op.A32_Mcr or Op.T32_Mcr => [0xEE0D3F50, 0xEE073FBA, 0xEE073F9A, 0xEE073F95],
        _ => null,
    };

    /// <summary>One encoding from several states; false when the reference could not run it.</summary>
    private static bool CompareEncoding(CortexA9Reference reference, CpuState* state, Random random, ArmForm form, uint encoding, uint address, int states, bool allFpModes,
        ReferenceReport report, ref string reason)
    {
        bool thumb = form.Set != ArmSet.Arm;
        bool inIt = form.Set == ArmSet.Thumb16InIt;
        Span<byte> code = stackalloc byte[6];
        int length = 0;
        uint at = address;
        var insts = new List<DecodedInst>();
        if (inIt)
        {
            BitConverter.TryWriteBytes(code, (ushort)0xBFE8); // IT AL
            insts.Add(ArmForms.Decode(ArmSet.Thumb16, 0xBFE8, address));
            length = 2;
            at += 2;
        }

        DecodedInst inst = ArmForms.Decode(form.Set, encoding, at);
        insts.Add(inst);
        if (form.Set == ArmSet.Thumb32)
        {
            BitConverter.TryWriteBytes(code, (encoding << 16) | (encoding >> 16));
            length = 4;
        }
        else
        {
            BitConverter.TryWriteBytes(code[length..], form.Set == ArmSet.Arm ? encoding : (ushort)encoding);
            length += inst.Size;
        }

        reference.WriteCode(address, code[..length]);
        code[..length].CopyTo(GuestMemory.Span(address, length)); // a data access may reach the code of earlier instructions
        var block = new Block { Start = address, End = address + (uint)length, Thumb = thumb, Insts = insts.ToArray(), Cycles = 1 };
        bool simd = form.Op.ToString().StartsWith("Vfp_", StringComparison.Ordinal) || form.Op.ToString().StartsWith("Neon_", StringComparison.Ordinal);
        bool undefinedInUserMode = form.Op is Op.A32_Srs or Op.A32_Rfe or Op.T32_Srs or Op.T32_Rfe;
        int samples = states;
        int done = 0;
        bool tlsRegister = form.Op is Op.A32_Mrc or Op.A32_Mcr or Op.T32_Mrc or Op.T32_Mcr;
        CompiledBlock? native = null, il = null;
        for (int attempt = 0; done < samples && attempt < samples * 8 + 24; attempt++)
        {
            (string mode, uint fpscr) = s_fpModes[simd && allFpModes ? done % s_fpModes.Length : 0];
            var start = new ReferenceState(random, fpscr, thumb, attempt);
            if (tlsRegister)
            {
                reference.Tls = start.Tls;
            }

            start.Apply(reference);
            byte[] literals = new byte[2 * LiteralWindow];
            reference.Read(address - LiteralWindow, literals);
            CortexA9Reference.Outcome outcome = reference.Run(address, thumb, insts.Count);
            if (outcome is CortexA9Reference.Outcome.MemoryFault or CortexA9Reference.Outcome.Other)
            {
                reason = outcome.ToString();
                continue;
            }

            if (outcome == CortexA9Reference.Outcome.Undefined && !undefinedInUserMode)
            {
                // an encoding the architecture leaves undefined: the NEON handlers are not safe with those
                reason = "undefined on the Cortex-A9";
                return false;
            }

            done++;
            report.Samples++;
            byte[] expectedData = new byte[ReferenceDataSize];
            reference.Read(ReferenceData, expectedData);
            byte[] expectedLiterals = new byte[literals.Length];
            reference.Read(address - LiteralWindow, expectedLiterals);
            native ??= NativeX64Compiler.Instance.Compile(block) ?? throw new InvalidOperationException($"{form}: the native backend rejected it");
            il ??= IlJitCompiler.Instance.Compile(block) ?? throw new InvalidOperationException($"{form}: the IL backend rejected it");
            uint expectedTls = tlsRegister ? reference.ReadTlsKeepingState() : 0;
            string interpreted = "";
            for (int backend = 0; backend < 3; backend++)
            {
                start.Apply(state, address);
                literals.CopyTo(GuestMemory.Span(address - LiteralWindow, literals.Length));
                string? error = backend switch
                {
                    0 => Guard(() => CpuCore.Interpret(state, block)),
                    1 => Guard(() => il.Managed!(state)),
                    _ => Guard(() => RunNative(state, native.NativeEntry)),
                };
                string difference = error ?? CompareWithReference(reference, state, outcome, expectedData, expectedLiterals, address);
                if (tlsRegister && error == null && state->TpidrUrw != expectedTls)
                {
                    difference += $" TPIDRURW {state->TpidrUrw:X8}, reference {expectedTls:X8}";
                }

                if (backend == 0)
                {
                    interpreted = difference;
                    if (difference.Length > 0)
                    {
                        report.Differences.TryAdd($"{form} [{mode}]", $"{encoding:X8} {difference} from {start.Describe()}");
                    }
                }
                else if (difference != interpreted)
                {
                    report.Differences.TryAdd($"{form} [{mode}] {(backend == 1 ? "il" : "native")}", $"{encoding:X8} {difference} from {start.Describe()}");
                }
            }
        }

        return done > 0;
    }

    private static string CompareWithReference(CortexA9Reference reference, CpuState* state, CortexA9Reference.Outcome outcome, byte[] expectedData,
        byte[] expectedLiterals, uint address)
    {
        var text = new StringBuilder();
        ExitReason expectedExit = outcome switch
        {
            CortexA9Reference.Outcome.Undefined => ExitReason.Undefined,
            CortexA9Reference.Outcome.Svc => ExitReason.Svc,
            CortexA9Reference.Outcome.Breakpoint => ExitReason.Breakpoint,
            _ => ExitReason.None,
        };
        ExitReason exit = state->Exit is ExitReason.Yield or ExitReason.FpMode ? ExitReason.None : state->Exit; // scheduling, not an exception
        if (exit != expectedExit)
        {
            text.Append($" exit {exit}, reference {outcome}");
        }

        for (int r = 0; r < 15; r++)
        {
            if ((uint)reference.Core[r] != state->R[r])
            {
                text.Append($" R{r} {state->R[r]:X8}, reference {reference.Core[r]:X8}");
            }
        }

        // a branch to ARM code at an address with bits 1:0 = 10 is UNPREDICTABLE
        bool oddTarget = (reference.Pc & 3) == 2 && (reference.Cpsr & 0x20) == 0;
        if (expectedExit == ExitReason.None && !oddTarget && (reference.Pc & ~1u) != state->R[15])
        {
            text.Append($" PC {state->R[15]:X8}, reference {reference.Pc:X8}");
        }

        const uint CpsrMask = 0xF80F_0020;
        if ((reference.Cpsr & CpsrMask) != (state->Cpsr & CpsrMask))
        {
            text.Append($" CPSR {state->Cpsr & CpsrMask:X8}, reference {reference.Cpsr & CpsrMask:X8}");
        }

        for (int d = 0; d < 32; d++)
        {
            if (reference.Doubles[d] != state->D[d])
            {
                text.Append($" D{d} {state->D[d]:X16}, reference {reference.Doubles[d]:X16}");
            }
        }

        if ((reference.Fpscr & ~CumulativeFlags) != (state->Fpscr & ~CumulativeFlags))
        {
            text.Append($" FPSCR {state->Fpscr:X8}, reference {reference.Fpscr:X8}");
        }

        if (!GuestMemory.Span(ReferenceData, ReferenceDataSize).SequenceEqual(expectedData))
        {
            text.Append(" data memory");
        }

        if (!GuestMemory.Span(address - LiteralWindow, expectedLiterals.Length).SequenceEqual(expectedLiterals))
        {
            text.Append(" memory around the instruction");
        }

        return text.ToString();
    }

    private sealed class ReferenceState
    {
        private static readonly uint[] s_edges = [0, 1, 0x7FFF_FFFF, 0x8000_0000, 0xFFFF_FFFF, 0x7FFF, 0x8000, 0xFF, 0x80];
        private readonly uint[] _core = new uint[15];
        private readonly ulong[] _doubles = new ulong[32];
        private readonly byte[] _data = new byte[ReferenceDataSize];
        private readonly uint _cpsr, _fpscr;

        public ReferenceState(Random random, uint fpscr, bool thumb, int attempt)
        {
            for (int r = 0; r < 15; r++)
            {
                uint pointer = ReferenceData + 0x1800 + (uint)random.Next(0x200) * 4;
                _core[r] = (attempt & 1) == 0
                    ? random.Next(3) == 0 ? (uint)random.Next(64) : pointer
                    : random.Next(2) == 0 ? s_edges[random.Next(s_edges.Length)] : (uint)random.NextInt64();
            }

            for (int d = 0; d < 32; d++)
            {
                _doubles[d] = CpuFuzzTests.RandomSpecialSimd(random);
            }

            random.NextBytes(_data);
            _cpsr = (uint)random.Next(32) << 27 | (uint)random.Next(16) << 16 | 0x10 | (thumb ? 0x20u : 0);
            _fpscr = (uint)random.Next(16) << 28 | fpscr;
            Tls = (uint)random.NextInt64();
        }

        public uint Tls { get; }

        public void Apply(CortexA9Reference reference)
        {
            reference.Cpsr = _cpsr;
            reference.Fpscr = _fpscr;
            for (int r = 0; r < 15; r++)
            {
                reference.Core[r] = _core[r];
            }

            _doubles.CopyTo(reference.Doubles);
            reference.Write(ReferenceData, _data);
        }

        public void Apply(CpuState* state, uint address)
        {
            *state = default;
            state->MemBase = GuestMemory.Base;
            for (int r = 0; r < 15; r++)
            {
                state->R[r] = _core[r];
            }

            state->R[15] = address;
            state->Cpsr = _cpsr;
            state->Fpscr = _fpscr;
            state->TpidrUro = CortexA9Reference.TlsReadOnly;
            state->TpidrUrw = Tls;
            for (int d = 0; d < 32; d++)
            {
                state->D[d] = _doubles[d];
            }

            _data.CopyTo(GuestMemory.Span(ReferenceData, ReferenceDataSize));
        }

        public string Describe() => $"R=[{string.Join(' ', _core.Select(v => v.ToString("X")))}] cpsr={_cpsr:X8} fpscr={_fpscr:X8} D=[{string.Join(' ', _doubles.Take(8).Select(v => v.ToString("X16")))}]";
    }
}
