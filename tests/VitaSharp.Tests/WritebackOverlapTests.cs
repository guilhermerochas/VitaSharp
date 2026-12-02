using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// The renderer's own writebacks are not taken for CPU writes when it decides whether a surface's memory was
/// overwritten since the surface was rendered (<see cref="VulkanRenderer.WritebackLandedSince"/>). A writeback marks
/// the pages it writes like a CPU store and lands when its frame retires, at a time set by the GPU: Metal Gear Solid
/// HD's 360x224 scene and 1024x512 bloom atlas share 0x60E0CA00, and the scene's late writeback made the next surface
/// start from memory in some replays and from the atlas in others (frame 2749 of a capture differed between runs).
/// </summary>
public sealed class WritebackOverlapTests
{
    private static readonly (uint Start, uint End, uint Epoch)[] s_landed =
    [
        (0x60E0CA00, 0x60E0CA00 + 360 * 4 * 224, 40), // the 360x224 scene's writeback, landed in epoch 40
        (0x61000000, 0x61010000, 90),                 // another surface's
    ];

    [Theory]
    // the atlas was rendered at epoch 38 (MemStamp 40): the scene's writeback landed after it -> not the CPU
    [InlineData(0x60E0CA00u, 0x60E40000u, 40u, true)]
    // rendered after the writeback landed (MemStamp 50): pages written since are someone else's
    [InlineData(0x60E0CA00u, 0x60E40000u, 50u, false)]
    // pages the writebacks never touched
    [InlineData(0x62000000u, 0x62010000u, 10u, false)]
    // a range that only touches the end of the other surface's writeback, landed late
    [InlineData(0x6100F000u, 0x61020000u, 80u, true)]
    // the ranges meet without overlapping (end is exclusive)
    [InlineData(0x61010000u, 0x61020000u, 10u, false)]
    public void AWritebackThatLandedAfterTheRenderingIsNotACpuWrite(uint start, uint end, uint memStamp, bool expected)
    {
        Assert.Equal(expected, VulkanRenderer.WritebackLandedSince(s_landed, start, end, memStamp));
    }

    [Fact]
    public void NoWritebacksNothingToExcuse()
    {
        Assert.False(VulkanRenderer.WritebackLandedSince([], 0x60E0CA00, 0x60E40000, 1));
    }
    /// <summary>
    /// The writebacks that landed are recorded when a frame retires, and a frame retires inside whatever command the GPU
    /// worker runs when the GPU finished it: a draw, when the GPU runs late. Recording them past the ring's capacity and
    /// checking a range against them allocate nothing. The record was a <c>Queue</c> that grew to 32 and 64 entries
    /// (536 and 1048 bytes) as writebacks landed, and the steady-draw allocation test failed when that retirement fell
    /// inside a draw (~1 in 30 runs under load, 01/12/2026).
    /// </summary>
    [Fact]
    public void RecordingLandedWritebacksAllocatesNothing()
    {
        const int Capacity = 64;
        var ring = new VulkanRenderer.RecentWritebackRing(Capacity);
        ring.Add(0x60000000, 0x60001000, 1); // first call: JIT, out of the measured window
        Assert.True(VulkanRenderer.WritebackLandedSince(ring.Entries, 0x60000000, 0x60001000, 1));
        long before = GC.GetAllocatedBytesForCurrentThread();
        bool landed = false;
        for (uint i = 1; i < Capacity * 3; i++)
        {
            ring.Add(0x60000000 + i * 0x1000, 0x60001000 + i * 0x1000, i);
            landed |= VulkanRenderer.WritebackLandedSince(ring.Entries, 0x70000000, 0x70001000, 1);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.False(landed);
        Assert.True(allocated == 0, $"recording {Capacity * 3} landed writebacks allocated {allocated} bytes");
    }

    /// <summary>The ring keeps the latest writebacks: once full, the oldest one is the one replaced.</summary>
    [Fact]
    public void TheRingKeepsTheLatestWritebacks()
    {
        var ring = new VulkanRenderer.RecentWritebackRing(4);
        for (uint i = 0; i < 6; i++)
        {
            ring.Add(0x60000000 + i * 0x1000, 0x60001000 + i * 0x1000, 50);
        }

        Assert.Equal(4, ring.Count);
        Assert.False(VulkanRenderer.WritebackLandedSince(ring.Entries, 0x60000000, 0x60002000, 50)); // writebacks 0 and 1: replaced
        Assert.True(VulkanRenderer.WritebackLandedSince(ring.Entries, 0x60002000, 0x60003000, 50));
        Assert.True(VulkanRenderer.WritebackLandedSince(ring.Entries, 0x60005000, 0x60006000, 50));
    }
}
