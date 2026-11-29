using System.Reflection;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Renderer.Vulkan;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// A display flip that reaches the GPU worker inside a scene (VulkanRenderer.DeferredPresent.cs). The display queue
/// submits the flip of frame N once its fence was reached; by then the game has often queued the start of scene N+1,
/// so in the GPU queue the present lands between two draws of the next scene (Killzone Mercenary on the phone: 0.2-0.45
/// per frame, each splitting its 4X scene: samples and depth stored and loaded back). On the Vita the flip only changes
/// what the display reads; the scene is rendered whole. The present now waits for the end of the scene: one rendering
/// per scene, the same pictures in the same order.
/// </summary>
[Collection("guest")]
public sealed class RendererPresentInSceneTests(GuestMemoryFixture fx)
{
    private const int W = 64, H = 64;

    /// <summary>
    /// Scene 1 draws surface A; scene 2 draws surface B and the present of A arrives between its two draws (the order
    /// on the phone). The scene is not split by the present (no "Present" break, held once), and the pictures are the
    /// ones of the same stream with the present after the scene. With VITASHARP_PRESENT_IN_SCENE=break the same
    /// stream splits the scene: the case sees the split.
    /// </summary>
    [SoftwareVulkanTheory]
    [InlineData((ushort)2, "+TileBased", null, false)]
    [InlineData((ushort)2, "+TileBased", null, true)]
    [InlineData((ushort)2, null, "mali", false)]
    [InlineData((ushort)1, "+TileBased", null, false)]
    [InlineData((ushort)0, "+TileBased", null, false)]
    [InlineData((ushort)2, "-TileBased", "desktop", false)]
    public void PresentOfThePreviousFrameDoesNotSplitTheOpenScene(ushort multisample, string? gpuQuirks, string? gpuProfile, bool vsync)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        Result held = Run("pis-held", multisample, gpuQuirks, gpuProfile, vsync, Stream.PresentInsideNextScene, defer: true);
        Result split = Run("pis-split", multisample, gpuQuirks, gpuProfile, vsync, Stream.PresentInsideNextScene, defer: false);
        Result after = Run("pis-after", multisample, gpuQuirks, gpuProfile, vsync, Stream.PresentAfterNextScene, defer: true);

        Assert.Equal(0L, held.PresentBreaks);
        Assert.Equal((1L, 0L), (held.Held, held.AtOnce));
        Assert.True(split.PresentBreaks >= 1, "the stream did not put the present inside an open rendering: the case cannot see a split");
        Assert.Equal((0L, 1L), (split.Held, split.AtOnce));
        Assert.Equal(2, held.Frames.Count);
        Assert.False(held.Frames[0].SequenceEqual(held.Frames[1]), "A and B are drawn alike: the order of the presents cannot be seen");
        for (int i = 0; i < 2; i++)
        {
            Assert.True(held.Frames[i].SequenceEqual(after.Frames[i]), $"frame {i + 1} differs from the present after the scene");
            Assert.True(held.Frames[i].SequenceEqual(split.Frames[i]), $"frame {i + 1} differs from the split scene");
        }
    }

    /// <summary>
    /// The neighbour: the present inside the scene shows the scene's own colour surface (what the scene is drawing),
    /// so it runs at once, as before; it is not held.
    /// </summary>
    [SoftwareVulkanTheory]
    [InlineData((ushort)2, "+TileBased", null)]
    [InlineData((ushort)0, "+TileBased", null)]
    public void PresentOfTheOpenScenesOwnSurfaceRunsAtOnce(ushort multisample, string? gpuQuirks, string? gpuProfile)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        Result own = Run("pis-own", multisample, gpuQuirks, gpuProfile, vsync: false, Stream.PresentOfOwnSurfaceInsideScene, defer: true);

        Assert.Equal((0L, 1L), (own.Held, own.AtOnce));
        Assert.True(own.PresentBreaks >= 1, "the present of the open scene's surface must end its rendering");
        Assert.Equal(2, own.Frames.Count);
    }

    /// <summary>
    /// Two presents inside one scene (A, then B) and several scenes in the frame: both are held, run in their queue
    /// order after the scene, and the pictures equal the stream with the presents after the scene.
    /// </summary>
    [SoftwareVulkanTheory]
    [InlineData((ushort)2, "+TileBased", null)]
    [InlineData((ushort)0, "+TileBased", null)]
    public void PresentsHeldInOneSceneKeepTheirOrder(ushort multisample, string? gpuQuirks, string? gpuProfile)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        Result held = Run("pis-two", multisample, gpuQuirks, gpuProfile, vsync: false, Stream.TwoPresentsInsideThirdScene, defer: true);
        Result after = Run("pis-two-after", multisample, gpuQuirks, gpuProfile, vsync: false, Stream.TwoPresentsAfterThirdScene, defer: true);

        Assert.Equal((2L, 0L, 0L), (held.Held, held.AtOnce, held.PresentBreaks));
        Assert.Equal(3, held.Frames.Count);
        Assert.False(held.Frames[0].SequenceEqual(held.Frames[1]), "A and B are drawn alike: the order of the presents cannot be seen");
        for (int i = 0; i < 3; i++)
        {
            Assert.True(held.Frames[i].SequenceEqual(after.Frames[i]), $"frame {i + 1} differs from the presents after the scene");
        }
    }

    /// <summary>The decisions and the runtime switch.</summary>
    [Fact]
    public void DecisionsAndSwitch()
    {
        Assert.True(VulkanRenderer.DefersPresent(enabled: true, inScene: true, rendering: true, showsSceneSurface: false));
        Assert.False(VulkanRenderer.DefersPresent(enabled: true, inScene: true, rendering: true, showsSceneSurface: true));
        Assert.False(VulkanRenderer.DefersPresent(enabled: true, inScene: true, rendering: false, showsSceneSurface: false));
        Assert.False(VulkanRenderer.DefersPresent(enabled: true, inScene: false, rendering: false, showsSceneSurface: false));
        Assert.False(VulkanRenderer.DefersPresent(enabled: false, inScene: true, rendering: true, showsSceneSurface: false));
        Assert.False(VulkanRenderer.DeferredPresentsOverdue(0, 1000));
        Assert.False(VulkanRenderer.DeferredPresentsOverdue(1, VulkanRenderer.DeferredPresentIdleLimitMs - 0.1));
        Assert.True(VulkanRenderer.DeferredPresentsOverdue(1, VulkanRenderer.DeferredPresentIdleLimitMs));
        Assert.True(VulkanRenderer.RangesOverlap(0x1000, 0x2000, 0x1FFF, 0x3000));
        Assert.False(VulkanRenderer.RangesOverlap(0x1000, 0x2000, 0x2000, 0x3000));
        Assert.False(VulkanRenderer.RangesOverlap(0x2000, 0x3000, 0x1000, 0x2000));
        Assert.True(VulkanRenderer.DeferPresentInSceneSwitch(null));
        Assert.True(VulkanRenderer.DeferPresentInSceneSwitch("defer"));
        Assert.False(VulkanRenderer.DeferPresentInSceneSwitch("break"));
        Assert.False(VulkanRenderer.DeferPresentInSceneSwitch(" Break "));
    }

    private enum Stream
    {
        PresentInsideNextScene,
        PresentAfterNextScene,
        PresentOfOwnSurfaceInsideScene,
        TwoPresentsInsideThirdScene,
        TwoPresentsAfterThirdScene,
    }

    private readonly record struct Result(List<byte[]> Frames, long PresentBreaks, long Held, long AtOnce);

    private Result Run(string tag, ushort multisample, string? gpuQuirks, string? gpuProfile, bool vsync, Stream stream, bool defer)
    {
        string frames = Path.Combine(Path.GetTempPath(), "vitasharp-pis-" + Guid.NewGuid().ToString("N"));
        try
        {
            VulkanRenderer renderer = new(new VulkanRendererOptions
            {
                VSync = vsync,
                AsyncShaders = false,
                AsyncPipelines = false,
                GpuQuirks = gpuQuirks,
                GpuProfile = gpuProfile,
                Msaa = "native",
                DumpFramesDir = frames,
                DumpEvery = 1,
            });
            Field("_deferPresentInScene").SetValue(renderer, defer);
            long presentBreaks, held, atOnce;
            using (HleHarness harness = new(fx, tag))
            {
                try
                {
                    harness.Emu.Gpu.Backend = renderer;
                    RendererTextureTests.Workload workload = new(harness, multisample, 0, scaleMode: multisample != 0 ? 1u : 0u);
                    try
                    {
                        RenderStream(harness, workload, multisample, stream);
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
                    var reasons = (Dictionary<string, long>)Field("_breakReasons").GetValue(renderer)!;
                    presentBreaks = reasons.GetValueOrDefault("Present");
                    held = (long)Field("_statPresentsDeferred").GetValue(renderer)!;
                    atOnce = (long)Field("_statPresentsInSceneAtOnce").GetValue(renderer)!;
                    renderer.Dispose();
                }
            }

            List<byte[]> images = [];
            foreach (string file in Directory.GetFiles(frames, "frame_*.png").Order())
            {
                images.Add(Pixels(file));
            }

            return new Result(images, presentBreaks, held, atOnce);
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

    private static byte[] Pixels(string file)
    {
        using var bitmap = SkiaSharp.SKBitmap.Decode(file);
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

        return image;
    }

    private static FieldInfo Field(string name) =>
        typeof(VulkanRenderer).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static void RenderStream(HleHarness harness, RendererTextureTests.Workload workload, ushort multisample, Stream stream)
    {
        Gxm gxm = harness.Module<Gxm>();
        (uint colorA, uint dataA) = (workload.Color, workload.Data);
        (uint colorB, uint dataB) = ColorSurface(harness, gxm, multisample);
        (uint colorC, uint dataC) = ColorSurface(harness, gxm, multisample);
        List<uint> textures = DistinctTextures(workload);

        // 1. A
        Scene(gxm, workload, colorA, textures[0], textures[0]);
        switch (stream)
        {
            case Stream.PresentInsideNextScene:
                // 2. B, A's present between its draws
                Scene(gxm, workload, colorB, textures[1], textures[2], () => Present(harness, dataA));
                Present(harness, dataB);
                break;
            case Stream.PresentAfterNextScene:
                Scene(gxm, workload, colorB, textures[1], textures[2]);
                Present(harness, dataA);
                Present(harness, dataB);
                break;
            case Stream.PresentOfOwnSurfaceInsideScene:
                // 2. A again, A's present between its draws: the present shows what the scene draws
                Scene(gxm, workload, colorA, textures[1], textures[2], () => Present(harness, dataA));
                Present(harness, dataA);
                break;
            case Stream.TwoPresentsInsideThirdScene:
                // 2. B; 3. C with the presents of A and B between its draws
                Scene(gxm, workload, colorB, textures[1], textures[1]);
                Scene(gxm, workload, colorC, textures[2], textures[0], () =>
                {
                    Present(harness, dataA);
                    Present(harness, dataB);
                });
                Present(harness, dataC);
                break;
            case Stream.TwoPresentsAfterThirdScene:
                Scene(gxm, workload, colorB, textures[1], textures[1]);
                Scene(gxm, workload, colorC, textures[2], textures[0]);
                Present(harness, dataA);
                Present(harness, dataB);
                Present(harness, dataC);
                break;
        }

        Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
    }

    private static void Present(HleHarness harness, uint data) =>
        harness.Emu.Gpu.Submit(new PresentCommand { Frame = new DisplayFrame(data, W, W, H, DisplayPixelFormat.A8B8G8R8) });

    /// <summary>A scene into <paramref name="color"/>: a full-surface draw of each texture, <paramref name="between"/>
    /// queued between them.</summary>
    private static void Scene(Gxm gxm, RendererTextureTests.Workload workload, uint color, uint firstTexture, uint secondTexture, Action? between = null)
    {
        Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, color, 0u));
        Draw(gxm, workload, firstTexture);
        between?.Invoke();
        Draw(gxm, workload, secondTexture);
        Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
    }

    private static (uint Color, uint Data) ColorSurface(HleHarness harness, Gxm gxm, ushort multisample)
    {
        uint data = harness.Alloc(W * H * 8);
        uint color = harness.Alloc(0x40);
        uint scaleMode = multisample != 0 ? 1u : 0u;
        Assert.Equal(0, Call(gxm, "sceGxmColorSurfaceInit", color, 0u, 0u, scaleMode, 0u, (uint)W, (uint)H, (uint)W, data));
        return (color, data);
    }

    /// <summary>Three 2D textures of different formats (different colours on the screen).</summary>
    private static List<uint> DistinctTextures(RendererTextureTests.Workload workload)
    {
        List<uint> textures = [];
        HashSet<TexBase> formats = [];
        for (int i = 0; i < workload.Textures.Count && textures.Count < 3; i++)
        {
            if (!workload.CubeTextures.Contains(workload.Textures[i]) && formats.Add(workload.TextureFormats[i]))
            {
                textures.Add(workload.Textures[i]);
            }
        }

        Assert.Equal(3, textures.Count);
        return textures;
    }

    private static void Draw(Gxm gxm, RendererTextureTests.Workload workload, uint texture)
    {
        Invoke(gxm, "sceGxmSetVertexProgram", workload.Ctx, workload.Vp);
        Invoke(gxm, "sceGxmSetFragmentProgram", workload.Ctx, workload.Fp);
        Invoke(gxm, "sceGxmSetCullMode", workload.Ctx, 0u);
        Assert.Equal(0, Call(gxm, "sceGxmSetVertexStream", workload.Ctx, 0u, workload.Verts));
        Assert.Equal(0, Call(gxm, "sceGxmSetFragmentTexture", workload.Ctx, 3u, texture));
        Assert.Equal(0, Call(gxm, "sceGxmDraw", workload.Ctx, 0u, 0u, workload.Idx, 3u));
    }
}
