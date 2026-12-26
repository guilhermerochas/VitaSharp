using VitaSharp.Renderer.Vulkan;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// PERF worker draw body (VITASHARP_WORKER_PROF=1): the GPU worker's time per draw split by step, on the base of the
/// draws themselves (a line per presented frame mixed the 590-700 draws of a match frame with the menus' frames).
/// </summary>
public sealed class WorkerDrawBodyLineTests
{
    private const long TicksPerSecond = 1_000_000; // one tick = 1 us

    [Fact]
    public void EachStepIsItsTicksPerDrawAndOtherIsWhatNoStepCovers()
    {
        long[] ticks = new long[(int)VulkanRenderer.ProfPhase.Count];
        const long DrawCount = 100;
        ticks[(int)VulkanRenderer.ProfPhase.GeoMinMax] = 100;   // indices 1 + 1 us per draw
        ticks[(int)VulkanRenderer.ProfPhase.GeoIndex] = 100;
        ticks[(int)VulkanRenderer.ProfPhase.TexMemHash] = 300;  // textures 3 + 2 + 1 us per draw
        ticks[(int)VulkanRenderer.ProfPhase.TexMemCheck] = 200;
        ticks[(int)VulkanRenderer.ProfPhase.Texture] = 100;
        ticks[(int)VulkanRenderer.ProfPhase.TexAlloc] = 400;    // descriptors 4 + 1 us per draw
        ticks[(int)VulkanRenderer.ProfPhase.RecSets] = 100;
        ticks[(int)VulkanRenderer.ProfPhase.Shader] = 200;      // pipeline 2 + 1 us per draw
        ticks[(int)VulkanRenderer.ProfPhase.RecPipeline] = 100;
        ticks[(int)VulkanRenderer.ProfPhase.RecDraw] = 700;     // recording/driver 7 us per draw
        ticks[(int)VulkanRenderer.ProfPhase.Uniform] = 50;      // uniforms 0.5 us per draw
        ticks[(int)VulkanRenderer.ProfPhase.GeoStreams] = 150;  // geometry 1.5 us per draw
        ticks[(int)VulkanRenderer.ProfPhase.BsPoll] = 99_999;   // a BeginScene sub-phase: never a draw's
        long drawTicks = 3_000;                                 // 30 us per draw, 5 of it in no step

        string line = VulkanRenderer.WorkerDrawBodyLine(ticks, DrawCount, drawTicks, frames: 2, TicksPerSecond);

        Assert.Equal("PERF worker draw body (50 draws/frame, us per draw): total 30.00; indices 2.00, textures 6.00 (hash 3.00, dirty check 2.00), "
            + "descriptors 5.00, pipeline 3.00, recording/driver 7.00, uniforms 0.50, geometry 1.50, other 5.00", line);
    }

    [Fact]
    public void NoDrawsMeansNoDivision()
    {
        long[] ticks = new long[(int)VulkanRenderer.ProfPhase.Count];

        Assert.Equal("PERF worker draw body: no draws measured", VulkanRenderer.WorkerDrawBodyLine(ticks, 0, 0, 10, TicksPerSecond));
    }
}
