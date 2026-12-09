using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Renderer.Vulkan;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// Surfaces that two scenes see through the same memory (Metal Gear Solid HD Collection, the MGS3 plane intro), on the
/// software Vulkan device with the texture workload of <see cref="RendererTextureTests"/>:
/// <list type="bullet">
/// <item>a depth surface written by a one-sample scene and loaded by a 4X scene: the depth surface is sample-sized,
/// so the 4X scene's samples hold the one-sample scene's texels (the plane's monitor screen, drawn in the 4X effects
/// scene with a depth test, was drawn over the crew in front of it);</item>
/// <item>a colour surface replaced by a larger one at the same address: the new one starts with what the old one
/// rendered (the 1024x512 bloom atlas started from guest memory a frame or more old, and the old frames' effects
/// ghosted over the new picture).</item>
/// </list>
/// </summary>
[Collection("guest")]
public sealed class RendererSurfaceReuseTests(GuestMemoryFixture fx)
{
    private const int W = 64, H = 64;
    private const uint DepthLess = 0x00400000, DepthGreaterEqual = 0x01800000, DepthAlways = 0x01C00000;

    /// <summary>The last presented frame (RGB per pixel) after <paramref name="body"/> ran on a renderer with MSAA mode
    /// <paramref name="msaa"/> (GPU quirks forced by <paramref name="gpuQuirks"/>, as VITASHARP_GPU_QUIRKS) at internal
    /// resolution <paramref name="resScale"/> (a whole factor: the frame, dumped at that resolution, is read back one
    /// pixel per guest pixel).</summary>
    private byte[] Run(string tag, Action<HleHarness, RendererTextureTests.Workload> body, ushort multisample, uint scaleMode, string msaa = "native", string? gpuQuirks = null, int resScale = 1)
    {
        string frames = Path.Combine(Path.GetTempPath(), "vitasharp-reuse-" + Guid.NewGuid().ToString("N"));
        try
        {
            VulkanRenderer renderer = new(new VulkanRendererOptions
            {
                VSync = false,
                AsyncShaders = false,
                AsyncPipelines = false,
                Msaa = msaa,
                GpuQuirks = gpuQuirks,
                DumpFramesDir = frames,
                DumpEvery = 1,
                ResScale = resScale,
            });
            using (HleHarness harness = new(fx, tag))
            {
                try
                {
                    harness.Emu.Gpu.Backend = renderer;
                    RendererTextureTests.Workload workload = new(harness, multisample, scaleMode: scaleMode);
                    try
                    {
                        body(harness, workload);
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
                    renderer.Dispose();
                }
            }
            string last = Directory.GetFiles(frames, "frame_*.png").Order().Last();
            using var bitmap = SkiaSharp.SKBitmap.Decode(last);
            Assert.Equal((W * resScale, H * resScale), (bitmap.Width, bitmap.Height));
            byte[] image = new byte[W * H * 3];
            for (int y = 0; y < H; y++)
            {
                for (int x = 0; x < W; x++)
                {
                    SkiaSharp.SKColor pixel = bitmap.GetPixel(x * resScale + resScale / 2, y * resScale + resScale / 2);
                    image[(y * W + x) * 3] = pixel.Red;
                    image[(y * W + x) * 3 + 1] = pixel.Green;
                    image[(y * W + x) * 3 + 2] = pixel.Blue;
                }
            }
            return image;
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

    private static (byte, byte, byte) At(byte[] image, int x, int y) => (image[(y * W + x) * 3], image[(y * W + x) * 3 + 1], image[(y * W + x) * 3 + 2]);

    private static uint PatternTexel(uint i) => 0xFF000000u | (i * 2654435761u >> 8);

    private static (byte, byte, byte) Pattern(int x, int y, int stride)
    {
        uint p = PatternTexel((uint)(y * stride + x));
        return ((byte)p, (byte)(p >> 8), (byte)(p >> 16));
    }

    private static bool Near((byte, byte, byte) a, (byte, byte, byte) b) =>
        Math.Abs(a.Item1 - b.Item1) <= 2 && Math.Abs(a.Item2 - b.Item2) <= 2 && Math.Abs(a.Item3 - b.Item3) <= 2;

    /// <summary>The workload's RGBA8 texture on unit 3 and its programs, depth test <paramref name="func"/>.</summary>
    private static void Setup(Gxm gxm, RendererTextureTests.Workload workload, uint func, bool depthWrite)
    {
        Invoke(gxm, "sceGxmSetVertexProgram", workload.Ctx, workload.Vp);
        Invoke(gxm, "sceGxmSetFragmentProgram", workload.Ctx, workload.Fp);
        Invoke(gxm, "sceGxmSetFrontDepthFunc", workload.Ctx, func);
        Invoke(gxm, "sceGxmSetFrontDepthWriteEnable", workload.Ctx, depthWrite ? 0u : 0x00100000u);
        Invoke(gxm, "sceGxmSetCullMode", workload.Ctx, 0u);
        uint rgba = workload.Textures[workload.TextureFormats.IndexOf(TexBase.U8U8U8U8)];
        Assert.Equal(0, Call(gxm, "sceGxmSetFragmentTexture", workload.Ctx, 3u, rgba));
    }

    private static uint RenderTarget(HleHarness harness, Gxm gxm, int width, int height, ushort multisample)
    {
        uint renderTargetParams = harness.Alloc(0x14), outWord = harness.Word(0);
        GuestMemory.Write(renderTargetParams + 4, (ushort)width);
        GuestMemory.Write(renderTargetParams + 6, (ushort)height);
        GuestMemory.Write(renderTargetParams + 8, (ushort)1);
        GuestMemory.Write(renderTargetParams + 10, multisample);
        Assert.Equal(0, Call(gxm, "sceGxmCreateRenderTarget", renderTargetParams, new Ptr<uint>(outWord)));
        return GuestMemory.R32(outWord);
    }

    /// <summary>
    /// A one-sample scene larger than the 4X scene's sample-sized area (Metal Gear Solid 3 HD: 768x480 against the
    /// 4X 360x224 scene's 720x448 samples) writes the depth surface, and the 4X scene loads it and tests against it, in
    /// every MSAA emulation: real samples (packed), supersampled (one texel per sample, copied) and one sample
    /// (one texel per pixel, resampled). Without the resample the one-sample emulation copied the top-left quarter of
    /// the larger image and the supersampled one tested against zero, so LESS drew nothing and GREATER_EQUAL
    /// everything (the cockpit glass drawn over or hidden behind the wrong depth).
    /// Each case also runs as a tile-based GPU (TileBased forced on the software device: Apple, Adreno, Mali and
    /// PowerVR are tile-based), whose renderings begin only over the tiles the scene's draws can write: the supersampled
    /// scene's render area was trimmed in guest pixels instead of its 2x attachment pixels, so the samples past the
    /// first 96x96 of its 128x128 image were never drawn (the CI's MoltenVK run: 644 and 1,288 of 1,680 pixels).
    /// </summary>
    [SoftwareVulkanTheory]
    [InlineData("native", DepthLess, null)]
    [InlineData("native", DepthGreaterEqual, null)]
    [InlineData("ss", DepthLess, null)]
    [InlineData("ss", DepthGreaterEqual, null)]
    [InlineData("off", DepthLess, null)]
    [InlineData("off", DepthGreaterEqual, null)]
    [InlineData("native", DepthLess, "+TileBased")]
    [InlineData("native", DepthGreaterEqual, "+TileBased")]
    [InlineData("ss", DepthLess, "+TileBased")]
    [InlineData("ss", DepthGreaterEqual, "+TileBased")]
    [InlineData("off", DepthLess, "+TileBased")]
    [InlineData("off", DepthGreaterEqual, "+TileBased")]
    public void FourXSceneLoadsTheDepthAOneSampleSceneStored(string msaa, uint depthFunc, string? gpuQuirks)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        byte[] image = Run("vkreuse-depth", (harness, workload) =>
        {
            Gxm gxm = harness.Module<Gxm>();
            // the 4X scene's 64x64 downscaled surface holds a pattern; its depth surface is 128x128 samples, inside the
            // 160x128 one-sample scene that shares it (stride 160 samples)
            for (uint i = 0; i < W * H; i++)
            {
                GuestMemory.W32(workload.Data + i * 4, PatternTexel(i));
            }

            const int S = W * 2, Wide = S + 32;
            uint depth = harness.Alloc(0x20), depthData = harness.Alloc(Wide * S * 4);
            Assert.Equal(0, Call(gxm, "sceGxmDepthStencilSurfaceInit", depth, 0x00044000u, 0u, (uint)Wide, depthData, 0u));
            Invoke(gxm, "sceGxmDepthStencilSurfaceSetForceStoreMode", depth, 4u);

            // 1. a one-sample 160x128 scene: depth cleared to the background (1.0), texels 0-63 of each row drawn at 0.2
            uint rt1 = RenderTarget(harness, gxm, Wide, S, 0), color1 = harness.Alloc(0x40), data1 = harness.Alloc(Wide * S * 4);
            Assert.Equal(0, Call(gxm, "sceGxmColorSurfaceInit", color1, 0u, 0u, 0u, 0u, (uint)Wide, (uint)S, (uint)Wide, data1));
            uint quad = harness.Alloc(64), quadIdx = harness.Alloc(12);
            const float Edge = W * 2f / Wide - 1f; // clip-space x of texel 64
            float[] vertices = [-1, -1, -0.6f, 1, Edge, -1, -0.6f, 1, -1, 1, -0.6f, 1, Edge, 1, -0.6f, 1];
            for (int i = 0; i < vertices.Length; i++)
            {
                GuestMemory.Write(quad + (uint)i * 4, vertices[i]);
            }

            ushort[] indices = [0, 1, 2, 2, 1, 3];
            for (int i = 0; i < indices.Length; i++)
            {
                GuestMemory.Write(quadIdx + (uint)i * 2, indices[i]);
            }

            Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, rt1, 0u, 0u, 0u, color1, depth));
            Setup(gxm, workload, DepthAlways, depthWrite: true);
            Assert.Equal(0, Call(gxm, "sceGxmSetVertexStream", workload.Ctx, 0u, quad));
            Assert.Equal(0, Call(gxm, "sceGxmDraw", workload.Ctx, 0u, 0u, quadIdx, 6u));
            Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));

            // 2. the 4X scene loads that depth and draws the whole surface at 0.75: with LESS only the right half (1.0)
            // passes, with GREATER_EQUAL only the left half (0.2)
            Invoke(gxm, "sceGxmDepthStencilSurfaceSetForceLoadMode", depth, 2u);
            Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, workload.Color, depth));
            Setup(gxm, workload, depthFunc, depthWrite: false);
            Assert.Equal(0, Call(gxm, "sceGxmSetVertexStream", workload.Ctx, 0u, workload.Verts));
            Assert.Equal(0, Call(gxm, "sceGxmDraw", workload.Ctx, 0u, 0u, workload.Idx, 3u));
            Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
            harness.Emu.Gpu.Submit(new PresentCommand { Frame = new DisplayFrame(workload.Data, W, W, H, DisplayPixelFormat.A8B8G8R8) });
            Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
        }, multisample: 2, scaleMode: 1, msaa: msaa, gpuQuirks: gpuQuirks);

        bool lessPasses = depthFunc == DepthLess;
        int keptWhereFailing = 0, drawnWherePassing = 0, total = 0;
        for (int y = 2; y < H - 2; y++)
        {
            for (int x = 2; x < W / 2 - 2; x++)
            {
                total++;
                (int failX, int passX) = lessPasses ? (x, x + W / 2) : (x + W / 2, x);
                keptWhereFailing += Near(At(image, failX, y), Pattern(failX, y, W)) ? 1 : 0;
                drawnWherePassing += Near(At(image, passX, y), Pattern(passX, y, W)) ? 0 : 1;
            }
        }
        // the left half's samples hold 0.2 (texels 0-63 of each row of the depth), the right half's 1.0
        Assert.True(keptWhereFailing == total, $"MSAA {msaa}, GPU quirks {gpuQuirks ?? "of the device"}: {total - keptWhereFailing} of {total} pixels were drawn where the one-sample scene's depth fails the test");
        Assert.True(drawnWherePassing > total * 9 / 10, $"MSAA {msaa}, GPU quirks {gpuQuirks ?? "of the device"}: only {drawnWherePassing} of {total} pixels were drawn where the one-sample scene's depth passes the test: the 4X scene did not load it");
    }

    /// <summary>
    /// The other direction: a 4X scene that forces its depth store writes every sample to the sample-sized surface, and
    /// a one-sample scene that loads the surface tests against those samples, texel (x, y) = sample (x&amp;1, y&amp;1)
    /// of pixel (x/2, y/2). Without the resample the one-sample image kept its own (zeroed) depth.
    /// </summary>
    [SoftwareVulkanTheory]
    [InlineData(DepthLess, null)]
    [InlineData(DepthGreaterEqual, null)]
    [InlineData(DepthLess, "+TileBased")]
    [InlineData(DepthGreaterEqual, "+TileBased")]
    public void OneSampleSceneLoadsTheDepthAForceStored4XSceneStored(uint depthFunc, string? gpuQuirks)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        byte[] image = Run("vkreuse-depth-back", (harness, workload) =>
        {
            Gxm gxm = harness.Module<Gxm>();
            const int S = W * 2;
            uint depth = harness.Alloc(0x20), depthData = harness.Alloc(S * S * 4);
            Assert.Equal(0, Call(gxm, "sceGxmDepthStencilSurfaceInit", depth, 0x00044000u, 0u, (uint)S, depthData, 0u));
            Invoke(gxm, "sceGxmDepthStencilSurfaceSetForceStoreMode", depth, 4u);

            // 1. the 4X 64x64 scene: depth cleared to 1.0, pixels 0-15 of each row (samples 0-31) drawn at 0.2
            uint quad = harness.Alloc(64), quadIdx = harness.Alloc(12);
            float[] vertices = [-1, -1, -0.6f, 1, -0.5f, -1, -0.6f, 1, -1, 1, -0.6f, 1, -0.5f, 1, -0.6f, 1];
            for (int i = 0; i < vertices.Length; i++)
            {
                GuestMemory.Write(quad + (uint)i * 4, vertices[i]);
            }

            ushort[] indices = [0, 1, 2, 2, 1, 3];
            for (int i = 0; i < indices.Length; i++)
            {
                GuestMemory.Write(quadIdx + (uint)i * 2, indices[i]);
            }

            Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, workload.Color, depth));
            Setup(gxm, workload, DepthAlways, depthWrite: true);
            Assert.Equal(0, Call(gxm, "sceGxmSetVertexStream", workload.Ctx, 0u, quad));
            Assert.Equal(0, Call(gxm, "sceGxmDraw", workload.Ctx, 0u, 0u, quadIdx, 6u));
            Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));

            // 2. a one-sample 128x128 scene over the samples loads that depth and draws everything at 0.75; its
            // surface holds the pattern, and its top-left 64x64 (texels 0-31 at 0.2, 32-63 at 1.0) is presented
            uint rt1 = RenderTarget(harness, gxm, S, S, 0), color1 = harness.Alloc(0x40), data1 = harness.Alloc(S * S * 4);
            for (uint y = 0; y < S; y++)
            {
                for (uint x = 0; x < S; x++)
                {
                    GuestMemory.W32(data1 + (y * S + x) * 4, PatternTexel(y * W + x));
                }
            }

            Assert.Equal(0, Call(gxm, "sceGxmColorSurfaceInit", color1, 0u, 0u, 0u, 0u, (uint)S, (uint)S, (uint)S, data1));
            Invoke(gxm, "sceGxmDepthStencilSurfaceSetForceLoadMode", depth, 2u);
            Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, rt1, 0u, 0u, 0u, color1, depth));
            Setup(gxm, workload, depthFunc, depthWrite: false);
            Assert.Equal(0, Call(gxm, "sceGxmSetVertexStream", workload.Ctx, 0u, workload.Verts));
            Assert.Equal(0, Call(gxm, "sceGxmDraw", workload.Ctx, 0u, 0u, workload.Idx, 3u));
            Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
            harness.Emu.Gpu.Submit(new PresentCommand { Frame = new DisplayFrame(data1, S, W, H, DisplayPixelFormat.A8B8G8R8) });
            Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
        }, multisample: 2, scaleMode: 1, gpuQuirks: gpuQuirks);

        bool lessPasses = depthFunc == DepthLess;
        int keptWhereFailing = 0, drawnWherePassing = 0, total = 0;
        for (int y = 2; y < H - 2; y++)
        {
            for (int x = 2; x < W / 2 - 2; x++)
            {
                total++;
                (int failX, int passX) = lessPasses ? (x, x + W / 2) : (x + W / 2, x);
                keptWhereFailing += Near(At(image, failX, y), Pattern(failX, y, W)) ? 1 : 0;
                drawnWherePassing += Near(At(image, passX, y), Pattern(passX, y, W)) ? 0 : 1;
            }
        }
        Assert.True(keptWhereFailing == total, $"GPU quirks {gpuQuirks ?? "of the device"}: {total - keptWhereFailing} of {total} pixels were drawn where the 4X scene's stored samples fail the test");
        Assert.True(drawnWherePassing > total * 9 / 10, $"GPU quirks {gpuQuirks ?? "of the device"}: only {drawnWherePassing} of {total} pixels were drawn where the 4X scene's stored samples pass the test: the one-sample scene did not load them");
    }

    /// <summary>The sample mapping of each MSAA emulation's one-sample depth image (texels per surface sample).</summary>
    [Fact]
    public void DepthImagesMapTheSampleSizedSurfaceByEmulation()
    {
        Assert.Equal((1f, 1f), VulkanRenderer.DepthTexelsPerSample(0, false, false, false));
        Assert.Equal((1f, 1f), VulkanRenderer.DepthTexelsPerSample(2, true, false, false));
        Assert.Equal((1f, 1f), VulkanRenderer.DepthTexelsPerSample(2, false, false, true));
        Assert.Equal((1f, 1f), VulkanRenderer.DepthTexelsPerSample(2, false, true, false));
        Assert.Equal((2f, 1f), VulkanRenderer.DepthTexelsPerSample(1, false, true, false));
        Assert.Equal((0.5f, 0.5f), VulkanRenderer.DepthTexelsPerSample(2, false, false, false));
        Assert.Equal((1f, 0.5f), VulkanRenderer.DepthTexelsPerSample(1, false, false, false));
        // another mapping, or a multisampled image only when it stored its samples
        Assert.True(VulkanRenderer.DepthResamplable(0.5f, 0.5f, Silk.NET.Vulkan.SampleCountFlags.Count1Bit, false, 1f, 1f));
        Assert.False(VulkanRenderer.DepthResamplable(1f, 1f, Silk.NET.Vulkan.SampleCountFlags.Count1Bit, false, 1f, 1f));
        Assert.True(VulkanRenderer.DepthResamplable(1f, 1f, Silk.NET.Vulkan.SampleCountFlags.Count4Bit, true, 1f, 1f));
        Assert.False(VulkanRenderer.DepthResamplable(1f, 1f, Silk.NET.Vulkan.SampleCountFlags.Count4Bit, false, 1f, 1f));
    }

    [SoftwareVulkanFact]
    public void LargerSurfaceAtTheSameAddressStartsWithTheSmallerOnesRendering()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        byte[]? texelsDrawn = null;
        byte[] image = Run("vkreuse-color", (harness, workload) =>
        {
            Gxm gxm = harness.Module<Gxm>();
            for (uint i = 0; i < W * H; i++)
            {
                GuestMemory.W32(workload.Data + i * 4, PatternTexel(i));
            }

            // 1. a 32x32 surface over the first rows of the 64x64 one (same memory, same stride), drawn over entirely
            const int Half = W / 2;
            uint rtA = RenderTarget(harness, gxm, Half, Half, 0), colorA = harness.Alloc(0x40);
            Assert.Equal(0, Call(gxm, "sceGxmColorSurfaceInit", colorA, 0u, 0u, 0u, 0u, (uint)Half, (uint)Half, (uint)W, workload.Data));
            Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, rtA, 0u, 0u, 0u, colorA, 0u));
            Setup(gxm, workload, DepthAlways, depthWrite: false);
            Assert.Equal(0, Call(gxm, "sceGxmSetVertexStream", workload.Ctx, 0u, workload.Verts));
            Assert.Equal(0, Call(gxm, "sceGxmDraw", workload.Ctx, 0u, 0u, workload.Idx, 3u));
            Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
            // 2. at once the 64x64 surface at the same address: a scene without draws keeps what memory holds
            Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, workload.Color, 0u));
            Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
            harness.Emu.Gpu.Submit(new PresentCommand { Frame = new DisplayFrame(workload.Data, W, W, H, DisplayPixelFormat.A8B8G8R8) });
            Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
            // what the 32x32 scene stored, as the CPU sees it once the GPU is idle
            texelsDrawn = GuestMemory.ReadSpan(workload.Data, Half * W * 4).ToArray();
        }, multisample: 0, scaleMode: 0);

        // the 32x32 scene drew its texture over its whole surface: the 64x64 surface's top-left quarter shows it
        int same = 0, kept = 0, total = 0;
        for (int y = 2; y < H / 2 - 2; y++)
        {
            for (int x = 2; x < W / 2 - 2; x++)
            {
                total++;
                kept += Near(At(image, x, y), Pattern(x, y, W)) ? 1 : 0;
                uint memoryTexel = BitConverter.ToUInt32(texelsDrawn!, (y * W + x) * 4);
                same += Near(At(image, x, y), ((byte)memoryTexel, (byte)(memoryTexel >> 8), (byte)(memoryTexel >> 16))) ? 1 : 0;
            }
        }
        Assert.True(kept < total / 10, $"{kept} of {total} pixels of the 64x64 surface show guest memory from before the 32x32 scene");
        Assert.True(same > total * 9 / 10, $"only {same} of {total} pixels show the 32x32 scene's rendering");
        // the rest of the 64x64 surface keeps its memory
        Assert.True(Near(At(image, W - 3, H - 3), Pattern(W - 3, H - 3, W)), "the 64x64 surface lost its memory outside the 32x32 one");
    }
    /// <summary>A quad over guest columns [<paramref name="x0"/>, <paramref name="x1"/>) of the 64x64 surface at clip
    /// depth <paramref name="z"/>, drawn with the current state.</summary>
    private static void DrawColumns(HleHarness harness, Gxm gxm, RendererTextureTests.Workload workload, int x0, int x1, float z)
    {
        uint quad = harness.Alloc(64), quadIdx = harness.Alloc(12);
        float left = x0 * 2f / W - 1f, right = x1 * 2f / W - 1f;
        float[] vertices = [left, -1, z, 1, right, -1, z, 1, left, 1, z, 1, right, 1, z, 1];
        for (int i = 0; i < vertices.Length; i++)
        {
            GuestMemory.Write(quad + (uint)i * 4, vertices[i]);
        }

        ushort[] indices = [0, 1, 2, 2, 1, 3];
        for (int i = 0; i < indices.Length; i++)
        {
            GuestMemory.Write(quadIdx + (uint)i * 2, indices[i]);
        }

        Assert.Equal(0, Call(gxm, "sceGxmSetVertexStream", workload.Ctx, 0u, quad));
        Assert.Equal(0, Call(gxm, "sceGxmDraw", workload.Ctx, 0u, 0u, quadIdx, 6u));
    }

    /// <summary>
    /// A depth/stencil surface shared by colour scenes and a scene without a colour surface (a depth pre-pass, occlusion
    /// queries, a stencil mask) is one block of memory on the Vita: each scene loads what the one before it stored,
    /// whatever the internal resolution. A colour scene writes texels 0-15 of each row at 0.2, a colour-less scene
    /// loads that and writes texels 16-31 at 0.2, and a colour scene loads the result and draws the whole surface at
    /// 0.75: with LESS only the right half (1.0) passes, with GREATER_EQUAL only the left half. Above native scale the
    /// colour-less scene rendered into a native-size image of its own, so the colour scenes never saw its depth (and it
    /// never saw theirs): Assassin's Creed III Liberation clears depth and stencil in such a scene at the start of each
    /// frame, so at 2x its 3D scene loaded the stencil the HUD wrote the frame before, its geometry failed the stencil
    /// test under the HUD panels, and they blended over black. Also as a tile-based GPU (render-area trim).
    /// </summary>
    [SoftwareVulkanTheory]
    [InlineData(1, DepthLess, null)]
    [InlineData(1, DepthGreaterEqual, null)]
    [InlineData(2, DepthLess, null)]
    [InlineData(2, DepthGreaterEqual, null)]
    [InlineData(2, DepthLess, "+TileBased")]
    [InlineData(2, DepthGreaterEqual, "+TileBased")]
    [InlineData(3, DepthLess, null)]
    [InlineData(3, DepthGreaterEqual, "+TileBased")]
    public void SceneWithoutColourSharesTheDepthOfTheColourScenesAtEveryScale(int resScale, uint depthFunc, string? gpuQuirks)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        byte[] image = Run("vkreuse-colourless", (harness, workload) =>
        {
            Gxm gxm = harness.Module<Gxm>();
            for (uint i = 0; i < W * H; i++)
            {
                GuestMemory.W32(workload.Data + i * 4, PatternTexel(i));
            }

            uint depth = harness.Alloc(0x20), depthData = harness.Alloc(W * H * 4);
            Assert.Equal(0, Call(gxm, "sceGxmDepthStencilSurfaceInit", depth, 0x00044000u, 0u, (uint)W, depthData, 0u));
            Invoke(gxm, "sceGxmDepthStencilSurfaceSetForceStoreMode", depth, 4u);

            // 1. a colour scene (its own 64x64 surface): depth cleared to the background (1.0), texels 0-15 at 0.2
            uint colorA = harness.Alloc(0x40), dataA = harness.Alloc(W * H * 4);
            Assert.Equal(0, Call(gxm, "sceGxmColorSurfaceInit", colorA, 0u, 0u, 0u, 0u, (uint)W, (uint)H, (uint)W, dataA));
            Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, colorA, depth));
            Setup(gxm, workload, DepthAlways, depthWrite: true);
            DrawColumns(harness, gxm, workload, 0, W / 4, -0.6f);
            Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));

            // 2. a scene without a colour surface loads that depth and writes texels 16-31 at 0.2
            Invoke(gxm, "sceGxmDepthStencilSurfaceSetForceLoadMode", depth, 2u);
            Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, 0u, depth));
            Setup(gxm, workload, DepthAlways, depthWrite: true);
            DrawColumns(harness, gxm, workload, W / 4, W / 2, -0.6f);
            Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));

            // 3. the presented colour scene loads the depth and draws the whole surface at 0.75
            Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, workload.Color, depth));
            Setup(gxm, workload, depthFunc, depthWrite: false);
            Assert.Equal(0, Call(gxm, "sceGxmSetVertexStream", workload.Ctx, 0u, workload.Verts));
            Assert.Equal(0, Call(gxm, "sceGxmDraw", workload.Ctx, 0u, 0u, workload.Idx, 3u));
            Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
            harness.Emu.Gpu.Submit(new PresentCommand { Frame = new DisplayFrame(workload.Data, W, W, H, DisplayPixelFormat.A8B8G8R8) });
            Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
        }, multisample: 0, scaleMode: 0, gpuQuirks: gpuQuirks, resScale: resScale);

        bool lessPasses = depthFunc == DepthLess;
        int keptWhereFailing = 0, drawnWherePassing = 0, total = 0;
        for (int y = 2; y < H - 2; y++)
        {
            for (int x = 2; x < W / 2 - 2; x++)
            {
                total++;
                (int failX, int passX) = lessPasses ? (x, x + W / 2) : (x + W / 2, x);
                keptWhereFailing += Near(At(image, failX, y), Pattern(failX, y, W)) ? 1 : 0;
                drawnWherePassing += Near(At(image, passX, y), Pattern(passX, y, W)) ? 0 : 1;
            }
        }
        string setup = $"scale {resScale}x, GPU quirks {gpuQuirks ?? "of the device"}";
        Assert.True(keptWhereFailing == total, $"{setup}: {total - keptWhereFailing} of {total} pixels were drawn where the earlier scenes' depth (0.2) fails the test");
        Assert.True(drawnWherePassing > total * 9 / 10, $"{setup}: only {drawnWherePassing} of {total} pixels were drawn where the earlier scenes' depth (1.0) passes the test");
    }

    /// <summary>
    /// sceGxmBeginSceneEx loads the depth/stencil of one surface and stores it to another (libgxm, FW 3.74): the force
    /// load bit is the load surface's, the force store bit the store surface's. A scene writes texels 0-31 of each row
    /// of surface A at 0.2 (the rest is its background, 1.0); an Ex scene loads A (load bit on A only) and stores to B
    /// (store bit on B only, background 0.0), writing texels 32-47 at 0.2; a scene that loads B draws the whole surface
    /// at 0.75: with LESS only texels 48-63 pass, with GREATER_EQUAL only texels 0-47. The Ex scene took both bits from
    /// the store surface, so it cleared B to its background instead of loading A. Also as a tile-based GPU, which keeps
    /// a scene's depth past its end only when the scene stores it (the store surface's bit).
    /// </summary>
    [SoftwareVulkanTheory]
    [InlineData(DepthLess, null)]
    [InlineData(DepthGreaterEqual, null)]
    [InlineData(DepthLess, "+TileBased")]
    [InlineData(DepthGreaterEqual, "+TileBased")]
    public void SceneExLoadsTheLoadSurfaceAndStoresToTheStoreSurface(uint depthFunc, string? gpuQuirks)
    {
        const int Edge = W * 3 / 4;
        using IDisposable driver = SoftwareVulkan.Use();
        byte[] image = Run("vkreuse-scene-ex", (harness, workload) =>
        {
            Gxm gxm = harness.Module<Gxm>();
            for (uint i = 0; i < W * H; i++)
            {
                GuestMemory.W32(workload.Data + i * 4, PatternTexel(i));
            }

            uint loadSurface = harness.Alloc(0x20), loadData = harness.Alloc(W * H * 4);
            uint storeSurface = harness.Alloc(0x20), storeData = harness.Alloc(W * H * 4);
            Assert.Equal(0, Call(gxm, "sceGxmDepthStencilSurfaceInit", loadSurface, 0x00044000u, 0u, (uint)W, loadData, 0u));
            Assert.Equal(0, Call(gxm, "sceGxmDepthStencilSurfaceInit", storeSurface, 0x00044000u, 0u, (uint)W, storeData, 0u));
            Invoke(gxm, "sceGxmDepthStencilSurfaceSetBackgroundDepth", storeSurface, 0f);
            uint colorA = harness.Alloc(0x40), dataA = harness.Alloc(W * H * 4);
            Assert.Equal(0, Call(gxm, "sceGxmColorSurfaceInit", colorA, 0u, 0u, 0u, 0u, (uint)W, (uint)H, (uint)W, dataA));

            // 1. surface A: cleared to its background (1.0), texels 0-31 at 0.2, stored
            Invoke(gxm, "sceGxmDepthStencilSurfaceSetForceStoreMode", loadSurface, 4u);
            Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, colorA, loadSurface));
            Setup(gxm, workload, DepthAlways, depthWrite: true);
            DrawColumns(harness, gxm, workload, 0, W / 2, -0.6f);
            Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));

            // 2. the Ex scene: the load bit only on A, the store bit only on B; texels 32-47 at 0.2
            Invoke(gxm, "sceGxmDepthStencilSurfaceSetForceStoreMode", loadSurface, 0u);
            Invoke(gxm, "sceGxmDepthStencilSurfaceSetForceLoadMode", loadSurface, 2u);
            Invoke(gxm, "sceGxmDepthStencilSurfaceSetForceStoreMode", storeSurface, 4u);
            Assert.Equal(0, Call(gxm, "sceGxmBeginSceneEx", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, colorA, loadSurface, storeSurface));
            Setup(gxm, workload, DepthAlways, depthWrite: true);
            DrawColumns(harness, gxm, workload, W / 2, Edge, -0.6f);
            Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));

            // 3. the presented scene loads B and draws the whole surface at 0.75
            Invoke(gxm, "sceGxmDepthStencilSurfaceSetForceLoadMode", storeSurface, 2u);
            Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, workload.Color, storeSurface));
            Setup(gxm, workload, depthFunc, depthWrite: false);
            Assert.Equal(0, Call(gxm, "sceGxmSetVertexStream", workload.Ctx, 0u, workload.Verts));
            Assert.Equal(0, Call(gxm, "sceGxmDraw", workload.Ctx, 0u, 0u, workload.Idx, 3u));
            Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
            harness.Emu.Gpu.Submit(new PresentCommand { Frame = new DisplayFrame(workload.Data, W, W, H, DisplayPixelFormat.A8B8G8R8) });
            Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
        }, multisample: 0, scaleMode: 0, gpuQuirks: gpuQuirks);

        int keptWhereFailing = 0, failing = 0, drawnWherePassing = 0, passing = 0;
        for (int y = 2; y < H - 2; y++)
        {
            for (int x = 2; x < W - 2; x++)
            {
                if (Math.Abs(x - Edge) <= 2)
                {
                    continue;
                }

                bool passes = depthFunc == DepthLess ? x >= Edge : x < Edge;
                bool kept = Near(At(image, x, y), Pattern(x, y, W));
                if (passes)
                {
                    passing++;
                    drawnWherePassing += kept ? 0 : 1;
                }
                else
                {
                    failing++;
                    keptWhereFailing += kept ? 1 : 0;
                }
            }
        }
        string setup = $"GPU quirks {gpuQuirks ?? "of the device"}";
        Assert.True(keptWhereFailing == failing, $"{setup}: {failing - keptWhereFailing} of {failing} pixels were drawn where the loaded and stored depth (0.2) fails the test");
        Assert.True(drawnWherePassing > passing * 9 / 10, $"{setup}: only {drawnWherePassing} of {passing} pixels were drawn where the loaded depth (1.0) passes the test");
    }

    /// <summary>What the CPU writes into the 64x64 surface's memory between its two scenes.</summary>
    public enum CpuWriteCase
    {
        /// <summary>Nothing: the second scene keeps the first one's rendering.</summary>
        None,
        /// <summary>Every word of the surface.</summary>
        WholeSurface,
        /// <summary>Rows 32-63 (two of its whole pages and more): those rows come from memory, the rest keeps the rendering.</summary>
        BottomHalf,
        /// <summary>Only the memory right after the surface (its last page is shared with it): the surface is not touched.</summary>
        PastTheEnd,
    }

    private const uint CpuWord = 0xFF10C020;

    /// <summary>
    /// The Vita's GPU has no surface cache: a scene's tiles load what the colour surface's memory holds when it begins.
    /// The first scene draws the texture over the whole 64x64 surface (and is written back); the CPU then writes
    /// <paramref name="cpuWrite"/>; a second scene on the same surface draws nothing and stores what it loaded. The
    /// renderer kept the first rendering as the surface's image and the second scene stored it over what the CPU wrote
    /// (fila 0++g: the TestGame's ABGR surface created where the render-to-texture case's surface had been kept that
    /// older rendering in all 2,816 words outside its rectangle). The neighbours must not change: without a CPU write,
    /// or with one only next to the surface, the second scene keeps the rendering.
    /// </summary>
    [SoftwareVulkanTheory]
    [InlineData(CpuWriteCase.None)]
    [InlineData(CpuWriteCase.WholeSurface)]
    [InlineData(CpuWriteCase.BottomHalf)]
    [InlineData(CpuWriteCase.PastTheEnd)]
    public void SceneOnASurfaceLoadsWhatTheCpuWroteAfterTheGpu(CpuWriteCase cpuWrite)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        uint[]? rendered = null, stored = null;
        (int Reloads, int Kept) counts = (-1, -1);
        _ = Run("vkreuse-cpu", (harness, workload) =>
        {
            Gxm gxm = harness.Module<Gxm>();
            Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, workload.Color, 0u));
            Setup(gxm, workload, DepthAlways, depthWrite: false);
            Assert.Equal(0, Call(gxm, "sceGxmSetVertexStream", workload.Ctx, 0u, workload.Verts));
            Assert.Equal(0, Call(gxm, "sceGxmDraw", workload.Ctx, 0u, 0u, workload.Idx, 3u));
            Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
            Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
            rendered = ReadWords(workload.Data, W * H);
            WriteCpu(workload.Data, cpuWrite);
            Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, workload.Color, 0u));
            Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
            harness.Emu.Gpu.Submit(new PresentCommand { Frame = new DisplayFrame(workload.Data, W, W, H, DisplayPixelFormat.A8B8G8R8) });
            Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
            stored = ReadWords(workload.Data, W * H);
            harness.Emu.Gpu.WaitIdle();
            counts = ((VulkanRenderer)harness.Emu.Gpu.Backend!).CpuWriteCounts(workload.Data);
        }, multisample: 0, scaleMode: 0);

        Assert.NotEqual(CpuWord, rendered![0]); // the first scene drew the texture
        int wrong = 0, first = -1;
        for (int i = 0; i < W * H; i++)
        {
            bool fromCpu = cpuWrite == CpuWriteCase.WholeSurface || (cpuWrite == CpuWriteCase.BottomHalf && i >= W * H / 2);
            uint expected = fromCpu ? CpuWord : rendered[i];
            if (stored![i] != expected)
            {
                wrong++;
                first = first < 0 ? i : first;
            }
        }

        Assert.True(wrong == 0, $"{cpuWrite}: {wrong} of {W * H} words differ from what the second scene loads on the Vita (first at word {first}: {(first < 0 ? 0 : stored![first]):X8}, CPU {CpuWord:X8}, first rendering {(first < 0 ? 0 : rendered[first]):X8})");
        // F8 targets.txt: the reload is counted on the surface; no CPU write over it counts nothing
        int expectedReloads = cpuWrite is CpuWriteCase.WholeSurface or CpuWriteCase.BottomHalf ? 1 : 0;
        Assert.Equal((expectedReloads, 0), counts);
    }

    /// <summary>The F8 targets.txt note of a surface the CPU wrote after the GPU (nothing for one it never wrote).</summary>
    [Fact]
    public void TargetsTxtSaysHowOftenTheCpuWroteASurfaceAfterTheGpu()
    {
        Assert.Equal("", VulkanRenderer.CpuWriteNote(0, 0));
        Assert.Equal(" (memory written by the CPU after the GPU: reloaded 2x, kept 0x)", VulkanRenderer.CpuWriteNote(2, 0));
        Assert.Equal(" (memory written by the CPU after the GPU: reloaded 0x, kept 1x)", VulkanRenderer.CpuWriteNote(0, 1));
    }

    /// <summary>
    /// A smaller surface (64x48, same stride and format) created over the memory of the rendered 64x64 one after the CPU
    /// rewrote its first 48 rows starts from that memory, not from the older surface's pixels (the seed of
    /// <see cref="LargerSurfaceAtTheSameAddressStartsWithTheSmallerOnesRendering"/> is for memory nobody wrote since).
    /// The TestGame's 64x48 ABGR case returned the older rendering in every word outside its rectangle.
    /// </summary>
    [SoftwareVulkanFact]
    public void NewSurfaceOverMemoryTheCpuRewroteStartsFromTheMemory()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        const int Rows = 48;
        uint[]? stored = null;
        _ = Run("vkreuse-cpunew", (harness, workload) =>
        {
            Gxm gxm = harness.Module<Gxm>();
            Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, workload.Color, 0u));
            Setup(gxm, workload, DepthAlways, depthWrite: false);
            Assert.Equal(0, Call(gxm, "sceGxmSetVertexStream", workload.Ctx, 0u, workload.Verts));
            Assert.Equal(0, Call(gxm, "sceGxmDraw", workload.Ctx, 0u, 0u, workload.Idx, 3u));
            Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
            Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
            for (uint i = 0; i < W * Rows; i++)
            {
                GuestMemory.W32(workload.Data + i * 4, CpuWord);
            }

            uint rtSmall = RenderTarget(harness, gxm, W, Rows, 0), colorSmall = harness.Alloc(0x40);
            Assert.Equal(0, Call(gxm, "sceGxmColorSurfaceInit", colorSmall, 0u, 0u, 0u, 0u, (uint)W, (uint)Rows, (uint)W, workload.Data));
            Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, rtSmall, 0u, 0u, 0u, colorSmall, 0u));
            Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
            // a 64x64 frame of other memory (the 64x48 surface is not the size Run reads back)
            harness.Emu.Gpu.Submit(new PresentCommand { Frame = new DisplayFrame(harness.Alloc(W * H * 4), W, W, H, DisplayPixelFormat.A8B8G8R8) });
            Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
            stored = ReadWords(workload.Data, W * Rows);
        }, multisample: 0, scaleMode: 0);

        int wrong = 0;
        foreach (uint word in stored!)
        {
            wrong += word != CpuWord ? 1 : 0;
        }

        Assert.True(wrong == 0, $"{wrong} of {W * Rows} words of the new 64x48 surface are not what the CPU wrote (first {Array.Find(stored, word => word != CpuWord):X8})");
    }

    /// <summary>The decision itself: a write into every page reloads; a partial one only when memory holds the rest of
    /// the surface's pixels; the stamp is past both the scene's begin and the writeback's sweep.</summary>
    [Fact]
    public void CpuWriteReloadDecision()
    {
        Assert.False(VulkanRenderer.CpuWriteReplaces(CpuSurfaceWrite.None, pixelsInMemory: true));
        Assert.True(VulkanRenderer.CpuWriteReplaces(CpuSurfaceWrite.Whole, pixelsInMemory: false));
        Assert.True(VulkanRenderer.CpuWriteReplaces(CpuSurfaceWrite.Part, pixelsInMemory: true));
        Assert.False(VulkanRenderer.CpuWriteReplaces(CpuSurfaceWrite.Part, pixelsInMemory: false));
        Assert.Equal(7u, VulkanRenderer.CpuWriteStamp(7, 3));
        Assert.Equal(10u, VulkanRenderer.CpuWriteStamp(7, 9));
        Assert.Equal(1u, VulkanRenderer.CpuWriteStamp(0, 0));
        // 0x81000010, 16 KB: pages 0x81002000-0x81004000 (the first and the last, partial, are shared)
        Assert.Equal((0x81002000UL, 0x81004000UL), VulkanRenderer.OwnedPages(0x81000010, 0x4000));
        Assert.Equal((0x81001000UL, 0x81004000UL), VulkanRenderer.OwnedPages(0x81000000, 0x4000));
        (ulong start, ulong end) = VulkanRenderer.OwnedPages(0x81000010, 0x1000);
        Assert.True(end <= start, "a surface smaller than two pages owns none");
    }

    private static uint[] ReadWords(uint address, int count)
    {
        uint[] words = new uint[count];
        for (int i = 0; i < count; i++)
        {
            words[i] = GuestMemory.R32(address + (uint)i * 4);
        }

        return words;
    }

    private static void WriteCpu(uint data, CpuWriteCase cpuWrite)
    {
        (uint first, uint count) = cpuWrite switch
        {
            CpuWriteCase.WholeSurface => (0u, (uint)(W * H)),
            CpuWriteCase.BottomHalf => ((uint)(W * H / 2), (uint)(W * H / 2)),
            CpuWriteCase.PastTheEnd => ((uint)(W * H), 1024u),
            _ => (0u, 0u),
        };
        for (uint i = first; i < first + count; i++)
        {
            GuestMemory.W32(data + i * 4, CpuWord);
        }
    }
}
