using VitaSharp.Core.Gpu;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// The upload ring of each command-buffer slot is 32 MB on Android (VITASHARP_UPLOAD_RING_MB; 64 on the desktop, as
/// before). With 16 MB, FIFA 13's GPU worker went past the ring every frame (1.3-2.1 MB a frame) and allocated a new
/// 16 MB overflow chunk 0.16-0.47 times a frame (a vkAllocateMemory and its vkFreeMemory each). The placement is the
/// renderer's own (<c>VulkanRenderer.PlaceUpload</c>): a frame of 20 MB of uploads makes no overflow chunk with the
/// Android ring.
/// </summary>
public sealed class UploadRingDefaultTests
{
    /// <summary>The overflow chunks a frame of <paramref name="frameBytes"/> bytes of uploads in pieces of
    /// <paramref name="piece"/> bytes makes with a ring of <paramref name="ringMb"/> MB.</summary>
    private static int OverflowChunks(int ringMb, ulong frameBytes, ulong piece)
    {
        ulong ringSize = (ulong)ringMb << 20;
        ulong ringOffset = 0;
        ulong overflowOffset = VulkanRenderer.OverflowChunkBytes;
        int chunks = 0;
        for (ulong sent = 0; sent < frameBytes; sent += piece)
        {
            VulkanRenderer.UploadPlace place = VulkanRenderer.PlaceUpload(ref ringOffset, ref overflowOffset, piece, 16, ringSize, out _);
            if (place == VulkanRenderer.UploadPlace.NewChunk)
            {
                chunks++;
            }
        }

        return chunks;
    }

    [Fact]
    public void TwentyMegabytesOfUploadsMakeNoOverflowChunkWithTheAndroidRing()
    {
        int ringMb = GpuWorkerDefaults.UploadRingMb(null, android: true);
        Assert.True(OverflowChunks(ringMb, 20ul << 20, 48 << 10) == 0, $"a {ringMb} MB ring made new overflow chunks for a frame of 20 MB of uploads");
        Assert.True(OverflowChunks(16, 20ul << 20, 48 << 10) > 0); // the old 16 MB ring went past its end
    }

    [Fact]
    public void TheDesktopRingAndTheVariableStayAsTheyWere()
    {
        Assert.Equal(64, GpuWorkerDefaults.UploadRingMb(null, android: false));
        Assert.Equal(16, GpuWorkerDefaults.UploadRingMb("16", android: true)); // the A/B variant on the phone
        Assert.Equal(8, GpuWorkerDefaults.UploadRingMb("2", android: true)); // clamped to 8-64 MB
        Assert.Equal(64, GpuWorkerDefaults.UploadRingMb("128", android: false));
    }
}
