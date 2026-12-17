using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Renderer.Vulkan;
using Xunit.Abstractions;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// F8 capture: primitives before/after clipping and fragments per scene (VulkanRenderer.ClipStats.cs) and the report's
/// "Clipping and fragments by scene" section with the fully clipped draws. On the B15 Zero Time Dilemma bug whole
/// draws vanished at the near plane and the capture had no line saying so.
/// </summary>
[Collection("guest")]
public sealed class RendererClipStatsTests(GuestMemoryFixture fx, ITestOutputHelper output)
{
    private const int W = 64, H = 64;

    /// <summary>
    /// A scene with a draw over the whole surface (partly outside it: clipped, not lost) and a draw entirely to the
    /// right of the view volume, then a scene with one more covering draw: the line counts three draws in two scenes,
    /// one with no fragment, and names the fully clipped one by present and draw id. Off, no query is written and no
    /// line is logged. A device without pipeline statistics queries (SwiftShader; run with VK_DRIVER_FILES set to
    /// lavapipe or a real GPU's manifest to count) gives the "not measured" line instead.
    /// </summary>
    [SoftwareVulkanFact]
    public void TheClipLineCountsTheScenesAndNamesTheFullyClippedDraw()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        (long offQueries, string? offLine, _, _) = Run("clipstats-off", clipStats: false);
        Assert.Equal(0L, offQueries);
        Assert.Null(offLine);

        (long queries, string? line, bool supported, uint surface) = Run("clipstats-on", clipStats: true);
        output.WriteLine(line ?? "(no line)");
        Assert.NotNull(line);
        if (!supported)
        {
            Assert.Equal(0L, queries);
            Assert.StartsWith("[clip] not measured: the GPU driver has no pipeline statistics queries", line);
            return;
        }

        Assert.Equal(3L, queries);
        Assert.StartsWith("[clip] presents #1-#1: 3 draws in 2 scenes measured; primitives in 3, ", line);
        Assert.Contains($"; draws with 0 fragments 1 (fully clipped 1: p1#2@0x{surface:X8}; 0 rasterized with no fragment); ", line);
        Assert.Contains($"by scene target: 0x{surface:X8} {W}x{H} 2 scenes 3 draws: in 3, ", line);
        Assert.Contains("0-fragment draws 1 (fully clipped 1)", line);
        Assert.DoesNotContain("fragments 0;", line);
    }

    [Fact]
    public void TheClipLineListsTheTargetsWithFullyClippedDrawsFirst()
    {
        var total = new VulkanRenderer.ClipCounts { Scenes = 3 };
        var menu = new VulkanRenderer.ClipCounts { Scenes = 2 };
        var shadow = new VulkanRenderer.ClipCounts { Scenes = 1 };
        menu.Add(2, 2, 4, 5000);
        menu.Add(2, 2, 0, 0);
        shadow.Add(100, 100, 90, 0);
        total.Add(2, 2, 4, 5000);
        total.Add(2, 2, 0, 0);
        total.Add(100, 100, 90, 0);
        var scenes = new List<(uint, uint, uint, VulkanRenderer.ClipCounts)>
        {
            (0x81000000, 256, 256, shadow),
            (0x82000000, 960, 544, menu),
        };

        string line = VulkanRenderer.FormatClipLine(11, 70, total, scenes, [(12, 7, 0x82000000)], unmeasured: 4);

        Assert.Equal("[clip] presents #11-#70: 3 draws in 3 scenes measured (4 not measured); primitives in 104, into clipping 104, out of clipping 94, fragments 5000; "
            + "draws with 0 fragments 2 (fully clipped 1: p12#7@0x82000000; 1 rasterized with no fragment); by scene target: "
            + "0x82000000 960x544 2 scenes 2 draws: in 4, clipping 4 -> 4, fragments 5000, 0-fragment draws 1 (fully clipped 1), "
            + "0x81000000 256x256 1 scenes 1 draws: in 100, clipping 100 -> 90, fragments 0, 0-fragment draws 1 (fully clipped 0)", line);
    }

    /// <summary>The draws whose fragment program writes its own depth (DEPTHF) and how many of them clamp depth instead
    /// of clipping at the near plane, in total and per scene target (Zero Time Dilemma on Mali: its DEPTHF rooms were
    /// drawn unclamped and clipped away); a window without such draws keeps the line as it was.</summary>
    [Fact]
    public void TheClipLineCountsTheDepthWritingDrawsAndTheClampedOnes()
    {
        var total = new VulkanRenderer.ClipCounts { Scenes = 2 };
        var room = new VulkanRenderer.ClipCounts { Scenes = 1 };
        var menu = new VulkanRenderer.ClipCounts { Scenes = 1 };
        room.Add(2, 2, 2, 4000);
        room.AddDepthDraw(clamped: true);
        room.Add(2, 2, 0, 0);
        room.AddDepthDraw(clamped: false);
        menu.Add(2, 2, 2, 100);
        total.Add(2, 2, 2, 4000);
        total.AddDepthDraw(clamped: true);
        total.Add(2, 2, 0, 0);
        total.AddDepthDraw(clamped: false);
        total.Add(2, 2, 2, 100);
        var scenes = new List<(uint, uint, uint, VulkanRenderer.ClipCounts)>
        {
            (0x81000000, 960, 544, room),
            (0x82000000, 960, 544, menu),
        };

        string line = VulkanRenderer.FormatClipLine(1, 60, total, scenes, [(3, 2, 0x81000000)], unmeasured: 0);

        Assert.Equal("[clip] presents #1-#60: 3 draws in 2 scenes measured; primitives in 6, into clipping 6, out of clipping 4, fragments 4100; "
            + "draws with 0 fragments 1 (fully clipped 1: p3#2@0x81000000; 0 rasterized with no fragment); depthf draws 2 (clamped 1); by scene target: "
            + "0x81000000 960x544 1 scenes 2 draws: in 4, clipping 4 -> 2, fragments 4000, 0-fragment draws 1 (fully clipped 1), depthf draws 2 (clamped 1), "
            + "0x82000000 960x544 1 scenes 1 draws: in 2, clipping 2 -> 2, fragments 100, 0-fragment draws 0 (fully clipped 0)", line);
    }

    [Fact]
    public void TheStatisticsRunWhileTheDetailedLogIsOnUnlessTheOptionSaysOtherwise()
    {
        Assert.True(VulkanRenderer.ClipStatsActive(null, detailedLog: true));
        Assert.False(VulkanRenderer.ClipStatsActive(null, detailedLog: false));
        Assert.True(VulkanRenderer.ClipStatsActive(true, detailedLog: false));
        Assert.False(VulkanRenderer.ClipStatsActive(false, detailedLog: true));
    }

    /// <summary>The F8 report sums the fully clipped and the 0-fragment draws of every [clip] line into its alert and
    /// lists the lines; a driver without the queries gives its "not measured" line; a log without them, no section.</summary>
    [Fact]
    public void TheCaptureReportAlertsOnFullyClippedDraws()
    {
        string dir = Path.Combine(Path.GetTempPath(), "vitasharp-clipstats-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string log = Path.Combine(dir, "log.txt");
            File.WriteAllLines(log,
            [
                "[03:10:01.000] [Info ] [2] [clip] presents #1-#60: 10 draws in 2 scenes measured; primitives in 30, into clipping 30, out of clipping 20, fragments 900; draws with 0 fragments 3 (fully clipped 2: p5#3@0x81000000 p9#3@0x81000000; 1 rasterized with no fragment); by scene target: a",
                "[03:10:03.000] [Info ] [2] [clip] presents #61-#120: 10 draws in 2 scenes measured; primitives in 30, into clipping 30, out of clipping 29, fragments 900; draws with 0 fragments 1 (fully clipped 1: p70#3@0x81000000; 0 rasterized with no fragment); by scene target: b",
            ]);

            List<string> lines = VitaSharp.Core.Capture.CaptureAnalyzer.ClipLines(dir);

            Assert.Equal(5, lines.Count);
            Assert.StartsWith("Clipping and fragments by scene", lines[1]);
            Assert.StartsWith("  ALERT: 3 draws fully clipped (no primitive left after clipping", lines[2]);
            Assert.Contains(" and 1 more rasterized with no fragment, in 2 windows;", lines[2]);
            Assert.StartsWith("  presents #1-#60: ", lines[3]);
            Assert.EndsWith("by scene target: b", lines[4]);

            File.WriteAllLines(log, ["[03:10:01.000] [Info ] [2] [clip] not measured: the GPU driver has no pipeline statistics queries (pipelineStatisticsQuery), so ..."]);
            lines = VitaSharp.Core.Capture.CaptureAnalyzer.ClipLines(dir);
            Assert.Equal(3, lines.Count);
            Assert.StartsWith("  not measured: the GPU driver has no pipeline statistics queries", lines[2]);

            File.WriteAllLines(log, ["[03:10:01.000] [Info ] [2] PERF gpu: 30 ms"]);
            Assert.Empty(VitaSharp.Core.Capture.CaptureAnalyzer.ClipLines(dir));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private (long Queries, string? Line, bool Supported, uint Surface) Run(string tag, bool clipStats)
    {
        VulkanRenderer renderer = new(new VulkanRendererOptions
        {
            VSync = false,
            AsyncShaders = false,
            AsyncPipelines = false,
            ClipStats = clipStats,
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
            renderer.FlushClipStats();
            return (renderer.ClipQueriesWritten, renderer.LastClipLine, renderer.ClipStatsSupported, surface);
        }
        finally
        {
            harness.Emu.Gpu.WaitIdle();
            harness.Emu.Gpu.Backend = null;
            renderer.Dispose();
        }
    }

    /// <summary>Scene 1: a triangle over the whole surface (it reaches x = y = 3: partly outside, clipped but drawn)
    /// and one with every vertex at x &gt;= 2 (outside the view volume: fully clipped); scene 2: the covering triangle
    /// again. Then a present and a finish.</summary>
    private static void RenderScenes(HleHarness harness, RendererTextureTests.Workload workload)
    {
        Gxm gxm = harness.Module<Gxm>();
        uint covering = Vertices(harness, [-1, -1, 0.5f, 1, 3, -1, 0.5f, 1, -1, 3, 0.5f, 1]);
        uint outside = Vertices(harness, [2, -1, 0.5f, 1, 4, -1, 0.5f, 1, 2, 1, 0.5f, 1]);
        uint texture = workload.Textures[workload.TextureFormats.IndexOf(TexBase.U8U8U8U8)];
        void Draw(uint vertices)
        {
            Invoke(gxm, "sceGxmSetVertexProgram", workload.Ctx, workload.Vp);
            Invoke(gxm, "sceGxmSetFragmentProgram", workload.Ctx, workload.Fp);
            Assert.Equal(0, Call(gxm, "sceGxmSetVertexStream", workload.Ctx, 0u, vertices));
            Assert.Equal(0, Call(gxm, "sceGxmSetFragmentTexture", workload.Ctx, 3u, texture));
            Assert.Equal(0, Call(gxm, "sceGxmDraw", workload.Ctx, 0u, 0u, workload.Idx, 3u));
        }

        Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, workload.Color, 0u));
        Draw(covering);
        Draw(outside);
        Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
        Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, workload.Color, 0u));
        Draw(covering);
        Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
        harness.Emu.Gpu.Submit(new PresentCommand { Frame = new DisplayFrame(workload.Data, W, W, H, DisplayPixelFormat.A8B8G8R8) });
        Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
    }

    private static uint Vertices(HleHarness harness, float[] values)
    {
        uint vertices = harness.Alloc((uint)values.Length * 4);
        for (int i = 0; i < values.Length; i++)
        {
            GuestMemory.Write(vertices + (uint)i * 4, values[i]);
        }

        return vertices;
    }
}
