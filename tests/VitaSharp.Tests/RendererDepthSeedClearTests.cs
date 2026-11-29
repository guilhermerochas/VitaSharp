using Silk.NET.Vulkan;
using System.Reflection;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Renderer.Vulkan;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// A scene begun with sceGxmBeginSceneEx that force-loads its depth/stencil from another surface no earlier scene
/// rendered (Killzone Mercenary's main 4X scene, every frame): the load reads zeroed memory. The renderer used to clear
/// the scene's depth image with a transfer before the scene and load it in the render pass; on a tile-based GPU that is
/// the whole image written to memory and read back (a 960x544 4X D24S8 image: 8 MB each way, per frame, multisampled
/// images get no framebuffer compression). The first rendering now clears it to depth 0 / stencil 0 in its render
/// pass: the same content, kept on chip. A load surface an earlier scene rendered is still copied and loaded.
/// </summary>
[Collection("guest")]
public sealed class RendererDepthSeedClearTests(GuestMemoryFixture fx)
{
    private const int W = 64, H = 64;
    private const uint S8D24 = 0x01266000;          // SCE_GXM_DEPTH_STENCIL_FORMAT_S8D24
    private const uint DepthNever = 0x00000000;     // SCE_GXM_DEPTH_FUNC_NEVER
    private const uint DepthGreater = 0x01000000;   // SCE_GXM_DEPTH_FUNC_GREATER
    private const uint DepthAlways = 0x01C00000;    // SCE_GXM_DEPTH_FUNC_ALWAYS

    /// <summary>
    /// Scene 1 leaves depth 0.625 in the store surface's image (not stored: the image keeps it on a desktop GPU and the
    /// software device). Scene 2 force-loads from a surface nothing rendered and draws depth 0.25 with GREATER: it
    /// passes only over the zeroed depth the load reads, so the frame equals the one drawn with ALWAYS, and differs from
    /// the one drawn with NEVER (scene 1's colour). The seeded depth is a clear in the scene's render pass, never a
    /// load (the old transfer clear + load counted one depth load).
    /// </summary>
    [SoftwareVulkanTheory]
    [InlineData((ushort)0, "+TileBased", null)]
    [InlineData((ushort)2, "+TileBased", null)]
    [InlineData((ushort)1, "+TileBased", null)]
    [InlineData((ushort)2, null, "mali")]
    [InlineData((ushort)0, "-TileBased", "desktop")]
    [InlineData((ushort)2, "-TileBased", "desktop")]
    public void UnrenderedLoadSurfaceIsClearedInTheRenderPass(ushort multisample, string? gpuQuirks, string? gpuProfile)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        Result greater = Run("seedclear-greater", multisample, gpuQuirks, gpuProfile, DepthGreater, renderLoadSurface: false);
        Result always = Run("seedclear-always", multisample, gpuQuirks, gpuProfile, DepthAlways, renderLoadSurface: false);
        Result never = Run("seedclear-never", multisample, gpuQuirks, gpuProfile, DepthNever, renderLoadSurface: false);

        Assert.Equal(0L, greater.DepthLoads);
        Assert.Equal((1L, 0L, 0L), (greater.SeedsInPass, greater.SeedTransferClears, greater.SeedsCopied));
        Assert.False(never.Image.SequenceEqual(always.Image), "scene 1 and scene 2 draw the same colours: the case cannot tell them apart");
        Assert.True(greater.Image.SequenceEqual(always.Image), "the GREATER draw failed somewhere: the loaded depth was not zero");
    }

    /// <summary>
    /// The neighbour: the load surface was rendered by an earlier scene (depth 0.625 stored), so the image is copied
    /// from that scene's image and loaded, as before; the GREATER draw at 0.25 fails everywhere and scene 1's colour
    /// stays.
    /// </summary>
    [SoftwareVulkanTheory]
    [InlineData((ushort)0, "+TileBased", null)]
    [InlineData((ushort)2, "+TileBased", null)]
    [InlineData((ushort)2, "-TileBased", "desktop")]
    public void RenderedLoadSurfaceIsStillCopiedAndLoaded(ushort multisample, string? gpuQuirks, string? gpuProfile)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        Result greater = Run("seedcopy-greater", multisample, gpuQuirks, gpuProfile, DepthGreater, renderLoadSurface: true);
        Result never = Run("seedcopy-never", multisample, gpuQuirks, gpuProfile, DepthNever, renderLoadSurface: true);

        Assert.Equal((0L, 1L), (greater.SeedsInPass, greater.SeedsCopied));
        Assert.True(greater.DepthLoads >= 1, $"{greater.DepthLoads} depth loads: the copied depth must be loaded");
        Assert.True(greater.Image.SequenceEqual(never.Image), "the GREATER draw passed somewhere: the load surface's depth (0.625) was not loaded");
    }

    /// <summary>The decision and its runtime switch (VITASHARP_DEPTH_SEED_CLEAR=transfer: the earlier transfer clear).</summary>
    [Fact]
    public void SeedClearsInThePassOnlyWhenNothingIsCopiedAndTheAreaCoversTheImage()
    {
        var full = new Extent2D(960, 544);
        Assert.True(VulkanRenderer.SeedClearsInPass(fresh: true, hasSource: false, full, 960, 544, enabled: true));
        Assert.False(VulkanRenderer.SeedClearsInPass(fresh: false, hasSource: false, full, 960, 544, enabled: true));
        Assert.False(VulkanRenderer.SeedClearsInPass(fresh: true, hasSource: true, full, 960, 544, enabled: true));
        Assert.False(VulkanRenderer.SeedClearsInPass(fresh: true, hasSource: false, new Extent2D(480, 544), 960, 544, enabled: true));
        Assert.False(VulkanRenderer.SeedClearsInPass(fresh: true, hasSource: false, new Extent2D(960, 272), 960, 544, enabled: true));
        Assert.False(VulkanRenderer.SeedClearsInPass(fresh: true, hasSource: false, full, 960, 544, enabled: false));
        Assert.True(VulkanRenderer.SeedClearInPassSwitch(null));
        Assert.True(VulkanRenderer.SeedClearInPassSwitch("pass"));
        Assert.False(VulkanRenderer.SeedClearInPassSwitch("transfer"));
        Assert.False(VulkanRenderer.SeedClearInPassSwitch(" Transfer "));
    }

    private readonly record struct Result(byte[] Image, long DepthLoads, long SeedsInPass, long SeedTransferClears, long SeedsCopied);

    private Result Run(string tag, ushort multisample, string? gpuQuirks, string? gpuProfile, uint secondDepthFunc, bool renderLoadSurface)
    {
        string frames = Path.Combine(Path.GetTempPath(), "vitasharp-seedclear-" + Guid.NewGuid().ToString("N"));
        try
        {
            VulkanRenderer renderer = new(new VulkanRendererOptions
            {
                VSync = false,
                AsyncShaders = false,
                AsyncPipelines = false,
                GpuQuirks = gpuQuirks,
                GpuProfile = gpuProfile,
                Msaa = "native",
                DumpFramesDir = frames,
                DumpEvery = 1,
            });
            long depthLoads, seedsInPass, seedTransferClears, seedsCopied;
            using (HleHarness harness = new(fx, tag))
            {
                try
                {
                    harness.Emu.Gpu.Backend = renderer;
                    RendererTextureTests.Workload workload = new(harness, multisample, 0, scaleMode: multisample != 0 ? 1u : 0u);
                    try
                    {
                        RenderScenes(harness, workload, multisample, secondDepthFunc, renderLoadSurface);
                        harness.Emu.Gpu.WaitIdle();
                    }
                    finally
                    {
                        workload.Terminate();
                    }
                }
                finally
                {
                    harness.Emu.Gpu.WaitIdle();
                    harness.Emu.Gpu.Backend = null;
                    depthLoads = ((long[])Field(renderer, "_depthLoads"))[0];
                    seedsInPass = (long)Field(renderer, "_statSeedInPass");
                    seedTransferClears = (long)Field(renderer, "_statSeedTransferClears");
                    seedsCopied = (long)Field(renderer, "_statSeedCopied");
                    renderer.Dispose();
                }
            }

            string last = Directory.GetFiles(frames, "frame_*.png").Order().Last();
            using var bitmap = SkiaSharp.SKBitmap.Decode(last);
            Assert.Equal((W, H), (bitmap.Width, bitmap.Height));
            byte[] image = new byte[W * H * 3];
            for (int y = 0; y < H; y++)
            {
                for (int x = 0; x < W; x++)
                {
                    SkiaSharp.SKColor pixel = bitmap.GetPixel(x, y);
                    int index = (y * W + x) * 3;
                    image[index] = pixel.Red;
                    image[index + 1] = pixel.Green;
                    image[index + 2] = pixel.Blue;
                }
            }

            return new Result(image, depthLoads, seedsInPass, seedTransferClears, seedsCopied);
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

    private static object Field(VulkanRenderer renderer, string name) =>
        typeof(VulkanRenderer).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(renderer)!;

    private static void RenderScenes(HleHarness harness, RendererTextureTests.Workload workload, ushort multisample, uint secondDepthFunc, bool renderLoadSurface)
    {
        Gxm gxm = harness.Module<Gxm>();
        // the depth surfaces are sample-sized: 2x2 samples per pixel (4X), two samples one above the other (2X)
        uint widthInSamples = multisample == 2 ? 2u * W : W;
        uint heightInSamples = multisample != 0 ? 2u * H : H;
        uint store = DepthSurface(harness, gxm, widthInSamples, heightInSamples);
        uint load = DepthSurface(harness, gxm, widthInSamples, heightInSamples);
        uint near = Triangle(harness, 0.25f), far = Triangle(harness, -0.5f);
        uint first = workload.Textures[workload.TextureFormats.IndexOf(TexBase.U8U8U8U8)];
        uint second = OtherTexture(workload);

        if (renderLoadSurface)
        {
            // 0. the load surface gets depth 0.625, stored
            Invoke(gxm, "sceGxmDepthStencilSurfaceSetForceStoreMode", load, 4u);
            Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, workload.Color, load));
            Draw(gxm, workload, near, first, DepthAlways);
            Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
        }

        // 1. depth 0.625 in the store surface's image (not stored)
        Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, workload.Color, store));
        Draw(gxm, workload, near, first, DepthAlways);
        Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));

        // 2. loads the other surface, stores to this one, draws depth 0.25
        Invoke(gxm, "sceGxmDepthStencilSurfaceSetForceLoadMode", load, 2u);
        Assert.Equal(0, Call(gxm, "sceGxmBeginSceneEx", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, workload.Color, load, store));
        Draw(gxm, workload, far, second, secondDepthFunc);
        Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
        harness.Emu.Gpu.Submit(new PresentCommand { Frame = new DisplayFrame(workload.Data, W, W, H, DisplayPixelFormat.A8B8G8R8) });
        Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
    }

    private static uint DepthSurface(HleHarness harness, Gxm gxm, uint widthInSamples, uint heightInSamples)
    {
        uint depthData = harness.Alloc(widthInSamples * heightInSamples * 4);
        uint stencilData = harness.Alloc(widthInSamples * heightInSamples);
        uint surface = harness.Alloc(0x20);
        Assert.Equal(0, Call(gxm, "sceGxmDepthStencilSurfaceInit", surface, S8D24, 0u, widthInSamples, depthData, stencilData));
        return surface;
    }

    /// <summary>A 2D texture of another format than U8U8U8U8, so the second scene's colour differs from the first's.</summary>
    private static uint OtherTexture(RendererTextureTests.Workload workload)
    {
        for (int i = 0; i < workload.Textures.Count; i++)
        {
            if (workload.TextureFormats[i] != TexBase.U8U8U8U8 && !workload.CubeTextures.Contains(workload.Textures[i]))
            {
                return workload.Textures[i];
            }
        }

        throw new InvalidOperationException("the workload has no texture of another format");
    }

    /// <summary>A triangle over the whole surface at clip-space depth <paramref name="z"/>.</summary>
    private static uint Triangle(HleHarness harness, float z)
    {
        uint vertices = harness.Alloc(48);
        float[] values = [-1, -1, z, 1, 3, -1, z, 1, -1, 3, z, 1];
        for (int i = 0; i < values.Length; i++)
        {
            GuestMemory.Write(vertices + (uint)i * 4, values[i]);
        }

        return vertices;
    }

    private static void Draw(Gxm gxm, RendererTextureTests.Workload workload, uint vertices, uint texture, uint depthFunc)
    {
        Invoke(gxm, "sceGxmSetVertexProgram", workload.Ctx, workload.Vp);
        Invoke(gxm, "sceGxmSetFragmentProgram", workload.Ctx, workload.Fp);
        Invoke(gxm, "sceGxmSetFrontDepthFunc", workload.Ctx, depthFunc);
        Invoke(gxm, "sceGxmSetCullMode", workload.Ctx, 0u);
        Assert.Equal(0, Call(gxm, "sceGxmSetVertexStream", workload.Ctx, 0u, vertices));
        Assert.Equal(0, Call(gxm, "sceGxmSetFragmentTexture", workload.Ctx, 3u, texture));
        Assert.Equal(0, Call(gxm, "sceGxmDraw", workload.Ctx, 0u, 0u, workload.Idx, 3u));
    }
}
