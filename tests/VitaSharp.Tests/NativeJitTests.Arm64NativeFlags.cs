using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Backends;
using VitaSharp.Core.Cpu.Native;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// Guest flags in the host's NZCV between linked blocks (<see cref="Arm64Emitter.NativeFlags"/>): a
/// flag set in one block is read in another, with a handler, an HLE call, a guest call and return, a data abort or a
/// return to the dispatcher between them, and everything outside the generated code finds the flags in the state.
/// </summary>
public sealed unsafe partial class NativeJitTests
{
    /// <summary>Sets the two ARM64 options for a scope (the allocation check and the audit of NZCV writes on).</summary>
    private readonly struct Arm64Modes : IDisposable
    {
        private readonly bool _flags, _static, _verify, _faults;

        public Arm64Modes(bool nativeFlags, bool staticRegs)
        {
            _flags = Arm64Emitter.NativeFlags;
            _static = Arm64Emitter.StaticRegs;
            _verify = Arm64Emitter.VerifyAllocation;
            _faults = HostFaultAborts.Arm64FaultExits;
            Arm64Emitter.NativeFlags = nativeFlags;
            Arm64Emitter.StaticRegs = staticRegs;
            Arm64Emitter.VerifyAllocation = true;
        }

        public void Dispose()
        {
            Arm64Emitter.NativeFlags = _flags;
            Arm64Emitter.StaticRegs = _static;
            Arm64Emitter.VerifyAllocation = _verify;
            HostFaultAborts.Arm64FaultExits = _faults;
        }
    }

    /// <summary>The modes to test: the four combinations of the two options in the sandbox; the process's one on an ARM64
    /// host.</summary>
    private static (bool Flags, bool Static)[] FlagModes()
    {
        if (Arm64Runner.Native)
        {
            return [(NativeRuntime.Instance.Arm64Stubs.NativeFlags, NativeRuntime.Instance.Arm64Stubs.StaticRegs)];
        }

        return [(false, false), (true, false), (false, true), (true, true)];
    }

    /// <summary>Guest flag state accesses (LDR/STR, LDP/STP of W registers at x19 + N..V), CSETs and NZCV writes in the
    /// instructions of a compiled block (its constants, host addresses that differ in every process, are not looked at).</summary>
    private static (int State, int Csets, int FlagWrites) CountFlagWork(CompiledBlock cb)
    {
        int offset = StateLayout.Of(nameof(CpuState.N)), state = 0, csets = 0, writes = 0;
        uint* words = (uint*)cb.NativeEntry;
        int end = cb.Native!.Value.Size / 4;
        for (int i = 0; i < end; i++)
        {
            uint word = words[i];
            if ((word & 0x3B000000) == 0x18000000)
            {
                end = Math.Min(end, i + ((int)(word << 8) >> 13)); // LDR (literal): the constants follow the code
            }

            bool baseIsState = ((word >> 5) & 0x1F) == 19;
            if (baseIsState && (word & 0xFF800000) == 0xB9000000)
            {
                int at = (int)((word >> 10) & 0xFFF) * 4;
                state += at >= offset && at < offset + 16 ? 1 : 0;
            }
            else if (baseIsState && (word & 0xFF800000) == 0x29000000)
            {
                int at = (int)(((word >> 15) & 0x7F) ^ 0x40) * 4 - 256;
                state += at + 4 >= offset && at < offset + 16 ? 1 : 0;
            }

            csets += Arm64Emitter.IsCset(word) ? 1 : 0;
            writes += Arm64Emitter.WritesHostFlags(word) ? 1 : 0;
        }

        return (state, csets, writes);
    }

    private static void PlaceProgram(uint[] program)
    {
        Span<byte> code = GuestMemory.Span(CodeBase, 0x1000);
        code.Clear();
        program.SelectMany(BitConverter.GetBytes).ToArray().CopyTo(code);
    }

    /// <summary>
    /// Runs an ARM program from <see cref="CodeBase"/> until it reaches <paramref name="end"/> (an index of
    /// <paramref name="program"/>) as the dispatcher does: static exits are linked after their first use and indirect ones
    /// go through the table. Returns the pc and cycles of each return.
    /// </summary>
    private static List<(uint Pc, long Cycles)> RunProgram(IArm64Runner sb, CpuState* s, uint[] program, int end, long window, Dictionary<uint, CompiledBlock> compiled, BlockCache cache)
    {
        var returns = new List<(uint, long)>();
        uint last = CodeBase + 4 * (uint)end;
        Block? Successor(uint pc, bool thumb) => pc >= CodeBase && pc < CodeBase + 4 * (uint)program.Length ? cache.Get(pc, thumb) : null;
        CompiledBlock Compiled(uint pc)
        {
            if (!compiled.TryGetValue(pc, out CompiledBlock? block))
            {
                block = NativeArm64Compiler.Instance.Compile(cache.Get(pc, false), sb.Stubs, hleCallouts: true, successors: Successor)!;
                compiled[pc] = block;
                sb.Publish(pc, false, block.NativeEntry);
            }

            return block;
        }

        if (compiled.Count == 0)
        {
            // every address the program can reach: the table of this runner may still lead to the blocks of another program
            for (uint pc = CodeBase; pc <= last; pc += 4)
            {
                Compiled(pc);
            }
        }

        s->CycleAcc = 0;
        while (s->R[15] != last)
        {
            CompiledBlock block = Compiled(s->R[15]);
            s->CheckWindow = s->CycleAcc + window;
            s->LinkBreak = 0;
            s->Exit = ExitReason.None;
            s->LastExitSlot = 0;
            sb.Run(s, block.NativeEntry);
            Assert.Equal(0u, (uint)s->CalloutFault);
            if (s->TierUpRequest == 2)
            {
                // FPSCR outside the Vita mode at the block's entry: the dispatcher interprets it
                s->TierUpRequest = 0;
                CpuCore.Interpret(s, cache.Get(s->R[15], false));
            }

            returns.Add((s->R[15], s->CycleAcc));
            Assert.True(returns.Count < 20_000, $"no progress at {s->R[15]:X}");
            if (s->LastExitSlot != 0 && *(nint*)s->LastExitSlot == 0 && s->R[15] != last)
            {
                *(nint*)s->LastExitSlot = Compiled(s->R[15]).NativeEntry;
            }
        }

        return returns;
    }

    /// <summary>
    /// The flags cross the link in NZCV: a loop of two linked blocks, each reading the flags the other one set (a compare in
    /// the first, a SUBS in the second). With the option neither block has a CSET or an access to the state's flags, and the only instructions that write NZCV are the
    /// guest's two (the cycle budget has none); the default code computes a word per flag and stores them.
    /// </summary>
    [Arm64SandboxFact]
    public void Arm64NativeFlagsAcrossLinks()
    {
        EnsureGuestPages();
        // 0 movhi r4, #3; 1 cmp r0, r1; 2 b 5 (over a gap); 5 movgt r3, #1; 6 movle r3, #2; 7 subs r2, r2, #1; 8 bne 0; 9 b .
        uint[] loop = [0x83A04003, 0xE1500001, 0xEA000001, 0xEAFFFFFE, 0xEAFFFFFE, 0xC3A03001, 0xD3A03002, 0xE2522001, 0x1AFFFFF6, 0xEAFFFFFE];
        foreach ((bool flags, bool fixedRegs) in FlagModes())
        {
            using var modes = new Arm64Modes(flags, fixedRegs);
            using var arena = new ArenaScope();
            using IArm64Runner sb = Arm64Runner.Create();
            PlaceProgram(loop);
            var cache = new BlockCache();
            int state = 0, csets = 0, writes = 0;
            foreach (uint at in new uint[] { 0, 5 })
            {
                CompiledBlock cb = NativeArm64Compiler.Instance.Compile(cache.Get(CodeBase + 4 * at, false), sb.Stubs, successors: (pc, thumb) => cache.Get(pc, thumb))!;
                (int blockState, int blockCsets, int blockWrites) = CountFlagWork(cb);
                state += blockState;
                csets += blockCsets;
                writes += blockWrites;
            }

            output.WriteLine($"native flags {flags} static registers {fixedRegs}: {csets} CSET, {state} accesses to N Z C V in the state, {writes} instructions that write NZCV in the loop's two blocks");
            if (flags)
            {
                Assert.Equal((0, 0, 2), (state, csets, writes));
            }
            else
            {
                Assert.True(csets >= 4 && state >= 2, "the default code no longer materialises the flags: the comparison says nothing");
            }
        }
    }

    /// <summary>
    /// Every condition after every kind of flag setter in the block before, with nothing, a SIMD handler, a handler that
    /// reads the flags, one that writes them, or a conditional compare in between: the interpreter's state.
    /// </summary>
    [Arm64SandboxFact]
    public void Arm64NativeFlagsConditionsMatchInterpreter()
    {
        EnsureGuestPages();
        uint[] setters = [0xE1500001, 0xE1700001, 0xE1100001, 0xE1300001, 0xE0903001, 0xE0503001, 0xE0B03001, 0xE0D03001, 0xE1B03080, 0xE1B03110, 0xE3B03000, 0xE0933190];
        // nothing (mov r0, r0), vqshl.s32 (a SIMD handler), mrs r5 (reads the flags), msr APSR_nzcvq, r6 (writes them),
        // cmpne r1, #5 (sets them on one path)
        uint[] between = [0xE1A00000, 0xF2220411, 0xE10F5000, 0xE128F006, 0x13510005];
        uint[] edge = [0, 1, 2, 0x7FFFFFFF, 0x80000000, 0x80000001, 0xFFFFFFFF, 0xFFFFFFFE, 0x12345678];
        var rng = new Random(4242);
        CpuState* s = CpuState.Allocate();
        var failures = new List<string>();
        int compared = 0;
        try
        {
            foreach ((bool flags, bool fixedRegs) in FlagModes())
            {
                using var modes = new Arm64Modes(flags, fixedRegs);
                foreach (uint setter in setters)
                {
                    using var arena = new ArenaScope();
                    using IArm64Runner sb = Arm64Runner.Create();
                    foreach (uint middle in between)
                    {
                        for (uint cond = 0; cond < 14; cond++)
                        {
                            bool first = (cond & 1) == 0;
                            uint[] program =
                            [
                                setter,
                                first ? middle : 0xE1A00000u,
                                0xEA000000, // b 4
                                0xEAFFFFFE,
                                first ? 0xE1A00000u : middle,
                                cond << 28 | 0x03A02001,       // mov<c> r2, #1
                                (cond ^ 1) << 28 | 0x03A02002, // mov<!c> r2, #2
                                0xE0A44005,                    // adc r4, r4, r5
                                0xEA000000,                    // b 10
                                0xEAFFFFFE,
                                0xEAFFFFFE,
                            ];
                            PlaceProgram(program);
                            var cache = new BlockCache();
                            var compiled = new Dictionary<uint, CompiledBlock>();
                            for (int k = 0; k < 5; k++)
                            {
                                var start = new RandomState(rng);
                                start.Regs[0] = edge[rng.Next(edge.Length)];
                                start.Regs[1] = edge[rng.Next(edge.Length)];
                                start.Regs[6] = (uint)rng.Next(32) << 27;
                                start.Flags = (uint)rng.Next(16) << 28;
                                start.Apply(s, false);
                                while (s->R[15] != CodeBase + 40)
                                {
                                    CpuCore.Interpret(s, cache.Get(s->R[15], false));
                                }

                                Snapshot interpreted = Take(s, null);
                                start.Apply(s, false);
                                RunProgram(sb, s, program, 10, k == 4 ? 1 : 1L << 40, compiled, cache);
                                string diff = Diff(interpreted, Take(s, null));
                                compared++;
                                if (diff.Length > 0 && failures.Count < 20)
                                {
                                    failures.Add($"flags {flags} static {fixedRegs} setter {setter:X8} between {middle:X8} cond {cond} run {k}:{diff}");
                                }
                            }
                        }
                    }
                }
            }
        }
        finally
        {
            CpuState.Free(s);
        }

        output.WriteLine($"compared {compared} runs");
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    /// <summary>
    /// Flags set before a guest call, an HLE call or a return to the dispatcher and read after it: the loop compares, calls
    /// a function (return stack and dispatch table), calls the HLE (which reads and writes registers) and only then uses
    /// the flags. Every pacing window gives the same returns (pc and cycles) as the default code, and the final state is
    /// the one computed by hand.
    /// </summary>
    [Arm64SandboxFact]
    public void Arm64NativeFlagsAcrossCallsHleAndTheDispatcher()
    {
        EnsureGuestPages();
        uint[] program =
        [
            0xE1500001, // 0 loop: cmp r0, r1
            0xEB000008, // 1 bl function (11)
            0x80833001, // 2 addhi r3, r3, r1
            0xE0A44003, // 3 adc r4, r4, r3
            0xE0500004, // 4 subs r0, r0, r4
            0xEF000001, // 5 svc #1
            0x40255000, // 6 eormi r5, r5, r0
            0x60866005, // 7 addvs r6, r6, r5
            0xE2522001, // 8 subs r2, r2, #1
            0x1AFFFFF5, // 9 bne loop
            0xEAFFFFFE, // 10 b .
            0xE2877001, // 11 function: add r7, r7, #1
            0xE12FFF1E, // 12 bx lr
        ];
        CpuCore? oldCore = CpuCore.CurrentCore;
        using var core = new CpuCore(new BlockCache());
        core.SvcHandler = new RegisterMixingHandler();
        CpuCore.CurrentCore = core;
        CpuState* s = CpuState.Allocate();
        var expected = new Dictionary<(int, long), (Snapshot State, List<(uint, long)> Returns)>();
        try
        {
            foreach ((bool flags, bool fixedRegs) in FlagModes())
            {
                using var modes = new Arm64Modes(flags, fixedRegs);
                using var arena = new ArenaScope();
                using IArm64Runner sb = Arm64Runner.Create();
                PlaceProgram(program);
                var cache = new BlockCache();
                var compiled = new Dictionary<uint, CompiledBlock>();
                for (int seed = 1; seed <= 6; seed++)
                {
                    foreach (long window in new long[] { 1L << 40, 1, 2, 3, 5, 9, 40 })
                    {
                        string label = $"flags {flags} static {fixedRegs} seed {seed} window {window}";
                        var start = new RandomState(new Random(seed));
                        start.Regs[2] = 60;
                        uint[] byHand = RunCallLoopByHand(start);
                        start.Apply(s, false);
                        RunProgram(sb, s, program, 10, window, compiled, cache); // links the blocks: its returns are not compared
                        Snapshot firstPass = Take(s, null);
                        for (int k = 0; k < 8; k++)
                        {
                            Assert.True(byHand[k] == s->R[k], $"{label}: R{k} {s->R[k]:X8}, expected {byHand[k]:X8}");
                        }

                        Assert.Equal((0u, 1u, 1u, 0u), (s->N, s->Z, s->C, s->V));
                        start.Apply(s, false);
                        List<(uint, long)> returns = RunProgram(sb, s, program, 10, window, compiled, cache);
                        Assert.Equal("", Diff(firstPass, Take(s, null)));
                        if (!expected.TryGetValue((seed, window), out (Snapshot State, List<(uint, long)> Returns) reference))
                        {
                            expected[(seed, window)] = (firstPass, returns);
                            continue;
                        }

                        Assert.True(reference.Returns.SequenceEqual(returns), $"{label}: {returns.Count} returns to the dispatcher, {reference.Returns.Count} with the default code, or at other points or cycles");
                    }
                }
            }
        }
        finally
        {
            CpuCore.CurrentCore = oldCore;
            CpuState.Free(s);
        }
    }

    /// <summary>The program of <see cref="Arm64NativeFlagsAcrossCallsHleAndTheDispatcher"/> in C#.</summary>
    private static uint[] RunCallLoopByHand(RandomState start)
    {
        uint[] r = new uint[16];
        start.Regs.CopyTo(r, 0);
        do
        {
            bool carry = r[0] >= r[1], zero = r[0] == r[1];
            r[7]++;
            if (carry && !zero)
            {
                r[3] += r[1];
            }

            r[4] += r[3] + (carry ? 1u : 0u);
            uint before = r[0];
            r[0] -= r[4];
            bool negative = (int)r[0] < 0, overflow = ((before ^ r[4]) & (before ^ r[0])) >> 31 != 0;
            r[0] = r[0] * 3 + r[12]; // RegisterMixingHandler
            r[12] ^= r[4];
            if (negative)
            {
                r[5] ^= r[0];
            }

            if (overflow)
            {
                r[6] += r[5];
            }

            r[2]--;
        }
        while (r[2] != 0);

        return r;
    }

    /// <summary>An HLE that changes R0 and the flags and then fails.</summary>
    private sealed class FailingHandler : CpuCore.ISvcHandler
    {
        public uint Flags;

        public bool TryHandleSvc(CpuState* s) => TryHandleSvcNative(s);

        public bool TryHandleSvcNative(CpuState* s)
        {
            s->R[0] = 0xCAFE_0000 | Flags;
            s->N = Flags >> 3 & 1;
            s->Z = Flags >> 2 & 1;
            s->C = Flags >> 1 & 1;
            s->V = Flags & 1;
            throw new InvalidOperationException("the handler failed");
        }
    }

    /// <summary>
    /// A handler that writes the flags and then stops the block leaves its own flags in the state, not an older copy: a
    /// SIMD handler earlier in the block made one (its abort path takes the flags from there), the ADCS after it and the
    /// failing handler changed them since. With static registers both kinds of handler leave through a path that also loads
    /// the guest registers.
    /// </summary>
    [Arm64SandboxFact]
    public void Arm64NativeFlagsOfAHandlerThatStopsTheBlock()
    {
        EnsureGuestPages();
        // cmp r0, r1; vqshl.s32 d0, d1, d2 (a SIMD handler); adcs r4, r4, r5; svc #1 (fails); b .
        uint[] program = [0xE1500001, 0xF2220411, 0xE0B44005, 0xEF000001, 0xEAFFFFFE];
        CpuCore? oldCore = CpuCore.CurrentCore;
        using var core = new CpuCore(new BlockCache());
        var handler = new FailingHandler();
        core.SvcHandler = handler;
        CpuCore.CurrentCore = core;
        CpuState* s = CpuState.Allocate();
        var problems = new List<string>();
        try
        {
            foreach ((bool flags, bool fixedRegs) in FlagModes())
            {
                using var modes = new Arm64Modes(flags, fixedRegs);
                using var arena = new ArenaScope();
                using IArm64Runner sb = Arm64Runner.Create();
                PlaceProgram(program);
                CompiledBlock compiled = NativeArm64Compiler.Instance.Compile(BlockBuilder.Build(CodeBase, false), sb.Stubs, hleCallouts: true)!;
                for (uint expected = 0; expected < 16; expected++)
                {
                    handler.Flags = expected;
                    new RandomState(new Random((int)expected)).Apply(s, false);
                    s->R[0] = 5;
                    s->R[1] = 5;
                    Assert.Throws<InvalidOperationException>(() => RunArm64(sb, s, compiled.NativeEntry));
                    s->CalloutFault = 0;
                    uint found = s->N << 3 | s->Z << 2 | s->C << 1 | s->V;
                    if (found != expected || s->R[0] != (0xCAFE_0000 | expected))
                    {
                        problems.Add($"flags {flags} static {fixedRegs}: NZCV {found:X} R0 {s->R[0]:X8}, the handler left {expected:X} and {0xCAFE_0000 | expected:X8}");
                    }
                }
            }
        }
        finally
        {
            CpuCore.CurrentCore = oldCore;
            CpuState.Free(s);
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    /// <summary>The data abort matrix with the guest flags in NZCV: guards and host fault exits leave the flags the
    /// instruction started with (LDM/STM with writeback, PUSH/POP, VLDM, exclusives).</summary>
    [Arm64SandboxTheory]
    [MemberData(nameof(AbortMatrixCases))]
    public void Arm64NativeFlagsDataAbortsMatchTheInterpreter(bool thumb, string words, AbortBase r0, int r0Offset, AbortBase sp, int spOffset, int abortAt)
    {
        if (Arm64Runner.Native)
        {
            return; // the host runtime's mode is fixed for the process: NativeArm64*DataAbort* cover it
        }

        foreach (bool fixedRegs in new[] { false, true })
        {
            using var modes = new Arm64Modes(nativeFlags: true, fixedRegs);
            string name = $"arm64 nflags static {fixedRegs}";
            using (var plain = new Arm64Sandbox())
            {
                Assert.True(plain.Stubs.NativeFlags);
                CheckAbortMatrix(name, (s, b) => RunArm64(plain, s, NativeArm64Compiler.Instance.Compile(b, plain.Stubs)!.NativeEntry), thumb, words, r0, r0Offset, sp, spOffset, abortAt);
                CheckAbortMatrix($"{name} guards", (s, b) => RunArm64(plain, s, NativeArm64Compiler.Instance.Compile(b, plain.Stubs)!.NativeEntry), thumb, words, r0, r0Offset, sp, spOffset, abortAt, guards: true);
            }

            if (!HostFaultAborts.Supported)
            {
                return;
            }

            HostFaultAborts.Arm64FaultExits = true;
            using var sandbox = new Arm64Sandbox();
            sandbox.ProtectGuestPage(AbortTestAddress);
            sandbox.ProtectGuestPage(DataBase + DataSize);
            CheckAbortMatrix($"{name} host faults", (s, b) => RunArm64(sandbox, s, NativeArm64Compiler.Instance.Compile(b, sandbox.Stubs)!.NativeEntry), thumb, words, r0, r0Offset, sp, spOffset, abortAt);
        }
    }

    /// <summary>
    /// A host fault at each place relative to the setter and the reader, in the same block and in the block a branch leads
    /// to. The state at the abort has the flags of the last instruction that completed.
    /// </summary>
    [Arm64SandboxTheory]
    [InlineData("E1500001,E5983000,E0903001,EAFFFFFE")]                   // cmp r0,r1; ldr r3,[r8] (aborts); adds r3,r0,r1
    [InlineData("E1500001,EA000000,EAFFFFFE,E5983000,E1100001,EAFFFFFE")] // cmp; b over a gap; ldr (aborts); tst
    [InlineData("E1500001,EA000000,EAFFFFFE,85983000,E0B04001,EAFFFFFE")] // cmp; b over a gap; ldrhi (aborts or not); adcs r4,r0,r1
    [InlineData("E1B03080,E8B80018,30944001,EAFFFFFE")]                   // movs r3,r0,lsl #1; ldmia r8!,{r3,r4} (aborts); addscc
    [InlineData("E1500001,F2220411,E5983000,E0D04001,EAFFFFFE")]          // cmp; vqshl (a handler); ldr (aborts); sbcs
    [InlineData("E1500001,11510000,E5983000,E1A04061,EAFFFFFE")]          // cmp; cmpne r1,r0; ldr (aborts); mov r4,r1,rrx
    public void Arm64NativeFlagsAtHostFaults(string words)
    {
        if (!HostFaultAborts.Supported || (Arm64Runner.Native && !HostFaultAborts.Arm64FaultExits))
        {
            return; // this host takes no data aborts from host faults
        }

        EnsureGuestPages();
        uint[] program = words.Split(',').Select(w => Convert.ToUInt32(w, 16)).ToArray();
        CpuState* s = CpuState.Allocate();
        int aborted = 0;
        try
        {
            foreach ((bool flags, bool fixedRegs) in FlagModes())
            {
                using var modes = new Arm64Modes(flags, fixedRegs);
                HostFaultAborts.Arm64FaultExits = true;
                using var arena = new ArenaScope();
                PlaceProgram(program);
                var cache = new BlockCache();
                cache.ArmDataAborts();
                using IArm64Runner sb = Arm64Runner.Create();
                var rng = new Random(99);
                for (int k = 0; k < 60; k++)
                {
                    // the sandbox: another page per run, since its emulator does not raise a second fault on one page (a
                    // sandbox per fault, as the data abort matrix has, takes minutes here). An ARM64 process takes every
                    // fault on the same page, through the real signal handler.
                    uint unmapped = Arm64Runner.Native ? AbortTestAddress : AbortTestAddress + (uint)k * 0x1000;
                    Assert.Equal(0, GuestMemory.MappedTable(GuestMemory.Base)[unmapped >> 12]);
                    (sb as Arm64Sandbox)?.ProtectGuestPage(unmapped);
                    void RunNative(Block block, CpuState* state) => RunArm64(sb, state, NativeArm64Compiler.Instance.Compile(block, sb.Stubs, successors: (pc, thumb) => cache.Get(pc, thumb))!.NativeEntry);
                    var start = new RandomState(rng);
                    start.Regs[0] = (uint)rng.Next(4) << 30 | (uint)rng.Next(3);
                    start.Regs[1] = (uint)rng.Next(4) << 30 | (uint)rng.Next(3);
                    start.Regs[8] = unmapped;
                    start.Flags = (uint)rng.Next(16) << 28;
                    start.Apply(s, false);
                    s->AbortGuard = 1; // the process has a data abort handler: the interpreter checks every access too
                    Snapshot interpreted = RunToAbort(s, static (block, state) => CpuCore.Interpret(state, block), cache);
                    aborted += s->Exit != ExitReason.None ? 1 : 0;
                    start.Apply(s, false);
                    s->AbortGuard = 1;
                    Snapshot native = RunToAbort(s, RunNative, cache);
                    string diff = Diff(interpreted, native);
                    Assert.True(diff.Length == 0, $"flags {flags} static {fixedRegs} r0 {start.Regs[0]:X8} r1 {start.Regs[1]:X8} flags {start.Flags:X8}:{diff}");
                }
            }
        }
        finally
        {
            CpuState.Free(s);
        }

        Assert.True(aborted > 10, $"only {aborted} runs aborted: the case does not test the fault exits");
    }

    private delegate void FlagBlockRunner(Block block, CpuState* s);

    private static Snapshot RunToAbort(CpuState* s, FlagBlockRunner run, BlockCache cache)
    {
        for (int k = 0; k < 4 && s->Exit == ExitReason.None; k++)
        {
            uint pc = s->R[15];
            run(cache.Get(pc, false), s);
            if (s->R[15] == pc)
            {
                break; // b .
            }
        }

        return Take(s, null);
    }

    /// <summary>
    /// Random programs full of flag setters and readers (data processing, register shifts, ADC/SBC/RRX, long multiplies,
    /// conditional memory accesses, MRS/MSR, VCMP + VMRS, SIMD handlers), split by branches into linked blocks: the
    /// interpreter's state at the end, with few temp registers too (spilled flag temps).
    /// </summary>
    [Arm64SandboxTheory]
    [InlineData(400, 7001, int.MaxValue)]
    [InlineData(250, 7002, 3)]
    [InlineData(250, 7003, 5)]
    [InlineData(300, 7004, int.MaxValue)]
    public void Arm64NativeFlagsRandomProgramsMatchInterpreter(int iterations, int seed, int temps)
    {
        EnsureGuestPages();
        if (int.TryParse(Environment.GetEnvironmentVariable(EnvVars.FuzzIter), out int itOverride))
        {
            iterations = itOverride;
        }

        int wasTemps = Arm64Emitter.MaxTempRegisters;
        CpuState* s = CpuState.Allocate();
        var failures = new List<string>();
        try
        {
            Arm64Emitter.MaxTempRegisters = temps;
            foreach ((bool flags, bool fixedRegs) in FlagModes())
            {
                var rng = new Random(seed);
                using var modes = new Arm64Modes(flags, fixedRegs);
                using var arena = new ArenaScope();
                using IArm64Runner sb = Arm64Runner.Create();
                for (int it = 0; it < iterations && failures.Count < 5; it++)
                {
                    uint[] program = RandomFlagProgram(rng);
                    PlaceProgram(program);
                    var cache = new BlockCache();
                    var compiled = new Dictionary<uint, CompiledBlock>();
                    int end = program.Length - 1;
                    for (int k = 0; k < 3; k++)
                    {
                        var start = new RandomState(rng);
                        start.Regs[0] = DataBase + 0x1000;
                        start.Apply(s, false);
                        while (s->R[15] != CodeBase + 4 * (uint)end)
                        {
                            CpuCore.Interpret(s, cache.Get(s->R[15], false));
                        }

                        Snapshot interpreted = Take(s, null);
                        start.Apply(s, false);
                        RunProgram(sb, s, program, end, k == 2 ? 1 : 1L << 40, compiled, cache);
                        string diff = Diff(interpreted, Take(s, null));
                        if (diff.Length > 0)
                        {
                            failures.Add($"flags {flags} static {fixedRegs} program {it} run {k} flags {start.Flags:X8}:{diff}\n{string.Join(",", program.Select(w => w.ToString("X8")))}");
                            break;
                        }
                    }
                }
            }
        }
        finally
        {
            Arm64Emitter.MaxTempRegisters = wasTemps;
            CpuState.Free(s);
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    /// <summary>The fused conditions test with the guest flags in NZCV.</summary>
    [Arm64SandboxTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void Arm64NativeFlagsFusedConditions(bool fixedRegs)
    {
        using var modes = new Arm64Modes(true, fixedRegs);
        Arm64FusedConditionsMatchInterpreter();
    }

    /// <summary>The deferred regions test with the guest flags in NZCV: a flag kept back until after a conditional region
    /// needs a register there, while storing it before the branch costs nothing.</summary>
    [Arm64SandboxTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void Arm64NativeFlagsDeferredRegions(bool fixedRegs)
    {
        using var modes = new Arm64Modes(true, fixedRegs);
        Arm64DeferredRegionsMatchInterpreter(600, 3301);
    }

    /// <summary>
    /// Blocks of the greatest length, with and without data abort guards (their exits are laid out after the block): longer
    /// than the one-instruction budget check reaches (32 KB) they are lowered with its long form, and with a budget that is
    /// spent at once and one that is not they end in the interpreter's state. The log has each block's length and whether
    /// its short form could be encoded at all. One case compiles and runs for 15 s: under the coverage instrumentation it
    /// passed the 10 minutes after which the run is taken for hung, so it is not part of that measurement.
    /// </summary>
    [Arm64SandboxTheory]
    [Trait("Category", "Timing")]
    [InlineData("E0B44005", false)]                     // adcs r4, r4, r5
    [InlineData("E1901F9F,E1803F94", false)]            // ldrex r1, [r0]; strex r3, r4, [r0]
    [InlineData("E8B000FE,E240001C,E0D44001", false)]   // ldmia r0!, {r1-r7}; sub r0, r0, #28; sbcs r4, r4, r1
    [InlineData("E8901FFE", true)]                      // ldmia r0, {r1-r12}: with the guards' exits, more than a TBZ reaches
    public void Arm64NativeFlagsInLongBlocks(string words, bool outOfReach)
    {
        EnsureGuestPages();
        uint[] pattern = words.Split(',').Select(w => Convert.ToUInt32(w, 16)).ToArray();
        uint[] program = new uint[BlockBuilder.MaxInstructions * 2 / pattern.Length * pattern.Length + 4];
        for (int i = 0; i < program.Length - 4; i++)
        {
            program[i] = pattern[i % pattern.Length];
        }

        program[^4] = 0x23A02001; // movhs r2, #1
        program[^3] = 0xEA000000; // b end
        program[^2] = 0xE1A00000;
        program[^1] = 0xEAFFFFFE; // end: b .
        int end = program.Length - 1, wasReach = Arm64Emitter.s_maxShortBranchWords;
        CpuState* s = CpuState.Allocate();
        try
        {
            foreach ((bool flags, bool fixedRegs, bool guards) in FlagModes().SelectMany(mode => new[] { (mode.Flags, mode.Static, false), (mode.Flags, mode.Static, true) }))
            {
                using var modes = new Arm64Modes(flags, fixedRegs);
                using var arena = new ArenaScope();
                using IArm64Runner sb = Arm64Runner.Create();
                PlaceProgram(program);
                var cache = new BlockCache();
                if (guards)
                {
                    cache.ArmDataAborts();
                }

                long farBefore = Arm64Emitter.s_farExitBlocks;
                int longest = NativeArm64Compiler.Instance.Compile(cache.Get(CodeBase, false), sb.Stubs, hleCallouts: true)!.Native!.Value.Size / 4;
                bool far = Arm64Emitter.s_farExitBlocks != farBefore;
                string shortForm = "fits";
                Arm64Emitter.s_maxShortBranchWords = int.MaxValue;
                try
                {
                    NativeArm64Compiler.Instance.Compile(cache.Get(CodeBase, false), sb.Stubs, hleCallouts: true);
                }
                catch (InvalidOperationException e)
                {
                    shortForm = e.Message;
                }

                Arm64Emitter.s_maxShortBranchWords = wasReach;
                output.WriteLine($"flags {flags} static {fixedRegs} guards {guards}: {longest} words, long form {far}, short form: {shortForm}");
                Assert.True(flags || !far, "the default code has no short form");
                Assert.True(far || shortForm == "fits", "a block whose short form does not reach was not lowered again");
                // an ARM64 host takes the aborts through host faults: without a guard per access the same block is half as
                // long (10300 words with its exits) and its branch still reaches
                bool guardCode = guards && !HostFaultAborts.Arm64FaultExits;
                Assert.Equal(flags && guardCode && outOfReach, shortForm != "fits");
                var compiled = new Dictionary<uint, CompiledBlock>();
                for (int k = 0; k < 8; k++)
                {
                    var start = new RandomState(new Random(k));
                    start.Regs[0] = DataBase + 0x1000;
                    start.Apply(s, false);
                    while (s->R[15] != CodeBase + 4 * (uint)end)
                    {
                        CpuCore.Interpret(s, cache.Get(s->R[15], false));
                    }

                    Snapshot interpreted = Take(s, null);
                    start.Apply(s, false);
                    RunProgram(sb, s, program, end, (k & 1) == 0 ? 1 : 1L << 40, compiled, cache);
                    string diff = Diff(interpreted, Take(s, null));
                    Assert.True(diff.Length == 0, $"flags {flags} static {fixedRegs} guards {guards} run {k}:{diff}");
                }
            }
        }
        finally
        {
            Arm64Emitter.s_maxShortBranchWords = wasReach;
            CpuState.Free(s);
        }
    }

    private static uint[] RandomFlagProgram(Random rng)
    {
        var program = new List<uint>();
        int count = rng.Next(4, 26);
        for (int attempts = 0; program.Count < count && attempts < 500; attempts++)
        {
            uint r = (uint)rng.NextInt64();
            uint cond = (rng.Next(3) != 0 ? 14u : (uint)rng.Next(14)) << 28;
            uint operands = r & 0x00076007 | 0x00001000; // Rn 0-7, Rd odd (r0 stays the data pointer), Rm 0-7
            uint ins = rng.Next(16) switch
            {
                < 4 => cond | 0x00100000 | r & 0x00E00FE0 | operands,                            // flag setters, shifted register
                4 or 5 => cond | r & 0x01F00FE0 | operands,                                      // data processing
                6 => cond | 0x02000000 | r & 0x01F000F8 | operands,                              // immediate
                7 => cond | 0x00100010 | r & 0x00E00060 | r >> 4 & 0x700 | operands,             // register-controlled shift
                8 => cond | 0x05800000 | r & 0x00100000 | operands & 0xF000 | r >> 4 & 0x3FC,    // ldr/str [r0, #imm]
                9 => rng.Next(3) == 0 ? cond | 0x0128F003 : cond | 0x010F1000 | r & 0x6000,      // msr APSR_nzcvq, r3 / mrs
                10 => 0xF2220411,                                                                // vqshl.s32 d0, d1, d2
                11 => rng.Next(2) == 0 ? 0xEEB40A60 : 0xEEF1FA10,                                // vcmp.f32 s0, s1 / vmrs APSR_nzcv, fpscr
                12 => cond | 0x00900090 | (r & 2) << 21 | 0x00043000 | r & 0x0700 | r >> 12 & 7, // umulls/smulls r3, r4
                13 => 0xE1A01061 | r & 0x6000,                                                   // mov rd, r1, rrx
                14 => 0xEA000000,                                                                // b over one instruction
                _ => cond | 0x0A000000,                                                          // b<c> over one instruction
            };
            DecodedInst decoded = Decoder.DecodeArm(ins, CodeBase);
            bool branch = (ins & 0x0F000000) == 0x0A000000;
            if ((decoded.EndsBlock && !branch) || CpuFuzzTests.IsUnpredictable(decoded, false))
            {
                continue;
            }

            program.Add(ins);
        }

        program.Add(0xE1A00000); // a branch over one instruction lands here at the latest
        program.Add(0xEA000000); // b end
        program.Add(0xE1A00000);
        program.Add(0xEAFFFFFE); // end: b .
        return [.. program];
    }

    /// <summary>Loops whose flags outlive the block or the instruction that sets them, next to the code-quality table's.</summary>
    private static readonly (string Name, bool Thumb, string Words)[] s_flagLoops =
    [
        // adds r4,r4,r3; adc r5,r5,#0; sub r2,r2,#1; teq r2,#0; bne loop (a 64-bit sum: teq keeps C and V)
        ("arm adds adc teq", false, "E0944003,E2A55000,E2422001,E3320000,1AFFFFFA"),
        // movs r3,#1; lsls r4,r3,#2; subs r2,#1; bne loop
        ("thumb movs lsls", true, "2301,009C,3A01,D1FB"),
    ];

    /// <summary>
    /// Host instructions per iteration with and without the option for the loops of the code-quality table, in the device's
    /// mode (budget-only trampoline), alone and with static registers; no loop ends in another state.
    /// </summary>
    [Arm64SandboxFact]
    public void Arm64NativeFlagsCostTable()
    {
        if (Arm64Runner.Native)
        {
            return; // counts instructions with a Unicorn hook
        }

        EnsureGuestPages();
        using var arena = new ArenaScope();
        var cost = new Dictionary<(string, bool, bool), double>();
        var problems = new List<string>();
        foreach (bool flags in new[] { false, true })
        {
            foreach (bool fixedRegs in new[] { false, true })
            {
                using var modes = new Arm64Modes(flags, fixedRegs);
                using var device = new Arm64Sandbox(countInstructions: true, noBlockCounts: true);
                foreach ((string name, bool thumb, string words) in s_perfBlocks.Concat(s_flagLoops))
                {
                    (double executed, _, string diff) = MeasureLoop(device, thumb, words, 40, budgetOnly: true);
                    cost[(name, flags, fixedRegs)] = executed;
                    if (diff.Length > 0)
                    {
                        problems.Add($"{name} flags {flags} static {fixedRegs}:{diff}");
                    }
                }
            }
        }

        output.WriteLine($"{"host instr/iteration",-22} {"default",8} {"nflags",8} {"sra",8} {"both",8}");
        foreach ((string name, _, _) in s_perfBlocks.Concat(s_flagLoops))
        {
            output.WriteLine($"{name,-22} {cost[(name, false, false)],8:F1} {cost[(name, true, false)],8:F1} {cost[(name, false, true)],8:F1} {cost[(name, true, true)],8:F1}");
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }
}
