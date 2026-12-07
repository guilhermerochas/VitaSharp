using VitaSharp.Core.Gpu;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// Which tiled textures inside a rendered surface read a rectangle of it (<see cref="VulkanRenderer.TiledRowsOfSurface"/>).
/// Tiled memory is one row of 32x32-texel tiles after another, so only a texture with the surface's tiles per row that
/// starts on a tile-row boundary sees whole rows of the surface; everything else keeps reading guest memory, as before.
/// </summary>
public sealed class RendererTiledRegionTests
{
    private const int Bpp8 = 8;   // F16F16F16F16

    [Theory]
    // Table Top Tanks' bloom surface, 256x384 F16x4: the three 256x128 thirds (bright pass, horizontal blur, vertical blur)
    [InlineData(0x00000u, 256u, 128u, 0u)]
    [InlineData(0x40000u, 256u, 128u, 128u)]
    [InlineData(0x80000u, 256u, 128u, 256u)]
    // one tile row in, any height that fits
    [InlineData(0x10000u, 256u, 32u, 32u)]
    // a width that rounds to the same 8 tiles per row
    [InlineData(0x40000u, 250u, 128u, 128u)]
    public void ATextureOnTileRowsReadsThoseRows(uint offset, uint width, uint height, uint firstRow)
    {
        Assert.True(VulkanRenderer.TiledRowsOfSurface(offset, width, height, 256, 256, 384, Bpp8, out uint row));
        Assert.Equal(firstRow, row);
    }

    [Theory]
    // half a tile row in: the tiles are cut differently
    [InlineData(0x08000u, 256u, 128u)]
    // one texel in
    [InlineData(0x00008u, 256u, 32u)]
    // fewer tiles per row than the surface (a 128-wide texture reads two tile rows of the surface as one)
    [InlineData(0x00000u, 128u, 64u)]
    // wider than the surface
    [InlineData(0x00000u, 512u, 64u)]
    // past the bottom of the surface
    [InlineData(0x80000u, 256u, 160u)]
    [InlineData(0xC0000u, 256u, 32u)]
    public void ATextureOffTheTileRowsKeepsReadingMemory(uint offset, uint width, uint height)
    {
        Assert.False(VulkanRenderer.TiledRowsOfSurface(offset, width, height, 256, 256, 384, Bpp8, out _));
    }

    [Fact]
    public void TheTileRowPitchFollowsTheSurfaceStrideAndTexelSize()
    {
        // 960x544 RGBA8 surface (stride 960 = 30 tiles): one tile row is 30 * 1024 * 4 bytes
        Assert.True(VulkanRenderer.TiledRowsOfSurface(30u * 1024 * 4 * 2, 960, 64, 960, 960, 544, 4, out uint row));
        Assert.Equal(64u, row);
        // the same offset is one tile row of an 8-byte surface
        Assert.True(VulkanRenderer.TiledRowsOfSurface(30u * 1024 * 4 * 2, 960, 64, 960, 960, 544, 8, out row));
        Assert.Equal(32u, row);
    }

    [Fact]
    public void ATextureNoSurfaceLayoutMatchesIsNotedForTheCapture()
    {
        string note = VulkanRenderer.RenderTargetLayoutMissNote(0x6163E000, 128, 128, GxmTextureDesc.TypeTiled, 0x615FE000, 256, 384, 256, false);
        Assert.Contains("texture 0x6163E000 128x128 (tiled)", note);
        Assert.Contains("render target 0x615FE000 256x384 (stride 256) at offset 0x40000", note);
        Assert.Contains("read from guest memory", note);
        Assert.Contains("not written back", note);
        Assert.Contains("is written back", VulkanRenderer.RenderTargetLayoutMissNote(0x1000, 4, 4, GxmTextureDesc.TypeLinear, 0x0, 8, 8, 8, true));
    }
}
