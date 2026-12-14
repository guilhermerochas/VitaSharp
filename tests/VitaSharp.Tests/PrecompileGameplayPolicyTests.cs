using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Backends;
using VitaSharp.Core.Loader;
using VitaSharp.Core.Memory;
using Xunit.Abstractions;

namespace VitaSharp.Tests;

/// <summary>
/// What the background code precompilation does once the game runs (<see cref="CodePrecompiler.GameplayPolicy"/>,
/// <c>VITASHARP_PRECOMPILE_GAMEPLAY</c>). Measured on a phone in FIFA 13 (30 s windows): translating the whole code cache
/// in the background ("full") made 9-19 frames of 100 ms or more and 2.1-3.0 s of GC per minute; an allocation budget of
/// 256 KB/s, 3-5 and 1.1-1.6 s (its gain came from the translation nearly stopping: 366 blocks in a minute, 507K left,
/// 20 threads waiting for the budget); no precompilation at all, 2 and 0.6-0.9 s. So on a phone the default is
/// <see cref="CodePrecompiler.GameplayPolicy.Demand"/>: as Ryujinx's PTC, the code cache is translated while the game
/// loads (the boot step) and, once it runs, only what it reaches (and the blocks right after it); the rest the JIT
/// compiles when the game gets there. The budget, asked for by a number of KB/s, counts the bytes of steady translation
/// (not a new thread's warm-up) and is waited for by one thread.
/// </summary>
[Collection("guest")]
public sealed unsafe class PrecompileGameplayPolicyTests(GuestMemoryFixture fixture, ITestOutputHelper output)
{
    private const int Blocks = 256;

    /// <summary>A chain of ARM blocks, each ending in a branch to the next.</summary>
    private uint WriteChain()
    {
        uint code = fixture.Memory.Alloc(Blocks * 16 + 16, "precompile gameplay policy chain");
        for (uint i = 0; i < Blocks; i++)
        {
            uint at = code + i * 16;
            GuestMemory.W32(at + 0x00, 0xE5910000); // ldr r0, [r1]
            GuestMemory.W32(at + 0x04, 0xE0800002); // add r0, r0, r2
            GuestMemory.W32(at + 0x08, 0xE5810004); // str r0, [r1, #4]
            GuestMemory.W32(at + 0x0C, 0xEAFFFFFF); // b next (at + 16)
        }

        GuestMemory.W32(code + Blocks * 16, 0xEF000002); // svc #2
        return code;
    }

    private static List<((uint Pc, bool Thumb) Target, CodePrecompiler.Priority Priority)> Seeds(uint code)
    {
        var seeds = new List<((uint Pc, bool Thumb) Target, CodePrecompiler.Priority Priority)>();
        for (int i = 0; i < Blocks; i++)
        {
            seeds.Add(((code + (uint)i * 16, false), CodePrecompiler.Priority.Cached));
        }

        return seeds;
    }

    private static bool Supported => NativeX64Compiler.Instance.IsSupported || NativeArm64Compiler.Instance.IsSupported;

    [Theory]
    [InlineData(null, true, CodePrecompiler.GameplayPolicy.Demand)]
    [InlineData("", true, CodePrecompiler.GameplayPolicy.Demand)]
    [InlineData("x", true, CodePrecompiler.GameplayPolicy.Demand)]
    [InlineData("demand", false, CodePrecompiler.GameplayPolicy.Demand)]
    [InlineData("DEMAND", true, CodePrecompiler.GameplayPolicy.Demand)]
    [InlineData(null, false, CodePrecompiler.GameplayPolicy.Full)]
    [InlineData("full", true, CodePrecompiler.GameplayPolicy.Full)]
    [InlineData("0", true, CodePrecompiler.GameplayPolicy.Full)]
    [InlineData("256", true, CodePrecompiler.GameplayPolicy.Budget)]
    [InlineData("512", false, CodePrecompiler.GameplayPolicy.Budget)]
    public void PolicyComesFromTheKey(string? value, bool phone, CodePrecompiler.GameplayPolicy expected)
    {
        Assert.Equal(expected, CodePrecompiler.BackgroundBudget.ParseGameplayPolicy(value, phone));
        var budget = CodePrecompiler.BackgroundBudget.ForGameplay(value, phone);
        Assert.Equal(expected, budget.Policy);
        // one background thread translates unless everything is (as before)
        Assert.Equal(expected == CodePrecompiler.GameplayPolicy.Full ? CodePrecompiler.BackgroundWorkers : 1, budget.Slots);
    }

    [Fact]
    public void OnDemandTheBackgroundTranslatesWhatTheGameReachesAndWhatFollowsOnly()
    {
        if (!Supported)
        {
            return;
        }

        uint code = WriteChain();
        using JitTestState.Scope jitOn = JitTestState.Enable();
        string oldMode = Jit.Mode;
        var budget = new CodePrecompiler.BackgroundBudget(1, CodePrecompiler.GameplayPolicy.Demand);
        CodePrecompiler? run = null;
        const int Reached = 8;
        try
        {
            Assert.True(Jit.Select("native"));
            var cache = new BlockCache();
            // the whole chain is in the code cache (the boot step's leftovers), and the game runs on
            run = CodePrecompiler.Run(cache, AddressSpace.Current, Seeds(code), _ => true, null, 1, null, CancellationToken.None, budget: budget);

            // the game reaches every 4th block (interpreted: nothing compiled them yet)
            for (int i = 0; i < Reached; i++)
            {
                run.Expand(cache.Get(code + (uint)(i * 4) * 16, false), interpreted: true);
            }

            Assert.True(SpinWait.SpinUntil(() => run.DemandIdle, TimeSpan.FromMinutes(1)), "the demand work did not end");
            output.WriteLine(budget.Line());
            // the blocks it reached and the one right after each: the code cache's backlog is left to the JIT
            Assert.Equal(2 * Reached, budget.Translated);
            for (int i = 0; i < Reached; i++)
            {
                Assert.NotEqual(0, cache.Get(code + (uint)(i * 4) * 16, false).JitState);
                Assert.NotEqual(0, cache.Get(code + (uint)(i * 4 + 1) * 16, false).JitState);
                Assert.Equal(0, cache.Get(code + (uint)(i * 4 + 2) * 16, false).JitState);
            }

            Assert.Contains("policy demand", budget.Line());
            Assert.Equal(0, budget.Paced);
        }
        finally
        {
            run?.Stop();
            Jit.Select(oldMode);
        }
    }

    /// <summary>
    /// The code cache's backlog, which the background does not take on demand, signalled its threads all the same: each
    /// signal was a step that found nothing. Measured in FIFA 13 on a phone: a slow core at 80% for the first 75 s, with
    /// windows of 10 s without one block translated.
    /// </summary>
    [Fact]
    public void OnDemandTheBacklogDoesNotWakeTheBackground()
    {
        OnDemandRun(Blocks, (run, budget, cache, code) =>
        {
            Thread.Sleep(500);
            run.Expand(cache.Get(code, false), interpreted: true);
            Assert.True(SpinWait.SpinUntil(() => run.DemandIdle, TimeSpan.FromMinutes(1)), "the demand work did not end");
            Thread.Sleep(200);
            output.WriteLine(budget.Line());
            Assert.Equal(2, budget.Translated);
            Assert.InRange(budget.EmptySteps, 0, 20);
            Assert.Contains($"{budget.EmptySteps} steps without work", budget.Line());
        });
    }

    /// <summary>With nothing to do a thread sleeps instead of looking ten times per second (a wait on a semaphore spins
    /// before it sleeps: with 22 threads, a fifth of a slow core for nothing).</summary>
    [Fact]
    public void OnDemandAnIdleBackgroundSleeps()
    {
        OnDemandRun(0, (_, budget, _, _) =>
        {
            Thread.Sleep(2000);
            Assert.InRange(budget.EmptySteps, 0, 5);
        });
    }

    /// <summary>The game's blocks wake a sleeping thread at once, every time: a lost wake would leave them to the JIT.</summary>
    [Fact]
    public void OnDemandEachReachedBlockWakesTheSleepingBackground()
    {
        OnDemandRun(Blocks, (run, budget, cache, code) =>
        {
            const int Rounds = Blocks / 4;
            var time = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < Rounds; i++)
            {
                run.Expand(cache.Get(code + (uint)(i * 4) * 16, false), interpreted: true);
                Assert.True(SpinWait.SpinUntil(() => run.DemandIdle, TimeSpan.FromMinutes(1)), "the demand work did not end");
            }

            output.WriteLine($"{time.ElapsedMilliseconds} ms; {budget.Line()}");
            Assert.Equal(2 * Rounds, budget.Translated);
            Assert.InRange(time.Elapsed.TotalSeconds, 0, 20); // a lost wake costs a second each
        });
    }

    private void OnDemandRun(int backlog, Action<CodePrecompiler, CodePrecompiler.BackgroundBudget, BlockCache, uint> test)
    {
        if (!Supported)
        {
            return;
        }

        uint code = WriteChain();
        using JitTestState.Scope jitOn = JitTestState.Enable();
        string oldMode = Jit.Mode;
        var budget = new CodePrecompiler.BackgroundBudget(1, CodePrecompiler.GameplayPolicy.Demand);
        CodePrecompiler? run = null;
        try
        {
            Assert.True(Jit.Select("native"));
            var cache = new BlockCache();
            run = CodePrecompiler.Run(cache, AddressSpace.Current, Seeds(code).Take(backlog), _ => true, null, 1, null, CancellationToken.None, budget: budget);
            test(run, budget, cache, code);
        }
        finally
        {
            run?.Stop();
            Jit.Select(oldMode);
        }
    }

    [Fact]
    public void ThreadWarmUpDoesNotSpendTheBudget()
    {
        // a new thread's first block allocated 174 KB (its decoder and IR buffers) against 648 B per block after it:
        // counted, one warm-up spent the budget of 256 KB/s for most of a second
        var budget = new CodePrecompiler.BackgroundBudget(1, CodePrecompiler.GameplayPolicy.Budget, 8 * 1024, () => TimeSpan.Zero);
        Assert.True(budget.HasRoom);
        budget.Spend(174 * 1024, warmUp: true);
        Assert.True(budget.HasRoom, "a thread's warm-up spent the budget");
        Assert.Equal(174 * 1024, budget.WarmUpBytes);
        budget.Spend(9 * 1024, warmUp: false);
        Assert.False(budget.HasRoom);
        Assert.Contains("174 KB thread warm-up", budget.Line());
    }

    [Fact]
    public void OneThreadWaitsForTheBudget()
    {
        if (!Supported)
        {
            return;
        }

        uint code = WriteChain();
        using JitTestState.Scope jitOn = JitTestState.Enable();
        string oldMode = Jit.Mode;
        // the clock stands still: once the first second's budget is spent nothing more is translated
        var budget = CodePrecompiler.BackgroundBudget.ForGameplay("1", phone: true, () => TimeSpan.Zero);
        var runs = new List<CodePrecompiler>();
        const int Runs = 3;
        int threads = Runs * Math.Min(2, CodePrecompiler.BackgroundWorkers);
        try
        {
            Assert.True(Jit.Select("native"));
            for (int i = 0; i < Runs; i++)
            {
                runs.Add(CodePrecompiler.Run(new BlockCache(), AddressSpace.Current, Seeds(code), null, null, 2, null, CancellationToken.None, budget: budget));
            }

            // a thread that takes a free slot counts as waiting for a moment, so the sum alone can be reached before the
            // budget is spent: the state that stays is one thread waiting for the budget and the others for its slot
            bool stopped = SpinWait.SpinUntil(() => budget.Paced == 1 && budget.Waiting == threads - 1, TimeSpan.FromMinutes(1));
            output.WriteLine(budget.Line());
            Assert.True(stopped, $"{budget.Paced} threads wait for the budget and {budget.Waiting} for a slot");
            Assert.Equal(1, budget.Paced);
            Assert.Equal(threads - 1, budget.Waiting);
        }
        finally
        {
            foreach (CodePrecompiler run in runs)
            {
                run.Stop();
            }

            Jit.Select(oldMode);
        }
    }

    /// <summary>
    /// A loop calling a function: main (C+0) sets r0 = 0, r1 = 100; loop (C+8) calls func (C+0x20, r0 += 3) and counts r1
    /// down; then SVC #2. r0 ends at 300; func runs 100 times a run.
    /// </summary>
    private static void WriteLoop(uint code)
    {
        GuestMemory.W32(code + 0x00, 0xE3A00000); // mov r0, #0
        GuestMemory.W32(code + 0x04, 0xE3A01064); // mov r1, #100
        GuestMemory.W32(code + 0x08, 0xEB000004); // loop: bl func
        GuestMemory.W32(code + 0x0C, 0xE2511001); //       subs r1, r1, #1
        GuestMemory.W32(code + 0x10, 0x1AFFFFFC); //       bne loop
        GuestMemory.W32(code + 0x14, 0xEF000002); //       svc #2
        GuestMemory.W32(code + 0x18, 0xE12FFF1E); //       bx lr (never reached)
        GuestMemory.W32(code + 0x20, 0xE2800003); // func: add r0, r0, #3
        GuestMemory.W32(code + 0x24, 0xE12FFF1E); //       bx lr
    }

    private static LoadedModule LoopModule(uint code) => new()
    {
        Name = "covered demand test",
        ImageHash = 0xC0DE_D3AD,
        StartEntry = code + 0x80, // an SVC alone: the analysis gives a run for the demand work, and never reaches the loop
        Segments = { [0] = new SegmentInfo(code, 0x81000000, 0x100) },
        SegmentFlags = { [0] = (5, 0x100, 0x100) }, // R X
    };

    private static uint RunLoop(CpuCore core, uint entry)
    {
        CpuState* s = core.State;
        s->R[0] = 0;
        s->R[15] = entry;
        s->Thumb = 0;
        Assert.Equal(ExitReason.Svc, core.Run());
        return s->R[0];
    }

    /// <summary>
    /// The FIFA 13 case on a phone: a save state is loaded with the translations of unchanged code kept, and the blocks
    /// that ran before the load and never got hot (the JIT's threshold on ARM64: 64 runs and 2000 instructions) have no
    /// first run left to send them to the background translation. With the demand at <paramref name="runs"/> runs, a block a
    /// record of the code cache covers (<paramref name="covered"/>) gets code after a few interpreted runs; code outside
    /// every record, or the demand off (0), keeps the JIT's threshold. <paramref name="runs"/> null: the system's (off on
    /// the PC, the test host).
    /// </summary>
    private (Block Func, CpuCore Core, string Reasons) RunAfterLoad(int? runs, bool covered)
    {
        // the module: the loop and, at +0x80, its entry point (an SVC); outside the records, the loop runs in a memory
        // block larger than a code region, so it never becomes one
        uint module = fixture.Memory.Alloc(0x1000, "covered demand module");
        WriteLoop(module);
        GuestMemory.W32(module + 0x80, 0xEF000002); // svc #2
        uint code = covered ? module : fixture.Memory.Alloc(CodeCache.MaxHeapRegionBytes + 0x1000u, "covered demand loop outside");
        WriteLoop(code);
        long oldX64 = NativeX64Compiler.Instance.HotInstructions;
        long oldArm64 = NativeArm64Compiler.Instance.HotInstructions;
        string oldMode = Jit.Mode;
        using JitTestState.Scope jitOn = JitTestState.Enable();
        CodeCache? codeCache = null;
        try
        {
            // a threshold no run here reaches: only the demand work can give the blocks code
            NativeX64Compiler.Instance.HotInstructions = 1L << 40;
            NativeArm64Compiler.Instance.HotInstructions = 1L << 40;
            Assert.True(Jit.Select("native"));
            var cache = new BlockCache();
            var core = new CpuCore(cache);
            // before the load: the code runs with no code cache yet (its first runs are gone)
            Assert.Equal(300u, RunLoop(core, code));
            Block func = cache.Get(code + 0x20, false);
            Assert.Equal(100, func.ExecCount);
            Assert.Equal(0, func.JitState);

            codeCache = new CodeCache(null, cache, coveredDemandRuns: runs);
            codeCache.ModuleLoaded(LoopModule(module));
            codeCache.PrecompilePending(null, CancellationToken.None, wait: false);
            // the load keeps the unchanged blocks (VITASHARP_LOAD_KEEP_CODE, the default)
            cache.Revalidate();
            Assert.True(cache.TryGet(code + 0x20, false, out Block? kept) && ReferenceEquals(kept, func));

            for (int i = 0; i < 3; i++)
            {
                Assert.Equal(300u, RunLoop(core, code));
                Assert.All(codeCache.Runs, run => Assert.True(run.WaitFinished(TimeSpan.FromSeconds(60))));
                Assert.True(Jit.WaitIdle(TimeSpan.FromSeconds(60)));
            }

            Assert.True(codeCache.WaitHeapRegions(TimeSpan.FromSeconds(60)));
            string reasons = core.DescribeInterpretedReasons();
            output.WriteLine($"func: JitState {func.JitState}, native entry {func.NativeEntry != 0}, runs {func.ExecCount}; {reasons}");
            return (func, core, reasons);
        }
        finally
        {
            codeCache?.Stop();
            NativeX64Compiler.Instance.HotInstructions = oldX64;
            NativeArm64Compiler.Instance.HotInstructions = oldArm64;
            Jit.Select(oldMode);
            fixture.Memory.Free(module);
            if (code != module)
            {
                fixture.Memory.Free(code);
            }
        }
    }

    [Fact]
    public void CoveredBlockThatRanBeforeTheLoadGetsCodeWithinThreeRuns()
    {
        if (!Supported)
        {
            return;
        }

        (Block func, CpuCore core, string reasons) = RunAfterLoad(2, covered: true);
        using (core)
        {
            // three runs after the load: sent to the demand at the first, translated, published at the next
            Assert.True(func.JitState == 2 && func.NativeEntry != 0, $"the covered block is still interpreted (JitState {func.JitState}): {reasons}");
            Assert.Contains("sent-to-demand=", reasons);
            // the PERF cycles line of the thread says why its code was interpreted (F8)
            string line = VitaSharp.Core.Util.SessionReport.CycleLine("main", core, core.PerfTotals(10), "test", -1);
            output.WriteLine(line);
            Assert.Contains("interpreted-why per frame: below-threshold", line);
            Assert.Contains("sent-to-demand", line);
        }
    }

    [Fact]
    public void BlockOutsideTheCodeCacheKeepsTheJitThreshold()
    {
        if (!Supported)
        {
            return;
        }

        (Block func, CpuCore core, string reasons) = RunAfterLoad(2, covered: false);
        using (core)
        {
            Assert.Equal(0, func.JitState);
            Assert.Equal(400, func.ExecCount);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(null)] // the PC's: off
    public void WithTheDemandOffACoveredBlockKeepsTheJitThreshold(int? runs)
    {
        if (!Supported || VitaSharp.Core.Util.PhoneProfile.Active)
        {
            return;
        }

        (Block func, CpuCore core, string reasons) = RunAfterLoad(runs, covered: true);
        using (core)
        {
            Assert.Equal(0, func.JitState);
            Assert.Equal(400, func.ExecCount);
        }
    }

    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 0)]
    public void CoveredBlocksGoToTheDemandAtTheirSecondRunOnThePhone(bool phone, int expected)
    {
        Assert.Equal(expected, CodeCache.CoveredDemandRunsOf(phone));
    }

    /// <summary>The variable that used to set the runs has no effect on a new code cache.</summary>
    [Theory]
    [InlineData("8")]
    [InlineData("0")]
    public void TheOldVariableOfTheDemandRunsHasNoEffect(string value)
    {
        const string OldVariable = "VITASHARP_" + "COVERED_DEMAND_RUNS";
        string? before = Environment.GetEnvironmentVariable(OldVariable);
        Environment.SetEnvironmentVariable(OldVariable, value);
        try
        {
            var cache = new BlockCache();
            var codeCache = new CodeCache(null, cache);
            codeCache.Stop();
            Assert.Equal(CodeCache.CoveredDemandRunsOf(VitaSharp.Core.Gpu.GpuWorkerDefaults.Phone), cache.CoveredDemandRuns);
        }
        finally
        {
            Environment.SetEnvironmentVariable(OldVariable, before);
        }
    }
}
