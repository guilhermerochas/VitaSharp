using System.Reflection;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Renderer.Vulkan;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// A depth/stencil surface whose memory a GPU transfer wrote is what the next SCE_GXM_DEPTH_STENCIL_FORCE_LOAD scene
/// reads, even when a scene without a store rendered that surface in between: on the Vita that scene's depth stays in
/// the tile buffer (VulkanRenderer.DepthMemory.cs). Assassin's Creed III Liberation copies a depth image over its depth
/// surface every frame, renders a depth-only occlusion pre-pass there without storing it, then force-loads the surface
/// for its G-buffer: loading the pre-pass's depth instead made a wall coplanar with an occluder z-fight and flicker.
/// </summary>
[Collection("guest")]
public sealed class RendererDepthMemoryTests(GuestMemoryFixture fx)
{
    private const int W = 64, H = 64;
    private const uint S8D24 = 0x01266000;          // SCE_GXM_DEPTH_STENCIL_FORMAT_S8D24
    private const uint Linear = 0x00000000;         // SCE_GXM_DEPTH_STENCIL_SURFACE_LINEAR
    private const uint Tiled = 0x00011000;          // SCE_GXM_DEPTH_STENCIL_SURFACE_TILED
    private const uint TransferLinear = 0x00000000; // SCE_GXM_TRANSFER_LINEAR
    private const uint TransferTiled = 0x00400000;  // SCE_GXM_TRANSFER_TILED
    private const uint Transfer32 = 0x00060000;     // a 32-bit transfer format
    private const uint DepthNever = 0x00000000;     // SCE_GXM_DEPTH_FUNC_NEVER
    private const uint DepthLessEqual = 0x00C00000; // SCE_GXM_DEPTH_FUNC_LESS_EQUAL
    private const uint DepthAlways = 0x01C00000;    // SCE_GXM_DEPTH_FUNC_ALWAYS
    private const uint Far = 0x00FFFFFF;            // S8D24: depth 1.0, stencil 0
    private const uint Near = 0x00200000;           // S8D24: depth 0.125, stencil 0

    /// <summary>
    /// The transfer fills the surface with far depth; a pre-pass (no load, no store) draws depth 0.25 over all of it;
    /// the force-loading scene draws depth 0.625 LESS_EQUAL. It loads the transferred far depth and passes everywhere
    /// (the frame equals the one drawn with ALWAYS); loading the pre-pass's depth failed everywhere (NEVER's frame).
    /// Linear and tiled surfaces, native and 2x internal resolution, tile-based and immediate renderers.
    /// </summary>
    [SoftwareVulkanTheory]
    [InlineData(Linear, 1f, "-TileBased", "desktop")]
    [InlineData(Tiled, 1f, "-TileBased", "desktop")]
    [InlineData(Linear, 2f, "-TileBased", "desktop")]
    [InlineData(Tiled, 2f, "+TileBased", null)]
    public void ForceLoadReadsTheDepthATransferWroteNotTheUnstoredPrePass(uint surfaceType, float scale, string? gpuQuirks, string? gpuProfile)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        Options options = new(surfaceType, scale, gpuQuirks, gpuProfile, HalfNear: false, StoreBetween: false);
        Result lessEqual = Run("depthmem-le", options, DepthLessEqual);
        Result always = Run("depthmem-always", options, DepthAlways);
        Result never = Run("depthmem-never", options, DepthNever);

        Assert.False(never.Image.SequenceEqual(always.Image), "the pre-pass and the loading scene draw the same colours: the case cannot tell them apart");
        Assert.True(lessEqual.Image.SequenceEqual(always.Image), "the LESS_EQUAL draw failed: the load saw the pre-pass's depth (0.25), not the transferred far depth");
        Assert.Equal(1L, lessEqual.MemoryLoads);
    }

    /// <summary>
    /// Memory that is not a clear: the left half far, the right half depth 0.125. The loading scene's LESS_EQUAL draw
    /// at 0.625 passes on the left half only (decoded and uploaded at the image's scale, not cleared).
    /// </summary>
    [SoftwareVulkanTheory]
    [InlineData(Linear, 1f)]
    [InlineData(Tiled, 1f)]
    [InlineData(Tiled, 2f)]
    public void ForceLoadUploadsTransferredDepthThatIsNotUniform(uint surfaceType, float scale)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        Options options = new(surfaceType, scale, "-TileBased", "desktop", HalfNear: true, StoreBetween: false);
        Result lessEqual = Run("depthmem-half", options, DepthLessEqual);
        Result always = Run("depthmem-half-always", options, DepthAlways);
        Result never = Run("depthmem-half-never", options, DepthNever);

        int width = lessEqual.Width;
        int height = lessEqual.Height;
        int mismatches = 0;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                byte[] expected = x < width / 2 ? always.Image : never.Image;
                int index = (y * width + x) * 3;
                if (lessEqual.Image[index] != expected[index] || lessEqual.Image[index + 1] != expected[index + 1] || lessEqual.Image[index + 2] != expected[index + 2])
                {
                    mismatches++;
                }
            }
        }

        Assert.Equal(0, mismatches);
        Assert.Equal((1L, 0L), (lessEqual.MemoryLoads, lessEqual.MemoryClears));
    }

    /// <summary>
    /// The neighbour: a scene that stores the surface after the transfer overwrites its memory, so the load reads
    /// that scene's depth (0.25) and the LESS_EQUAL draw at 0.625 fails, as with NEVER; nothing is loaded from memory.
    /// </summary>
    [SoftwareVulkanTheory]
    [InlineData(Linear, 1f)]
    [InlineData(Tiled, 2f)]
    public void AStoreAfterTheTransferIsWhatTheLoadReads(uint surfaceType, float scale)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        Options options = new(surfaceType, scale, "-TileBased", "desktop", HalfNear: false, StoreBetween: true);
        Result lessEqual = Run("depthmem-store-le", options, DepthLessEqual);
        Result never = Run("depthmem-store-never", options, DepthNever);

        Assert.True(lessEqual.Image.SequenceEqual(never.Image), "the LESS_EQUAL draw passed: the load read the transfer's far depth, not the later stored 0.25");
        Assert.Equal(0L, lessEqual.MemoryLoads);
    }

    /// <summary>The memory decode: S8D24 and D16, linear and tiled (32x32-sample tiles), and the uniform flag.</summary>
    [Fact]
    public void GuestDepthMemoryDecodes()
    {
        const uint Stride = 40;
        const uint Width = 36, Height = 34;
        byte[] linear = new byte[Stride * Height * 4];
        byte[] tiled = new byte[VulkanRenderer.GuestDepthSpanBytes(true, Stride, Height, 4)];
        for (uint y = 0; y < Height; y++)
        {
            for (uint x = 0; x < Width; x++)
            {
                uint word = ((x + y) & 0xFF) << 24 | (x * 1000 + y);
                BitConverter.TryWriteBytes(linear.AsSpan((int)((y * Stride + x) * 4)), word);
                BitConverter.TryWriteBytes(tiled.AsSpan((int)(TextureLayout.Tiled(x, y, Stride) * 4)), word);
            }
        }

        uint[] depth = new uint[Width * Height];
        byte[] stencil = new byte[Width * Height];
        foreach ((byte[] memory, bool isTiled) in new[] { (linear, false), (tiled, true) })
        {
            Assert.True(VulkanRenderer.DecodeGuestDepth(memory, VulkanRenderer.GuestDepthS8D24, isTiled, Stride, Width, Height, depth, stencil, out bool uniform));
            Assert.False(uniform);
            Assert.Equal(35u * 1000 + 33, depth[33 * Width + 35]);
            Assert.Equal((byte)(35 + 33), stencil[33 * Width + 35]);
            Assert.Equal(7u * 1000 + 2, depth[2 * Width + 7]);
        }

        byte[] clear = new byte[Stride * Height * 4];
        for (int i = 0; i < clear.Length; i += 4)
        {
            BitConverter.TryWriteBytes(clear.AsSpan(i), 0x05FFFFFFu);
        }

        Assert.True(VulkanRenderer.DecodeGuestDepth(clear, VulkanRenderer.GuestDepthS8D24, false, Stride, Width, Height, depth, stencil, out bool clearUniform));
        Assert.True(clearUniform);
        Assert.Equal((0xFFFFFFu, (byte)5), (depth[0], stencil[0]));

        byte[] d16 = new byte[Stride * Height * 2];
        BitConverter.TryWriteBytes(d16.AsSpan(2), (ushort)0xFFFF);
        Assert.True(VulkanRenderer.DecodeGuestDepth(d16, VulkanRenderer.GuestDepthD16, false, Stride, Width, Height, depth, stencil, out bool d16Uniform));
        Assert.False(d16Uniform);
        Assert.Equal((0u, 0xFFFFFFu), (depth[0], depth[1]));

        Assert.False(VulkanRenderer.DecodeGuestDepth(clear, 0x00044000, false, Stride, Width, Height, depth, stencil, out _));
        Assert.Equal(Stride * 3 * 4, VulkanRenderer.GuestDepthSpanBytes(false, Stride, 3, 4));
        Assert.Equal(2u * 2 * 1024 * 4, VulkanRenderer.GuestDepthSpanBytes(true, Stride, 33, 4));
    }

    private readonly record struct Options(uint SurfaceType, float Scale, string? GpuQuirks, string? GpuProfile, bool HalfNear, bool StoreBetween);

    private readonly record struct Result(byte[] Image, int Width, int Height, long MemoryLoads, long MemoryClears);

    private Result Run(string tag, Options options, uint loadingDepthFunc)
    {
        string frames = Path.Combine(Path.GetTempPath(), "vitasharp-depthmem-" + Guid.NewGuid().ToString("N"));
        try
        {
            VulkanRenderer renderer = new(new VulkanRendererOptions
            {
                VSync = false,
                AsyncShaders = false,
                AsyncPipelines = false,
                GpuQuirks = options.GpuQuirks,
                GpuProfile = options.GpuProfile,
                ResScale = options.Scale,
                DumpFramesDir = frames,
                DumpEvery = 1,
            });
            long memoryLoads, memoryClears;
            using (HleHarness harness = new(fx, tag))
            {
                try
                {
                    harness.Emu.Gpu.Backend = renderer;
                    RendererTextureTests.Workload workload = new(harness);
                    try
                    {
                        RenderScenes(harness, workload, options, loadingDepthFunc);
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
                    memoryLoads = (long)Field(renderer, "_statDepthMemoryLoads");
                    memoryClears = (long)Field(renderer, "_statDepthMemoryClears");
                    renderer.Dispose();
                }
            }

            string last = Directory.GetFiles(frames, "frame_*.png").Order().Last();
            using var bitmap = SkiaSharp.SKBitmap.Decode(last);
            byte[] image = new byte[bitmap.Width * bitmap.Height * 3];
            for (int y = 0; y < bitmap.Height; y++)
            {
                for (int x = 0; x < bitmap.Width; x++)
                {
                    SkiaSharp.SKColor pixel = bitmap.GetPixel(x, y);
                    int index = (y * bitmap.Width + x) * 3;
                    image[index] = pixel.Red;
                    image[index + 1] = pixel.Green;
                    image[index + 2] = pixel.Blue;
                }
            }

            return new Result(image, bitmap.Width, bitmap.Height, memoryLoads, memoryClears);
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

    private static object Field(VulkanRenderer renderer, string name) =>
        typeof(VulkanRenderer).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(renderer)!;

    private static void RenderScenes(HleHarness harness, RendererTextureTests.Workload workload, Options options, uint loadingDepthFunc)
    {
        Gxm gxm = harness.Module<Gxm>();
        uint depthData = harness.Alloc(W * H * 4);
        uint surface = harness.Alloc(0x20);
        Assert.Equal(0, Call(gxm, "sceGxmDepthStencilSurfaceInit", surface, S8D24, options.SurfaceType, (uint)W, depthData, 0u));
        uint prePassDepth = Triangle(harness, -0.5f), loadingDepth = Triangle(harness, 0.25f);
        uint first = workload.Textures[workload.TextureFormats.IndexOf(TexBase.U8U8U8U8)];
        uint second = OtherTexture(workload);

        // 0. a scene that knows the surface (as the game's previous frame): the renderer learns where it lies
        Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, workload.Color, surface));
        Draw(gxm, workload, prePassDepth, first, DepthAlways);
        Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));

        // 1. the transfer writes the surface's memory (far, or far | near by halves)
        uint source = harness.Alloc(W * H * 4);
        for (uint y = 0; y < H; y++)
        {
            for (uint x = 0; x < W; x++)
            {
                GuestMemory.W32(source + (y * W + x) * 4, options.HalfNear && x >= W / 2 ? Near : Far);
            }
        }

        uint destinationType = options.SurfaceType == Tiled ? TransferTiled : TransferLinear;
        Assert.Equal(0, Call(gxm, "sceGxmTransferCopy", (uint)W, (uint)H, 0u, 0u, 0u, Transfer32, TransferLinear, source, 0u, 0u, W * 4,
            Transfer32, destinationType, depthData, 0u, 0u, W * 4, 0u, 0u, 0u));

        if (options.StoreBetween)
        {
            // 2'. a scene that stores depth 0.25: memory holds it from here on
            Invoke(gxm, "sceGxmDepthStencilSurfaceSetForceStoreMode", surface, 4u);
            Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, workload.Color, surface));
            Draw(gxm, workload, prePassDepth, first, DepthAlways);
            Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
            Invoke(gxm, "sceGxmDepthStencilSurfaceSetForceStoreMode", surface, 0u);
        }
        else
        {
            // 2. the pre-pass: depth 0.25 everywhere, neither loaded nor stored
            Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, workload.Color, surface));
            Draw(gxm, workload, prePassDepth, first, DepthAlways);
            Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
        }

        // 3. the force-loading scene draws depth 0.625
        Invoke(gxm, "sceGxmDepthStencilSurfaceSetForceLoadMode", surface, 2u);
        Invoke(gxm, "sceGxmDepthStencilSurfaceSetForceStoreMode", surface, 4u);
        Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, workload.Color, surface));
        Draw(gxm, workload, loadingDepth, second, loadingDepthFunc);
        Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
        harness.Emu.Gpu.Submit(new PresentCommand { Frame = new DisplayFrame(workload.Data, W, W, H, DisplayPixelFormat.A8B8G8R8) });
        Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
    }

    /// <summary>A 2D texture of another format than U8U8U8U8, so the loading scene's colour differs from the pre-pass's.</summary>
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

    /// <summary>A triangle over the whole surface at clip-space depth <paramref name="z"/>.</summary>
    private static uint Triangle(HleHarness harness, float z)
    {
        uint vertices = harness.Alloc(48);
        float[] values = [-1, -1, z, 1, 3, -1, z, 1, -1, 3, z, 1];
        for (int i = 0; i < values.Length; i++)
        {
            GuestMemory.Write(vertices + (uint)i * 4, values[i]);
        }

        return vertices;
    }

    private static void Draw(Gxm gxm, RendererTextureTests.Workload workload, uint vertices, uint texture, uint depthFunc)
    {
        Invoke(gxm, "sceGxmSetVertexProgram", workload.Ctx, workload.Vp);
        Invoke(gxm, "sceGxmSetFragmentProgram", workload.Ctx, workload.Fp);
        Invoke(gxm, "sceGxmSetFrontDepthFunc", workload.Ctx, depthFunc);
        Invoke(gxm, "sceGxmSetCullMode", workload.Ctx, 0u);
        Assert.Equal(0, Call(gxm, "sceGxmSetVertexStream", workload.Ctx, 0u, vertices));
        Assert.Equal(0, Call(gxm, "sceGxmSetFragmentTexture", workload.Ctx, 3u, texture));
        Assert.Equal(0, Call(gxm, "sceGxmDraw", workload.Ctx, 0u, 0u, workload.Idx, 3u));
    }
}
