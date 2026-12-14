using System.Reflection;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Renderer.Vulkan;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// A multisampled scene that samples its own forced-stored depth surface as a texture, on the software Vulkan device
/// with native MSAA. On the Vita a texture fetch reads memory, and the tile-based GPU stores a scene's depth there only
/// at the end of the scene's tiles: what the draw sees is what the last store left, the depth as the scene began, even
/// after the scene drew over it. The renderer unpacks the samples once per scene, before the open rendering, instead
/// of ending the rendering at every sampling draw (FIFA 13's match: 2.5 renderings per scene on a Mali-G57, each break a
/// store and a load of the samples and depth).
/// </summary>
[Collection("guest")]
public sealed class RendererOwnDepthSampleTests(GuestMemoryFixture fx)
{
    private const int W = 64, H = 64;
    private const uint DepthAlways = 0x01C00000;   // SCE_GXM_DEPTH_FUNC_ALWAYS
    private const uint DepthS8D24 = 0x01266000;    // SCE_GXM_DEPTH_STENCIL_FORMAT_S8D24

    /// <summary>
    /// Scene 1 writes depth z1 and stores it. Scene 2 loads it, draws z2 over the whole surface (or not), then samples
    /// its own depth surface twice. Both versions of scene 2 must present the same frame, the depth of scene 1: the
    /// renderer used to end the rendering at both sampling draws and unpack what scene 2 had drawn by then. As a
    /// tile-based GPU (renderings recorded first, begun when they end) no rendering ends for the samples. On a desktop
    /// GPU the renderings are begun directly, so the unpack still ends the rendering, once per scene (at most), and sees
    /// what the scene drew before it (the frame with no draw before the samples is still the exact one).
    /// The path follows the device (<see cref="VulkanRenderer.DefersRenderingsByDevice"/>): the vendor turns
    /// <see cref="GpuQuirk.TileBased"/> on by itself (the macOS CI's Apple device under MoltenVK, where the desktop case
    /// used to run tile-based and found no break), so the desktop case asks for the desktop profile (no vendor quirks)
    /// with the quirk off, and the profile case gets the deferred renderings from the emulated vendor instead of a
    /// forced quirk.
    /// </summary>
    [SoftwareVulkanTheory]
    [InlineData((ushort)2, "+TileBased", null, true)]
    [InlineData((ushort)1, "+TileBased", null, true)]
    [InlineData((ushort)2, "-TileBased", "desktop", false)]
    [InlineData((ushort)2, null, "mali", true)]
    public void SamplingItsOwnDepthSeesTheDepthAsTheSceneBegan(ushort multisample, string? gpuQuirks, string? gpuProfile, bool hoisted)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        (byte[] drawnOver, long breaks) = Run("owndepth-over", multisample, gpuQuirks, gpuProfile, hoisted, drawOver: true);
        (byte[] untouched, long untouchedBreaks) = Run("owndepth-plain", multisample, gpuQuirks, gpuProfile, hoisted, drawOver: false);
        // scene 1's depth: z = 0.25 in clip space is 0.625 in the depth buffer (159 of 255), not the drawn-over 0.875
        Assert.True(untouched.All(value => Math.Abs(value - 159) <= 2), $"the sampling draw saw depth {untouched[0]}, not scene 1's (159)");
        if (hoisted)
        {
            Assert.True(drawnOver.All(value => Math.Abs(value - 159) <= 2), $"the sampling draw saw depth {drawnOver[0]}, the depth its scene drew, not scene 1's (159)");
        }

        // no rendering is open yet when the samples come first in the scene
        Assert.Equal((hoisted ? 0L : 1L, 0L), (breaks, untouchedBreaks));
    }

    /// <summary>
    /// The same scene with the display's present of another framebuffer arriving between its two sampling draws (the
    /// flip of the previous frame, VulkanRenderer.DeferredPresent.cs): the present waits for the scene's end, so the
    /// samples still see scene 1's depth and the rendering is neither split by the present nor by the samples.
    /// </summary>
    [SoftwareVulkanTheory]
    [InlineData((ushort)2, "+TileBased", null)]
    [InlineData((ushort)2, null, "mali")]
    public void SamplingItsOwnDepthWithAPresentInsideTheScene(ushort multisample, string? gpuQuirks, string? gpuProfile)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        (byte[] image, long breaks) = Run("owndepth-present", multisample, gpuQuirks, gpuProfile, deferred: true, drawOver: true, presentInside: true);
        Assert.True(image.All(value => Math.Abs(value - 159) <= 2), $"the sampling draw saw depth {image[0]}, not scene 1's (159)");
        Assert.Equal(0L, breaks);
    }

    /// <summary>The PERF gpu line (and so the F8 report) gives the tile traffic per presented frame.</summary>
    [Fact]
    public void PerfLineGivesTheTileTrafficPerPresentedFrame()
    {
        Assert.Equal("per presented frame: renderings 2.50, mid-scene breaks 1.50, depth stores 1.51, depth loads 1.51",
            VulkanRenderer.PerFrameTileTraffic(10_000, 25_000, 15_000, 15_100, 15_100));
        Assert.Equal("per presented frame: renderings 3.00, mid-scene breaks 0.00, depth stores 0.00, depth loads 0.00",
            VulkanRenderer.PerFrameTileTraffic(0, 3, 0, 0, 0));
    }

    /// <summary>The presented frame (R per pixel) and the mid-scene breaks of the sampling scene's kind.</summary>
    private (byte[] Image, long Breaks) Run(string tag, ushort multisample, string? gpuQuirks, string? gpuProfile, bool deferred, bool drawOver, bool presentInside = false)
    {
        string frames = Path.Combine(Path.GetTempPath(), "vitasharp-owndepth-" + Guid.NewGuid().ToString("N"));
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
            bool deferredByDevice = renderer.DefersRenderingsByDevice;
            long breaks;
            using (HleHarness harness = new(fx, tag))
            {
                try
                {
                    harness.Emu.Gpu.Backend = renderer;
                    RendererTextureTests.Workload workload = new(harness, multisample, 0, scaleMode: 1);
                    try
                    {
                        RenderScenes(harness, workload, multisample, drawOver, presentInside);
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
                    var reasons = (Dictionary<string, long>)typeof(VulkanRenderer).GetField("_breakReasons", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(renderer)!;
                    breaks = reasons.GetValueOrDefault("UnpackedDepthTexture") + reasons.GetValueOrDefault("Present");
                    long scenes = (long)typeof(VulkanRenderer).GetField("_statMsScenes", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(renderer)!;
                    renderer.Dispose();
                    Assert.True(deferredByDevice == deferred, $"the case expects renderings {(deferred ? "recorded first (tile-based or render passes)" : "begun directly")}, the device {(deferredByDevice ? "records them first" : "begins them directly")}");
                    Assert.True(scenes >= 2, $"{scenes} multisampled scenes (the device must support native MSAA)");
                }
            }

            string last = Directory.GetFiles(frames, "frame_*.png").Order().Last();
            using var bitmap = SkiaSharp.SKBitmap.Decode(last);
            Assert.Equal((W, H), (bitmap.Width, bitmap.Height));
            byte[] image = new byte[W * H];
            for (int y = 0; y < H; y++)
            {
                for (int x = 0; x < W; x++)
                {
                    image[y * W + x] = bitmap.GetPixel(x, y).Red;
                }
            }

            return (image, breaks);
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

    private static void RenderScenes(HleHarness harness, RendererTextureTests.Workload workload, ushort multisample, bool drawOver, bool presentInside)
    {
        Gxm gxm = harness.Module<Gxm>();
        // the depth surface is sample-sized: 2x2 samples per pixel (4X), two samples one above the other (2X)
        uint widthInSamples = multisample == 2 ? 2u * W : W;
        uint heightInSamples = 2u * H;
        uint depthData = harness.Alloc(widthInSamples * heightInSamples * 4);
        uint depth = harness.Alloc(0x20);
        Assert.Equal(0, Call(gxm, "sceGxmDepthStencilSurfaceInit", depth, DepthS8D24, 0u, widthInSamples, depthData, 0u));
        Invoke(gxm, "sceGxmDepthStencilSurfaceSetForceStoreMode", depth, 4u);
        uint depthTexture = harness.Alloc(16);
        Assert.Equal(0, Call(gxm, "sceGxmTextureInitLinear", depthTexture, depthData, (uint)TexBase.X8U24, widthInSamples, heightInSamples, 1u));
        Call(gxm, "sceGxmTextureSetMinFilter", depthTexture, 0u);
        Call(gxm, "sceGxmTextureSetMagFilter", depthTexture, 0u);
        uint near = Triangle(harness, 0.25f), far = Triangle(harness, 0.75f);
        uint plain = workload.Textures[workload.TextureFormats.IndexOf(TexBase.U8U8U8U8)];

        // 1. depth 0.25 everywhere, stored at the scene's end
        Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, workload.Color, depth));
        Draw(gxm, workload, near, plain);
        Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));

        // 2. loads it, [draws depth 0.75 over it,] samples its own depth surface twice
        Invoke(gxm, "sceGxmDepthStencilSurfaceSetForceLoadMode", depth, 2u);
        Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, workload.Color, depth));
        if (drawOver)
        {
            Draw(gxm, workload, far, plain);
        }

        Draw(gxm, workload, far, depthTexture);
        if (presentInside)
        {
            // the flip of the previous frame: another framebuffer
            uint previous = harness.Alloc(W * H * 4);
            harness.Emu.Gpu.Submit(new PresentCommand { Frame = new DisplayFrame(previous, W, W, H, DisplayPixelFormat.A8B8G8R8) });
        }

        Draw(gxm, workload, far, depthTexture);
        Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
        harness.Emu.Gpu.Submit(new PresentCommand { Frame = new DisplayFrame(workload.Data, W, W, H, DisplayPixelFormat.A8B8G8R8) });
        Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
    }

    /// <summary>A triangle over the whole surface at depth <paramref name="z"/>.</summary>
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

    private static void Draw(Gxm gxm, RendererTextureTests.Workload workload, uint vertices, uint texture)
    {
        Invoke(gxm, "sceGxmSetVertexProgram", workload.Ctx, workload.Vp);
        Invoke(gxm, "sceGxmSetFragmentProgram", workload.Ctx, workload.Fp);
        Invoke(gxm, "sceGxmSetFrontDepthFunc", workload.Ctx, DepthAlways);
        Invoke(gxm, "sceGxmSetCullMode", workload.Ctx, 0u);
        Assert.Equal(0, Call(gxm, "sceGxmSetVertexStream", workload.Ctx, 0u, vertices));
        Assert.Equal(0, Call(gxm, "sceGxmSetFragmentTexture", workload.Ctx, 3u, texture));
        Assert.Equal(0, Call(gxm, "sceGxmDraw", workload.Ctx, 0u, 0u, workload.Idx, 3u));
    }

    private const int SceneOneDepth = 159;  // clip z 0.25 -> depth 0.625
    private const int SceneTwoDepth = 223;  // clip z 0.75 -> depth 0.875

    public enum Between
    {
        /// <summary>No present until both scenes ended (the GPU worker got both before the display queue's flip).</summary>
        Nothing,
        /// <summary>A flip of another framebuffer between the two scenes.</summary>
        PresentBetween,
        /// <summary>The flip inside the second scene, held until it ends.</summary>
        PresentInside,
    }

    /// <summary>
    /// Two scenes in a row that draw over their depth and then sample it, with no present between them: each sees the
    /// depth it began with and neither is split. The second was: its first rendering has the serial the previous
    /// scene's last draws were stamped with (an upper bound), so the unpack looked like it rewrote a texture the
    /// rendering already sampled, ended it and read the depth drawn so far (FIFA 13: 13-36% of the scenes).
    /// With a present between the scenes it was right.
    /// </summary>
    [SoftwareVulkanTheory]
    [InlineData((ushort)2, "+TileBased", null, Between.Nothing, false)]
    [InlineData((ushort)2, "+TileBased", null, Between.Nothing, true)]
    [InlineData((ushort)1, "+TileBased", null, Between.Nothing, false)]
    [InlineData((ushort)2, null, "mali", Between.Nothing, false)]
    [InlineData((ushort)2, "+TileBased", null, Between.PresentInside, false)]
    [InlineData((ushort)2, "+TileBased", null, Between.PresentBetween, false)]
    public void TwoScenesInARowSampleTheDepthTheyBeganWith(ushort multisample, string? gpuQuirks, string? gpuProfile, Between between, bool keptSets)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        (byte[][] images, long breaks) = RunScenes("owndepth-two", multisample, gpuQuirks, gpuProfile, keptSets,
            (harness, workload) => TwoSamplingScenes(harness, workload, multisample, between, secondDrawsFirst: true));
        AssertDepth(SceneOneDepth, images[^2], "the first sampling scene");
        AssertDepth(SceneTwoDepth, images[^1], "the second sampling scene");
        Assert.Equal(0L, breaks);
    }

    /// <summary>
    /// The second scene samples the depth before it draws anything. The texture the first one sampled was unpacked
    /// before that scene's rendering, so it does not hold what the scene stored: it is unpacked again.
    /// </summary>
    [SoftwareVulkanTheory]
    [InlineData((ushort)2, "+TileBased", null)]
    [InlineData((ushort)2, null, "mali")]
    public void ASceneThatSamplesFirstSeesWhatThePreviousSamplingSceneStored(ushort multisample, string? gpuQuirks, string? gpuProfile)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        (byte[][] images, long breaks) = RunScenes("owndepth-first", multisample, gpuQuirks, gpuProfile, keptSets: false,
            (harness, workload) => TwoSamplingScenes(harness, workload, multisample, Between.Nothing, secondDrawsFirst: false));
        AssertDepth(SceneOneDepth, images[^2], "the first sampling scene");
        AssertDepth(SceneTwoDepth, images[^1], "the second sampling scene");
        Assert.Equal(0L, breaks);
    }

    /// <summary>
    /// A scene on another depth surface (a depth of field pass) reads the depth after a scene that sampled it as its own:
    /// it sees what memory holds. That is the second scene's depth when that scene stored it, and still the first one's
    /// when it did not (soft particles drawn over a finished depth).
    /// </summary>
    [SoftwareVulkanTheory]
    [InlineData((ushort)2, "+TileBased", null, true)]
    [InlineData((ushort)2, "+TileBased", null, false)]
    [InlineData((ushort)1, null, "mali", true)]
    [InlineData((ushort)1, null, "mali", false)]
    public void AnotherScenesReadSeesTheDepthThatWasStored(ushort multisample, string? gpuQuirks, string? gpuProfile, bool samplingSceneStores)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        (byte[][] images, _) = RunScenes("owndepth-other", multisample, gpuQuirks, gpuProfile, keptSets: false,
            (harness, workload) => TwoSamplingScenes(harness, workload, multisample, Between.Nothing, secondDrawsFirst: false, samplingSceneStores, otherDepth: true));
        AssertDepth(samplingSceneStores ? SceneTwoDepth : SceneOneDepth, images[^1], "the scene on another depth surface");
    }

    /// <summary>One-sample scenes take another path (DepthTexture: a copy that always ends the rendering, "own-depth"):
    /// a present between the scenes changes neither the pictures nor the breaks, before and after the change.</summary>
    [SoftwareVulkanTheory]
    [InlineData("+TileBased")]
    public void OneSampleScenesDoNotDependOnAPresentBetweenThem(string gpuQuirks)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        (byte[][] without, long breaksWithout) = RunScenes("owndepth-one", 0, gpuQuirks, null, keptSets: false,
            (harness, workload) => TwoSamplingScenes(harness, workload, 0, Between.Nothing, secondDrawsFirst: true));
        (byte[][] with, long breaksWith) = RunScenes("owndepth-one-present", 0, gpuQuirks, null, keptSets: false,
            (harness, workload) => TwoSamplingScenes(harness, workload, 0, Between.PresentBetween, secondDrawsFirst: true));
        Assert.Equal(with[^2], without[^2]);
        Assert.Equal(with[^1], without[^1]);
        Assert.Equal(breaksWith, breaksWithout);
    }

    /// <summary>
    /// A texture rewritten between two draws of ONE scene still ends the rendering: the first draw keeps the old
    /// contents. Rewritten between two scenes it does not.
    /// The second draw binds the memory with another filter: the same cached image, not the per-frame unit memo.
    /// </summary>
    [SoftwareVulkanTheory]
    [InlineData((ushort)2, true, false)]
    [InlineData((ushort)2, true, true)]
    [InlineData((ushort)0, true, false)]
    [InlineData((ushort)2, false, false)]
    [InlineData((ushort)0, false, false)]
    public void ATextureRewrittenInTheSameSceneStillEndsTheRendering(ushort multisample, bool sameScene, bool keptSets)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        (byte[][] images, long breaks) = RunScenes("owndepth-rewrite", multisample, "+TileBased", null, keptSets,
            (harness, workload) => RewriteATexture(harness, workload, sameScene));
        Assert.Equal(sameScene ? 1L : 0L, breaks);
        // R: 255 = the old contents (drawn over the whole surface), 0 = the new ones (over a corner)
        Assert.Contains((byte)255, images[^1]);
        Assert.Contains((byte)0, images[^1]);
    }

    private static void AssertDepth(int expected, byte[] image, string what)
    {
        Assert.True(image.All(value => Math.Abs(value - expected) <= 2), $"{what} saw depth {image[0]}, not {expected}, the depth it began with");
    }

    private static void TwoSamplingScenes(HleHarness harness, RendererTextureTests.Workload workload, ushort multisample, Between between, bool secondDrawsFirst,
        bool samplingSceneStores = true, bool otherDepth = false)
    {
        Gxm gxm = harness.Module<Gxm>();
        uint widthInSamples = multisample == 2 ? 2u * W : W;
        uint heightInSamples = multisample != 0 ? 2u * H : H;
        uint depthData = harness.Alloc(widthInSamples * heightInSamples * 4);
        uint depth = harness.Alloc(0x20);
        Assert.Equal(0, Call(gxm, "sceGxmDepthStencilSurfaceInit", depth, DepthS8D24, 0u, widthInSamples, depthData, 0u));
        Invoke(gxm, "sceGxmDepthStencilSurfaceSetForceStoreMode", depth, 4u);
        uint depthTexture = harness.Alloc(16);
        Assert.Equal(0, Call(gxm, "sceGxmTextureInitLinear", depthTexture, depthData, (uint)TexBase.X8U24, widthInSamples, heightInSamples, 1u));
        Call(gxm, "sceGxmTextureSetMinFilter", depthTexture, 0u);
        Call(gxm, "sceGxmTextureSetMagFilter", depthTexture, 0u);
        uint secondData = harness.Alloc(W * H * 8);
        uint secondColor = harness.Alloc(0x40);
        Assert.Equal(0, Call(gxm, "sceGxmColorSurfaceInit", secondColor, 0u, 0u, multisample != 0 ? 1u : 0u, 0u, (uint)W, (uint)H, (uint)W, secondData));
        uint otherFrame = harness.Alloc(W * H * 4);
        uint one = Triangle(harness, 0.25f);
        uint two = Triangle(harness, 0.75f);
        uint three = Triangle(harness, 0f);
        uint plain = workload.Textures[workload.TextureFormats.IndexOf(TexBase.U8U8U8U8)];

        // 1. stores depth 0.625
        Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, workload.Color, depth));
        Draw(gxm, workload, one, plain);
        Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));

        // 2. loads it, draws 0.875 over it, samples it twice: the sampling draws stamp the texture with the serial the
        // next scene's rendering gets
        Invoke(gxm, "sceGxmDepthStencilSurfaceSetForceLoadMode", depth, 2u);
        Invoke(gxm, "sceGxmDepthStencilSurfaceSetForceStoreMode", depth, samplingSceneStores ? 4u : 0u);
        Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, workload.Color, depth));
        Draw(gxm, workload, two, plain);
        Draw(gxm, workload, two, depthTexture);
        Draw(gxm, workload, two, depthTexture);
        Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
        if (between == Between.PresentBetween)
        {
            Show(harness, otherFrame);
        }

        // 3. the same with depth 0.5, on another colour surface (and on another depth surface)
        if (otherDepth)
        {
            uint otherData = harness.Alloc(widthInSamples * heightInSamples * 4);
            depth = harness.Alloc(0x20);
            Assert.Equal(0, Call(gxm, "sceGxmDepthStencilSurfaceInit", depth, DepthS8D24, 0u, widthInSamples, otherData, 0u));
        }

        Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, secondColor, depth));
        if (secondDrawsFirst)
        {
            Draw(gxm, workload, three, plain);
        }

        if (between == Between.PresentInside)
        {
            Show(harness, otherFrame);
        }

        Draw(gxm, workload, three, depthTexture);
        Draw(gxm, workload, three, depthTexture);
        Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));

        Show(harness, workload.Data);
        Show(harness, secondData);
        Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
    }

    private static void RewriteATexture(HleHarness harness, RendererTextureTests.Workload workload, bool sameScene)
    {
        const uint OldTexel = 0xFF0000FFu; // R 255
        const uint NewTexel = 0xFF00FF00u; // R 0
        Gxm gxm = harness.Module<Gxm>();
        uint texels = PageOfTexels(harness, OldTexel);
        uint texture = PointTexture(harness, gxm, texels, minFilter: 0);
        uint textureAgain = PointTexture(harness, gxm, texels, minFilter: 1);
        uint whole = Triangle(harness, 0.5f);
        uint corner = harness.Alloc(48);
        float[] values = [-1, -1, 0.5f, 1, 1, -1, 0.5f, 1, -1, 1, 0.5f, 1];
        for (int i = 0; i < values.Length; i++)
        {
            GuestMemory.Write(corner + (uint)i * 4, values[i]);
        }

        Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, workload.Color, 0u));
        Draw(gxm, workload, whole, texture);
        Draw(gxm, workload, whole, texture);
        if (!sameScene)
        {
            Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
        }

        // in the GPU's command order, as a transfer writes memory
        harness.Emu.Gpu.Submit(new CallbackCommand { Action = () => FillTexels(texels, NewTexel), WriteAddress = texels, WriteSize = W * H * 4 });
        if (!sameScene)
        {
            uint otherTexture = PointTexture(harness, gxm, PageOfTexels(harness, OldTexel), minFilter: 0);
            Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, workload.Color, 0u));
            Draw(gxm, workload, whole, otherTexture); // opens the rendering
        }

        Draw(gxm, workload, corner, textureAgain);
        Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
        Show(harness, workload.Data);
        Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
    }

    private static uint PointTexture(HleHarness harness, Gxm gxm, uint texels, uint minFilter)
    {
        uint texture = harness.Alloc(16);
        Assert.Equal(0, Call(gxm, "sceGxmTextureInitLinear", texture, texels, (uint)TexBase.U8U8U8U8, (uint)W, (uint)H, 1u));
        Call(gxm, "sceGxmTextureSetMinFilter", texture, minFilter);
        return texture;
    }

    /// <summary>A texture's memory filled with one colour, at the start of a page of its own.</summary>
    private static uint PageOfTexels(HleHarness harness, uint texel)
    {
        uint texels = harness.Alloc(W * H * 4 + 0x1000) + 0xFFF & ~0xFFFu;
        FillTexels(texels, texel);
        return texels;
    }

    private static void FillTexels(uint texels, uint texel)
    {
        for (uint i = 0; i < W * H; i++)
        {
            GuestMemory.Write(texels + i * 4, texel);
        }
    }

    private static void Show(HleHarness harness, uint data)
    {
        harness.Emu.Gpu.Submit(new PresentCommand { Frame = new DisplayFrame(data, W, W, H, DisplayPixelFormat.A8B8G8R8) });
    }

    /// <summary>The presented frames (R per pixel, in order) and the renderings ended before their scene.</summary>
    private (byte[][] Images, long Breaks) RunScenes(string tag, ushort multisample, string? gpuQuirks, string? gpuProfile, bool keptSets,
        Action<HleHarness, RendererTextureTests.Workload> render)
    {
        string frames = Path.Combine(Path.GetTempPath(), "vitasharp-owndepth-" + Guid.NewGuid().ToString("N"));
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
                TexSetPersist = keptSets,
            });
            bool deferred = renderer.DefersRenderingsByDevice;
            long breaks;
            using (HleHarness harness = new(fx, tag))
            {
                try
                {
                    harness.Emu.Gpu.Backend = renderer;
                    RendererTextureTests.Workload workload = new(harness, multisample, 0, scaleMode: multisample != 0 ? 1u : 0u);
                    try
                    {
                        render(harness, workload);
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
                    var reasons = (Dictionary<string, long>)typeof(VulkanRenderer).GetField("_breakReasons", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(renderer)!;
                    breaks = reasons.Values.Sum();
                    renderer.Dispose();
                }
            }

            Assert.True(deferred, "the case needs renderings recorded first (tile-based)");
            string[] files = [.. Directory.GetFiles(frames, "frame_*.png").Order()];
            byte[][] images = new byte[files.Length][];
            for (int file = 0; file < files.Length; file++)
            {
                images[file] = RedOf(files[file]);
            }

            return (images, breaks);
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

    private static byte[] RedOf(string file)
    {
        using var bitmap = SkiaSharp.SKBitmap.Decode(file);
        Assert.Equal((W, H), (bitmap.Width, bitmap.Height));
        byte[] image = new byte[W * H];
        for (int y = 0; y < H; y++)
        {
            for (int x = 0; x < W; x++)
            {
                image[y * W + x] = bitmap.GetPixel(x, y).Red;
            }
        }

        return image;
    }

    /// <summary>A draw stamps its textures with the open rendering's serial + 1. The stamp reaches the next rendering of
    /// the same scene and every rendering merged with it, not the first one of the next scene (one serial is left out). No
    /// simple scene leaves merged renderings pending across the write, so the rule is asked alone.</summary>
    [Fact]
    public void TextureStampsEndWithTheirScene()
    {
        const long Rendering = 5;
        const long Stamp = Rendering + 1;
        Assert.True(VulkanRenderer.SampledSince(Stamp, renderingsPending: false, chainStartSerial: 0, renderingSerial: Rendering));
        Assert.True(VulkanRenderer.SampledSince(Stamp, renderingsPending: false, chainStartSerial: 0, renderingSerial: Rendering + 1));
        // renderings 5, 6 and 7 wait to be begun together: the draw of 5 still counts
        Assert.True(VulkanRenderer.SampledSince(Stamp, renderingsPending: true, chainStartSerial: Rendering, renderingSerial: Rendering + 2));
        // the next scene: one serial left out, then its first rendering
        Assert.False(VulkanRenderer.SampledSince(Stamp, renderingsPending: false, chainStartSerial: Rendering, renderingSerial: Rendering + 2));
    }
}
