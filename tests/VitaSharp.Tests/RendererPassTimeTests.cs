using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Renderer.Vulkan;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// GPU time per rendering, summed per surface (VulkanRenderer.PassTime.cs): the "PERF gpu passes" line and the F8
/// report's "GPU time by surface". The PERF gpu line had the GPU time of whole command buffers only, so a GPU-bound
/// capture (Killzone Mercenary on a Mali-G57: 32 of 41 ms on the GPU) could not say which pass to attack first.
/// </summary>
[Collection("guest")]
public sealed class RendererPassTimeTests(GuestMemoryFixture fx)
{
    private const int W = 64, H = 64;
    private const int Scenes = 6;

    /// <summary>On the software device: every scene rendering is timed against its surface, the renderings' time is
    /// part of the command buffers' time (never more), and with the switch off no timestamp is written.</summary>
    [SoftwareVulkanTheory]
    [InlineData(null)]
    [InlineData("mali")]
    public void RenderingsAreTimedPerSurfaceAndAddUpToTheFrame(string? gpuProfile)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        (long queries, double gpuNs, double passNs, int surfaces, string? line, uint surface) = Run("passtime-on", gpuProfile, passTime: true);

        (long offQueries, _, double offPassNs, int offSurfaces, string? offLine, _) = Run("passtime-off", gpuProfile, passTime: false);
        Assert.Equal((0L, 0d, 0), (offQueries, offPassNs, offSurfaces));
        Assert.Null(offLine);
        if (gpuNs <= 0)
        {
            // The device measures no elapsed time (the Apple paravirtual GPU of the macOS CI runners through MoltenVK
            // gives no usable timestamps): the per-surface sums cannot be checked there; the switch contract above can.
            return;
        }

        Assert.True(queries >= 2 * Scenes, $"{queries} rendering timestamps for {Scenes} scenes");
        Assert.True(passNs > 0, "the renderings were timed at 0 ns");
        // the renderings run inside the command buffers the frame time spans (both on the same timestamp clock)
        Assert.True(passNs <= gpuNs * 1.001, $"renderings {passNs} ns are more than the command buffers' {gpuNs} ns");
        Assert.Equal(1, surfaces);
        Assert.NotNull(line);
        Assert.Contains($"costliest: 0x{surface:X8} {W}x{H} 1x ", line);
    }

    [Fact]
    public void ThePassLineSplitsTheFrameAndListsTheCostliestSurfacesFirst()
    {
        var entries = new List<VulkanRenderer.PassTimeEntry>
        {
            new(0x66272000, 384, 512, 1, VulkanRenderer.PassKind.Scene, 20e6, 140, 130, 140, 0, 0),
            new(0x65C78000, 960, 544, 4, VulkanRenderer.PassKind.Scene, 200e6, 10, 0, 10, 10, 0),
            new(0x65C78000, 960, 544, 4, VulkanRenderer.PassKind.Resolve, 10e6, 10, 0, 0, 0, 0),
            new(0, 240, 136, 1, VulkanRenderer.PassKind.FetchPass, 5e6, 10, 0, 10, 10, 10),
        };

        string line = VulkanRenderer.FormatPassTimes(10, 300e6, entries, 3);

        Assert.Equal("PERF gpu passes (10 presented frames): 30.00 ms GPU per frame = renderings 23.50 ms (78%, 17.0 per frame) + outside renderings 6.50 ms (3 renderings not timed); costliest: " +
            "0x65C78000 960x544 4x 20.00 ms/frame (1.0 renderings, 0.0 ended mid-scene; colour loads 1.0, depth loads 1.0, depth stores 0.0), " +
            "0x66272000 384x512 1x 2.00 ms/frame (14.0 renderings, 13.0 ended mid-scene; colour loads 14.0, depth loads 0.0, depth stores 0.0), " +
            "0x65C78000 960x544 4x resolve 1.00 ms/frame (1.0 renderings, 0.0 ended mid-scene; colour loads 0.0, depth loads 0.0, depth stores 0.0), " +
            "no colour 240x136 1x fetch pass 0.50 ms/frame (1.0 renderings, 0.0 ended mid-scene; colour loads 1.0, depth loads 1.0, depth stores 1.0)", line);
        Assert.Equal("PERF gpu passes (0 presented frames): 0.00 ms GPU per frame = renderings 0.00 ms (0%, 0.0 per frame) + outside renderings 0.00 ms; costliest: none",
            VulkanRenderer.FormatPassTimes(0, 0, [], 0));
    }

    [Fact]
    public void TheSwitchFollowsTheVariableElseTheBuild()
    {
        Assert.True(VulkanRenderer.PassTimeSwitch("1", developerBuild: false));
        Assert.False(VulkanRenderer.PassTimeSwitch(" 0 ", developerBuild: true));
        Assert.True(VulkanRenderer.PassTimeSwitch(null, developerBuild: true));
        Assert.False(VulkanRenderer.PassTimeSwitch(null, developerBuild: false));
        Assert.False(VulkanRenderer.PassTimeSwitch("yes", developerBuild: false));
    }

    /// <summary>The F8 report takes the last pass line and the last breaks of the recording's log.</summary>
    [Fact]
    public void TheCaptureReportGivesTheGpuTimeBySurfaceAndTheBreakCauses()
    {
        string dir = Path.Combine(Path.GetTempPath(), "vitasharp-passtime-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllLines(Path.Combine(dir, "log.txt"),
            [
                "[03:10:01.000] [Info ] [2] PERF gpu passes (300 presented frames): 31.00 ms GPU per frame = renderings 28.00 ms (90%, 24.0 per frame) + outside renderings 3.00 ms; costliest: old",
                "[03:10:01.000] [Info ] [2] PERF gpu: 32,099 ms GPU time per presented frame (8855 submits, 5,198 ms each), MSAA native: ...; mid-scene breaks: RenderTargetRegion 17220, BeginSingleFetchPass 2871; break causes: RenderTargetRegion own-drawn 17220; region copies reused 8616; scene-start mirrors kept 2208",
                "[03:10:11.000] [Info ] [2] PERF gpu passes (310 presented frames): 32.00 ms GPU per frame = renderings 29.00 ms (91%, 24.3 per frame) + outside renderings 3.00 ms; costliest: new",
            ]);

            List<string> lines = VitaSharp.Core.Capture.CaptureAnalyzer.GpuTimeLines(dir);

            Assert.Equal(4, lines.Count);
            Assert.StartsWith("GPU time by surface", lines[1]);
            Assert.Equal("  (310 presented frames): 32.00 ms GPU per frame = renderings 29.00 ms (91%, 24.3 per frame) + outside renderings 3.00 ms; costliest: new", lines[2]);
            Assert.Equal("  mid-scene breaks by caller (and why they could not be hoisted): RenderTargetRegion 17220, BeginSingleFetchPass 2871; break causes: RenderTargetRegion own-drawn 17220", lines[3]);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private (long Queries, double GpuNs, double PassNs, int Surfaces, string? Line, uint Surface) Run(string tag, string? gpuProfile, bool passTime)
    {
        VulkanRenderer renderer = new(new VulkanRendererOptions
        {
            VSync = false,
            AsyncShaders = false,
            AsyncPipelines = false,
            GpuProfile = gpuProfile,
            PassTime = passTime,
        });
        using HleHarness harness = new(fx, tag);
        try
        {
            harness.Emu.Gpu.Backend = renderer;
            RendererTextureTests.Workload workload = new(harness);
            uint surface = workload.Data;
            try
            {
                RenderScenes(harness, workload);
                harness.Emu.Gpu.WaitIdle();
            }
            finally
            {
                workload.Terminate();
            }

            harness.Emu.Gpu.WaitIdle();
            harness.Emu.Gpu.Backend = null;
            (double gpuNs, double passNs, int surfaces) = renderer.PassTimeTotals();
            long queries = renderer.PassQueriesWritten;
            string? line = renderer.Report()?.Split('\n').FirstOrDefault(l => l.StartsWith("PERF gpu passes", StringComparison.Ordinal));
            return (queries, gpuNs, passNs, surfaces, line, surface);
        }
        finally
        {
            harness.Emu.Gpu.WaitIdle();
            harness.Emu.Gpu.Backend = null;
            renderer.Dispose();
        }
    }

    /// <summary><see cref="Scenes"/> scenes of a few textured triangles over the whole surface, then a present and a finish.</summary>
    private static void RenderScenes(HleHarness harness, RendererTextureTests.Workload workload)
    {
        Gxm gxm = harness.Module<Gxm>();
        uint vertices = harness.Alloc(48);
        float[] values = [-1, -1, 0.5f, 1, 3, -1, 0.5f, 1, -1, 3, 0.5f, 1];
        for (int i = 0; i < values.Length; i++)
        {
            GuestMemory.Write(vertices + (uint)i * 4, values[i]);
        }

        uint texture = workload.Textures[workload.TextureFormats.IndexOf(TexBase.U8U8U8U8)];
        for (int scene = 0; scene < Scenes; scene++)
        {
            Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, workload.Color, 0u));
            for (int draw = 0; draw < 4; draw++)
            {
                Invoke(gxm, "sceGxmSetVertexProgram", workload.Ctx, workload.Vp);
                Invoke(gxm, "sceGxmSetFragmentProgram", workload.Ctx, workload.Fp);
                Assert.Equal(0, Call(gxm, "sceGxmSetVertexStream", workload.Ctx, 0u, vertices));
                Assert.Equal(0, Call(gxm, "sceGxmSetFragmentTexture", workload.Ctx, 3u, texture));
                Assert.Equal(0, Call(gxm, "sceGxmDraw", workload.Ctx, 0u, 0u, workload.Idx, 3u));
            }

            Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
        }

        harness.Emu.Gpu.Submit(new PresentCommand { Frame = new DisplayFrame(workload.Data, W, W, H, DisplayPixelFormat.A8B8G8R8) });
        Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
    }
}
