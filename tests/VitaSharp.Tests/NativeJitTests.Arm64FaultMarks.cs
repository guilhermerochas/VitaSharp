using VitaSharp.Core.Capture;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Backends;
using VitaSharp.Core.Cpu.Native;
using VitaSharp.Core.Memory;

namespace VitaSharp.Tests;

/// <summary>
/// Grouped dirty-page marks in ARM64 blocks whose data aborts come through host faults
/// (<see cref="Arm64Emitter.GroupFaultMarks"/>): stores through one base share the marks of the group's two ends, and
/// whatever stops the block in between (a fault, a sweep of the marks by another thread), no store made is left without
/// its mark and no other page gets one.
/// </summary>
public sealed unsafe partial class NativeJitTests
{
    private const string Vstm64 = "ECA00B10,EAFFFFFE";           // vstmia r0!, {d0-d7}
    private const string Stm32 = "E8A003FC,EAFFFFFE";            // stmia r0!, {r2-r9}
    private const string TwoVstm = "ECA00B08,ECA08B08,EAFFFFFE"; // vstmia r0!, {d0-d3}; vstmia r0!, {d8-d11}
    private const string ThreeFields = "E5801000,E5803004,E5802008,EAFFFFFE"; // str r1, [r0]; str r3, [r0, #4]; str r2, [r0, #8]

    /// <summary>Sets what the tests here change and puts it back.</summary>
    private sealed class FaultMarkScope : IDisposable
    {
        private readonly bool _grouped = Arm64Emitter.GroupFaultMarks, _faults = HostFaultAborts.Arm64FaultExits, _wide = NativeArm64Compiler.WideVfp;

        public FaultMarkScope()
        {
            HostFaultAborts.Arm64FaultExits = true;
            NativeArm64Compiler.WideVfp = true;
        }

        public void Dispose()
        {
            Arm64Emitter.GroupFaultMarks = _grouped;
            HostFaultAborts.Arm64FaultExits = _faults;
            NativeArm64Compiler.WideVfp = _wide;
        }
    }

    /// <summary>The dirty-page bytes of the test data and the pages around it.</summary>
    private static Span<byte> DataPageMarks() =>
        new(DirtyPages.Table + (DataBase >> DirtyPages.PageShift) - 1, (int)(DataSize >> DirtyPages.PageShift) + 2);

    private static (int Stores, int Marks) CountPageMarks(string words, bool grouped)
    {
        Arm64Emitter.GroupFaultMarks = grouped;
        Arm64BlockCost? cost = Arm64BlockCost.Of(AbortMatrixBlock(false, words), null, out (int Stores, int Marks) marking);
        Assert.NotNull(cost);
        return marking;
    }

    /// <summary>The marks of the code on the way through: one set for the group (its two ends), not one per store.</summary>
    [Theory]
    [InlineData(Vstm64, 8, 2)]
    [InlineData(Stm32, 8, 2)]
    [InlineData(TwoVstm, 8, 2)] // one group over two instructions
    [InlineData(ThreeFields, 3, 2)]
    [InlineData("E5801000,E5803004,EAFFFFFE", 2, 2)]          // two stores: nothing to gain
    [InlineData("E5801000,E5883004,E5802008,EAFFFFFE", 3, 3)] // another base (r8) in between: no group
    [InlineData("E5801000,E5803004,E1882F91,E5802008,E5801000,EAFFFFFE", 4, 4)] // strex r2, r1, [r8] ends the group
    public void Arm64FaultExitBlocksGroupTheirMarks(string words, int stores, int groupedMarks)
    {
        EnsureGuestPages();
        using var scope = new FaultMarkScope();
        if (!HostFaultAborts.Supported)
        {
            return; // the cache guards every access instead
        }

        Assert.Equal((stores, stores), CountPageMarks(words, grouped: false));
        Assert.Equal((stores, groupedMarks), CountPageMarks(words, grouped: true));
    }

    /// <summary>
    /// A fault in the middle of a group: the pages of the stores made are marked when the block leaves, and no other one.
    /// r0 starts <paramref name="before"/> bytes before the end of a page; the page after that one is unmapped when
    /// <paramref name="nextUnmapped"/> (a store faults there), and r8 points to an unmapped page (a load faults).
    /// </summary>
    [Arm64SandboxTheory]
    [InlineData("E5801000,E5982000,E5803004,E5803008,EAFFFFFE", 0x800, false, 1)]          // str; ldr r2, [r8]; str; str
    [InlineData("E5801000,E5806800,E5803004,E5982000,E5803008,EAFFFFFE", 0x800, false, 2)] // with str r6, [r0, #0x800]
    [InlineData("E5982000,E5801000,E5803004,E5803008,EAFFFFFE", 0x800, false, 0)]          // the load comes first
    [InlineData(Vstm64, 32, true, 1)] // the fifth store
    [InlineData(Vstm64, 4, true, 0)]  // the first one, which runs into the unmapped page
    [InlineData(Vstm64, 0, true, 0)]  // the first one
    [InlineData(Stm32, 16, true, 1)]
    [InlineData(TwoVstm, 48, true, 1)]
    [InlineData(TwoVstm, 32, true, 1)] // the second instruction's first store: the first instruction's are marked
    public void Arm64FaultInsideAGroupMarksItsStores(string words, uint before, bool nextUnmapped, int pages)
    {
        EnsureGuestPages();
        if (!HostFaultAborts.Supported || !EndOfDataIsUnmapped())
        {
            return;
        }

        uint next = nextUnmapped ? DataBase + DataSize : DataBase + 0x3000;
        int lastMapped = (int)((next - DataBase) >> DirtyPages.PageShift); // its index in DataPageMarks
        using var scope = new FaultMarkScope();
        CpuState* s = CpuState.Allocate();
        try
        {
            using IArm64Runner runner = FaultRunner();
            foreach (bool grouped in new[] { false, true })
            {
                Arm64Emitter.GroupFaultMarks = grouped;
                CompiledBlock compiled = NativeArm64Compiler.Instance.Compile(AbortMatrixBlock(false, words), runner.Stubs)!;
                AbortMatrixState(s, false, next - before, DataBase + 0x100);
                s->R[8] = AbortTestAddress;
                DataPageMarks().Clear();
                RunArm64(runner, s, compiled.NativeEntry);
                Assert.True(s->Exit == ExitReason.DataAbort, $"grouped {grouped}: exit {s->Exit}");
                byte[] expected = new byte[DataPageMarks().Length];
                for (int page = 0; page < pages; page++)
                {
                    expected[lastMapped + page] = 1;
                }

                Assert.Equal(expected, DataPageMarks().ToArray());
            }
        }
        finally
        {
            CpuState.Free(s);
        }
    }

    /// <summary>The pages after the test data have no guest memory (another test may have mapped them).</summary>
    private static bool EndOfDataIsUnmapped() =>
        new ReadOnlySpan<byte>(GuestMemory.MappedTable(GuestMemory.Base) + ((DataBase + DataSize) >> DirtyPages.PageShift), 4).IndexOfAnyExcept((byte)0) < 0;

    /// <summary>The runner of the host, or the sandbox with the unmapped pages the tests here reach protected, as
    /// <see cref="HostFaultAborts"/> leaves them on a device.</summary>
    private static IArm64Runner FaultRunner()
    {
        if (Arm64Runner.Native)
        {
            return Arm64Runner.Create();
        }

        var sandbox = new Arm64Sandbox();
        sandbox.ProtectGuestPage(AbortTestAddress);
        for (uint page = 0; page < 4; page++)
        {
            sandbox.ProtectGuestPage(DataBase + DataSize + page * GuestMemory.PageSize);
        }

        return sandbox;
    }

    /// <summary>
    /// Random stores and loads around page boundaries, with an unmapped page many of them fault on, in the modes of a PC
    /// and of the phone: registers, memory and fault of the interpreter, and exactly the dirty pages of the code that marks
    /// every store, faulted or not.
    /// </summary>
    [Arm64SandboxTheory]
    [InlineData(200, 8301, false, false)]
    [InlineData(200, 8302, true, false)]
    [InlineData(200, 8303, true, true)]
    public void Arm64GroupedFaultMarksMatchOneMarkPerStore(int iterations, int seed, bool phoneModes, bool unaligned)
    {
        EnsureGuestPages();
        if (!HostFaultAborts.Supported || !EndOfDataIsUnmapped() || (phoneModes && Arm64Runner.Native))
        {
            return; // (an ARM64 host's modes are fixed for the process)
        }

        const uint Hole = DataBase + DataSize;
        // qemu-user's signal frame does not say whether the access was a write (WnR, the ESR record of a device's), and an
        // unaligned doubleword faults at the 16 bytes around it there
        uint statusBits = Arm64Runner.Native ? ~0x800u : ~0u, addressBits = Arm64Runner.Native ? ~15u : ~0u;
        var rng = new Random(seed);
        using var modes = new Arm64Modes(phoneModes || Arm64Emitter.NativeFlags, phoneModes || Arm64Emitter.StaticRegs);
        using var scope = new FaultMarkScope();
        CpuState* s = CpuState.Allocate();
        int aborted = 0, fewer = 0, crossing = 0;
        try
        {
            using var arena = new ArenaScope();
            using IArm64Runner runner = FaultRunner();
            for (int it = 0; it < iterations; it++)
            {
                NativeArm64Compiler.WideVfp = phoneModes || rng.Next(2) == 0;
                Arm64Emitter.MaxTempRegisters = it % 3 == 0 ? 2 : int.MaxValue; // the group's base may be spilled
                string words = RandomStoresBlock(rng, unaligned);
                var state = new RandomState(rng) { Fpscr = 0x0300_0000 };
                state.Regs[0] = (rng.Next(4) == 0 ? Hole : DataBase + 0x2000) - (uint)rng.Next(0x60) * 4;
                state.Regs[8] = DataBase + 0x5000 - (uint)rng.Next(0x400) * 4;
                state.Regs[7] = rng.Next(2) == 0 ? DataBase + 0x4000 : Hole; // the loads that fault

                state.Apply(s, false);
                s->AbortGuard = 1;
                Block reference = AbortMatrixBlock(false, words);
                Snapshot expected = Take(s, Guard(() => CpuCore.Interpret(s, reference)));
                (uint, uint) expectedFault = (s->AbortAddr & addressBits, s->AbortStatus & statusBits);
                bool faulted = s->Exit == ExitReason.DataAbort;
                byte[][] marks = new byte[2][];
                byte[][] memory = new byte[2][];
                int[] count = new int[2];
                var faults = new (uint, uint)[2];
                foreach (int grouped in new[] { 0, 1 })
                {
                    count[grouped] = CountPageMarks(words, grouped == 1).Marks;
                    CompiledBlock compiled = NativeArm64Compiler.Instance.Compile(AbortMatrixBlock(false, words), runner.Stubs)!;
                    state.Apply(s, false);
                    s->AbortGuard = 1;
                    DataPageMarks().Clear();
                    Snapshot left = Take(s, Guard(() => RunArm64(runner, s, compiled.NativeEntry)));
                    marks[grouped] = DataPageMarks().ToArray();
                    memory[grouped] = left.Mem;
                    if (faulted)
                    {
                        left.D = expected.D; // UNKNOWN after an abort (CheckAbortMatrix)
                        left.Mem = expected.Mem;
                    }

                    faults[grouped] = (s->AbortAddr, s->AbortStatus);
                    string diff = Diff(expected, left);
                    Assert.True(diff == "" && expectedFault == (s->AbortAddr & addressBits, s->AbortStatus & statusBits), $"{words} grouped {grouped}:{diff} fault {expectedFault} vs {faults[grouped]}");
                }

                Assert.Equal(faults[0], faults[1]);
                Assert.True(memory[0].AsSpan().SequenceEqual(memory[1]), $"{words}: other memory");
                Assert.True(marks[0].AsSpan().SequenceEqual(marks[1]), $"{words} faulted {faulted}: pages {string.Join(' ', marks[0])} one by one, {string.Join(' ', marks[1])} grouped");
                aborted += faulted ? 1 : 0;
                crossing += marks[1].Count(static mark => mark != 0) > 1 ? 1 : 0;
                fewer += count[1] < count[0] ? 1 : 0;
            }
        }
        finally
        {
            Arm64Emitter.MaxTempRegisters = int.MaxValue;
            CpuState.Free(s);
        }

        output.WriteLine($"{iterations} blocks: {aborted} aborted, {crossing} marked two pages or more, {fewer} with fewer marks");
        Assert.True(aborted * 5 > iterations, $"only {aborted} aborts");
        Assert.True(crossing * 5 > iterations, $"only {crossing} blocks on two pages");
        Assert.True(fewer * 4 > iterations, $"only {fewer} blocks with fewer marks");
    }

    /// <summary>3-10 loads and stores through r0 and r8, sometimes a load through r7, then <c>b .</c>. With
    /// <paramref name="unaligned"/> the word stores are at any byte: some cross into the next page.</summary>
    private static string RandomStoresBlock(Random rng, bool unaligned)
    {
        var words = new List<uint>();
        int count = rng.Next(3, 11);
        while (words.Count < count)
        {
            uint rn = rng.Next(4) == 0 ? 8u << 16 : 0, rt = (uint)rng.Next(1, 7) << 12;
            uint offset = (uint)rng.Next(rng.Next(3) == 0 ? 0x380 : 0x20) * 4, writeBack = (uint)rng.Next(2) << 21;
            uint doubles = (uint)rng.Next(1, 5), first = (uint)rng.Next(0, 8) << 12;
            words.Add(rng.Next(12) switch
            {
                0 => 0xE5C00000 | rn | rt | (offset + (uint)rng.Next(4)),                // STRB
                1 => 0xE1C000B0 | rn | rt | (offset & 0xF0) << 4 | (offset & 0xC),       // STRH
                2 => 0xE1C000F0 | rn | 2u << 12 | (offset & 0xF0) << 4 | (offset & 0xC), // STRD r2, r3
                3 => 0xE8800000 | rn | writeBack | (0x007E & ~(1u << rng.Next(1, 7))),   // STMIA
                4 => 0xE9200000 | rn | 0x007E,                                           // STMDB rn!
                5 => 0xEC800B00 | rn | writeBack | first | (doubles * 2),                // VSTMIA
                6 => 0xED800B00 | rn | first | (offset >> 2 & 0xFF),                     // VSTR D
                7 => 0xE5900000 | rn | rt | offset,                                      // LDR
                8 => 0xE5970000 | rt | (offset & 0xFC),                                  // LDR rt, [r7]
                9 => 0xE2800000 | rn | rn >> 4 | 0xF00 | (uint)rng.Next(64),             // ADD rn, rn, #n * 4
                _ => 0xE5800000 | rn | rt | (offset + (unaligned ? (uint)rng.Next(4) : 0)),                                      // STR
            });
        }

        words.Add(0xEAFFFFFE);
        return string.Join(',', words.Select(static word => word.ToString("X8")));
    }

    /// <summary>
    /// Another thread sweeps the marks in the middle of a group, before any of its host instructions: what the block wrote
    /// after that sweep counts as written since it, also when the block then leaves through a fault.
    /// </summary>
    [Arm64SandboxTheory]
    [InlineData(Vstm64, 32, false)]
    [InlineData(TwoVstm, 48, false)]
    [InlineData(TwoVstm, 48, true)]
    [InlineData(Stm32, 16, true)]
    public void Arm64AGroupSweptInTheMiddleKeepsItsWrites(string words, uint before, bool faults)
    {
        if (!HostFaultAborts.Supported || Arm64Runner.Native)
        {
            return; // the sandbox runs the fault handler's logic and stops before each instruction
        }

        EnsureGuestPages();
        const uint Next = DataBase + 0x3000;
        byte* mapped = GuestMemory.MappedTable(GuestMemory.Base) + (Next >> 12);
        byte wasMapped = *mapped;
        using var scope = new FaultMarkScope();
        Arm64Emitter.GroupFaultMarks = true;
        CpuState* s = CpuState.Allocate();
        try
        {
            using var sandbox = new Arm64Sandbox(countInstructions: true);
            if (faults)
            {
                sandbox.ProtectGuestPage(Next);
                *mapped = 0;
            }

            CompiledBlock compiled = NativeArm64Compiler.Instance.Compile(AbortMatrixBlock(false, words), sandbox.Stubs)!;
            long instructions = long.MaxValue;
            int written = 0;
            for (long sweepAt = 0; sweepAt < instructions; sweepAt++)
            {
                Assert.True(sweepAt < 1000, "the block does not end");
                AbortMatrixState(s, false, Next - before, DataBase + 0x100);
                DirtyPages.Sweep();
                uint stamp = 0;
                byte[] then = [];
                sandbox.BeforeInstruction = at =>
                {
                    if (at == sweepAt)
                    {
                        stamp = DirtyPages.Sweep();
                        then = new ReadOnlySpan<byte>(GuestMemory.Base + DataBase, (int)DataSize).ToArray();
                    }
                };
                sandbox.Executed = 0;
                sandbox.Counting = true;
                RunArm64(sandbox, s, compiled.NativeEntry);
                sandbox.Counting = false;
                instructions = sandbox.Executed;
                Assert.Equal(faults, s->Exit == ExitReason.DataAbort);
                DirtyPages.Sweep();
                var now = new ReadOnlySpan<byte>(GuestMemory.Base + DataBase, (int)DataSize);
                for (uint page = 0; page < DataSize; page += GuestMemory.PageSize)
                {
                    if (!now.Slice((int)page, (int)GuestMemory.PageSize).SequenceEqual(then.AsSpan((int)page, (int)GuestMemory.PageSize)))
                    {
                        written++;
                        Assert.True(DirtyPages.WrittenSince(DataBase + page, GuestMemory.PageSize, stamp), $"swept before instruction {sweepAt}: the write to page {page:X} is lost");
                    }
                }
            }

            Assert.True(written > 8, $"only {written} sweeps before a write");
        }
        finally
        {
            *mapped = wasMapped;
            CpuState.Free(s);
        }
    }

    /// <summary>The data abort cases with grouped marks, in the modes of a PC and of the phone, also moved into the hot code.</summary>
    [Arm64SandboxTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Arm64GroupedFaultMarksDataAbortsMatchTheInterpreter(bool phoneModes, bool moved)
    {
        if (!HostFaultAborts.Supported || Arm64Runner.Native)
        {
            return; // the sandbox runs the fault handler's logic
        }

        using var modes = new Arm64Modes(phoneModes || Arm64Emitter.NativeFlags, phoneModes || Arm64Emitter.StaticRegs);
        using var scope = new FaultMarkScope();
        using var sandbox = (Arm64Sandbox)FaultRunner();
        using HotCodeScope? hot = moved ? new HotCodeScope() : null;
        Arm64Emitter.GroupFaultMarks = true;
        foreach (object?[] c in AbortMatrixCases)
        {
            output.WriteLine($"{c[1]} r0 {c[2]} {c[3]}");
            CheckHostFaultAborts(sandbox, (bool)c[0]!, (string)c[1]!, (AbortBase)c[2]!, (int)c[3]!, (AbortBase)c[4]!, (int)c[5]!, (int)c[6]!);
        }
    }

    /// <summary>The hot block table of an F8 capture takes both states from its context.txt.</summary>
    [Theory]
    [InlineData("data aborts: no handler registered (no checks); with one, native code finds them through host faults (no check per access)", "off", false, false)]
    [InlineData("data aborts: a handler is registered; native code checks every guest access (a guard per load/store)", "on", false, true)]
    [InlineData("data aborts: a handler is registered; native code finds them through host faults (no check per access)", "off", true, false)]
    [InlineData("data aborts: a handler is registered; native code finds them through host faults (no check per access)", "on", true, true)]
    public void ACaptureSaysHowItsBlocksMarkPages(string aborts, string key, bool hostFaults, bool grouped)
    {
        string context = $"[start of the recording]\n{aborts}\nPERF measure keys: VITASHARP_GC_PACE off, VITASHARP_JIT_FAULTMARKS {key}\n";
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(context));
        Assert.Equal((hostFaults, grouped), CaptureBlockCosts.ReadMarkModes(stream));
        Assert.Equal((false, false), CaptureBlockCosts.ReadMarkModes(null));
    }
}
