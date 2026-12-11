using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Backends;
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
public sealed class PrecompileGameplayPolicyTests(GuestMemoryFixture fixture, ITestOutputHelper output)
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
        CodePrecompiler.BackgroundBudget budget = CodePrecompiler.BackgroundBudget.ForGameplay(value, phone);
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
        CodePrecompiler.BackgroundBudget budget = CodePrecompiler.BackgroundBudget.ForGameplay("1", phone: true, () => TimeSpan.Zero);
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

            Assert.True(SpinWait.SpinUntil(() => budget.Paced + budget.Waiting == threads, TimeSpan.FromMinutes(1)), "the threads did not all stop");
            output.WriteLine(budget.Line());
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
}
