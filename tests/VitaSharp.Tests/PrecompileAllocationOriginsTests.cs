using System.Reflection;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Backends;
using VitaSharp.Core.Cpu.Native;
using VitaSharp.Core.Memory;
using Xunit.Abstractions;

namespace VitaSharp.Tests;

/// <summary>
/// Where the bytes of a translated block come from, beyond the compile itself (<see cref="PrecompileAllocationTests"/>):
/// the precompilation's own thread (the flow it follows, its queues) and the ARM64 backend's look at the blocks a block
/// exits to. A large game's first minute translates ~150k blocks in the background, and the young collections its
/// garbage triggers pause the game.
/// </summary>
[Collection("guest")]
public sealed unsafe class PrecompileAllocationOriginsTests(GuestMemoryFixture fixture, ITestOutputHelper output)
{
    private const int Steps = 4096;
    private const uint StepBytes = 32;

    /// <summary>A chain of ARM code shaped like compiled game code, every step one block to its conditional branch and
    /// one that falls through into the next step (two blocks of 7 and 8 instructions per step).</summary>
    private uint WriteChain()
    {
        uint code = fixture.Memory.Alloc(Steps * StepBytes + 16, "precompile allocation origins");
        for (uint i = 0; i < Steps; i++)
        {
            uint at = code + i * StepBytes;
            GuestMemory.W32(at + 0x00, 0xE5910000); // ldr r0, [r1]
            GuestMemory.W32(at + 0x04, 0xE0800002); // add r0, r0, r2
            GuestMemory.W32(at + 0x08, 0xE1A03100); // lsl r3, r0, #2
            GuestMemory.W32(at + 0x0C, 0xE0234002); // eor r4, r3, r2
            GuestMemory.W32(at + 0x10, 0xE5814004); // str r4, [r1, #4]
            GuestMemory.W32(at + 0x14, 0xE3540010); // cmp r4, #16
            GuestMemory.W32(at + 0x18, 0x1A000000); // bne next (at + 0x20)
            GuestMemory.W32(at + 0x1C, 0xE2811001); // add r1, r1, #1
        }

        GuestMemory.W32(code + Steps * StepBytes, 0xE12FFF1E); // bx lr
        return code;
    }

    /// <summary>Room for <paramref name="blocks"/> more blocks in the process-wide map of native code, so a growth of
    /// that table (how large it is depends on the tests that ran before) is not counted as this test's blocks.</summary>
    private static void ReserveNativeBlocks(int blocks)
    {
        FieldInfo field = typeof(NativeRuntime).GetField("_blocks", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var map = (Dictionary<nint, (int Size, Block Block)>)field.GetValue(NativeRuntime.Instance)!;
        lock (map)
        {
            map.EnsureCapacity(map.Count + blocks);
        }
    }

    /// <summary>The most a block the precompilation follows may allocate on its thread, all included (bytes).</summary>
    public const int MaxBytesPerFollowedBlock = 760;

    [Fact]
    public void ABlockThePrecompilationFollowsAllocatesLittle()
    {
        if (!NativeX64Compiler.Instance.IsSupported && !NativeArm64Compiler.Instance.IsSupported)
        {
            return;
        }

        uint code = WriteChain();
        uint end = code + Steps * StepBytes + 4;
        using JitTestState.Scope jitOn = JitTestState.Enable();
        string oldMode = Jit.Mode;
        CodePrecompiler? run = null;
        try
        {
            Assert.True(Jit.Select("native"));
            ReserveNativeBlocks(3 * Steps);
            var budget = new CodePrecompiler.BackgroundBudget(1);
            var cache = new BlockCache();
            run = CodePrecompiler.Run(cache, AddressSpace.Current, [((code, false), CodePrecompiler.Priority.Flow)],
                pc => pc >= code && pc < end, null, 1, null, CancellationToken.None, budget: budget);
            Assert.True(run.WaitFinished(TimeSpan.FromMinutes(1)), "the precompilation did not finish");
            run.Stop();
            Assert.InRange(budget.Translated, 2 * Steps - 8, 2 * Steps + 8);
            output.WriteLine($"{budget.BytesPerBlock} B per block followed ({budget.Translated} blocks)");
            Assert.True(budget.BytesPerBlock <= MaxBytesPerFollowedBlock, $"{budget.BytesPerBlock} B per block followed");
            cache.Clear();
        }
        finally
        {
            run?.Stop();
            Jit.Select(oldMode);
        }
    }

    /// <summary>The runtime entry points as on a device: the code is only generated, never run, so their addresses do
    /// not matter.</summary>
    private static Arm64Emitter.Runtime DeviceStubs => new()
    {
        Epilogue = 0x1000,
        Callout = 0x2000,
        DispatchTable = 0x10000,
        CodeBase = 0x100000,
        PinnedCounters = true,
        NoBlockCounts = true,
        TwoWayDispatch = true,
        PatchLinks = true,
    };

    /// <summary>The most one compile of the ARM64 backend may allocate (bytes): the code record, the dependency
    /// ranges the block keeps and one decode of a successor translated before it (its liveness is computed once).</summary>
    public const int MaxBytesPerArm64Compile = 280;

    /// <summary>The compiled code goes into the process's code arena: skipped where the host cannot have one.</summary>
    [ExecutableMemoryFact]
    public void TheArm64BackendAllocatesLittlePerCompile()
    {
        uint code = WriteChain();
        var cache = new BlockCache();
        const int Warm = 64;
        const int Measured = 2048;
        ReserveNativeBlocks(Warm + Measured);
        for (uint i = 0; i < Warm + Measured + 2; i++)
        {
            Block ahead = cache.Get(code + i * StepBytes, false);
            cache.Get(code + i * StepBytes + 0x1C, false);
            if (i >= Warm)
            {
                // translated ahead before the blocks that exit to it: the usual order around a function call
                ahead.JitState = Jit.AheadPending;
                ahead.ReleaseInstructions();
            }
        }

        Func<uint, bool, Block?> successors = cache.GetFromAnyThread;
        long allocated = 0;
        for (uint i = 0; i < Warm + Measured; i++)
        {
            Block block = cache.Get(code + i * StepBytes + 0x1C, false);
            long before = GC.GetAllocatedBytesForCurrentThread();
            Assert.NotNull(NativeArm64Compiler.Instance.Compile(block, DeviceStubs, hleCallouts: false, successors));
            if (i >= Warm)
            {
                allocated += GC.GetAllocatedBytesForCurrentThread() - before;
            }
        }

        output.WriteLine($"{allocated / Measured} B per ARM64 compile");
        Assert.True(allocated / Measured <= MaxBytesPerArm64Compile, $"{allocated / Measured} B per ARM64 compile");
    }
}
