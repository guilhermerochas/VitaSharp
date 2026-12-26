using VitaSharp.Core.Gpu;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Renderer.Vulkan;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The start of a GPU dump marks guest memory as written so the renderer reads it again into the dump. The memory of a
/// surface the GPU rendered is not part of that: the next scene took it for a write by the CPU and loaded the old
/// memory over the picture (Killzone Mercenary, the almost black frame in an F8 capture's contact sheet). A real write
/// by the CPU, before or during the recording, still reaches the picture.
/// </summary>
[Collection("guest")]
public sealed class RendererCaptureSurfaceTests(GuestMemoryFixture fx)
{
    private const uint SurfaceBytes = FlashScene.W * FlashScene.H * 4;

    public enum CpuWrite
    {
        None,
        BeforeTheRecording,
        DuringTheRecording,
    }

    [SoftwareVulkanTheory]
    [InlineData(CpuWrite.None)]
    [InlineData(CpuWrite.BeforeTheRecording)]
    [InlineData(CpuWrite.DuringTheRecording)]
    public void OnlyAWriteByTheCpuReplacesThePictureOfARecordedSurface(CpuWrite write)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        string folder = Path.Combine(Path.GetTempPath(), "vitasharp-surface-" + Guid.NewGuid().ToString("N"));
        string frames = Path.Combine(folder, "frames"), dump = Path.Combine(folder, "gpu.vsgd");
        Directory.CreateDirectory(folder);
        try
        {
            int reloads = Record(write, frames, dump);

            string last = Directory.GetFiles(frames, "frame_*.png").Order().Last();
            using var bitmap = SkiaSharp.SKBitmap.Decode(last);
            // away from the corner the recorded scenes draw: what the surface held when they began
            SkiaSharp.SKColor pixel = bitmap.GetPixel(40, 40);
            (byte, byte, byte) expected = write == CpuWrite.None ? ((byte)0, (byte)0, (byte)0xFF) : ((byte)0x40, (byte)0x40, (byte)0x40);
            Assert.Equal(expected, (pixel.Red, pixel.Green, pixel.Blue));
            Assert.Equal(write == CpuWrite.None ? 0 : 1, reloads);
        }
        finally
        {
            TempFolder.DeleteQuietly(folder);
        }
    }

    /// <summary>A blue picture, then a recording whose scenes draw only its corner; returns how often the surface was
    /// loaded from memory meanwhile.</summary>
    private int Record(CpuWrite write, string frames, string dump)
    {
        VulkanRenderer renderer = new(new VulkanRendererOptions
        {
            VSync = false,
            AsyncShaders = false,
            AsyncPipelines = false,
            DumpFramesDir = frames,
            DumpEvery = 1,
        });
        using HleHarness harness = new(fx, "capture-surface");
        try
        {
            harness.Emu.Gpu.Backend = renderer;
            FlashScene scene = new(harness);
            uint surface = scene.Workload.Data;
            for (int i = 0; i < 3; i++)
            {
                scene.Frame();
                Finish(harness, scene);
            }

            int before = renderer.CpuWriteCounts(surface).Reloads;
            if (write == CpuWrite.BeforeTheRecording)
            {
                GuestMemory.Span(surface, (int)SurfaceBytes).Fill(0x40);
            }

            using ManualResetEventSlim done = new();
            GpuDumpResult? result = null;
            var recorder = GpuDumpRecorder.Start(new GpuDumpOptions
            {
                Path = dump,
                Queue = harness.Emu.Gpu,
                Finished = finished =>
                {
                    result = finished;
                    done.Set();
                },
            });
            Assert.NotNull(recorder);
            harness.Emu.Gpu.Submit(scene.Present());
            harness.Emu.Gpu.WaitIdle();
            CornerFrame(harness, scene);
            CornerFrame(harness, scene);
            if (write == CpuWrite.DuringTheRecording)
            {
                GuestMemory.Span(surface, (int)SurfaceBytes).Fill(0x40);
            }

            CornerFrame(harness, scene);
            CornerFrame(harness, scene);
            int reloads = renderer.CpuWriteCounts(surface).Reloads - before;

            recorder.Stop();
            harness.Emu.Gpu.Submit(scene.Present());
            harness.Emu.Gpu.WaitIdle();
            Assert.True(done.Wait(30_000), "the dump was not finished");
            Assert.Null(result!.Error);
            // the capture stays complete: the pages left unmarked are in the dump all the same
            Assert.True(HoldsMemory(dump, (surface + 0xFFF) & ~0xFFFu), "the surface's memory is not in the dump");
            scene.Workload.Terminate();
            return reloads;
        }
        finally
        {
            harness.Emu.Gpu.WaitIdle();
            harness.Emu.Gpu.Backend = null;
            renderer.Dispose();
        }
    }

    private static void CornerFrame(HleHarness harness, FlashScene scene)
    {
        Gxm gxm = harness.Module<Gxm>();
        RendererTextureTests.Workload workload = scene.Workload;
        Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, workload.Color, 0u));
        Invoke(gxm, "sceGxmSetVertexProgram", workload.Ctx, workload.Vp);
        Invoke(gxm, "sceGxmSetFragmentProgram", workload.Ctx, workload.Fp);
        Invoke(gxm, "sceGxmSetFrontDepthFunc", workload.Ctx, FlashScene.DepthAlways);
        Assert.Equal(0, Call(gxm, "sceGxmSetVertexStream", workload.Ctx, 0u, scene.HudVerts));
        Assert.Equal(0, Call(gxm, "sceGxmSetFragmentTexture", workload.Ctx, 3u, scene.Red));
        Assert.Equal(0, Call(gxm, "sceGxmDraw", workload.Ctx, 0u, 0u, workload.Idx, 3u));
        Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
        harness.Emu.Gpu.Submit(scene.Present());
        Finish(harness, scene);
    }

    /// <summary>As a game does before it touches a surface: the GPU's own write to that memory has landed.</summary>
    private static void Finish(HleHarness harness, FlashScene scene)
    {
        Assert.Equal(0, Call(harness.Module<Gxm>(), "sceGxmFinish", scene.Workload.Ctx));
        harness.Emu.Gpu.WaitIdle();
    }

    private static bool HoldsMemory(string dump, uint address)
    {
        using GpuDumpReader reader = new(dump);
        while (reader.Next())
        {
            if (reader.Kind == GpuDumpRecord.Memory && reader.Address <= address && address < reader.Address + (ulong)reader.Data.Length)
            {
                return true;
            }
        }

        return false;
    }
}
