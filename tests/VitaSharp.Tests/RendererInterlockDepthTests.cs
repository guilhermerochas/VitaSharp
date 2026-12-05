using System.Reflection;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Renderer.Vulkan;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// Depth test of programmable-blending draws (Persona 4 Golden's Velvet Room, 05/12/2026): the car's walls are drawn
/// first with depth write, then the clouds outside the windows with depth LESS and no depth write, through a fragment
/// program that reads the surface colour. On the Vita the hidden-surface removal tests every fragment before its program
/// runs, so the clouds show only where nothing nearer was drawn (the windows). On the pixel-interlock path
/// (VulkanRenderer.Interlock.cs: the colour is a storage image stored by the shader) Vulkan ran the depth test after the
/// shader, and a failing fragment had already stored its colour: the clouds covered the walls on both sides.
/// The scene here: two walls (left and right strips, near), then a programmable-blending draw over the whole surface
/// behind them (the clouds). The walls must keep their colour on both sides and the clouds must fill the gap between them.
/// </summary>
[Collection("guest")]
public sealed class RendererInterlockDepthTests(GuestMemoryFixture fx)
{
    private const int W = 64, H = 64;
    private const uint S8D24 = 0x01266000;          // SCE_GXM_DEPTH_STENCIL_FORMAT_S8D24
    private const uint DepthLess = 0x00400000;      // SCE_GXM_DEPTH_FUNC_LESS
    private const uint DepthAlways = 0x01C00000;    // SCE_GXM_DEPTH_FUNC_ALWAYS
    private const uint DepthWriteDisabled = 0x00100000; // SCE_GXM_DEPTH_WRITE_DISABLED

    /// <summary>Clip-space depth of the walls (depth 0.25 after the default viewport), of the clouds (0.625) and of the
    /// probe drawn after them (0.75: hidden wherever the walls or clouds wrote their depth).</summary>
    private const float WallZ = -0.5f, CloudZ = 0.25f, ProbeZ = 0.5f;

    /// <summary>Masks rasterization-order access (which the renderer prefers): a device with both (lavapipe) takes the
    /// interlock path, as NVIDIA and Intel desktop GPUs (interlock only) do.</summary>
    private const string NoRasterizationOrder = "-" + nameof(GpuFeature.RasterizationOrderColor);

    /// <summary>Columns checked: inside the left wall, the gap (the window) and the right wall, away from the edges.</summary>
    private static readonly (int From, int To) s_left = (1, 13), s_window = (20, 43), s_right = (50, 62);

    private enum Clouds
    {
        None,
        Fetch,
        Plain,
    }

    private readonly record struct Result(byte[] Image, long InterlockDraws, bool DeviceInterlock, string? Trace);

    /// <summary>The bug: on the interlock path the clouds behind the walls must not show over them, on both sides, and
    /// they still fill the window between them. The draw trace (F8 draws.txt) says the draw's tests run early.</summary>
    [SoftwareVulkanInterlockFact]
    public void BlendedCloudsBehindBothWallsShowOnlyThroughTheWindow()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        Result walls = Run("p4g-walls", NoRasterizationOrder, Clouds.None, DepthLess, trace: false);
        Result everywhere = Run("p4g-everywhere", NoRasterizationOrder, Clouds.Plain, DepthAlways, trace: false);
        Result fetch = Run("p4g-fetch", NoRasterizationOrder, Clouds.Fetch, DepthLess, trace: true);

        Assert.True(fetch.DeviceInterlock);
        Assert.True(fetch.InterlockDraws > 0, $"{fetch.InterlockDraws} interlock draws: the case did not take the interlock path");
        AssertWallsAndWindow(walls, everywhere, fetch, "interlock");
        Assert.Contains("[interlock] id=", fetch.Trace);
        Assert.Contains(" tests=early", fetch.Trace);
    }

    /// <summary>The neighbour with the depth write on: the blended clouds still write their depth where they pass (the
    /// early tests write it as the late ones did), so a draw after them at depth 0.75 with LESS shows nowhere (walls at
    /// 0.25, clouds at 0.625): walls on both sides, clouds in the window, on the interlock path.</summary>
    [SoftwareVulkanInterlockFact]
    public void BlendedCloudsWithTheDepthWriteOnStillWriteTheirDepth()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        Result walls = Run("p4g-dw-walls", NoRasterizationOrder, Clouds.None, DepthLess, trace: false);
        Result everywhere = Run("p4g-dw-everywhere", NoRasterizationOrder, Clouds.Plain, DepthAlways, trace: false);
        Result fetch = Run("p4g-dw-fetch", NoRasterizationOrder, Clouds.Fetch, DepthLess, trace: false, cloudDepthWrite: true, probe: true);

        Assert.True(fetch.InterlockDraws > 0, $"{fetch.InterlockDraws} interlock draws: the case did not take the interlock path");
        AssertWallsAndWindow(walls, everywhere, fetch, "interlock, depth write on");
    }

    /// <summary>The neighbours: the same scene on the other programmable-blending paths (rasterization-order
    /// attachment access, the fetch pass; and interlock wherever the device has it) and with a draw that does not read
    /// the colour (fixed-function depth test) give the same picture: walls on both sides, clouds in the window.</summary>
    [SoftwareVulkanTheory]
    [InlineData(null)]
    [InlineData("-TileBased")]
    [InlineData("+TileBased")]
    [InlineData(NoRasterizationOrder)]
    public void BlendedCloudsBehindTheWallsMatchThePlainDrawOnEveryPath(string? gpuQuirks)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        Result walls = Run("p4g-n-walls", gpuQuirks, Clouds.None, DepthLess, trace: false);
        Result everywhere = Run("p4g-n-everywhere", gpuQuirks, Clouds.Plain, DepthAlways, trace: false);
        Result plain = Run("p4g-n-plain", gpuQuirks, Clouds.Plain, DepthLess, trace: false);
        Result fetch = Run("p4g-n-fetch", gpuQuirks, Clouds.Fetch, DepthLess, trace: false);

        Result writing = Run("p4g-n-writing", gpuQuirks, Clouds.Fetch, DepthLess, trace: false, cloudDepthWrite: true, probe: true);

        AssertWallsAndWindow(walls, everywhere, plain, "plain");
        AssertWallsAndWindow(walls, everywhere, fetch, "fetch");
        AssertWallsAndWindow(walls, everywhere, writing, "fetch, depth write on");
        Assert.True(plain.Image.SequenceEqual(fetch.Image), "the programmable-blending draw differs from the plain one");
    }

    private static void AssertWallsAndWindow(Result walls, Result everywhere, Result actual, string what)
    {
        foreach ((string side, (int From, int To) columns) in new[] { ("left", s_left), ("right", s_right) })
        {
            Assert.False(SameColumns(walls.Image, everywhere.Image, columns), $"{side}: the walls and the clouds look the same, the case cannot tell them apart");
            Assert.True(SameColumns(actual.Image, walls.Image, columns), $"{what}: the clouds behind the {side} wall show over it");
        }

        Assert.True(SameColumns(actual.Image, everywhere.Image, s_window), $"{what}: the clouds do not fill the window between the walls");
    }

    private static bool SameColumns(byte[] a, byte[] b, (int From, int To) columns)
    {
        for (int y = 0; y < H; y++)
        {
            for (int x = columns.From; x <= columns.To; x++)
            {
                int index = (y * W + x) * 3;
                if (a[index] != b[index] || a[index + 1] != b[index + 1] || a[index + 2] != b[index + 2])
                {
                    return false;
                }
            }
        }

        return true;
    }

    private Result Run(string tag, string? gpuQuirks, Clouds clouds, uint cloudDepthFunc, bool trace, bool cloudDepthWrite = false, bool probe = false)
    {
        string frames = Path.Combine(Path.GetTempPath(), "vitasharp-interlockdepth-" + Guid.NewGuid().ToString("N"));
        string traceDir = Path.Combine(frames, "trace");
        try
        {
            VulkanRenderer renderer = new(new VulkanRendererOptions
            {
                VSync = false,
                AsyncShaders = false,
                AsyncPipelines = false,
                CompileOnProgramLoad = false,
                GpuQuirks = gpuQuirks,
                DumpFramesDir = frames,
                DumpEvery = 1,
            });
            long interlockDraws;
            bool deviceInterlock;
            string? traceText = null;
            using (HleHarness harness = new(fx, tag))
            {
                try
                {
                    harness.Emu.Gpu.Backend = renderer;
                    RendererTextureTests.Workload workload = new(harness);
                    try
                    {
                        DiagnosticCaptureResult? traceResult = null;
                        using var traceDone = new ManualResetEventSlim();
                        if (trace)
                        {
                            harness.Emu.Gpu.Submit(new CallbackCommand { Action = () => renderer.BeginDrawTrace(traceDir, "interlock depth trace", renderer.PresentCount, result => { traceResult = result; traceDone.Set(); }) });
                        }

                        RenderScene(harness, workload, clouds, cloudDepthFunc, cloudDepthWrite, probe);
                        if (trace)
                        {
                            harness.Emu.Gpu.Submit(new CallbackCommand { Action = renderer.EndDrawTrace });
                        }

                        harness.Emu.Gpu.WaitIdle();
                        if (trace)
                        {
                            Assert.True(traceDone.Wait(60_000), "the draw trace did not complete");
                            Assert.Null(traceResult!.Error);
                            traceText = File.ReadAllText(Path.Combine(traceDir, "draws.txt"));
                        }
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
                    interlockDraws = (long)typeof(VulkanRenderer).GetField("_statInterlockDraws", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(renderer)!;
                    object core = typeof(VulkanRenderer).GetField("_core", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(renderer)!;
                    deviceInterlock = (bool)core.GetType().GetField("PixelInterlock")!.GetValue(core)!;
                    renderer.Dispose();
                }
            }

            string last = Directory.GetFiles(frames, "frame_*.png").Order().Last();
            return new Result(Pixels(last), interlockDraws, deviceInterlock, traceText);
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

    private static byte[] Pixels(string path)
    {
        using var bitmap = SkiaSharp.SKBitmap.Decode(path);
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

    /// <summary>One scene with a depth surface: the two walls (depth write, ALWAYS), then the clouds over the whole
    /// surface behind them (<paramref name="cloudDepthFunc"/>, depth write off unless <paramref name="cloudDepthWrite"/>),
    /// optionally a plain probe over the whole surface behind both (LESS, no depth write), and a present.</summary>
    private static void RenderScene(HleHarness harness, RendererTextureTests.Workload workload, Clouds clouds, uint cloudDepthFunc, bool cloudDepthWrite, bool probe)
    {
        Gxm gxm = harness.Module<Gxm>();
        uint depthData = harness.Alloc(W * H * 4);
        uint stencilData = harness.Alloc(W * H);
        uint depthSurface = harness.Alloc(0x20);
        Assert.Equal(0, Call(gxm, "sceGxmDepthStencilSurfaceInit", depthSurface, S8D24, 0u, (uint)W, depthData, stencilData));
        (uint wallVertices, uint wallIndices) = Walls(harness);
        uint cloudVertices = FullTriangle(harness, CloudZ);
        uint probeVertices = FullTriangle(harness, ProbeZ);

        uint wallTexture = workload.Textures[workload.TextureFormats.IndexOf(TexBase.U8U8U8U8)];
        uint cloudTexture = OtherTexture(workload);

        Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, workload.Color, depthSurface));
        Invoke(gxm, "sceGxmSetVertexProgram", workload.Ctx, workload.Vp);
        Invoke(gxm, "sceGxmSetCullMode", workload.Ctx, 0u);
        Invoke(gxm, "sceGxmSetFragmentProgram", workload.Ctx, workload.Fp);
        Invoke(gxm, "sceGxmSetFrontDepthFunc", workload.Ctx, DepthAlways);
        Invoke(gxm, "sceGxmSetFrontDepthWriteEnable", workload.Ctx, 0u);
        Assert.Equal(0, Call(gxm, "sceGxmSetVertexStream", workload.Ctx, 0u, wallVertices));
        Assert.Equal(0, Call(gxm, "sceGxmSetFragmentTexture", workload.Ctx, 3u, wallTexture));
        Assert.Equal(0, Call(gxm, "sceGxmDraw", workload.Ctx, 0u, 0u, wallIndices, 12u));

        if (clouds != Clouds.None)
        {
            Invoke(gxm, "sceGxmSetFragmentProgram", workload.Ctx, clouds == Clouds.Fetch ? workload.FpFetch : workload.Fp);
            Invoke(gxm, "sceGxmSetFrontDepthFunc", workload.Ctx, cloudDepthFunc);
            Invoke(gxm, "sceGxmSetFrontDepthWriteEnable", workload.Ctx, cloudDepthWrite ? 0u : DepthWriteDisabled);
            Assert.Equal(0, Call(gxm, "sceGxmSetVertexStream", workload.Ctx, 0u, cloudVertices));
            Assert.Equal(0, Call(gxm, "sceGxmSetFragmentTexture", workload.Ctx, 3u, cloudTexture));
            Assert.Equal(0, Call(gxm, "sceGxmDraw", workload.Ctx, 0u, 0u, workload.Idx, 3u));
        }

        if (probe)
        {
            Invoke(gxm, "sceGxmSetFragmentProgram", workload.Ctx, workload.Fp);
            Invoke(gxm, "sceGxmSetFrontDepthFunc", workload.Ctx, DepthLess);
            Invoke(gxm, "sceGxmSetFrontDepthWriteEnable", workload.Ctx, DepthWriteDisabled);
            Assert.Equal(0, Call(gxm, "sceGxmSetVertexStream", workload.Ctx, 0u, probeVertices));
            Assert.Equal(0, Call(gxm, "sceGxmSetFragmentTexture", workload.Ctx, 3u, wallTexture));
            Assert.Equal(0, Call(gxm, "sceGxmDraw", workload.Ctx, 0u, 0u, workload.Idx, 3u));
        }

        Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
        harness.Emu.Gpu.Submit(new PresentCommand { Frame = new DisplayFrame(workload.Data, W, W, H, DisplayPixelFormat.A8B8G8R8) });
        Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
    }

    /// <summary>A triangle over the whole surface at clip-space depth <paramref name="z"/>.</summary>
    private static uint FullTriangle(HleHarness harness, float z)
    {
        uint vertices = harness.Alloc(48);
        float[] values = [-1, -1, z, 1, 3, -1, z, 1, -1, 3, z, 1];
        for (int i = 0; i < values.Length; i++)
        {
            GuestMemory.Write(vertices + (uint)i * 4, values[i]);
        }

        return vertices;
    }

    /// <summary>The walls: a strip down each side of the surface (x in [-1, -0.5] and [0.5, 1], pixels 0-15 and
    /// 48-63), two triangles each, at <see cref="WallZ"/>.</summary>
    private static (uint Vertices, uint Indices) Walls(HleHarness harness)
    {
        float[][] strips = [[-1f, -0.5f], [0.5f, 1f]];
        uint vertices = harness.Alloc(8 * 16);
        uint indices = harness.Alloc(12 * 2);
        int vertex = 0;
        int index = 0;
        foreach (float[] strip in strips)
        {
            int first = vertex;
            foreach ((float x, float y) in new[] { (strip[0], -1f), (strip[1], -1f), (strip[0], 1f), (strip[1], 1f) })
            {
                uint at = vertices + (uint)vertex * 16;
                GuestMemory.Write(at, x);
                GuestMemory.Write(at + 4, y);
                GuestMemory.Write(at + 8, WallZ);
                GuestMemory.Write(at + 12, 1f);
                vertex++;
            }

            foreach (int corner in new[] { 0, 1, 2, 2, 1, 3 })
            {
                GuestMemory.Write(indices + (uint)index * 2, (ushort)(first + corner));
                index++;
            }
        }

        return (vertices, indices);
    }

    /// <summary>A 2D texture of another format than U8U8U8U8, so the clouds' colour differs from the walls'.</summary>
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
}
