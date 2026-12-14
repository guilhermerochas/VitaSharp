using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Renderer.Vulkan;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The display shows memory a game rendered as F16F16F16F16 (8 bytes a pixel). Reading that frame back (screenshots,
/// recordings, frame dumps, the boot picture's check) copied the surface as it is into a buffer of 4 bytes a pixel: half
/// the rows came out as raw halves and the other half was written past the end of the buffer, which corrupted the heap
/// of a software Vulkan driver.
/// </summary>
[Collection("guest")]
public sealed class RendererPresentedFloatSurfaceTests(GuestMemoryFixture fx)
{
    private const uint Abgr8888 = 0, HalfFloats = 0x01000000; // SCE_GXM_COLOR_FORMAT_U8U8U8U8_ABGR, F16F16F16F16_ABGR

    /// <summary>One colour drawn over the surface is what the read back frame holds, whatever the surface's format. The
    /// frame is small so that, without the fix, what is written past the buffer is too.</summary>
    [SoftwareVulkanTheory]
    [InlineData(HalfFloats, 4u, 1f)]
    [InlineData(HalfFloats, 64u, 1f)]
    [InlineData(HalfFloats, 64u, 0.75f)]
    [InlineData(HalfFloats, 64u, 2f)]
    [InlineData(Abgr8888, 4u, 1f)]
    [InlineData(Abgr8888, 64u, 2f)]
    public void AReadBackFrameHoldsTheSurfacesColour(uint colorFormat, uint side, float scale)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        var pictures = new List<byte[]>();
        var renderer = new VulkanRenderer(new VulkanRendererOptions
        {
            VSync = false,
            AsyncShaders = false,
            AsyncPipelines = false,
            ResScale = scale,
            FrameSink = (_, pixels, _, _) => pictures.Add(pixels.ToArray()),
        });
        using (var harness = new HleHarness(fx, "presentfloat"))
        {
            try
            {
                harness.Emu.Gpu.Backend = renderer;
                var workload = new RendererTextureTests.Workload(harness, colorFormat: colorFormat);
                uint texels = harness.Alloc(8 * 8 * 4), texture = harness.Alloc(16);
                for (uint i = 0; i < 64; i++)
                {
                    GuestMemory.W32(texels + i * 4, 0xFF4080C0);
                }

                Gxm gxm = harness.Module<Gxm>();
                Assert.Equal(0, Call(gxm, "sceGxmTextureInitLinear", texture, texels, (uint)TexBase.U8U8U8U8, 8u, 8u, 1u));
                Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, workload.Color, 0u));
                Invoke(gxm, "sceGxmSetVertexProgram", workload.Ctx, workload.Vp);
                Invoke(gxm, "sceGxmSetFragmentProgram", workload.Ctx, workload.Fp);
                Invoke(gxm, "sceGxmSetFrontDepthFunc", workload.Ctx, 0x00E00000u); // ALWAYS
                Invoke(gxm, "sceGxmSetCullMode", workload.Ctx, 0u);
                Assert.Equal(0, Call(gxm, "sceGxmSetVertexStream", workload.Ctx, 0u, workload.Verts));
                Assert.Equal(0, Call(gxm, "sceGxmSetFragmentTexture", workload.Ctx, 3u, texture));
                Assert.Equal(0, Call(gxm, "sceGxmDraw", workload.Ctx, 0u, 0u, workload.Idx, 3u));
                Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
                harness.Emu.Gpu.Submit(new PresentCommand { Frame = new DisplayFrame(workload.Data, 64, side, side, DisplayPixelFormat.A8B8G8R8) });
                Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
                harness.Emu.Gpu.WaitIdle();
                workload.Terminate();
            }
            finally
            {
                harness.Emu.Gpu.WaitIdle();
                harness.Emu.Gpu.Backend = null;
                renderer.Dispose();
            }
        }

        byte[] picture = Assert.Single(pictures);
        Assert.Equal(VulkanRendererOptions.SinkWidth * VulkanRendererOptions.SinkHeight * 4, picture.Length);
        for (int i = 0; i < picture.Length; i += 4)
        {
            Assert.Equal((0xC0, 0x80, 0x40), (picture[i], picture[i + 1], picture[i + 2]));
        }
    }
}
