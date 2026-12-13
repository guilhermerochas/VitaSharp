using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Backends;
using VitaSharp.Core.Cpu.Native;
using VitaSharp.Core.Memory;

namespace VitaSharp.Tests;

/// <summary>
/// The exit slots linked to a block (<see cref="NativeRuntime.Link"/>): every one is cleared when the block is
/// invalidated, however many there are and while other threads are still linking exits to it. A slot left pointing at
/// the old code would keep running code the guest rewrote.
/// </summary>
[Collection("guest")]
public sealed unsafe class BlockLinkTests(GuestMemoryFixture fixture)
{
    private static Block PublishedBlock(BlockCache cache, uint code)
    {
        Block block = cache.Get(code, false);
        Assert.True(Jit.CompileAheadOne(block, 1, speculative: false));
        Assert.True(Jit.ActivateAhead(block));
        Assert.NotEqual(0, block.NativeEntry);
        return block;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(1000)]
    public void InvalidatingABlockClearsEverySlotLinkedToItAndOnlyThose(int count)
    {
        if (!NativeX64Compiler.Instance.IsSupported)
        {
            return; // ARM64 slots carry a patch site in real code (NativeJitTests.ReturnStack)
        }

        WithNative(code =>
        {
            var cache = new BlockCache();
            Block block = PublishedBlock(cache, code);
            Block neighbour = PublishedBlock(cache, code + 8);
            nint* slots = NativeRuntime.Instance.AllocateSlots(count + 1);
            for (int i = 0; i < count; i++)
            {
                NativeRuntime.Link((nint)(slots + i), block);
                Assert.Equal(block.NativeEntry, slots[i]);
            }

            NativeRuntime.Link((nint)(slots + count), neighbour);
            cache.Invalidate(code, 4);
            for (int i = 0; i < count; i++)
            {
                Assert.Equal(0, slots[i]);
            }

            Assert.Equal(neighbour.NativeEntry, slots[count]);
            NativeRuntime.Link((nint)slots, block); // invalidated: nothing links to it any more
            Assert.Equal(0, slots[0]);
            cache.Clear();
            Assert.Equal(0, slots[count]);
        });
    }

    [Fact]
    public void SlotsLinkedByOtherThreadsWhileTheBlockIsInvalidatedAreAllCleared()
    {
        if (!NativeX64Compiler.Instance.IsSupported)
        {
            return;
        }

        WithNative(code =>
        {
            const int Threads = 3;
            const int PerThread = 64;
            for (int round = 0; round < 200; round++)
            {
                var cache = new BlockCache();
                Block block = PublishedBlock(cache, code);
                nint slots = (nint)NativeRuntime.Instance.AllocateSlots(Threads * PerThread);
                using var start = new Barrier(Threads + 1);
                var linkers = new Thread[Threads];
                for (int t = 0; t < Threads; t++)
                {
                    int first = t * PerThread;
                    linkers[t] = new Thread(() =>
                    {
                        start.SignalAndWait();
                        for (int i = 0; i < PerThread; i++)
                        {
                            NativeRuntime.Link(slots + (first + i) * sizeof(nint), block);
                        }
                    });
                    linkers[t].Start();
                }

                start.SignalAndWait();
                cache.Invalidate(code, 4);
                foreach (Thread linker in linkers)
                {
                    linker.Join();
                }

                for (int i = 0; i < Threads * PerThread; i++)
                {
                    Assert.Equal(0, ((nint*)slots)[i]);
                }
            }
        });
    }

    /// <summary>Two ARM blocks 8 bytes apart (add r0, r0, #1; bx lr), with the native backend selected.</summary>
    private void WithNative(Action<uint> body)
    {
        uint code = fixture.Memory.Alloc(0x1000, "block links");
        for (uint at = code; at < code + 16; at += 8)
        {
            GuestMemory.W32(at, 0xE2800001);
            GuestMemory.W32(at + 4, 0xE12FFF1E);
        }

        using JitTestState.Scope jitOn = JitTestState.Enable();
        string oldMode = Jit.Mode;
        try
        {
            Assert.True(Jit.Select("native"));
            body(code);
        }
        finally
        {
            Jit.Select(oldMode);
            fixture.Memory.Free(code);
        }
    }
}
