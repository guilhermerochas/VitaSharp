using Silk.NET.Vulkan;
using System.Buffers.Binary;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Renderer.Vulkan;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// GXM triangle fans on devices without triangle fans (Metal through MoltenVK, the macOS CI runner's TestGame case
/// gfx/triangle_fan drew nothing): the fan's indices are rewritten as a triangle list. The rewrite itself, the device
/// decision, and a fan drawn on the software Vulkan device both natively and as a simulated fan-less device.
/// </summary>
public sealed class TriangleFanIndicesTests
{
    private static byte[] Indices16(params ushort[] indices)
    {
        byte[] bytes = new byte[indices.Length * 2];
        for (int i = 0; i < indices.Length; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(i * 2), indices[i]);
        }

        return bytes;
    }

    private static ushort[] Read16(byte[] bytes, int count)
    {
        ushort[] indices = new ushort[count];
        for (int i = 0; i < count; i++)
        {
            indices[i] = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(i * 2));
        }

        return indices;
    }

    [Fact]
    public void FanBecomesTheVulkanFanTrianglesInOrder()
    {
        // Vulkan "Triangle Fans": triangle i is (i + 1, i + 2, 0): same winding and provoking vertex as the fan
        byte[] fan = Indices16(7, 3, 9, 4, 12);
        byte[] list = new byte[TriangleFanIndices.ListIndexCount(5) * 2];
        int written = TriangleFanIndices.ToList(fan, index32: false, list);
        Assert.Equal(9, written);
        Assert.Equal(new ushort[] { 3, 9, 7, 9, 4, 7, 4, 12, 7 }, Read16(list, written));
    }

    [Fact]
    public void ThirtyTwoBitIndicesKeepTheirHighBits()
    {
        byte[] fan = new byte[16];
        uint[] values = [0x00010000, 0x00020001, 0x7FFFFFFF, 5];
        for (int i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(fan.AsSpan(i * 4), values[i]);
        }

        byte[] list = new byte[TriangleFanIndices.ListIndexCount(4) * 4];
        Assert.Equal(6, TriangleFanIndices.ToList(fan, index32: true, list));
        uint[] expected = [0x00020001, 0x7FFFFFFF, 0x00010000, 0x7FFFFFFF, 5, 0x00010000];
        for (int i = 0; i < expected.Length; i++)
        {
            Assert.Equal(expected[i], BinaryPrimitives.ReadUInt32LittleEndian(list.AsSpan(i * 4)));
        }
    }

    [Theory]
    [InlineData(0u, 0u)]
    [InlineData(1u, 0u)]
    [InlineData(2u, 0u)]
    [InlineData(3u, 3u)]
    [InlineData(4u, 6u)]
    [InlineData(65536u, 196602u)]
    public void ListHasThreeIndicesPerFanTriangle(uint fanCount, uint listCount)
    {
        Assert.Equal(listCount, TriangleFanIndices.ListIndexCount(fanCount));
    }

    [Fact]
    public void ShortFanWritesNothing()
    {
        Assert.Equal(0, TriangleFanIndices.ToList(Indices16(1, 2), index32: false, Span<byte>.Empty));
    }

    [Fact]
    public void TooSmallDestinationIsRefused()
    {
        Assert.Throws<ArgumentException>(() => TriangleFanIndices.ToList(Indices16(0, 1, 2, 3), index32: false, new byte[6]));
    }

    [Theory]
    // a native device with fans draws them as fans
    [InlineData(false, true, false)]
    // a device that reports no fans (VkPhysicalDevicePortabilitySubsetFeaturesKHR.triangleFans = VK_FALSE)
    [InlineData(true, false, true)]
    // MoltenVK reports triangleFans = VK_TRUE but emulates them in a compute pass of its own (drew nothing on CI)
    [InlineData(true, true, true)]
    public void DeviceDecidesWhetherFansAreDrawnAsLists(bool portabilitySubset, bool triangleFansFeature, bool asLists)
    {
        Assert.Equal(asLists, TriangleFanIndices.DrawAsLists(portabilitySubset, triangleFansFeature));
    }

    [Fact]
    public void OnlyFansChangeTopology()
    {
        Assert.Equal(PrimitiveTopology.TriangleList, Formats.Topology(4, fansAsLists: true));
        Assert.Equal(PrimitiveTopology.TriangleFan, Formats.Topology(4, fansAsLists: false));
        Assert.Equal(PrimitiveTopology.TriangleStrip, Formats.Topology(3, fansAsLists: true));
        Assert.Equal(PrimitiveTopology.LineList, Formats.Topology(1, fansAsLists: true));
        Assert.Equal(PrimitiveTopology.PointList, Formats.Topology(2, fansAsLists: true));
        Assert.Equal(PrimitiveTopology.TriangleList, Formats.Topology(0, fansAsLists: true));
    }
}

/// <summary>A five-vertex fan (centre, then the four corners) drawn on the software Vulkan device: it covers the top,
/// right and bottom of the surface and leaves the left quarter (the TestGame's gfx/triangle_fan case).</summary>
[Collection("guest")]
public sealed class TriangleFanRenderTests(GuestMemoryFixture fx)
{
    private const int W = 64, H = 64;
    /// <summary>SCE_GXM_PRIMITIVE_TRIANGLE_FAN (4 in bits 26-29) and SCE_GXM_TEXTURE_FORMAT_U8U8U8U8_ABGR.</summary>
    private const uint PrimitiveFan = 4u << 26, TexAbgr = 0x0C000000;

    [SoftwareVulkanTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void FanCoversItsTrianglesNativelyAndAsAList(bool simulateNoFans)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        string frames = Path.Combine(Path.GetTempPath(), "vitasharp-vkfan-" + Guid.NewGuid().ToString("N"));
        try
        {
            var renderer = new VulkanRenderer(new VulkanRendererOptions
            {
                VSync = false,
                AsyncShaders = false,
                AsyncPipelines = false,
                DumpFramesDir = frames,
                DumpEvery = 1,
            });
            if (simulateNoFans)
            {
                renderer.TriangleFansAsLists = true;
            }

            using (var h = new HleHarness(fx, "vkfan"))
            {
                try
                {
                    h.Emu.Gpu.Backend = renderer;
                    DrawFan(h);
                }
                finally
                {
                    h.Emu.Gpu.WaitIdle();
                    h.Emu.Gpu.Backend = null;
                    renderer.Dispose();
                }
            }

            string last = Directory.GetFiles(frames, "frame_*.png").Order().Last();
            using var bmp = SkiaSharp.SKBitmap.Decode(last);
            Assert.Equal((W, H), (bmp.Width, bmp.Height));
            // the solid texture is blue (ABGR 0xFFFF0000); the surface starts black
            Assert.True(IsBlue(bmp.GetPixel(56, 32)), $"right {bmp.GetPixel(56, 32)}");
            Assert.True(IsBlue(bmp.GetPixel(32, 8)), $"top {bmp.GetPixel(32, 8)}");
            Assert.True(IsBlue(bmp.GetPixel(32, 56)), $"bottom {bmp.GetPixel(32, 56)}");
            Assert.True(IsBlack(bmp.GetPixel(8, 32)), $"left {bmp.GetPixel(8, 32)}");
        }
        finally
        {
            try
            {
                Directory.Delete(frames, true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static bool IsBlue(SkiaSharp.SKColor color) => color.Blue > 200 && color.Red < 50 && color.Green < 50;

    private static bool IsBlack(SkiaSharp.SKColor color) => color.Blue < 50 && color.Red < 50 && color.Green < 50;

    private static void DrawFan(HleHarness h)
    {
        Gxm gxm = h.Module<Gxm>();
        var workload = new RendererTextureTests.Workload(h);
        for (uint i = 0; i < W * H; i++)
        {
            GuestMemory.W32(workload.Data + i * 4, 0xFF000000u);
        }

        uint texture = h.Alloc(16), texels = h.Alloc(8 * 8 * 4);
        for (uint i = 0; i < 64; i++)
        {
            GuestMemory.W32(texels + i * 4, 0xFFFF0000u);
        }

        Assert.Equal(0, Call(gxm, "sceGxmTextureInitLinear", texture, texels, TexAbgr, 8u, 8u, 1u));
        float[] vertices = [0, 0, 0.5f, 1, -1, -1, 0.5f, 1, 1, -1, 0.5f, 1, 1, 1, 0.5f, 1, -1, 1, 0.5f, 1];
        uint vertexBuffer = h.Alloc((uint)vertices.Length * 4);
        for (int i = 0; i < vertices.Length; i++)
        {
            GuestMemory.Write(vertexBuffer + (uint)i * 4, vertices[i]);
        }

        uint indexBuffer = h.Alloc(16);
        for (uint i = 0; i < 5; i++)
        {
            GuestMemory.Write(indexBuffer + i * 2, (ushort)i);
        }

        Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, workload.Color, 0u));
        Invoke(gxm, "sceGxmSetVertexProgram", workload.Ctx, workload.Vp);
        Invoke(gxm, "sceGxmSetFragmentProgram", workload.Ctx, workload.Fp);
        Invoke(gxm, "sceGxmSetFrontDepthFunc", workload.Ctx, 0x00E00000u); // ALWAYS
        Invoke(gxm, "sceGxmSetCullMode", workload.Ctx, 0u);
        Assert.Equal(0, Call(gxm, "sceGxmSetVertexStream", workload.Ctx, 0u, vertexBuffer));
        Assert.Equal(0, Call(gxm, "sceGxmSetFragmentTexture", workload.Ctx, 3u, texture));
        Assert.Equal(0, Call(gxm, "sceGxmDraw", workload.Ctx, PrimitiveFan, 0u, indexBuffer, 5u));
        Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
        h.Emu.Gpu.Submit(new PresentCommand { Frame = new DisplayFrame(workload.Data, W, W, H, DisplayPixelFormat.A8B8G8R8) });
        Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
        h.Emu.Gpu.WaitIdle();
        workload.Terminate();
    }
}
