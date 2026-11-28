using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Backends;
using VitaSharp.Core.Memory;

namespace VitaSharp.Tests;

/// <summary>
/// The boot step of "Precompilar código ARM" waits at most its time budget (<see cref="CodePrecompiler.BootBudget"/>):
/// the game starts with what is translated by then and the rest of the code cache follows in the background, in the
/// order the game first ran it. Before, the boot step waited for the whole cache (up to 65536 blocks): Killzone:
/// Mercenary on the phone sat 1.7 s on it with the loading screen up, God of War II's second executable 1.6-1.9 s on
/// a frozen picture. The clock is the test's (no host time decides anything); a translation hook holds the threads.
/// </summary>
[Collection("guest")]
public sealed class PrecompileBootBudgetTests(GuestMemoryFixture fixture)
{
    private const int Blocks = 64;

    /// <summary>A chain of ARM blocks, each ending in a branch to the next.</summary>
    private uint WriteChain()
    {
        uint code = fixture.Memory.Alloc(Blocks * 8 + 16, "precompile boot budget chain");
        for (uint i = 0; i < Blocks; i++)
        {
            uint at = code + i * 8;
            GuestMemory.W32(at + 0x00, 0xE2800001); // add r0, r0, #1
            GuestMemory.W32(at + 0x04, 0xEAFFFFFF); // b next (at + 8)
        }

        GuestMemory.W32(code + Blocks * 8, 0xEF000002); // svc #2
        return code;
    }

    private static List<((uint Pc, bool Thumb) Target, CodePrecompiler.Priority Priority)> CachedSeeds(uint code)
    {
        var seeds = new List<((uint Pc, bool Thumb) Target, CodePrecompiler.Priority Priority)>();
        for (int i = 0; i < Blocks; i++)
        {
            seeds.Add(((code + (uint)i * 8, false), CodePrecompiler.Priority.Cached));
        }

        return seeds;
    }

    private static bool JitAvailable => NativeX64Compiler.Instance.IsSupported || NativeArm64Compiler.Instance.IsSupported;

    [Fact]
    public async Task BootStepEndsWhenItsBudgetIsSpentAndTheRestFollowsInTheBackground()
    {
        if (!JitAvailable)
        {
            return;
        }

        uint code = WriteChain();
        using JitTestState.Scope jitOn = JitTestState.Enable();
        string oldMode = Jit.Mode;
        var budget = new CodePrecompiler.BackgroundBudget(1);
        using var gate = new ManualResetEventSlim(false);
        int held = 0;
        budget.Translating = () =>
        {
            Interlocked.Increment(ref held);
            gate.Wait();
        };
        // the test's clock: nothing elapsed until a translation is held, then past the budget
        TimeSpan Clock() => Volatile.Read(ref held) > 0 ? TimeSpan.FromSeconds(10) : TimeSpan.Zero;
        CodePrecompiler? run = null;
        try
        {
            Assert.True(Jit.Select("native"));
            var cache = new BlockCache();
            Task<CodePrecompiler> boot = Task.Run(() => CodePrecompiler.Run(cache, AddressSpace.Current, CachedSeeds(code), null,
                CodePrecompiler.Priority.Cached, 2, null, CancellationToken.None, budget: budget, bootBudget: TimeSpan.FromMilliseconds(500),
                elapsed: Clock));

            // without the budget the boot step waits for every cached block, and they are all held: it never returns
            bool returned = ((IAsyncResult)boot).AsyncWaitHandle.WaitOne(TimeSpan.FromMinutes(1));
            Assert.True(returned, "the boot step waited past its budget for the whole code cache");
            run = await boot; // already complete: continues on this thread
            Assert.True(run.Statistics.BootBudgetSpent);
            Assert.True(run.Statistics.Translated < Blocks, $"{run.Statistics.Translated} of {Blocks} translated when the boot step ended");

            // the rest is not dropped: the threads that stay translate it in the background
            gate.Set();
            Assert.True(run.WaitFinished(TimeSpan.FromMinutes(1)), "the background did not finish the code cache");
            Assert.Equal(Blocks, run.Statistics.Translated);
        }
        finally
        {
            gate.Set();
            run?.Stop();
            Jit.Select(oldMode);
        }
    }

    [Fact]
    public void CodeCacheReadyBeforeTheBudgetEndsTheBootStepWithAllOfIt()
    {
        if (!JitAvailable)
        {
            return;
        }

        uint code = WriteChain();
        using JitTestState.Scope jitOn = JitTestState.Enable();
        string oldMode = Jit.Mode;
        CodePrecompiler? run = null;
        try
        {
            Assert.True(Jit.Select("native"));
            var cache = new BlockCache();
            // the clock never moves: only the work ends the wait, as before the budget
            run = CodePrecompiler.Run(cache, AddressSpace.Current, CachedSeeds(code), null, CodePrecompiler.Priority.Cached, 2, null,
                CancellationToken.None, budget: new CodePrecompiler.BackgroundBudget(1), bootBudget: TimeSpan.FromMilliseconds(500),
                elapsed: () => TimeSpan.Zero);
            Assert.False(run.Statistics.BootBudgetSpent);
            Assert.Equal(Blocks, run.Statistics.Translated);
        }
        finally
        {
            run?.Stop();
            Jit.Select(oldMode);
        }
    }

    [Fact]
    public async Task CancellingTheBootStepStillEndsItBeforeTheBudget()
    {
        if (!JitAvailable)
        {
            return;
        }

        uint code = WriteChain();
        using JitTestState.Scope jitOn = JitTestState.Enable();
        string oldMode = Jit.Mode;
        var budget = new CodePrecompiler.BackgroundBudget(1);
        using var gate = new ManualResetEventSlim(false);
        using var cancel = new CancellationTokenSource();
        budget.Translating = () =>
        {
            cancel.Cancel();
            gate.Wait();
        };
        CodePrecompiler? run = null;
        try
        {
            Assert.True(Jit.Select("native"));
            var cache = new BlockCache();
            Task<CodePrecompiler> boot = Task.Run(() => CodePrecompiler.Run(cache, AddressSpace.Current, CachedSeeds(code), null,
                CodePrecompiler.Priority.Cached, 2, null, cancel.Token, budget: budget, bootBudget: TimeSpan.MaxValue, elapsed: () => TimeSpan.Zero));
            Assert.True(((IAsyncResult)boot).AsyncWaitHandle.WaitOne(TimeSpan.FromMinutes(1)), "the cancelled boot step did not end");
            run = await boot; // already complete: continues on this thread
            Assert.False(run.Statistics.BootBudgetSpent);
        }
        finally
        {
            gate.Set();
            run?.Stop();
            Jit.Select(oldMode);
        }
    }

    [Fact]
    public void BudgetEndsTheWaitOnlyWhenSpent()
    {
        var budget = TimeSpan.FromMilliseconds(500);
        Assert.False(CodePrecompiler.BootStepDone(CodePrecompiler.Priority.Cached, false, 10, TimeSpan.FromMilliseconds(499), budget));
        Assert.True(CodePrecompiler.BootStepDone(CodePrecompiler.Priority.Cached, false, 10, budget, budget));
        // the first session's wait (the code reached from the entry points) has the same budget
        Assert.True(CodePrecompiler.BootStepDone(CodePrecompiler.Priority.Flow, false, 10, budget, budget));
        // the work done ends it before
        Assert.True(CodePrecompiler.BootStepDone(CodePrecompiler.Priority.Cached, true, 10, TimeSpan.Zero, budget));
        // "all": no budget
        Assert.False(CodePrecompiler.BootStepDone(CodePrecompiler.Priority.Cached, false, 10, TimeSpan.FromHours(1), TimeSpan.MaxValue));
    }

    [Theory]
    [InlineData(null, 500)]
    [InlineData("", 500)]
    [InlineData("abc", 500)]
    [InlineData("-5", 500)]
    [InlineData("0", 0)]
    [InlineData("1500", 1500)]
    public void BudgetComesFromTheEnvironmentVariable(string? value, int expectedMs)
    {
        Assert.Equal(TimeSpan.FromMilliseconds(expectedMs), CodePrecompiler.ParseBootBudget(value));
    }

    [Fact]
    public void BudgetAllWaitsForTheWholeCodeCache()
    {
        Assert.Equal(TimeSpan.MaxValue, CodePrecompiler.ParseBootBudget("all"));
        Assert.Equal(TimeSpan.MaxValue, CodePrecompiler.ParseBootBudget("ALL"));
    }
}
