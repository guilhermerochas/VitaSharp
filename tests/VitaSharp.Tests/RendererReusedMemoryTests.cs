using VitaSharp.Core.Gpu;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Renderer.Vulkan;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// Memory a program stored to, freed, allocated again at the same address and written by the CPU while the GPU worker
/// is behind: on the Vita the GPU has no copy of memory, so a later scene reads what the new owner wrote. The renderer
/// keeps what programs stored in its CDRAM mirror (VulkanRenderer.Mapped.cs) until it sees a CPU write to the pages, and
/// a page remembers only its last write: one before the scene's end followed by one after it looked like no write for
/// that scene, and the freed buffer's contents were drawn. The worker is held by an event, so the order between the guest
/// and the worker is the same in every run.
/// </summary>
[Collection("guest")]
public sealed class RendererReusedMemoryTests(GuestMemoryFixture fx)
{
    private const int W = 64;
    private const int H = 64;
    private const int Pixels = W * H;
    private const uint BufferBytes = 0x40000; // above the mapped-slot threshold: read and written in place
    private const uint VertexBytes = 48;

    private static readonly (byte, byte, byte) s_stored = (0x00, 0x00, 0xE0);     // the float 7 a program stored at +0
    private static readonly (byte, byte, byte) s_firstOwner = (0x11, 0x11, 0x11);
    private static readonly (byte, byte, byte) s_newOwner = (0x22, 0x22, 0x22);
    private static readonly (byte, byte, byte) s_rewritten = (0x33, 0x33, 0x33);

    private sealed record Setup(HleHarness Harness, Gxm Gxm, RendererTextureTests.Workload Workload, uint Storing, uint Reading);

    /// <summary>The scene kicked with the new owner's data in the buffer never shows the freed buffer's, whatever the CPU
    /// writes after the kick; nor does the next one.</summary>
    [SoftwareVulkanTheory]
    [InlineData(MemoryRegion.User)]
    [InlineData(MemoryRegion.Cdram)]
    public void AReusedBufferIsReadAsItsNewOwnerWroteIt(MemoryRegion region)
    {
        List<byte[]> frames = Run($"reuse{region}", setup =>
        {
            uint buffer = fx.Memory.Alloc(BufferBytes, "first owner", region);
            GuestMemory.Fill(buffer, 0x11, BufferBytes);
            StoreAndWait(setup, buffer);
            using (Hold(setup))
            {
                fx.Memory.Free(buffer);
                Assert.Equal(buffer, fx.Memory.Alloc(BufferBytes, "new owner", region));
                GuestMemory.Fill(buffer, 0x22, BufferBytes);
                Kick(setup, setup.Reading, buffer, setup.Workload.Verts);
                GuestMemory.Fill(buffer, 0x33, BufferBytes);
                Kick(setup, setup.Reading, buffer, setup.Workload.Verts);
            }

            setup.Harness.Emu.Gpu.WaitIdle();
            fx.Memory.Free(buffer);
        });

        Assert.Equal(3, frames.Count);
        Assert.Equal(Pixels, Matching(frames[0], s_stored));
        int stale = Matching(frames[1], s_stored);
        int current = Matching(frames[1], s_newOwner) + Matching(frames[1], s_rewritten);
        Assert.True(current == Pixels, $"{region}: the first scene after the reuse read {stale} of {Pixels} pixels from the freed buffer and {current} from the new one");
        Assert.Equal(Pixels, Matching(frames[2], s_rewritten));
    }

    /// <summary>The same for a vertex stream: the triangle of the new owner covers the picture.</summary>
    [SoftwareVulkanTheory]
    [InlineData(MemoryRegion.User)]
    [InlineData(MemoryRegion.Cdram)]
    public void AReusedVertexBufferDrawsItsNewOwnersVertices(MemoryRegion region)
    {
        List<byte[]> frames = Run($"reusevertices{region}", setup =>
        {
            uint colour = fx.Memory.Alloc(BufferBytes, "colour", MemoryRegion.User);
            GuestMemory.Fill(colour, 0x22, BufferBytes);
            uint buffer = fx.Memory.Alloc(BufferBytes, "first owner", region);
            GuestMemory.Fill(buffer, 0x11, BufferBytes);
            StoreAndWait(setup, buffer);
            using (Hold(setup))
            {
                fx.Memory.Free(buffer);
                Assert.Equal(buffer, fx.Memory.Alloc(BufferBytes, "new owner", region));
                GuestMemory.Copy(buffer, setup.Workload.Verts, VertexBytes);
                Kick(setup, setup.Reading, colour, buffer);
                GuestMemory.Copy(buffer, setup.Workload.Verts, VertexBytes); // the same vertices: only the page's version moves
                Kick(setup, setup.Reading, colour, buffer);
            }

            setup.Harness.Emu.Gpu.WaitIdle();
            fx.Memory.Free(buffer);
            fx.Memory.Free(colour);
        });

        Assert.Equal(3, frames.Count);
        Assert.True(Matching(frames[1], s_newOwner) == Pixels, $"{region}: the new owner's triangle covers {Matching(frames[1], s_newOwner)} of {Pixels} pixels in the first scene after the reuse");
        Assert.Equal(Pixels, Matching(frames[2], s_newOwner));
    }

    /// <summary>A scene kicked before the memory was freed comes before the free: it reads what the program stored.</summary>
    [SoftwareVulkanTheory]
    [InlineData(MemoryRegion.User)]
    [InlineData(MemoryRegion.Cdram)]
    public void ASceneInFlightAtTheFreeReadsTheStores(MemoryRegion region)
    {
        List<byte[]> frames = Run($"reuseinflight{region}", setup =>
        {
            uint buffer = fx.Memory.Alloc(BufferBytes, "first owner", region);
            GuestMemory.Fill(buffer, 0x11, BufferBytes);
            StoreAndWait(setup, buffer);
            using (Hold(setup))
            {
                Kick(setup, setup.Reading, buffer, setup.Workload.Verts);
                fx.Memory.Free(buffer);
                Assert.Equal(buffer, fx.Memory.Alloc(BufferBytes, "new owner", region));
                GuestMemory.Fill(buffer, 0x33, BufferBytes);
                Kick(setup, setup.Reading, buffer, setup.Workload.Verts);
            }

            setup.Harness.Emu.Gpu.WaitIdle();
            fx.Memory.Free(buffer);
        });

        Assert.Equal(3, frames.Count);
        Assert.Equal(Pixels, Matching(frames[1], s_stored));
        Assert.Equal(Pixels, Matching(frames[2], s_rewritten));
    }

    /// <summary>Freeing other memory, next to the buffer included, leaves what a program stored where later scenes read
    /// it; a program's stores after the reuse count again.</summary>
    [SoftwareVulkanTheory]
    [InlineData(MemoryRegion.User)]
    [InlineData(MemoryRegion.Cdram)]
    public void OnlyTheFreedMemoryLosesItsStores(MemoryRegion region)
    {
        List<byte[]> frames = Run($"reuseother{region}", setup =>
        {
            uint before = fx.Memory.Alloc(BufferBytes, "neighbour before", region);
            uint buffer = fx.Memory.Alloc(BufferBytes, "kept", region);
            uint after = fx.Memory.Alloc(BufferBytes, "neighbour after", region);
            GuestMemory.Fill(buffer, 0x11, BufferBytes);
            StoreAndWait(setup, buffer);
            fx.Memory.Free(before);
            fx.Memory.Free(after);
            Kick(setup, setup.Reading, buffer, setup.Workload.Verts);
            setup.Harness.Emu.Gpu.WaitIdle();

            fx.Memory.Free(buffer);
            uint again = fx.Memory.Alloc(BufferBytes, "again", region);
            GuestMemory.Fill(again, 0x11, BufferBytes);
            Kick(setup, setup.Reading, again, setup.Workload.Verts);
            setup.Harness.Emu.Gpu.WaitIdle();
            StoreAndWait(setup, again);
            Kick(setup, setup.Reading, again, setup.Workload.Verts);
            setup.Harness.Emu.Gpu.WaitIdle();
            fx.Memory.Free(again);
        });

        Assert.Equal(5, frames.Count);
        Assert.Equal(Pixels, Matching(frames[1], s_stored));
        Assert.Equal(Pixels, Matching(frames[2], s_firstOwner));
        Assert.Equal(Pixels, Matching(frames[3], s_stored));
        Assert.Equal(Pixels, Matching(frames[4], s_stored));
    }

    /// <summary>Video memory that held a colour surface, freed and reused as a buffer a program reads in place: the
    /// buffer, not the picture rendered there.</summary>
    [SoftwareVulkanFact]
    public void AFreedColourSurfacesMemoryIsItsNewOwners()
    {
        List<byte[]> frames = Run("reusesurface", setup =>
        {
            uint colour = fx.Memory.Alloc(BufferBytes, "colour", MemoryRegion.User);
            GuestMemory.Fill(colour, 0x11, BufferBytes);
            uint memory = fx.Memory.Alloc(BufferBytes, "surface", MemoryRegion.Cdram);
            uint surface = setup.Harness.Alloc(0x40);
            Assert.Equal(0, Call(setup.Gxm, "sceGxmColorSurfaceInit", surface, 0u, 0u, 0u, 0u, (uint)W, (uint)H, (uint)W, memory));
            Assert.Equal(0, Call(setup.Gxm, "sceGxmBeginScene", setup.Workload.Ctx, 0u, setup.Workload.Rt, 0u, 0u, 0u, surface, 0u));
            Draw(setup, setup.Reading, colour, setup.Workload.Verts);
            Assert.Equal(0, Call(setup.Gxm, "sceGxmEndScene", setup.Workload.Ctx, 0u, 0u));
            Kick(setup, setup.Reading, memory, setup.Workload.Verts); // the picture rendered there
            setup.Harness.Emu.Gpu.WaitIdle();

            fx.Memory.Free(memory);
            Assert.Equal(memory, fx.Memory.Alloc(BufferBytes, "new owner", MemoryRegion.Cdram));
            GuestMemory.Fill(memory, 0x22, BufferBytes);
            Kick(setup, setup.Reading, memory, setup.Workload.Verts);
            setup.Harness.Emu.Gpu.WaitIdle();
            fx.Memory.Free(memory);
            fx.Memory.Free(colour);
        });

        Assert.Equal(2, frames.Count);
        Assert.Equal(Pixels, Matching(frames[0], s_firstOwner));
        Assert.True(Matching(frames[1], s_newOwner) == Pixels, $"{Matching(frames[1], s_firstOwner)} of {Pixels} pixels are the freed surface's, {Matching(frames[1], s_newOwner)} the new owner's");
    }

    /// <summary>The PERF gpu line (in the F8 capture's log) says what the mirror dropped for freed memory.</summary>
    [SoftwareVulkanFact]
    public void TheReportCountsWhatTheFreesDropped()
    {
        string report = "";
        Run("reusereport", setup =>
        {
            uint buffer = fx.Memory.Alloc(BufferBytes, "first owner", MemoryRegion.Cdram);
            StoreAndWait(setup, buffer);
            fx.Memory.Free(buffer);
            uint again = fx.Memory.Alloc(BufferBytes, "new owner", MemoryRegion.Cdram);
            Kick(setup, setup.Reading, again, setup.Workload.Verts);
            setup.Harness.Emu.Gpu.WaitIdle();
            fx.Memory.Free(again);
        }, renderer => report = ((IGpuBackend)renderer).Report() ?? "");

        Assert.Contains("freed memory: 1 blocks, 1 stored ranges, 0 stencil planes and 0 surfaces dropped from the mirror, 0 reads where a freed surface was, 0 frees missed", report, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ the scenes

    /// <summary>The GPU worker waits inside a command until this is disposed: the guest goes on, the worker does not.</summary>
    private sealed class WorkerHold : IDisposable
    {
        private readonly ManualResetEventSlim _released = new();
        private readonly ManualResetEventSlim _reached = new();

        public WorkerHold(GpuQueue queue)
        {
            queue.Submit(new CallbackCommand
            {
                Action = () =>
                {
                    _reached.Set();
                    _released.Wait();
                },
            });
            _reached.Wait();
        }

        public void Dispose() => _released.Set();
    }

    private static WorkerHold Hold(Setup setup) => new(setup.Harness.Emu.Gpu);

    /// <summary>A scene whose program stores into <paramref name="buffer"/>, then reads it, completed.</summary>
    private static void StoreAndWait(Setup setup, uint buffer)
    {
        Begin(setup);
        Draw(setup, setup.Storing, buffer, setup.Workload.Verts);
        Draw(setup, setup.Reading, buffer, setup.Workload.Verts);
        EndAndPresent(setup);
        Assert.Equal(0, Call(setup.Gxm, "sceGxmFinish", setup.Workload.Ctx));
        setup.Harness.Emu.Gpu.WaitIdle();
    }

    /// <summary>A scene with one draw and a present, without waiting for the worker.</summary>
    private static void Kick(Setup setup, uint program, uint buffer, uint vertices)
    {
        Begin(setup);
        Draw(setup, program, buffer, vertices);
        EndAndPresent(setup);
    }

    private static void Begin(Setup setup) =>
        Assert.Equal(0, Call(setup.Gxm, "sceGxmBeginScene", setup.Workload.Ctx, 0u, setup.Workload.Rt, 0u, 0u, 0u, setup.Workload.Color, 0u));

    private static void Draw(Setup setup, uint program, uint buffer, uint vertices)
    {
        uint context = setup.Workload.Ctx;
        Invoke(setup.Gxm, "sceGxmSetVertexProgram", context, setup.Workload.Vp);
        Invoke(setup.Gxm, "sceGxmSetFragmentProgram", context, program);
        Invoke(setup.Gxm, "sceGxmSetFrontDepthFunc", context, 0x00E00000u); // as the scenes of RendererMemoryStoreTests
        Invoke(setup.Gxm, "sceGxmSetCullMode", context, 0u);
        Assert.Equal(0, Call(setup.Gxm, "sceGxmSetVertexStream", context, 0u, vertices));
        Assert.Equal(0, Call(setup.Gxm, "sceGxmSetFragmentUniformBuffer", context, 0u, buffer));
        Assert.Equal(0, Call(setup.Gxm, "sceGxmDraw", context, 0u, 0u, setup.Workload.Idx, 3u));
    }

    private static void EndAndPresent(Setup setup)
    {
        Assert.Equal(0, Call(setup.Gxm, "sceGxmEndScene", setup.Workload.Ctx, 0u, 0u));
        setup.Harness.Emu.Gpu.Submit(new PresentCommand { Frame = new DisplayFrame(setup.Workload.Data, W, W, H, DisplayPixelFormat.A8B8G8R8) });
    }

    /// <summary>The RGB of every presented frame of <paramref name="scenes"/>.</summary>
    private List<byte[]> Run(string tag, Action<Setup> scenes, Action<VulkanRenderer>? inspect = null)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        string folder = Path.Combine(Path.GetTempPath(), "vitasharp-reuse-" + Guid.NewGuid().ToString("N"));
        try
        {
            VulkanRenderer renderer = new(new VulkanRendererOptions
            {
                VSync = false,
                AsyncShaders = false,
                AsyncPipelines = false,
                DumpFramesDir = folder,
                DumpEvery = 1,
            });
            using (HleHarness harness = new(fx, tag))
            {
                try
                {
                    harness.Emu.Gpu.Backend = renderer;
                    RendererTextureTests.Workload workload = new(harness);
                    try
                    {
                        uint storing = workload.CreateFragmentProgram(RendererMemoryStoreTests.StoringGxp(), 0);
                        uint reading = workload.CreateFragmentProgram(RendererMemoryStoreTests.ReadingGxp(0), 1 /* UCHAR4 */);
                        scenes(new Setup(harness, harness.Module<Gxm>(), workload, storing, reading));
                        Assert.Equal(0, Call(harness.Module<Gxm>(), "sceGxmFinish", workload.Ctx));
                        harness.Emu.Gpu.WaitIdle();
                        inspect?.Invoke(renderer);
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
                    renderer.Dispose();
                }
            }

            List<byte[]> frames = [];
            foreach (string file in Directory.GetFiles(folder, "frame_*.png").Order())
            {
                frames.Add(ReadRgb(file));
            }

            return frames;
        }
        finally
        {
            TempFolder.DeleteQuietly(folder);
        }
    }

    private static byte[] ReadRgb(string file)
    {
        using var bitmap = SkiaSharp.SKBitmap.Decode(file);
        byte[] rgb = new byte[Pixels * 3];
        for (int pixel = 0; pixel < Pixels; pixel++)
        {
            SkiaSharp.SKColor colour = bitmap.GetPixel(pixel % W, pixel / W);
            rgb[pixel * 3] = colour.Red;
            rgb[pixel * 3 + 1] = colour.Green;
            rgb[pixel * 3 + 2] = colour.Blue;
        }

        return rgb;
    }

    private static int Matching(byte[] rgb, (byte R, byte G, byte B) want)
    {
        int count = 0;
        for (int index = 0; index < rgb.Length; index += 3)
        {
            if ((rgb[index], rgb[index + 1], rgb[index + 2]) == want)
            {
                count++;
            }
        }

        return count;
    }
}
