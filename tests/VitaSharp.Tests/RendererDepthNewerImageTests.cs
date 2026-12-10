using System.Reflection;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Renderer.Vulkan;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// One depth/stencil surface rendered at two sizes keeps two images in the renderer (the image is per size). A scene
/// that force-loads the surface into the image an EARLIER scene used must take what the surface's newer image of
/// another size stored, where the two overlap: the surface's memory holds that, not what the older image kept. In a
/// live session Injustice's 960x544 depth/stencil image already existed from the menus, so the HUD scene of every
/// fight loaded the menus' stale stencil instead of what the 720x408 3D scene stored, and the health bars, names and
/// timer were missing (e26e5bda; before it only an image created for the loading scene was seeded).
/// </summary>
[Collection("guest")]
public sealed class RendererDepthNewerImageTests(GuestMemoryFixture fx)
{
    private const int W = 64, H = 64, ShortH = 32;
    private const uint S8D24 = 0x01266000;          // SCE_GXM_DEPTH_STENCIL_FORMAT_S8D24
    private const uint DepthNever = 0x00000000;     // SCE_GXM_DEPTH_FUNC_NEVER
    private const uint DepthGreater = 0x01000000;   // SCE_GXM_DEPTH_FUNC_GREATER
    private const uint DepthAlways = 0x01C00000;    // SCE_GXM_DEPTH_FUNC_ALWAYS

    /// <summary>
    /// Scene 1 renders the surface at 64x64 (depth 0.625), scene 2 at 64x32 over the same memory (depth 0.875),
    /// scene 3 force-loads it at 64x64 again and draws depth 0.75 with GREATER: over the top 32 rows it loads what
    /// scene 2 stored and fails (scene 1's colour stays), below it loads what only the 64x64 image holds and passes.
    /// One copy: the overlap of the newer image.
    /// </summary>
    [SoftwareVulkanTheory]
    [InlineData("+TileBased", null)]
    [InlineData("-TileBased", "desktop")]
    public void AnOlderImageLoadsTheOverlapANewerImageOfTheSurfaceStored(string? gpuQuirks, string? gpuProfile)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        Result greater = Run("newerdepth-greater", gpuQuirks, gpuProfile, DepthGreater, loadIntoTheShortImage: false);
        Result never = Run("newerdepth-never", gpuQuirks, gpuProfile, DepthNever, loadIntoTheShortImage: false);
        Result always = Run("newerdepth-always", gpuQuirks, gpuProfile, DepthAlways, loadIntoTheShortImage: false);

        Assert.False(Rows(never, 0, H).SequenceEqual(Rows(always, 0, H)), "scene 1 and scene 3 draw the same colours: the case cannot tell them apart");
        Assert.Equal(1L, greater.SeedsCopied);
        Assert.True(Rows(greater, 0, ShortH).SequenceEqual(Rows(never, 0, ShortH)),
            "the GREATER draw passed over the overlap: the 64x64 image kept its own depth (0.625) instead of loading what the newer 64x32 image stored (0.875)");
        Assert.True(Rows(greater, ShortH, H).SequenceEqual(Rows(always, ShortH, H)),
            "the GREATER draw failed outside the overlap: the rest of the 64x64 image lost its own depth (0.625)");
    }

    /// <summary>
    /// The neighbour that does not change: scene 3 force-loads into the 64x32 image, which is itself the surface's
    /// newest image (the 64x64 one rendered before it, older): nothing is copied, the image keeps its depth (0.875)
    /// and the GREATER draw at 0.75 fails everywhere.
    /// </summary>
    [SoftwareVulkanTheory]
    [InlineData("+TileBased", null)]
    [InlineData("-TileBased", "desktop")]
    public void TheNewestImageKeepsItsOwnDepth(string? gpuQuirks, string? gpuProfile)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        Result greater = Run("newestdepth-greater", gpuQuirks, gpuProfile, DepthGreater, loadIntoTheShortImage: true);
        Result never = Run("newestdepth-never", gpuQuirks, gpuProfile, DepthNever, loadIntoTheShortImage: true);
        Result always = Run("newestdepth-always", gpuQuirks, gpuProfile, DepthAlways, loadIntoTheShortImage: true);

        Assert.False(Rows(never, 0, ShortH).SequenceEqual(Rows(always, 0, ShortH)), "scene 2 and scene 3 draw the same colours: the case cannot tell them apart");
        Assert.Equal(0L, greater.SeedsCopied);
        Assert.True(Rows(greater, 0, ShortH).SequenceEqual(Rows(never, 0, ShortH)),
            "the GREATER draw passed somewhere: the 64x32 image did not keep its own depth (0.875)");
    }

    private readonly record struct Result(byte[] Image, long SeedsCopied);

    /// <summary>The RGB bytes of rows [<paramref name="from"/>, <paramref name="to"/>) of a frame.</summary>
    private static byte[] Rows(Result result, int from, int to) => result.Image[(from * W * 3)..(to * W * 3)];

    private Result Run(string tag, string? gpuQuirks, string? gpuProfile, uint thirdDepthFunc, bool loadIntoTheShortImage)
    {
        string frames = Path.Combine(Path.GetTempPath(), "vitasharp-newerdepth-" + Guid.NewGuid().ToString("N"));
        try
        {
            VulkanRenderer renderer = new(new VulkanRendererOptions
            {
                VSync = false,
                AsyncShaders = false,
                AsyncPipelines = false,
                GpuQuirks = gpuQuirks,
                GpuProfile = gpuProfile,
                DumpFramesDir = frames,
                DumpEvery = 1,
            });
            long seedsCopied;
            int height = loadIntoTheShortImage ? ShortH : H;
            using (HleHarness harness = new(fx, tag))
            {
                try
                {
                    harness.Emu.Gpu.Backend = renderer;
                    RendererTextureTests.Workload workload = new(harness);
                    try
                    {
                        RenderScenes(harness, workload, thirdDepthFunc, loadIntoTheShortImage);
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
                    seedsCopied = (long)typeof(VulkanRenderer).GetField("_statSeedCopied", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(renderer)!;
                    renderer.Dispose();
                }
            }

            string last = Directory.GetFiles(frames, "frame_*.png").Order().Last();
            using var bitmap = SkiaSharp.SKBitmap.Decode(last);
            Assert.Equal((W, height), (bitmap.Width, bitmap.Height));
            byte[] image = new byte[W * height * 3];
            for (int y = 0; y < height; y++)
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

            return new Result(image, seedsCopied);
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

    /// <summary>
    /// Scenes 1 (64x64, depth 0.625) and 2 (64x32, depth 0.875) render the same depth/stencil surface, stored; scene 3
    /// force-loads it into the older 64x64 image (or, for the neighbour, into the 64x32 image, the newest) and draws
    /// depth 0.75 with <paramref name="thirdDepthFunc"/>.
    /// </summary>
    private static void RenderScenes(HleHarness harness, RendererTextureTests.Workload workload, uint thirdDepthFunc, bool loadIntoTheShortImage)
    {
        Gxm gxm = harness.Module<Gxm>();
        uint depth = DepthSurface(harness, gxm);
        (uint shortRt, uint shortColor, uint shortData) = ShortTarget(harness, gxm);
        uint near = Triangle(harness, 0.25f), far = Triangle(harness, 0.75f), middle = Triangle(harness, 0.5f);
        uint first = workload.Textures[workload.TextureFormats.IndexOf(TexBase.U8U8U8U8)];
        uint second = OtherTexture(workload);
        Invoke(gxm, "sceGxmDepthStencilSurfaceSetForceStoreMode", depth, 4u);

        (uint Rt, uint Color, uint Vertices)[] earlier = [(workload.Rt, workload.Color, near), (shortRt, shortColor, far)];
        foreach ((uint rt, uint color, uint vertices) in earlier)
        {
            Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, rt, 0u, 0u, 0u, color, depth));
            Draw(gxm, workload, vertices, first, DepthAlways);
            Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
        }

        Invoke(gxm, "sceGxmDepthStencilSurfaceSetForceLoadMode", depth, 2u);
        (uint thirdRt, uint thirdColor, uint thirdData, uint thirdH) = loadIntoTheShortImage
            ? (shortRt, shortColor, shortData, (uint)ShortH)
            : (workload.Rt, workload.Color, workload.Data, (uint)H);
        Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, thirdRt, 0u, 0u, 0u, thirdColor, depth));
        Draw(gxm, workload, middle, second, thirdDepthFunc);
        Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
        harness.Emu.Gpu.Submit(new PresentCommand { Frame = new DisplayFrame(thirdData, W, W, thirdH, DisplayPixelFormat.A8B8G8R8) });
        Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
    }

    /// <summary>A 64x32 render target and colour surface: the depth surface rendered with it gets a 64x32 image.</summary>
    private static (uint Rt, uint Color, uint Data) ShortTarget(HleHarness harness, Gxm gxm)
    {
        uint parameters = harness.Alloc(0x14), result = harness.Word(0);
        GuestMemory.Write(parameters + 4, (ushort)W);
        GuestMemory.Write(parameters + 6, (ushort)ShortH);
        GuestMemory.Write(parameters + 8, (ushort)1);
        Assert.Equal(0, Call(gxm, "sceGxmCreateRenderTarget", parameters, new Ptr<uint>(result)));
        uint rt = GuestMemory.R32(result);
        uint data = harness.Alloc(W * ShortH * 4);
        uint color = harness.Alloc(0x40);
        Assert.Equal(0, Call(gxm, "sceGxmColorSurfaceInit", color, 0u, 0u, 0u, 0u, (uint)W, (uint)ShortH, (uint)W, data));
        return (rt, color, data);
    }

    /// <summary>A 64x64 depth/stencil surface (stride 64 samples): both sizes of scene render over the same memory.</summary>
    private static uint DepthSurface(HleHarness harness, Gxm gxm)
    {
        uint depthData = harness.Alloc(W * H * 4);
        uint stencilData = harness.Alloc(W * H);
        uint surface = harness.Alloc(0x20);
        Assert.Equal(0, Call(gxm, "sceGxmDepthStencilSurfaceInit", surface, S8D24, 0u, (uint)W, depthData, stencilData));
        return surface;
    }

    /// <summary>A 2D texture of another format than U8U8U8U8, so scene 3's colour differs from the earlier scenes'.</summary>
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
