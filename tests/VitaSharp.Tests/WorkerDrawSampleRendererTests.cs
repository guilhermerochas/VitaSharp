using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// PERF worker draw body in every build (the user's APK included, no VITASHARP_WORKER_PROF): the Vulkan renderer on the
/// software device times one executed draw in 17 by step and its report (log summary, F8) has the line for the frames
/// since the previous report. The FIFA 13 match (GPU worker 21.5-23.6 ms a frame, ~700 draws) had no division of the
/// worker's draws in the user's log.
/// </summary>
[Collection("guest")]
public sealed class WorkerDrawSampleRendererTests(GuestMemoryFixture fx)
{
    private const string LineStart = "PERF worker draw body (GPU worker, last ";

    [SoftwareVulkanFact]
    public void TheDefaultReportHasTheSampledLineOfTheWorkersDraws()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        using var h = new HleHarness(fx, "worker-draw-sample");
        var renderer = new VulkanRenderer(new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false });
        try
        {
            h.Emu.Gpu.Backend = renderer;
            var workload = new RendererTextureTests.Workload(h);
            uint texels = h.Alloc(64 * 64 * 4), texture = h.Alloc(16);
            Assert.Equal(0, HleHarness.Call(h.Module<Gxm>(), "sceGxmTextureInitLinear", texture, texels, 0x0C000000u, 64u, 64u, 1u));
            GuestMemory.W32(texels, 0xFF00FF00u);

            // 34 frames of one draw each: draws 17 and 34 are timed
            Frames(workload, texture, 34, h);
            string first = Line(renderer.Report());
            Assert.Contains("timed 1 in 17, 1 draws/frame, us per draw): total ", first);
            Assert.Contains(", other ", first);
            Assert.Contains(" clock reads per timed draw", first);

            // the next report covers only the frames after the first one
            Frames(workload, texture, 17, h);
            Assert.StartsWith(LineStart + "17 frames, timed 1 in 17, 1 draws/frame, us per draw): total ", Line(renderer.Report()));
            workload.Terminate();
        }
        finally
        {
            h.Emu.Gpu.WaitIdle();
            h.Emu.Gpu.Backend = null;
            renderer.Dispose();
        }
    }

    /// <summary>VITASHARP_WORKER_DRAW_BODY=0 (the sampler off): no draw is timed and the report has no line; the frames
    /// still render (the draw path is the same).</summary>
    [SoftwareVulkanFact]
    public void OffTheReportHasNoLine()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        using var h = new HleHarness(fx, "worker-draw-sample-off");
        var renderer = new VulkanRenderer(new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false });
        try
        {
            Assert.True(renderer.DrawSampler.Enabled); // on by default
            renderer.DrawSampler.Enabled = false;
            h.Emu.Gpu.Backend = renderer;
            var workload = new RendererTextureTests.Workload(h);
            uint texels = h.Alloc(64 * 64 * 4), texture = h.Alloc(16);
            Assert.Equal(0, HleHarness.Call(h.Module<Gxm>(), "sceGxmTextureInitLinear", texture, texels, 0x0C000000u, 64u, 64u, 1u));
            Frames(workload, texture, 34, h);
            Assert.DoesNotContain("PERF worker draw body", renderer.Report());
            Assert.Null(renderer.DrawSampler.Line(34, 1));
            workload.Terminate();
        }
        finally
        {
            h.Emu.Gpu.WaitIdle();
            h.Emu.Gpu.Backend = null;
            renderer.Dispose();
        }
    }

    private static void Frames(RendererTextureTests.Workload workload, uint texture, int count, HleHarness h)
    {
        for (int i = 0; i < count; i++)
        {
            workload.RunWith(workload.Fp, texture);
            h.Emu.Gpu.WaitIdle();
        }
    }

    private static string Line(string? report)
    {
        string? line = (report ?? "").Split('\n').FirstOrDefault(l => l.StartsWith(LineStart, StringComparison.Ordinal));
        Assert.True(line != null, "no PERF worker draw body line in the report:\n" + report);
        return line;
    }
}
