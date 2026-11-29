using System.Runtime.CompilerServices;
using VitaSharp.Core.Util;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// Steady draws allocate nothing on the GPU worker: the same textured scene drawn frame after frame (after the frames
/// that built its shaders, pipelines and textures) adds nothing to the "GPU worker DrawCommand" site of the PERF
/// allocators line. A lambda in a draw-path method that captured its parameter or locals made C# allocate the closure
/// at the method's entry on every draw (the uniform chunk's frame hold: God of War ~10 KB per frame in gameplay; the
/// memory texture resolve ~5 KB; the fragment shader lookup ~1.6 KB, 29/11/2026).
/// </summary>
[Collection("guest")]
public sealed class RendererDrawAllocationTests(GuestMemoryFixture fx)
{
    private const int WarmFrames = 12, MeasuredFrames = 30;

    [SoftwareVulkanFact]
    public void SteadyDrawsAllocateNothingOnTheGpuWorker()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        using var h = new HleHarness(fx, "draw-alloc");
        StrongBox<long> drawSite = AllocLedger.Site("GPU worker DrawCommand");
        var renderer = new VulkanRenderer(FlashScene.Options());
        try
        {
            h.Emu.Gpu.Backend = renderer;
            var scene = new FlashScene(h);
            for (int i = 0; i < WarmFrames; i++)
            {
                scene.Frame();
            }

            h.Emu.Gpu.WaitIdle();
            long before = Interlocked.Read(ref drawSite.Value);
            for (int i = 0; i < MeasuredFrames; i++)
            {
                scene.Frame();
            }

            h.Emu.Gpu.WaitIdle();
            long allocated = Interlocked.Read(ref drawSite.Value) - before;
            Assert.True(allocated == 0, $"{MeasuredFrames} steady frames allocated {allocated} bytes executing their draws");
            scene.Workload.Terminate();
        }
        finally
        {
            h.Emu.Gpu.WaitIdle();
            h.Emu.Gpu.Backend = null;
            renderer.Dispose();
        }
    }
}
