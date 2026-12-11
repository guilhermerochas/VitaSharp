using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Backends;
using VitaSharp.Core.Memory;
using Xunit.Abstractions;

namespace VitaSharp.Tests;

/// <summary>
/// The background code precompilation keeps to an allocation budget once the game runs
/// (<see cref="CodePrecompiler.BackgroundBudget"/>, <c>VITASHARP_PRECOMPILE_GAMEPLAY</c>): on a phone, FIFA 13 went on
/// translating its code cache for 25-60 s of gameplay, 156 KB of garbage per frame of the 189 KB allocated, and every
/// young collection paused the game ~90 ms (2.8-3.0 s per minute, 12-14 frames of 100 ms or more per 30 s); once it
/// ended, 36 KB per frame. The boot step (waited for) is not limited, and with "full" nothing is (as before).
/// </summary>
[Collection("guest")]
public sealed class PrecompileGameplayBudgetTests(GuestMemoryFixture fixture, ITestOutputHelper output)
{
    private const int Blocks = 256;

    /// <summary>The allocation budget of the paced runs: 8 KB per second, so the first second (the budget's burst)
    /// covers a handful of blocks (~0.8-1.4 KB each).</summary>
    private const long BytesPerSecond = 8 * 1024;

    /// <summary>A chain of ARM blocks shaped like compiled game code, each ending in a branch to the next.</summary>
    private uint WriteChain()
    {
        uint code = fixture.Memory.Alloc(Blocks * 16 + 16, "precompile gameplay chain");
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

    /// <summary>The native code size of each block of the chain, in order (0: not compiled).</summary>
    private static int[] CodeSizes(BlockCache cache, uint code)
    {
        int[] sizes = new int[Blocks];
        for (int i = 0; i < Blocks; i++)
        {
            Block block = cache.Get(code + (uint)i * 16, false);
            sizes[i] = block.Code?.Native is { } native ? native.Size : 0;
        }

        return sizes;
    }

    [Fact]
    public void BackgroundTranslationKeepsToTheAllocationBudget()
    {
        if (!Supported)
        {
            return;
        }

        uint code = WriteChain();
        using JitTestState.Scope jitOn = JitTestState.Enable();
        string oldMode = Jit.Mode;
        // stopped at first; then every reading is one second later (a step's bytes are always paid back)
        bool stopped = true;
        long seconds = 0;
        var budget = new CodePrecompiler.BackgroundBudget(1, BytesPerSecond, () => TimeSpan.FromSeconds(Volatile.Read(ref stopped) ? 0 : Interlocked.Increment(ref seconds)));
        CodePrecompiler? run = null;
        try
        {
            Assert.True(Jit.Select("native"));
            var cache = new BlockCache();
            run = CodePrecompiler.Run(cache, AddressSpace.Current, Seeds(code), null, null, 1, null, CancellationToken.None, budget: budget);

            // the clock stands still: once the first second's budget is spent the thread waits for it; without the
            // budget it translates the whole chain
            Assert.True(SpinWait.SpinUntil(() => run.Finished || budget.Paced > 0, TimeSpan.FromMinutes(1)), "neither finished nor paced");
            long translated = budget.Translated;
            output.WriteLine($"with the clock stopped: {translated} of {Blocks} blocks, {budget.AllocatedBytes} B, {budget.BytesPerBlock} B per block, {budget.BlocksLeft} left");
            Assert.True(translated < Blocks / 2, $"{translated} of {Blocks} blocks translated in the background within a budget of {BytesPerSecond} B/s with the clock stopped");
            Assert.Equal(1, budget.Paced);
            Assert.Equal(Blocks - translated, budget.BlocksLeft);
            Assert.Contains($"{Blocks - translated} blocks left", budget.Line());

            // time passes: the rest follows, nothing is lost
            Volatile.Write(ref stopped, false);
            Assert.True(run.WaitFinished(TimeSpan.FromMinutes(1)), "the precompilation did not finish once time passed");
            Assert.Equal(Blocks, budget.Translated);
            Assert.Equal(0, budget.BlocksLeft);
            Assert.True(budget.BytesPerBlock > 0, "bytes per block counted");
            output.WriteLine($"done: {budget.AllocatedBytes} B, {budget.BytesPerBlock} B per block");

            // the same code as an unpaced run translates (a new cache, the same blocks)
            var unpacedCache = new BlockCache();
            var unpaced = new CodePrecompiler.BackgroundBudget(1);
            CodePrecompiler other = CodePrecompiler.Run(unpacedCache, AddressSpace.Current, Seeds(code), null, null, 1, null, CancellationToken.None, budget: unpaced);
            try
            {
                Assert.True(other.WaitFinished(TimeSpan.FromMinutes(1)));
                Assert.Equal(CodeSizes(unpacedCache, code), CodeSizes(cache, code));
            }
            finally
            {
                other.Stop();
            }
        }
        finally
        {
            run?.Stop();
            Jit.Select(oldMode);
        }
    }

    [Fact]
    public void StopEndsAThreadWaitingForTheAllocationBudget()
    {
        if (!Supported)
        {
            return;
        }

        uint code = WriteChain();
        using JitTestState.Scope jitOn = JitTestState.Enable();
        string oldMode = Jit.Mode;
        var budget = new CodePrecompiler.BackgroundBudget(1, BytesPerSecond, () => TimeSpan.Zero);
        try
        {
            Assert.True(Jit.Select("native"));
            CodePrecompiler run = CodePrecompiler.Run(new BlockCache(), AddressSpace.Current, Seeds(code), null, null, 1, null, CancellationToken.None, budget: budget);
            Assert.True(SpinWait.SpinUntil(() => run.Finished || budget.Paced > 0, TimeSpan.FromMinutes(1)));
            Assert.Equal(1, budget.Paced);
            run.Stop();
            Assert.True(SpinWait.SpinUntil(() => budget.Paced == 0, TimeSpan.FromMinutes(1)), "the thread still waits after Stop");
            Assert.True(budget.Translated < Blocks);
        }
        finally
        {
            Jit.Select(oldMode);
        }
    }

    [Fact]
    public void WithoutALimitTheBackgroundTranslatesEverything()
    {
        if (!Supported)
        {
            return;
        }

        uint code = WriteChain();
        using JitTestState.Scope jitOn = JitTestState.Enable();
        string oldMode = Jit.Mode;
        var budget = new CodePrecompiler.BackgroundBudget(1, CodePrecompiler.BackgroundBudget.GameplayBytesPerSecond("full", phone: true), () => TimeSpan.Zero);
        CodePrecompiler? run = null;
        try
        {
            Assert.True(Jit.Select("native"));
            run = CodePrecompiler.Run(new BlockCache(), AddressSpace.Current, Seeds(code), null, null, 1, null, CancellationToken.None, budget: budget);
            Assert.True(run.WaitFinished(TimeSpan.FromMinutes(1)));
            Assert.Equal(Blocks, budget.Translated);
            Assert.Equal(0, budget.Paced);
        }
        finally
        {
            run?.Stop();
            Jit.Select(oldMode);
        }
    }

    [Fact]
    public void TheBootStepIsNotLimited()
    {
        if (!Supported)
        {
            return;
        }

        uint code = WriteChain();
        using JitTestState.Scope jitOn = JitTestState.Enable();
        string oldMode = Jit.Mode;
        var budget = new CodePrecompiler.BackgroundBudget(1, BytesPerSecond, () => TimeSpan.Zero);
        CodePrecompiler? run = null;
        try
        {
            Assert.True(Jit.Select("native"));
            // waited for (the boot step, whole code cache): the budget of the background does not apply
            run = CodePrecompiler.Run(new BlockCache(), AddressSpace.Current, Seeds(code), null, CodePrecompiler.Priority.Cached, 1, null,
                CancellationToken.None, budget: budget, bootBudget: TimeSpan.MaxValue);
            Assert.Equal(Blocks, run.Statistics.Translated);
            Assert.False(run.Statistics.BootBudgetSpent);
        }
        finally
        {
            run?.Stop();
            Jit.Select(oldMode);
        }
    }

    [Theory]
    [InlineData(null, true, 256 * 1024)]
    [InlineData(null, false, 0)]
    [InlineData("", true, 256 * 1024)]
    [InlineData("full", true, 0)]
    [InlineData("FULL", false, 0)]
    [InlineData("0", true, 0)]
    [InlineData("512", false, 512 * 1024)]
    [InlineData("64", true, 64 * 1024)]
    [InlineData("x", true, 256 * 1024)]
    [InlineData("-5", true, 256 * 1024)]
    public void GameplayBudgetComesFromTheKey(string? value, bool phone, long expected)
    {
        Assert.Equal(expected, CodePrecompiler.BackgroundBudget.GameplayBytesPerSecond(value, phone));
    }

    [Fact]
    public void PerfLineSaysBytesPerBlockAndBlocksLeft()
    {
        var budget = new CodePrecompiler.BackgroundBudget(2, 256 * 1024, () => TimeSpan.Zero);
        string line = budget.Line();
        Assert.StartsWith("PERF precompile: 0 blocks translated in the background so far", line);
        Assert.Contains("0 B allocated per block", line);
        Assert.Contains("0 blocks left", line);
        Assert.Contains("0 of 2 background slots busy now", line);
        Assert.Contains("allocation budget 256 KB/s while the game runs, 0 threads waiting for it", line);

        string unlimited = new CodePrecompiler.BackgroundBudget(2).Line();
        Assert.Contains("no allocation budget", unlimited);
    }
}
