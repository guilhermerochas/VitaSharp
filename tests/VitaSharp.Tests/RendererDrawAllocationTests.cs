using System.Runtime.CompilerServices;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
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
            long allocated = ThreadAllocations.OfAnotherThread(() =>
            {
                long before = Interlocked.Read(ref drawSite.Value);
                for (int i = 0; i < MeasuredFrames; i++)
                {
                    scene.Frame();
                }

                h.Emu.Gpu.WaitIdle();
                return Interlocked.Read(ref drawSite.Value) - before;
            });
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

    /// <summary>The memory pressure the renderer checks every 4 presents (to trim its caches) allocates nothing: it read the
    /// heaps into a new array each time, the 64 bytes per frame of the GPU worker's PresentCommand site.</summary>
    [SoftwareVulkanFact]
    public void ReadingTheDevicePressureAllocatesNothing()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        var core = new VkCore(null, false);
        try
        {
            core.DevicePressure(out _); // first call: JIT, out of the measured window
            long before = ThreadAllocations.Start();
            for (int i = 0; i < 16; i++)
            {
                core.DevicePressure(out _);
            }

            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.True(allocated == 0, $"16 device pressure reads allocated {allocated} bytes");
            Assert.Equal(core.Heaps().Length, core.MemoryHeapCount);
        }
        finally
        {
            core.Dispose();
        }
    }

    /// <summary>A frame's retirement gives its released images back to the image pool, and a later image takes a hole:
    /// neither allocates while a page has up to <see cref="ImageMemoryPool.FreeRangesReserved"/> free ranges. Each
    /// page's free list started empty and doubled as images left holes, so a loaded machine, whose frames retire later
    /// and hold more released images at once, reached a new high-water mark in the middle of a run: 176 or 272 bytes on
    /// the GPU worker inside a draw (the frame retirement of BeginFrameIfNeeded), the CI's intermittent failure of the
    /// steady-frame tests above.</summary>
    [SoftwareVulkanFact]
    public void ReleasingAndReusingPooledImageMemoryAllocatesNothing()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        var core = new VkCore(null, false);
        var pool = new ImageMemoryPool(core);
        try
        {
            var requirements = new Silk.NET.Vulkan.MemoryRequirements { Size = 64 << 10, Alignment = 256, MemoryTypeBits = uint.MaxValue };
            // every other image freed: a hole each, plus the page's free tail, so the page holds the reserved number of ranges
            const int Holes = ImageMemoryPool.FreeRangesReserved - 1;
            var images = new ImageMemoryPool.Allocation[2 * Holes];
            for (int i = 0; i < images.Length; i++)
            {
                images[i] = pool.Allocate(requirements, MemCat.Texture);
            }

            pool.Free(pool.Allocate(requirements, MemCat.Texture)); // first free: JIT, out of the measured window
            Assert.Equal(1, pool.PageCount);
            long before = ThreadAllocations.Start();
            for (int i = 0; i < images.Length; i += 2)
            {
                pool.Free(images[i]);
            }

            long freeing = GC.GetAllocatedBytesForCurrentThread() - before;
            // the holes taken again (each split from the free range it lands in), then released once more
            before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < images.Length; i += 2)
            {
                images[i] = pool.Allocate(requirements, MemCat.Texture);
            }

            for (int i = 0; i < images.Length; i += 2)
            {
                pool.Free(images[i]);
            }

            long reusing = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.True(freeing == 0, $"freeing {Holes} images into holes of one page allocated {freeing} bytes");
            Assert.True(reusing == 0, $"taking {Holes} holes again and freeing them allocated {reusing} bytes");
            Assert.Equal(1, pool.PageCount);
        }
        finally
        {
            pool.Dispose();
            core.Dispose();
        }
    }

    /// <summary>Draws whose uniform blocks live in the uniform heap: the chunk's frame hold (one per chunk and frame,
    /// then a check per draw) allocates nothing. Its lambda captured the chunk, so C# made the closure at the method's
    /// entry: one per draw, held chunk or not.</summary>
    [SoftwareVulkanFact]
    public void DrawsWithUniformsInTheHeapAllocateNothing()
    {
        long allocated = MeasureSteadyFrames(new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false }, rewriteTexture: false,
            (renderer, before) => Assert.True(renderer.UniformDrawsInHeap > before.UniformDrawsInHeap, $"no draw bound its uniforms in the heap ({renderer.UniformDrawsInHeap} in all)"));
        Assert.True(allocated == 0, $"{MeasuredFrames} steady frames with heap uniforms allocated {allocated} bytes executing their draws");
    }

    /// <summary>A texture the guest rewrites every frame (a video picture, a render-to-memory effect): its resolve
    /// hashes it again and takes its image back from the content cache, allocating nothing. Three allocations per changed
    /// texture were found here: the resolve's local function for a new image, passed as a delegate (C# allocated the
    /// captured locals at the method's entry); the content cache's record of the image it keeps (now reused); and the
    /// decoder-output lookup's LINQ lambda, which captured the parameters (a closure at that method's entry).</summary>
    [SoftwareVulkanFact]
    public void ATextureRewrittenEveryFrameAllocatesNothing()
    {
        long allocated = MeasureSteadyFrames(new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false }, rewriteTexture: true,
            (renderer, before) => Assert.True(renderer.TexturesHashed - before.TexturesHashed >= MeasuredFrames, $"the rewritten texture was hashed {renderer.TexturesHashed - before.TexturesHashed} times in {MeasuredFrames} frames"));
        Assert.True(allocated == 0, $"{MeasuredFrames} frames rewriting a texture allocated {allocated} bytes executing their draws");
    }

    /// <summary>A test run (<c>--dump-frames</c>) inspects every new texture content; a video's 8-bit planes are new every
    /// frame. God of War II's Bink cutscene allocated ~2.5 MB a frame on the GPU worker in test runs: the inspection
    /// copied each plane out of its pooled decode and expanded it into a new RGBA8 array. Both buffers are pooled now, and
    /// the set of inspected contents stops growing.</summary>
    [SoftwareVulkanFact]
    public void InspectingAVideoPlaneEveryFrameAllocatesNothing()
    {
        long allocated = MeasureSteadyFrames(new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false, InspectTextures = true }, rewriteTexture: true,
            (renderer, before) => Assert.True(renderer.TexturesInspected - before.TexturesInspected >= MeasuredFrames, $"the plane was inspected {renderer.TexturesInspected - before.TexturesInspected} times in {MeasuredFrames} frames"),
            new TextureUnderTest(0x00005000u, 16, true, ContentCacheBudget: 1)); // U8_1RRR 16x16
        Assert.True(allocated == 0, $"{MeasuredFrames} frames inspecting a new 8-bit plane allocated {allocated} bytes executing their draws");
    }

    /// <summary>The same plane when a frame goes over the inline inspection budget: the inspection goes to the background
    /// worker (the first deferral starts it); a deferred inspection allocates nothing on the GPU worker either. Every
    /// frame is over the budget from the first warm-up frame, so the worker's one-time start is part of the warm-up:
    /// with the budget lowered only after the warm-up, whether a warm-up frame already went over it depended on how
    /// long its inspection took (a cold JIT did; late in the suite, warm, none did) and the start's ~200 bytes landed
    /// in the measured frames now and then.</summary>
    [SoftwareVulkanFact]
    public void InspectingAVideoPlaneOverTheFrameBudgetAllocatesNothing()
    {
        long allocated = MeasureSteadyFrames(new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false, InspectTextures = true }, rewriteTexture: true,
            (renderer, before) => Assert.True(renderer.TexturesInspectionsDeferred - before.TexturesInspectionsDeferred >= MeasuredFrames, $"{renderer.TexturesInspectionsDeferred - before.TexturesInspectionsDeferred} inspections deferred in {MeasuredFrames} frames"),
            new TextureUnderTest(0x00005000u, 16, true, ContentCacheBudget: 1),
            beforeWarmUp: renderer => renderer.InspectBudgetTicks = -1); // every frame is over the budget
        Assert.True(allocated == 0, $"{MeasuredFrames} frames deferring the inspection of a new 8-bit plane allocated {allocated} bytes executing their draws");
    }

    /// <summary>The same deferred inspections while the background worker falls behind (a BelowNormal thread on a
    /// loaded machine, or still compiling its first inspection cold): the queue holds more than a few dozen pending
    /// inspections. The deferral allocates nothing on the GPU worker however far behind the worker is. The queue was a
    /// <c>ConcurrentQueue</c>, whose first ring holds 32 items: the 33rd pending one made it allocate a 64-slot segment
    /// (4864 bytes) on the GPU worker, which failed the test above in 2 of 7 runs in the suite (30/11/2026).</summary>
    [SoftwareVulkanFact]
    public void DeferringInspectionsWhileTheWorkerFallsBehindAllocatesNothing()
    {
        using var hold = new ManualResetEventSlim(false);
        long allocated = MeasureSteadyFrames(new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false, InspectTextures = true }, rewriteTexture: true,
            (renderer, before) =>
            {
                long deferred = renderer.TexturesInspectionsDeferred - before.TexturesInspectionsDeferred;
                long inspected = renderer.TexturesInspected - before.TexturesInspected;
                hold.Set();
                Assert.True(deferred >= 80 && inspected == 0, $"{deferred} inspections deferred and {inspected} done in 80 frames: the held worker must leave every one of them pending");
            },
            new TextureUnderTest(0x00005000u, 16, true, ContentCacheBudget: 1),
            beforeWarmUp: renderer =>
            {
                renderer.InspectBudgetTicks = -1; // every frame is over the budget
                renderer.HoldInspectWorkerForTests = hold;
            },
            measuredFrames: 80);
        Assert.True(allocated == 0, $"80 frames deferring inspections behind a held worker allocated {allocated} bytes executing their draws");
    }

    /// <summary>The player's side of the same video: an 8-bit plane with new contents every frame, without the test
    /// inspection, allocates nothing on the GPU worker. It allocated ~470 bytes a frame: the content cache made a new
    /// record for each image it kept while dropping the evicted one's, and the set of uploaded contents grew.</summary>
    [SoftwareVulkanFact]
    public void AVideoPlaneWithNewContentsEveryFrameAllocatesNothing()
    {
        long allocated = MeasureSteadyFrames(new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false }, rewriteTexture: true,
            (renderer, before) => Assert.True(renderer.TexturesHashed - before.TexturesHashed >= MeasuredFrames, $"the plane was hashed {renderer.TexturesHashed - before.TexturesHashed} times in {MeasuredFrames} frames"),
            new TextureUnderTest(0x00005000u, 16, true, ContentCacheBudget: 1));
        Assert.True(allocated == 0, $"{MeasuredFrames} frames uploading a new 8-bit plane allocated {allocated} bytes executing their draws");
    }

    /// <summary>The five cases above with the texture sets kept across submits (VITASHARP_TEXSET_PERSIST): a texture that
    /// changes replaces a view, so every kept set is written again. Its allocation from the kept pool made the closure
    /// that destroys a full pool at the loop's entry, for every set: 80 bytes a frame here. "rewritten on the phone": the
    /// rewritten texture with the phone's default (the kept sets on without the option).</summary>
    [SoftwareVulkanTheory]
    [InlineData("rewritten")]
    [InlineData("rewritten on the phone")]
    [InlineData("plane")]
    [InlineData("inspected")]
    [InlineData("deferred")]
    [InlineData("held worker")]
    public void ChangingTexturesWithKeptTextureSetsAllocateNothing(string textureCase)
    {
        using var hold = new ManualResetEventSlim(false);
        bool inspect = textureCase is "inspected" or "deferred" or "held worker";
        bool phoneDefault = textureCase == "rewritten on the phone";
        var options = new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false, InspectTextures = inspect, TexSetPersist = phoneDefault ? null : true, Phone = phoneDefault ? true : null };
        TextureUnderTest? plane = textureCase is "rewritten" or "rewritten on the phone" ? null : new TextureUnderTest(0x00005000u, 16, true, ContentCacheBudget: 1);
        int frames = textureCase == "held worker" ? 80 : MeasuredFrames;
        long hits = 0;
        long allocated = MeasureSteadyFrames(options, rewriteTexture: true,
            (renderer, before) =>
            {
                hold.Set();
                hits = renderer.KeptTexSetHits;
                Assert.True(renderer.KeepsTextureSets, "the renderer does not keep its texture sets");
                Assert.True(renderer.TexturesHashed - before.TexturesHashed >= frames, $"the texture was hashed {renderer.TexturesHashed - before.TexturesHashed} times in {frames} frames");
            },
            plane,
            beforeWarmUp: renderer =>
            {
                if (textureCase is "deferred" or "held worker")
                {
                    renderer.InspectBudgetTicks = -1; // every frame is over the budget
                }

                if (textureCase == "held worker")
                {
                    renderer.HoldInspectWorkerForTests = hold;
                }
            },
            measuredFrames: frames);
        Assert.True(allocated == 0, $"{frames} frames ({textureCase}) with kept texture sets allocated {allocated} bytes executing their draws ({hits} kept sets bound)");
    }

    /// <summary>Above native resolution the fragment shader lookup skips the memo and keys every draw: the keyed lookup
    /// allocates nothing on a cache hit (its render-target reinterpretation lambda captured its locals at the entry).</summary>
    [SoftwareVulkanFact]
    public void KeyedFragmentShaderLookupsAboveNativeAllocateNothing()
    {
        long allocated = MeasureSteadyFrames(new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false, ResScale = 2 }, rewriteTexture: false, null);
        Assert.True(allocated == 0, $"{MeasuredFrames} steady frames at 2x allocated {allocated} bytes executing their draws");
    }

    /// <summary>The vertex/index cache's eviction (a full cache, every 300 frames) removes the ranges in place: it
    /// copied the whole cache into a list first (God of War: a KeyValuePair array of a few hundred KB per eviction).</summary>
    [SoftwareVulkanFact]
    public void EvictingTheVertexCacheAllocatesNothing()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        var renderer = new VulkanRenderer(new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false });
        try
        {
            const int Ranges = 2000;
            for (int i = 0; i < Ranges; i++)
            {
                // every other range is in use (kept), the others went unused long ago
                renderer.AddVolatileRangeForTests(0x81000000u + (uint)i * 0x10000, 0x4000, i % 2 == 0 ? -1000 : 1000);
            }

            renderer.EvictRanges(force: false);
            Assert.Equal(Ranges / 2, renderer.CachedRangeCount);
            for (int i = 0; i < Ranges; i += 2)
            {
                renderer.AddVolatileRangeForTests(0x81000000u + (uint)i * 0x10000, 0x4000, -1000);
            }

            long before = ThreadAllocations.Start();
            renderer.EvictRanges(force: true);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(Ranges / 2, renderer.CachedRangeCount);
            Assert.True(allocated == 0, $"evicting {Ranges / 2} of {Ranges} cached ranges allocated {allocated} bytes");
        }
        finally
        {
            renderer.Dispose();
        }
    }

    private readonly record struct Counters(long UniformDrawsInHeap, long TexturesHashed, long TexturesInspected = 0, long TexturesInspectionsDeferred = 0);

    /// <summary>The rewritten texture: its GXM format, side (256 bytes of texels in all) and whether every frame writes
    /// contents never seen before (a video plane) instead of alternating two. A video fills the content cache in a few
    /// dozen frames and then keeps one image and evicts the oldest every frame; a tiny cache budget
    /// (<paramref name="ContentCacheBudget"/>, 0 = the default) reaches that state within the warm-up frames.</summary>
    private readonly record struct TextureUnderTest(uint Format, uint Side, bool NewContentEveryFrame, ulong ContentCacheBudget = 0);

    /// <summary>Bytes the GPU worker allocated executing the draws of <see cref="MeasuredFrames"/> frames after
    /// <see cref="WarmFrames"/>: each frame draws the surface with a fragment program that has a default uniform buffer
    /// (its block in the uniform heap), sampling a texture (rewritten with one of two contents each frame when
    /// <paramref name="rewriteTexture"/>), and a second draw with another texture without uniforms.</summary>
    private long MeasureSteadyFrames(VulkanRendererOptions options, bool rewriteTexture, Action<VulkanRenderer, Counters>? check, TextureUnderTest? textureUnderTest = null, Action<VulkanRenderer>? beforeWarmUp = null, int measuredFrames = MeasuredFrames)
    {
        TextureUnderTest sampled = textureUnderTest ?? new TextureUnderTest(0x0C000000u, 8, false);
        using IDisposable driver = SoftwareVulkan.Use();
        using var h = new HleHarness(fx, "draw-alloc-scene");
        StrongBox<long> drawSite = AllocLedger.Site("GPU worker DrawCommand");
        var renderer = new VulkanRenderer(options);
        if (sampled.ContentCacheBudget != 0)
        {
            renderer.ContentCacheBudgetBytes = sampled.ContentCacheBudget;
        }
        try
        {
            h.Emu.Gpu.Backend = renderer;
            Gxm gxm = h.Module<Gxm>();
            var workload = new RendererTextureTests.Workload(h);
            byte[] gxp = RendererTextureTests.SamplingFragmentGxp();
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(gxp.AsSpan(0x64), 4); // a default uniform buffer of 4 words
            uint uniformProgram = workload.CreateFragmentProgram(gxp, 0);
            uint texels = h.Alloc(8 * 8 * 4), texture = h.Alloc(16), other = workload.Textures[0];
            Assert.Equal(0, HleHarness.Call(gxm, "sceGxmTextureInitLinear", texture, texels, sampled.Format, sampled.Side, sampled.Side, 1u));
            void Texels(int frame)
            {
                for (uint i = 0; i < 64; i++)
                {
                    uint word = sampled.NewContentEveryFrame ? (uint)frame * 0x9E3779B1u ^ i * 0x85EBCA6Bu : (frame & 1) == 0 ? 0xFF00FF00u : 0xFFFF00FFu;
                    GuestMemory.Write(texels + i * 4, word); // marks the page written, as a CPU store does
                }
            }

            void Frame(int frame)
            {
                if (rewriteTexture)
                {
                    Texels(frame);
                }

                Assert.Equal(0, HleHarness.Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, workload.Color, 0u));
                HleHarness.Invoke(gxm, "sceGxmSetVertexProgram", workload.Ctx, workload.Vp);
                HleHarness.Invoke(gxm, "sceGxmSetFrontDepthFunc", workload.Ctx, 0x00E00000u); // ALWAYS
                HleHarness.Invoke(gxm, "sceGxmSetCullMode", workload.Ctx, 0u);
                Assert.Equal(0, HleHarness.Call(gxm, "sceGxmSetVertexStream", workload.Ctx, 0u, workload.Verts));
                HleHarness.Invoke(gxm, "sceGxmSetFragmentProgram", workload.Ctx, uniformProgram);
                Assert.Equal(0, HleHarness.Call(gxm, "sceGxmSetFragmentTexture", workload.Ctx, 3u, texture));
                Assert.Equal(0, HleHarness.Call(gxm, "sceGxmDraw", workload.Ctx, 0u, 0u, workload.Idx, 3u));
                HleHarness.Invoke(gxm, "sceGxmSetFragmentProgram", workload.Ctx, workload.Fp);
                Assert.Equal(0, HleHarness.Call(gxm, "sceGxmSetFragmentTexture", workload.Ctx, 3u, other));
                Assert.Equal(0, HleHarness.Call(gxm, "sceGxmDraw", workload.Ctx, 0u, 0u, workload.Idx, 3u));
                Assert.Equal(0, HleHarness.Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
                h.Emu.Gpu.Submit(new PresentCommand { Frame = new DisplayFrame(workload.Data, FlashScene.W, FlashScene.W, FlashScene.H, DisplayPixelFormat.A8B8G8R8) });
                if (rewriteTexture)
                {
                    h.Emu.Gpu.WaitIdle(); // the next frame's write comes after this frame read the texture, as a game's does
                }
            }

            beforeWarmUp?.Invoke(renderer);
            Texels(0);
            for (int i = 0; i < WarmFrames; i++)
            {
                Frame(i);
            }

            h.Emu.Gpu.WaitIdle();
            int next = WarmFrames;
            Counters before = default; // of the last measure: the one that counts
            long allocated = ThreadAllocations.OfAnotherThread(() =>
            {
                before = new Counters(renderer.UniformDrawsInHeap, renderer.TexturesHashed, renderer.TexturesInspected, renderer.TexturesInspectionsDeferred);
                long allocatedBefore = Interlocked.Read(ref drawSite.Value);
                for (int i = 0; i < measuredFrames; i++)
                {
                    Frame(next++);
                }

                h.Emu.Gpu.WaitIdle();
                return Interlocked.Read(ref drawSite.Value) - allocatedBefore;
            });
            check?.Invoke(renderer, before);
            workload.Terminate();
            return allocated;
        }
        finally
        {
            h.Emu.Gpu.WaitIdle();
            h.Emu.Gpu.Backend = null;
            renderer.Dispose();
        }
    }
}
