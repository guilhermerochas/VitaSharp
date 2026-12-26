using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Util;
using VitaSharp.Renderer.Vulkan;
using Xunit.Abstractions;

namespace VitaSharp.Tests;

/// <summary>
/// An F8 recording started over a scene already on the screen asks for no pipeline of that scene again. The z/w range
/// measurement (VulkanRenderer.ClipZw.cs) replaced the vertex shader of the measured draws, so each of their pipelines
/// was compiled again on the GPU thread: Killzone Mercenary stopped for 2075 ms on the first recorded frame (79
/// pipelines) and compiled 201 in 14 s. Software Vulkan device; every draw is measured (SwiftShader has no pipeline
/// statistics to name the fully clipped ones).
/// </summary>
[Collection("guest")]
public sealed class RendererCapturePipelineTests(GuestMemoryFixture fx, ITestOutputHelper output)
{
    [SoftwareVulkanFact]
    public void TheRecordingBuildsNoPipelineOfTheSceneOnTheGpuThread()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        VulkanRenderer renderer = new(new VulkanRendererOptions
        {
            VSync = false,
            AsyncShaders = false,
            AsyncPipelines = true,
            // the program-load workers sometimes built the scene's pipeline first, and the GPU thread then counted none
            CompileOnProgramLoad = false,
            ClipZwAllDraws = true,
        });
        using HleHarness harness = new(fx, "capture-pipelines");
        bool recording = false;
        try
        {
            harness.Emu.Gpu.Backend = renderer;
            RendererTextureTests.Workload workload = new(harness);
            try
            {
                Gxm gxm = harness.Module<Gxm>();
                uint texture = workload.Textures[workload.TextureFormats.IndexOf(TexBase.U8U8U8U8)];
                uint inside = RendererNearPlaneTests.Triangle(harness, 0.5f, [1, 1, 1]);
                void Frame()
                {
                    RendererNearPlaneTests.Scene(harness, workload, gxm, (workload.Fp, inside, texture));
                    harness.Emu.Gpu.WaitIdle();
                }

                Frame();
                Frame();
                int before = CriticalPath(renderer);
                Assert.True(before > 0, "the scene itself compiled its pipeline");

                DebugMode.CaptureStarted(); // as the F8 capture does
                recording = true;
                Frame();
                Frame();
                Frame();
                int during = CriticalPath(renderer) - before;
                output.WriteLine($"pipelines on the GPU thread: {before} before the recording, {during} because of it");
                Assert.Equal(0, during);

                // the measurement is not lost: once its own pipeline is ready the draws are measured (the time only
                // ends a run that would never measure)
                var limit = System.Diagnostics.Stopwatch.StartNew();
                while (renderer.ClipZwDrawsMeasured == 0 && limit.Elapsed < TimeSpan.FromMinutes(2))
                {
                    Frame();
                }

                Assert.True(renderer.ClipZwDrawsMeasured > 0, "no draw was measured");
                Assert.Equal(0, CriticalPath(renderer) - before);

                DebugMode.CaptureStopped();
                recording = false;
                Frame();
                output.WriteLine(renderer.LastClipZwLine ?? "(no line)");
                output.WriteLine(renderer.LastClipZwSummary ?? "(no summary)");
                Assert.Contains("z [0.5,0.5] w [1,1] z/w [0.5,0.5]", renderer.LastClipZwLine);
                // the report's line says what the recording built, and where
                Assert.Equal((1L, 0L), renderer.ClipZwPipelinesBuilt);
                Assert.StartsWith("[clip-zw] pipelines the recording itself built: 1 measuring pipelines", renderer.LastClipZwSummary);
                Assert.EndsWith("pipelines of the game built on the GPU thread meanwhile: 0", renderer.LastClipZwSummary);
                Assert.Equal(0, CriticalPath(renderer) - before);
            }
            finally
            {
                workload.Terminate();
            }
        }
        finally
        {
            if (recording)
            {
                DebugMode.CaptureStopped();
            }

            harness.Emu.Gpu.WaitIdle();
            harness.Emu.Gpu.Backend = null;
            renderer.Dispose();
        }
    }

    private static int CriticalPath(VulkanRenderer renderer) => renderer.PipelineStats.CriticalPath + renderer.PipelineStats.LinkedOnGpuThread;
}
