using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Backends;
using VitaSharp.Core.Cpu.Native;
using VitaSharp.Core.Memory;

namespace VitaSharp.Tests;

/// <summary>
/// Static register allocation of the ARM64 backend (<see cref="Arm64Emitter.StaticRegs"/>, VITASHARP_JIT_SRA=1): the
/// guest's R0-R14 stay in fixed host registers between linked blocks, and every way out of generated code (epilogue,
/// interpreter and HLE callouts, host fault exits) leaves them in the state, where the interpreter, HLE, save states and
/// the dispatcher read them.
/// </summary>
public sealed unsafe partial class NativeJitTests
{
    /// <summary>
    /// The loop blocks of the code-quality table, linked to themselves: with static registers no iteration loads or
    /// stores R0-R14 in the state (only the trampoline and the epilogue of the run do), the code is shorter, and every
    /// block still ends with the interpreter's state. "arm sum" (ldr post-index, add, subs, bne) was 31.9 host
    /// instructions per iteration with the state round trip of each block.
    /// </summary>
    [Arm64SandboxFact]
    public void Arm64StaticRegsKeepGuestRegistersAcrossLinks()
    {
        if (Arm64Runner.Native)
        {
            return; // counts instructions and state accesses with Unicorn hooks
        }

        EnsureGuestPages();
        using var arena = new ArenaScope();
        bool was = Arm64Emitter.StaticRegs, wasVerify = Arm64Emitter.VerifyAllocation;
        Arm64Emitter.VerifyAllocation = true; // whatever ran before: the allocation check of static registers always runs
        var perIteration = new Dictionary<(bool, string), double>();
        var budgetOnly = new Dictionary<(bool, string), double>();
        var problems = new List<string>();
        const int Iterations = 40;
        try
        {
            foreach (bool staticRegs in new[] { false, true })
            {
                Arm64Emitter.StaticRegs = staticRegs;
                using var sb = new Arm64Sandbox(countInstructions: true);
                Assert.Equal(staticRegs, sb.Stubs.StaticRegs);
                foreach ((string name, bool thumb, string words) in s_perfBlocks)
                {
                    sb.GuestRegisterAccesses = 0;
                    (double executed, int size, string diff) = MeasureLoop(sb, thumb, words, Iterations);
                    long accesses = sb.GuestRegisterAccesses;
                    perIteration[(staticRegs, name)] = executed;
                    output.WriteLine($"sra {(staticRegs ? "on " : "off")} {name,-16} {executed,5:F1} host instr/iteration, {size,4} words, {accesses,4} accesses to R0-R14 in the state over {Iterations - 1} linked iterations");
                    if (diff.Length > 0)
                    {
                        problems.Add($"sra {staticRegs} {name}:{diff}");
                    }

                    // the run's own trampoline load and epilogue store (11 fixed registers each, R8-R11 stay in the
                    // state); callouts store and reload them around the interpreter handler
                    if (staticRegs && !name.Contains("callouts", StringComparison.Ordinal) && accesses > 22)
                    {
                        problems.Add($"{name}: {accesses} accesses to R0-R14 in the state with static registers");
                    }
                }

                // the device's mode: budget only, no block counts (x26 and x27 free for the dirty table and a temp)
                using var device = new Arm64Sandbox(countInstructions: true, noBlockCounts: true);
                foreach ((string name, bool thumb, string words) in s_perfBlocks)
                {
                    (double executed, int size, string diff) = MeasureLoop(device, thumb, words, Iterations, budgetOnly: true);
                    budgetOnly[(staticRegs, name)] = executed;
                    output.WriteLine($"sra {(staticRegs ? "on " : "off")} {name,-16} {executed,5:F1} host instr/iteration, {size,4} words (budget only, the device's mode)");
                    if (diff.Length > 0)
                    {
                        problems.Add($"sra {staticRegs} budget only {name}:{diff}");
                    }
                }
            }
        }
        finally
        {
            Arm64Emitter.StaticRegs = was;
            Arm64Emitter.VerifyAllocation = wasVerify;
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
        // measured 26.4 with static registers (31.1 without): the limit keeps a margin under the 27.4 of R8-R11 without the
        // subs and load results computed in place
        Assert.True(budgetOnly[(true, "arm sum")] <= 27, $"arm sum: {budgetOnly[(true, "arm sum")]:F1} host instructions per iteration with static registers in the device's mode (at most 27)");
        foreach (string block in (ReadOnlySpan<string>)["arm sum", "arm cmp loop", "arm max", "thumb memcpy", "thumb bytecopy", "thumb push pop", "arm struct"])
        {
            Assert.True(perIteration[(true, block)] < perIteration[(false, block)], $"{block}: static registers save nothing ({perIteration[(true, block)]:F1} vs {perIteration[(false, block)]:F1})");
            Assert.True(budgetOnly[(true, block)] < budgetOnly[(false, block)], $"{block}: static registers save nothing in the device's mode ({budgetOnly[(true, block)]:F1} vs {budgetOnly[(false, block)]:F1})");
        }
    }

    /// <summary>
    /// The state the rest of the emulator sees stays exact with static registers: an HLE call made from native code (SVC
    /// callout) reads and writes core registers in the middle of a linked two-block loop; the run returns to the
    /// "dispatcher" every few blocks (pacing window), where the test does what a thread switch, a save state and a
    /// debugger write do (copies the state out, scribbles over it, restores it and changes R5); the guest registers must
    /// be the values computed by hand, with static registers on and off, and the block without a callout must not touch
    /// R0-R14 in the state at all.
    /// </summary>
    [Arm64SandboxFact]
    public void Arm64StaticRegsAcrossCalloutsAndFaults()
    {
        EnsureGuestPages();
        using var arena = new ArenaScope();
        bool was = Arm64Emitter.StaticRegs, wasVerify = Arm64Emitter.VerifyAllocation;
        Arm64Emitter.VerifyAllocation = true; // whatever ran before: the allocation check of static registers always runs
        CpuCore? oldCore = CpuCore.CurrentCore;
        using var core = new CpuCore(new BlockCache());
        var handler = new RegisterMixingHandler();
        core.SvcHandler = handler;
        CpuCore.CurrentCore = core;
        // A: add r0,r0,r1; add r4,r4,#1; svc #1 (HLE: r0 = r0 * 3 + r12, r12 ^= r4, lr = r0)
        // B: add r1,r1,r0; subs r2,r2,#1; bne A;  C: b .
        uint[] program = [0xE0800001, 0xE2844001, 0xEF000001, 0xE0811000, 0xE2522001, 0x1AFFFFF9, 0xEAFFFFFE];
        CpuState* s = CpuState.Allocate();
        try
        {
            foreach (bool staticRegs in Arm64Runner.Native ? new[] { NativeRuntime.Instance.Arm64Stubs.StaticRegs } : new[] { false, true })
            {
                Arm64Emitter.StaticRegs = staticRegs;
                using IArm64Runner sb = Arm64Runner.Create();
                Span<byte> code = GuestMemory.Span(CodeBase, 0x1000);
                code.Clear();
                for (int i = 0; i < program.Length; i++)
                {
                    BitConverter.GetBytes(program[i]).CopyTo(code[(4 * i)..]);
                }

                var cache = new BlockCache();
                var compiled = new Dictionary<uint, CompiledBlock>();
                foreach (uint pc in new[] { CodeBase, CodeBase + 12 })
                {
                    compiled[pc] = NativeArm64Compiler.Instance.Compile(cache.Get(pc, false), sb.Stubs, hleCallouts: true)!;
                    sb.Publish(pc, false, compiled[pc].NativeEntry);
                }

                if (staticRegs)
                {
                    // block B has no callout: its code never addresses R0-R14 in the state (x19 + 0..59)
                    Assert.Equal(0, CountGuestRegisterAccesses(compiled[CodeBase + 12]));
                }

                foreach (uint iterations in new uint[] { 1, 2, 7, 100 })
                {
                    foreach (long window in new long[] { 1L << 40, 3, 7 })
                    {
                        string label = $"sra {staticRegs} iterations {iterations} window {window}";
                        *s = default;
                        s->MemBase = GuestMemory.Base;
                        uint[] expected = new uint[16];
                        for (int r = 0; r < 15; r++)
                        {
                            s->R[r] = expected[r] = 0x1000_0001u * (uint)(r + 3);
                        }

                        s->R[2] = expected[2] = iterations;
                        s->R[15] = CodeBase;
                        handler.Calls = 0;
                        int returns = 0;
                        uint fixedUp = 0;
                        while (s->R[15] != CodeBase + 24)
                        {
                            Assert.True(compiled.TryGetValue(s->R[15], out CompiledBlock? next), $"{label}: stopped at {s->R[15]:X}");
                            s->CycleAcc = 0;
                            s->CheckWindow = window;
                            s->LinkBreak = 0;
                            s->Exit = ExitReason.None;
                            sb.Run(s, next!.NativeEntry);
                            Assert.Equal(0u, s->CalloutFault);
                            Assert.Equal(ExitReason.None, s->Exit);
                            if (s->LastExitSlot != 0 && *(nint*)s->LastExitSlot == 0 && compiled.TryGetValue(s->R[15], out CompiledBlock? target))
                            {
                                *(nint*)s->LastExitSlot = target.NativeEntry; // link B -> A
                            }

                            // what a thread switch, a save state and a debugger do at the dispatcher: the state is the
                            // whole truth there
                            CpuState saved = *s;
                            new RandomState(new Random(returns)).Apply(s, false);
                            *s = saved;
                            s->R[5] += 0x100;
                            fixedUp += 0x100;
                            Assert.True(++returns < 10_000, $"{label}: no progress");
                        }

                        // the same program by hand
                        for (uint k = 0; k < iterations; k++)
                        {
                            expected[0] += expected[1];
                            expected[4] += 1;
                            expected[0] = expected[0] * 3 + expected[12];
                            expected[12] ^= expected[4];
                            expected[14] = expected[0];
                            expected[1] += expected[0];
                            expected[2] -= 1;
                        }

                        expected[5] += fixedUp;
                        Assert.Equal((int)iterations, handler.Calls);
                        for (int r = 0; r < 15; r++)
                        {
                            Assert.True(expected[r] == s->R[r], $"{label}: R{r} {s->R[r]:X8}, expected {expected[r]:X8}");
                        }

                        Assert.Equal(1u, s->Z);
                        Assert.Equal(1u, s->C);
                        Assert.Equal(0u, s->N);
                        Assert.Equal(0u, s->V);
                    }
                }
            }
        }
        finally
        {
            Arm64Emitter.StaticRegs = was;
            Arm64Emitter.VerifyAllocation = wasVerify;
            CpuCore.CurrentCore = oldCore;
            CpuState.Free(s);
        }
    }

    /// <summary>
    /// The data abort matrix with static registers: the fault exits a host fault enters (writeback bases, LDM/STM, PUSH
    /// and POP, VLDM, exclusives) store the instruction's starting registers from the fixed host registers, and the
    /// guards' exits do the same.
    /// </summary>
    [Arm64SandboxTheory]
    [MemberData(nameof(AbortMatrixCases))]
    public void Arm64StaticRegsDataAbortsMatchTheInterpreter(bool thumb, string words, AbortBase r0, int r0Offset, AbortBase sp, int spOffset, int abortAt)
    {
        if (Arm64Runner.Native)
        {
            return; // the host runtime's mode is fixed for the process (VITASHARP_JIT_SRA): NativeArm64*DataAbort* cover it
        }

        bool was = Arm64Emitter.StaticRegs, wasFaults = HostFaultAborts.Arm64FaultExits, wasVerify = Arm64Emitter.VerifyAllocation;
        Arm64Emitter.VerifyAllocation = true;
        Arm64Emitter.StaticRegs = true;
        try
        {
            using (var plain = new Arm64Sandbox())
            {
                Assert.True(plain.Stubs.StaticRegs);
                CheckAbortMatrix("arm64 sra", (s, b) => RunArm64(plain, s, NativeArm64Compiler.Instance.Compile(b, plain.Stubs)!.NativeEntry), thumb, words, r0, r0Offset, sp, spOffset, abortAt);
                CheckAbortMatrix("arm64 sra guards", (s, b) => RunArm64(plain, s, NativeArm64Compiler.Instance.Compile(b, plain.Stubs)!.NativeEntry), thumb, words, r0, r0Offset, sp, spOffset, abortAt, guards: true);
            }

            if (!HostFaultAborts.Supported)
            {
                return;
            }

            HostFaultAborts.Arm64FaultExits = true;
            using var sandbox = new Arm64Sandbox();
            sandbox.ProtectGuestPage(AbortTestAddress);
            sandbox.ProtectGuestPage(DataBase + DataSize);
            CheckAbortMatrix("arm64 sra host faults", (s, b) => RunArm64(sandbox, s, NativeArm64Compiler.Instance.Compile(b, sandbox.Stubs)!.NativeEntry), thumb, words, r0, r0Offset, sp, spOffset, abortAt);
        }
        finally
        {
            Arm64Emitter.StaticRegs = was;
            Arm64Emitter.VerifyAllocation = wasVerify;
            HostFaultAborts.Arm64FaultExits = wasFaults;
        }
    }

    /// <summary>
    /// A STREX whose page went away after its LDREX (the monitor is armed for it, so the store is made and faults) leaves
    /// the registers and flags it started with: its code uses the host registers of R0-R3 as scratch and compares, and the
    /// fault comes when they and NZCV hold something else.
    /// </summary>
    [Arm64SandboxTheory]
    [InlineData("E1884F95,EAFFFFFE", false)]          // strex r4, r5, [r8]
    [InlineData("E1A84F96,EAFFFFFE", false)]          // strexd r4, r6, r7, [r8]
    [InlineData("E2811001,E1884F95,EAFFFFFE", true)]  // add r1, r1, #1; strex r4, r5, [r8]
    public void Arm64StaticRegsOfAnExclusiveStoreThatFaults(string words, bool addsOne)
    {
        if (!HostFaultAborts.Supported || (Arm64Runner.Native && !HostFaultAborts.Arm64FaultExits))
        {
            return; // this host takes no data aborts from host faults
        }

        EnsureGuestPages();
        uint[] program = words.Split(',').Select(w => Convert.ToUInt32(w, 16)).ToArray();
        ref uint generation = ref Arm.s_exclusiveGens[(AbortTestAddress >> 3) & (Arm.ExclusiveStripes - 1)];
        uint generationBefore = generation;
        CpuState* s = CpuState.Allocate();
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
                CompiledBlock compiled = NativeArm64Compiler.Instance.Compile(cache.Get(CodeBase, false), sb.Stubs)!;
                for (uint nzcv = 0; nzcv < 16; nzcv += 5)
                {
                    // the sandbox raises one fault per page, an ARM64 process every one (Arm64NativeFlagsAtHostFaults); the
                    // pages are 32 KB apart, so their first words share one generation
                    uint unmapped = Arm64Runner.Native ? AbortTestAddress : AbortTestAddress + nzcv * 0x8000;
                    Assert.Equal(0, GuestMemory.MappedTable(GuestMemory.Base)[unmapped >> 12]);
                    (sb as Arm64Sandbox)?.ProtectGuestPage(unmapped);
                    var start = new RandomState(new Random(5));
                    start.Regs[8] = unmapped;
                    start.Flags = nzcv << 28;
                    start.Apply(s, false);
                    s->AbortGuard = 1;
                    s->ExclusiveValid = 1;
                    s->ExclusiveAddr = unmapped;
                    s->ExclusiveGen = generationBefore;
                    RunArm64(sb, s, compiled.NativeEntry);
                    generation = generationBefore; // the store that faulted held its granule
                    string label = $"flags {flags} static {fixedRegs} NZCV {nzcv:X}";
                    Assert.True(s->Exit == ExitReason.DataAbort, $"{label}: {s->Exit}");
                    for (int r = 0; r < 15; r++)
                    {
                        uint expected = start.Regs[r] + (addsOne && r == 1 ? 1u : 0u);
                        Assert.True(expected == s->R[r], $"{label}: R{r} {s->R[r]:X8}, expected {expected:X8}");
                    }

                    uint found = s->N << 3 | s->Z << 2 | s->C << 1 | s->V;
                    Assert.True(nzcv == found, $"{label}: NZCV {found:X}");
                }
            }
        }
        finally
        {
            generation = generationBefore;
            CpuState.Free(s);
        }
    }

    /// <summary>32-bit LDR/STR (unsigned offset) and LDP/STP (signed offset) with base x19 at offsets 0-59 (R0-R14) in a
    /// compiled block's words.</summary>
    private static int CountGuestRegisterAccesses(CompiledBlock cb)
    {
        int count = 0;
        uint* words = (uint*)cb.NativeEntry;
        for (int i = 0; i < cb.Native!.Value.Size / 4; i++)
        {
            uint w = words[i];
            int offset;
            if ((w & 0xFF800000) == 0xB9000000)
            {
                offset = (int)((w >> 10) & 0xFFF) * 4; // LDR/STR Wt, [Xn, #imm]
            }
            else if ((w & 0xFF800000) == 0x29000000)
            {
                offset = (int)(((w >> 15) & 0x7F) ^ 0x40) * 4 - 256; // LDP/STP Wt, Wt2, [Xn, #imm]
            }
            else
            {
                continue;
            }

            if (((w >> 5) & 0x1F) == 19 && offset is >= 0 and < 60)
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>
    /// F8 and log: the PERF cycles line of a thread says how many guest instructions its blocks ran per frame (next to
    /// the blocks) and which ARM64 code it ran: block counts kept or not, static registers on or off (the A/B of
    /// VITASHARP_JIT_SRA read from one capture).
    /// </summary>
    [Fact]
    public void PerfCyclesLineNamesTheArm64CodeModes()
    {
        using var core = new CpuCore(new BlockCache());
        core.BlockCycles = 2_000_000;
        core.BlocksExecuted = 300_000;
        core.InstructionsExecuted = 1_500_000;
        core.NativeEntries = 10;
        core.NativeTicks = System.Diagnostics.Stopwatch.Frequency / 100;
        CpuCore.PerfSample window = core.TakePerfWindow(1);
        Assert.Equal(1_500_000, window.InstructionsExecuted);
        string line = VitaSharp.Core.Util.SessionReport.CycleLine("RenderThread", core, window, "since the last report", -1).Replace(',', '.');
        Assert.Contains("(300 K blocks. 1500 K instructions)", line);

        string on = NativeRuntime.FormatArm64Mode(new Arm64Emitter.Runtime { PinnedCounters = true, NoBlockCounts = true, StaticRegs = true, NativeFlags = true });
        Assert.Contains("block counts off", on);
        Assert.Contains("static registers on", on);
        Assert.Contains("native flags on (VITASHARP_JIT_NFLAGS)", on);
        string off = NativeRuntime.FormatArm64Mode(new Arm64Emitter.Runtime { PinnedCounters = true });
        Assert.Contains("block counts on", off);
        Assert.Contains("static registers off", off);
        Assert.Contains("native flags off", off);
        bool wasWide = NativeArm64Compiler.WideVfp;
        try
        {
            foreach (bool wide in new[] { false, true })
            {
                NativeArm64Compiler.WideVfp = wide;
                Assert.Contains($"64-bit VFP accesses {(wide ? "on" : "off")} (VITASHARP_JIT_VFP64)", NativeRuntime.FormatArm64Mode(new Arm64Emitter.Runtime()));
            }
        }
        finally
        {
            NativeArm64Compiler.WideVfp = wasWide;
        }
    }

    /// <summary>
    /// Results computed in a guest register's host register (PlanStaticRegs) when the destination is an operand that
    /// dies there (ADDS/SUBS/ADCS/SBCS, LDR/LDRB/LDRH, writeback, LDM): the block run with static registers equals the
    /// interpreter, with the allocation check on.
    /// </summary>
    [Arm64SandboxTheory]
    [InlineData(false, "E0900001,E2511001,E12FFF1E")]          // adds r0, r0, r1; subs r1, r1, #1; bx lr
    [InlineData(false, "E0D33004,E0B44005,E12FFF1E")]          // sbcs r3, r3, r4; adcs r4, r4, r5; bx lr
    [InlineData(false, "E5900000,E12FFF1E")]                   // ldr r0, [r0]; bx lr
    [InlineData(false, "E1D000B2,E12FFF1E")]                   // ldrh r0, [r0, #2]; bx lr
    [InlineData(false, "E5B02004,E2522001,E12FFF1E")]          // ldr r2, [r0, #4]!; subs r2, r2, #1; bx lr
    [InlineData(false, "E8900006,E0911002,E12FFF1E")]          // ldmia r0, {r1, r2}; adds r1, r1, r2; bx lr
    [InlineData(true, "6840,3801,4770")]                       // ldr r0, [r0, #4]; subs r0, #1; bx lr
    public void Arm64StaticRegsInPlaceResultsMatchTheInterpreter(bool thumb, string words)
    {
        if (Arm64Runner.Native)
        {
            return; // the host runtime's mode is fixed for the process (VITASHARP_JIT_SRA): Arm64Smoke covers it there
        }

        bool was = Arm64Emitter.StaticRegs, wasVerify = Arm64Emitter.VerifyAllocation;
        Arm64Emitter.StaticRegs = true;
        try
        {
            using (var probe = new Arm64Sandbox())
            {
                Assert.True(probe.Stubs.StaticRegs);
            }

            Arm64Smoke(thumb, words);
        }
        finally
        {
            Arm64Emitter.StaticRegs = was;
            Arm64Emitter.VerifyAllocation = wasVerify;
        }
    }

    /// <summary>
    /// The allocation check with static registers accepts only the sharing PlanStaticRegs makes: a result in the register
    /// of an operand that dies at the same instruction, for an op that reads its operands first (add x5, x5, #1). An
    /// operand still live after it, an op that is not one of those, and an ordinary temp given the register of a live
    /// precolored temp are overlaps.
    /// </summary>
    [Fact]
    public void StaticRegsAllocationCheckRejectsRealOverlaps()
    {
        int[] callerSaved = [0];
        int[] calleeSaved = [];

        // R0 = R0 + 1: the operand dies at the add
        (IrBlock ir, int[] pre) = PrecoloredBlock(IrOp.Add, operandLiveAfter: false);
        Assert.NotNull(LinearScan.Allocate(ir, callerSaved, calleeSaved, 8, 6, verify: true, precolored: pre));

        // the old R0 is stored to R1 after the add: both values live in one register
        (ir, pre) = PrecoloredBlock(IrOp.Add, operandLiveAfter: true);
        Assert.Throws<InvalidOperationException>(() => LinearScan.Allocate(ir, callerSaved, calleeSaved, 8, 6, verify: true, precolored: pre));

        // a shift is not an op the check lets meet (its lowering may write the result before reading the amount)
        (ir, pre) = PrecoloredBlock(IrOp.Shl, operandLiveAfter: false);
        Assert.Throws<InvalidOperationException>(() => LinearScan.Allocate(ir, callerSaved, calleeSaved, 8, 6, verify: true, precolored: pre));

        // an ordinary temp in the register of a precolored temp that is still live
        ir = new IrBlock();
        int fixedValue = ir.NewTemp();
        int one = ir.NewConst(1);
        int other = ir.NewTemp();
        ir.Insts.Add(new IrInst(IrOp.GetReg) { D = fixedValue, Imm = 0 });
        ir.Insts.Add(new IrInst(IrOp.Add) { D = other, A = fixedValue, B = one });
        ir.Insts.Add(new IrInst(IrOp.SetReg) { A = other, Imm = 1 });
        ir.Insts.Add(new IrInst(IrOp.SetReg) { A = fixedValue, Imm = 2 });
        pre = new int[ir.TempCount];
        Array.Fill(pre, -1);
        pre[fixedValue] = 0; // the pool's own register
        Assert.Throws<InvalidOperationException>(() => LinearScan.Allocate(ir, callerSaved, calleeSaved, 8, 6, verify: true, precolored: pre));
    }

    /// <summary>GetReg R0; result = op(R0, 1) in R0's register; SetReg R0 (and SetReg R1 of the old R0 after it when
    /// <paramref name="operandLiveAfter"/>): both temps precolored to host register 5.</summary>
    private static (IrBlock Ir, int[] Precolored) PrecoloredBlock(IrOp op, bool operandLiveAfter)
    {
        var ir = new IrBlock();
        int oldValue = ir.NewTemp();
        int one = ir.NewConst(1);
        int result = ir.NewTemp();
        ir.Insts.Add(new IrInst(IrOp.GetReg) { D = oldValue, Imm = 0 });
        ir.Insts.Add(new IrInst(op) { D = result, A = oldValue, B = one });
        ir.Insts.Add(new IrInst(IrOp.SetReg) { A = result, Imm = 0 });
        if (operandLiveAfter)
        {
            ir.Insts.Add(new IrInst(IrOp.SetReg) { A = oldValue, Imm = 1 });
        }

        int[] precolored = new int[ir.TempCount];
        Array.Fill(precolored, -1);
        precolored[oldValue] = 5;
        precolored[result] = 5;
        return (ir, precolored);
    }

    /// <summary>SVC #1 from native code: mixes core registers the way an HLE function reads arguments and returns.</summary>
    private sealed class RegisterMixingHandler : CpuCore.ISvcHandler
    {
        public int Calls;

        public bool TryHandleSvc(CpuState* s) => TryHandleSvcNative(s);

        public bool TryHandleSvcNative(CpuState* s)
        {
            Calls++;
            s->R[0] = s->R[0] * 3 + s->R[12];
            s->R[12] ^= s->R[4];
            s->R[14] = s->R[0];
            return true;
        }
    }
    /// <summary>
    /// SIMD-only callouts in a row with static registers: x5-x15 are caller-saved, so a call needs the guest registers
    /// stored before it and loaded after it, but the handlers of SIMD data operations never read or write R0-R14
    /// (ArmFrontend.IsSimdDataOnly), so a run of them stores them once and loads them once ("arm 2
    /// callouts" of the code-quality table was 78.5 host instructions per iteration with a copy around each call against
    /// 67.0 with every optimisation off). The neighbours stay exact against the interpreter, with the key on and off: an
    /// integer instruction between two callouts ends the run (it reads the registers), and a callout that stops the block
    /// inside a run (a fault) leaves in the state the guest registers the code without the key leaves there, not the host
    /// registers the call clobbered.
    /// </summary>
    [Arm64SandboxFact]
    public void Arm64StaticRegsShareOneCopyAcrossSimdCalloutRuns()
    {
        if (Arm64Runner.Native)
        {
            return; // compiles for the sandbox's runtime and runs it in Unicorn
        }

        EnsureGuestPages();
        using var arena = new ArenaScope();
        bool was = Arm64Emitter.StaticRegs;
        // vqshl.s32 d0,d1,d2; vqshl.s32 d3,d4,d5; vqshl.s32 d0,d1,d2; subs r2,r2,#1; bne loop
        const string Run = "F2220411,F2253414,F2220411,E2522001,1AFFFFFA";
        // vqshl.s32 d0,d1,d2; add r5,r5,r2; vqshl.s32 d3,d4,d5; subs r2,r2,#1; bne loop
        const string Split = "F2220411,E0855002,F2253414,E2522001,1AFFFFFA";
        var problems = new List<string>();
        var accesses = new Dictionary<(bool, string), int>();
        var stopped = new Dictionary<(string, int), uint[]>();
        try
        {
            foreach (bool staticRegs in new[] { false, true })
            {
                Arm64Emitter.StaticRegs = staticRegs;
                using var sb = new Arm64Sandbox(countInstructions: true);
                foreach ((string name, string words) in new[] { ("run", Run), ("split", Split) })
                {
                    (double executed, int size, string diff) = MeasureLoop(sb, false, words, 40);
                    output.WriteLine($"sra {(staticRegs ? "on " : "off")} {name,-6} {executed,5:F1} host instr/iteration, {size,4} words");
                    if (diff.Length > 0)
                    {
                        problems.Add($"sra {staticRegs} {name}:{diff}");
                    }

                    Block b = BlockBuilder.Build(CodeBase, false);
                    CompiledBlock cb = NativeArm64Compiler.Instance.Compile(b, sb.Stubs)!;
                    accesses[(staticRegs, name)] = CountGuestRegisterAccesses(cb);

                    // a fault at each callout of the first iteration: the state holds what the code without the key leaves
                    for (int fail = 0; fail < 2; fail++)
                    {
                        CpuState* s = CpuState.Allocate();
                        try
                        {
                            PerfState(s, false, 5);
                            s->R[5] = 0x1234_5678;
                            s->CycleAcc = 0;
                            s->CheckWindow = 1L << 40;
                            sb.FailCalloutAt = sb.Callouts + fail;
                            sb.Run(s, cb.NativeEntry);
                            sb.FailCalloutAt = -1;
                            uint[] after = new uint[15];
                            for (int r = 0; r < 15; r++)
                            {
                                after[r] = s->R[r]; // a clobbered host register reads (its number << 8)
                            }

                            if (!staticRegs)
                            {
                                stopped[(name, fail)] = after;
                            }
                            else
                            {
                                for (int r = 0; r < 15; r++)
                                {
                                    if (after[r] != stopped[(name, fail)][r])
                                    {
                                        problems.Add($"{name} fault at callout {fail}: R{r} = 0x{after[r]:X8} with static registers, 0x{stopped[(name, fail)][r]:X8} without");
                                    }
                                }
                            }
                        }
                        finally
                        {
                            CpuState.Free(s);
                        }
                    }
                }
            }
        }
        finally
        {
            Arm64Emitter.StaticRegs = was;
        }

        foreach (((bool staticRegs, string name), int count) in accesses)
        {
            output.WriteLine($"sra {(staticRegs ? "on " : "off")} {name,-6} {count,3} R0-R14 state accesses in the block's code");
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
        // one store (5 STP + 1 STR) and one load (5 LDP + 1 LDR) for the run of three, plus the reload of its abort exit;
        // a copy around each call is 3 x 12 = 36
        Assert.True(accesses[(true, "run")] <= 18, $"run of three SIMD callouts: {accesses[(true, "run")]} accesses to R0-R14 in the state (at most 18)");
        // all stored before the first callout (6), the pairs of R2 and R5 loaded for the add between the callouts (2), and
        // all but R5, written at the end of the block, loaded after the second (6) and in the abort exit (6); a copy around
        // each callout was 24 (Arm64StaticRegsCalloutKeepsOnlyWhatIsNeeded counts the registers of every iteration)
        Assert.Equal(20, accesses[(true, "split")]);
    }
}
