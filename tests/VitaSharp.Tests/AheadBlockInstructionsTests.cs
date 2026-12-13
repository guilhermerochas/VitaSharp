using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Backends;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// A block translated ahead that the guest has not reached keeps no decoded instructions (<see cref="Block.Insts"/>):
/// a large game's first session holds 300-450k of them (Devious Dungeon on the phone: heap 350 MB, ~127 MB of it in
/// blocks, ~35 MB their instruction arrays), and every full GC marks what they keep. Reading them decodes the guest
/// code again; what the block was decoded from stays checkable (<see cref="BlockCache.Revalidate"/>).
/// </summary>
[Collection("guest")]
public sealed unsafe class AheadBlockInstructionsTests(GuestMemoryFixture fixture)
{
    private uint WriteBlocks()
    {
        uint code = fixture.Memory.Alloc(0x1000, "ahead block instructions");
        GuestMemory.W32(code + 0x000, 0xE5910000); // A (ARM): ldr r0, [r1]
        GuestMemory.W32(code + 0x004, 0xE0800002); //            add r0, r0, r2
        GuestMemory.W32(code + 0x008, 0xE3500010); //            cmp r0, #16
        GuestMemory.W32(code + 0x00C, 0x1A000000); //            bne +8
        GuestMemory.W32(code + 0x010, 0xE12FFF1E); // B (ARM):   bx lr
        GuestMemory.Write<ushort>(code + 0x100, 0x2001); // C (Thumb): movs r0, #1
        GuestMemory.Write<ushort>(code + 0x102, 0xF04F); //            mov.w r1, #2 (32-bit)
        GuestMemory.Write<ushort>(code + 0x104, 0x0102);
        GuestMemory.Write<ushort>(code + 0x106, 0x4770); //            bx lr
        return code;
    }

    [Fact]
    public void AReleasedBlockDecodesTheSameInstructionsAgain()
    {
        uint code = WriteBlocks();
        var cache = new BlockCache();
        foreach ((uint pc, bool thumb) in new[] { (code, false), (code + 0x100, true) })
        {
            Block block = cache.Get(pc, thumb);
            DecodedInst[] original = block.Insts;
            block.JitState = Jit.AheadPending;
            block.ReleaseInstructions();
            Assert.True(block.InstructionsReleased);
            Assert.Equal(original.Length, block.InstLength);

            DecodedInst[] again = block.Insts;
            Assert.Equal(original, again);
            // still pending: reading them did not keep them
            Assert.True(block.InstructionsReleased);

            // once it runs it is read like any block: decoded once more, then kept
            block.JitState = 2;
            Assert.Equal(original, block.Insts);
            Assert.False(block.InstructionsReleased);
        }
    }

    [Fact]
    public void CountingTheInstructionsOfAReleasedBlockDoesNotDecode()
    {
        uint code = WriteBlocks();
        var cache = new BlockCache();
        Block block = cache.Get(code, false);
        int length = block.Insts.Length;
        block.JitState = Jit.AheadPending;
        block.ReleaseInstructions();
        int total = 0;
        long before = ThreadAllocations.Start();
        for (int i = 0; i < 1000; i++)
        {
            total += block.InstLength;
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(1000 * length, total);
        Assert.Equal(0, allocated);
    }

    /// <summary>The precompilation reads a block several times right after translating it (the exits it follows): those
    /// reads decoded the guest code into a new array each time.</summary>
    [Fact]
    public void ReadingAReleasedBlockOnTheThreadThatReleasedItAllocatesNothing()
    {
        uint code = WriteBlocks();
        var cache = new BlockCache();
        Block block = cache.Get(code, false);
        int length = block.Insts.Length;
        block.JitState = Jit.AheadPending;
        block.ReleaseInstructions();
        int total = 0;
        long before = ThreadAllocations.Start();
        for (int i = 0; i < 1000; i++)
        {
            total += block.Insts.Length;
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(1000 * length, total);
        Assert.Equal(0, allocated);
        Assert.True(block.InstructionsReleased); // the block itself still keeps none
    }

    /// <summary>The instructions a thread released last are found by what they were decoded from: never for a block
    /// decoded from other bytes at the same address, the other mode, another block, or a block that runs.</summary>
    [Fact]
    public void TheInstructionsReleasedLastAreNeverReadForOtherCode()
    {
        uint code = WriteBlocks();
        var cache = new BlockCache();
        Block first = cache.Get(code, false);
        DecodedInst[] firstInsts = first.Insts;
        Block other = cache.Get(code + 0x010, false);
        DecodedInst[] otherInsts = other.Insts;
        foreach (Block block in new[] { first, other })
        {
            block.JitState = Jit.AheadPending;
            block.ReleaseInstructions();
        }

        Assert.Equal(firstInsts, first.Insts);
        Assert.Equal(otherInsts, other.Insts);
        Assert.Equal(firstInsts, first.Insts);

        // rewritten and invalidated: the block decoded from the new bytes reads the new instructions once released
        GuestMemory.W32(code + 0x004, 0xE0800003); // add r0, r0, r3
        cache.Invalidate(code, 16);
        Block rewritten = cache.Get(code, false);
        Assert.NotSame(first, rewritten);
        Assert.True(first.Invalidated);
        rewritten.JitState = Jit.AheadPending;
        rewritten.ReleaseInstructions();
        Assert.Equal(0xE0800003u, rewritten.Insts[1].Raw);
        Assert.Equal(otherInsts, other.Insts);

        // another process's cache with the same code at the same address: the same instructions
        Block twin = new BlockCache().Get(code, false);
        twin.JitState = Jit.AheadPending;
        twin.ReleaseInstructions();
        Assert.Equal(rewritten.Insts, twin.Insts);
    }

    [Fact]
    public void BlocksOutsideACacheAndVectorExpansionsKeepTheirInstructions()
    {
        uint code = WriteBlocks();
        Block loose = BlockBuilder.Build(code, false); // no cache: nothing to decode it again for
        loose.ReleaseInstructions();
        Assert.False(loose.InstructionsReleased);

        var cache = new BlockCache();
        Block scalar = cache.Get(code, false);
        Block vector = BlockBuilder.ForVectorMode(scalar, 0x00010000); // LEN 2: its instructions are an expansion
        vector.ReleaseInstructions();
        Assert.False(vector.InstructionsReleased);
    }

    [Fact]
    public void RevalidateKeepsAReleasedBlockWhoseCodeIsTheSameAndDropsItWhenItChanged()
    {
        uint code = WriteBlocks();
        var cache = new BlockCache();
        Block arm = cache.Get(code, false);
        Block thumb = cache.Get(code + 0x100, true);
        foreach (Block block in new[] { arm, thumb })
        {
            block.JitState = Jit.AheadPending;
            block.ReleaseInstructions();
        }

        Assert.Equal(2, cache.Revalidate().Kept);
        Assert.Same(arm, cache.Get(code, false));
        Assert.Same(thumb, cache.Get(code + 0x100, true));

        // other code under both (the second half of the Thumb 32-bit instruction, an ARM operand): a block decoded
        // again from the new bytes would look unchanged, the fingerprint of what it was decoded from does not
        GuestMemory.W32(code + 0x004, 0xE0800003); // add r0, r0, r3
        GuestMemory.Write<ushort>(code + 0x104, 0x0103);
        (int kept, int dropped) = cache.Revalidate();
        Assert.Equal((0, 2), (kept, dropped));
        Assert.True(arm.Invalidated && thumb.Invalidated);
        Assert.Equal(0xE0800003u, cache.Get(code, false).Insts[1].Raw);
    }

    [Fact]
    public void TranslatingABlockAheadGivesItsInstructionsBack()
    {
        if (!NativeX64Compiler.Instance.IsSupported && !NativeArm64Compiler.Instance.IsSupported)
        {
            return;
        }

        uint code = WriteBlocks();
        using JitTestState.Scope jitOn = JitTestState.Enable();
        string oldMode = Jit.Mode;
        try
        {
            Assert.True(Jit.Select("native"));
            var cache = new BlockCache();
            var exits = new List<(uint Pc, bool Thumb)>();
            Jit.StaticExits = exits;
            Block block = cache.Get(code, false);
            DecodedInst[] original = block.Insts;
            Assert.True(Jit.CompileAheadOne(block, 1, speculative: false));
            Assert.Equal(Jit.AheadPending, block.JitState);
            Assert.True(block.InstructionsReleased);
            Assert.Equal(original, block.Insts);

            // the guest reaches it: published, and its instructions are read (and kept) as any running block's
            Jit.ActivateAhead(block);
            Assert.Equal(2, block.JitState);
            Assert.Equal(original.Length, block.InstLength);
            Assert.Equal(original, block.Insts);
            Assert.False(block.InstructionsReleased);
        }
        finally
        {
            Jit.StaticExits = null;
            Jit.Select(oldMode);
        }
    }

    [Fact]
    public void TheHeapCensusCountsReleasedBlocksAndTheirKeptInstructions()
    {
        uint code = WriteBlocks();
        var cache = new BlockCache();
        Block arm = cache.Get(code, false);
        Block thumb = cache.Get(code + 0x100, true);
        BlockCache.HeapCensus before = BlockCache.Census([cache]);
        int armBytes = 24 + arm.InstLength * System.Runtime.CompilerServices.Unsafe.SizeOf<DecodedInst>();
        arm.JitState = Jit.AheadPending;
        arm.ReleaseInstructions();
        BlockCache.HeapCensus after = BlockCache.Census([cache]);
        Assert.Equal((1, 2L, 0L, 0L), (before.Caches, before.Blocks, before.Pending, before.Released));
        Assert.Equal((1, 2L, 1L, 1L), (after.Caches, after.Blocks, after.Pending, after.Released));
        Assert.Equal(before.InstructionBytes - armBytes, after.InstructionBytes);
        Assert.Equal(before.EstimatedBytes - armBytes, after.EstimatedBytes);
        Assert.True(BlockCache.Census().Blocks >= 2); // the cache is registered with the process-wide census
        Assert.Contains("PERF heap blocks: ", BlockCache.HeapLine());
        GC.KeepAlive(thumb);
    }
}
