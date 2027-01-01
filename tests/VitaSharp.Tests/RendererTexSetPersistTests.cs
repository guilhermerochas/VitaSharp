using System.Diagnostics;
using System.Globalization;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Renderer.Vulkan;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// Texture descriptor sets kept across submits (VITASHARP_TEXSET_PERSIST, VulkanRenderer.TexSetPersist.cs): a draw that
/// binds a kept set reads exactly what it reads without it. Each case binds one SceGxmTexture twice, with something
/// between the two draws that changes what its memory holds, and runs with the kept sets on and off: the same pixels.
/// </summary>
[Collection("guest")]
public sealed class RendererTexSetPersistTests(GuestMemoryFixture fx)
{
    private const int W = 64, H = 64;
    private const uint Abgr = 0x0C000000u; // SCE_GXM_TEXTURE_FORMAT_U8U8U8U8_ABGR
    private const uint Red = 0xFF0000FFu, Green = 0xFF00FF00u, Blue = 0xFFFF0000u;

    /// <summary>One renderer with an output surface, uniform textures and the draws of the cases.</summary>
    private sealed class Screen : IDisposable
    {
        private readonly IDisposable _driver;
        private readonly HleHarness _harness;
        private readonly Gxm _gxm;
        private readonly RendererTextureTests.Workload _workload;
        private readonly uint _output;
        /// <summary>The render targets of the surfaces smaller than the workload's.</summary>
        private readonly Dictionary<uint, uint> _smallTargets = [];

        /// <param name="persist">The kept sets on or off; null = the renderer's default for <paramref name="phone"/>.</param>
        /// <param name="phone">Whether the renderer takes the phone's defaults; null = this process's.</param>
        public Screen(GuestMemoryFixture fixture, string tag, bool? persist, int keptSets = 0, bool? phone = null)
        {
            _driver = SoftwareVulkan.Use();
            _harness = new HleHarness(fixture, tag);
            Renderer = new VulkanRenderer(new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false, TexSetPersist = persist, KeptTexSets = keptSets, Phone = phone });
            _harness.Emu.Gpu.Backend = Renderer;
            _gxm = _harness.Module<Gxm>();
            _workload = new RendererTextureTests.Workload(_harness);
            _output = _workload.Color;
        }

        public VulkanRenderer Renderer { get; }

        /// <summary>Memory for <paramref name="pixels"/> 32-bit pixels, at the start of a page.</summary>
        public uint Memory(uint pixels)
        {
            return _harness.Alloc(pixels * 4 + 0x1000) + 0xFFF & ~0xFFFu;
        }

        public uint Texture(uint data, uint width, uint height)
        {
            uint texture = _harness.Alloc(16);
            Assert.Equal(0, Call(_gxm, "sceGxmTextureInitLinear", texture, data, Abgr, width, height, 1u));
            return texture;
        }

        public uint Surface(uint data, uint width, uint height)
        {
            uint surface = _harness.Alloc(0x40);
            Assert.Equal(0, Call(_gxm, "sceGxmColorSurfaceInit", surface, 0u, 0u, 0u, 0u, width, height, width, data));
            if (height < H)
            {
                // a scene's surface is at least as large as its render target
                uint parameters = _harness.Alloc(0x14), created = _harness.Word(0);
                GuestMemory.Write(parameters + 4, (ushort)width);
                GuestMemory.Write(parameters + 6, (ushort)height);
                GuestMemory.Write(parameters + 8, (ushort)1);
                Assert.Equal(0, Call(_gxm, "sceGxmCreateRenderTarget", parameters, new Ptr<uint>(created)));
                _smallTargets[surface] = GuestMemory.R32(created);
            }

            return surface;
        }

        /// <summary>A scene on <paramref name="surface"/> that covers it with each of <paramref name="textures"/>.</summary>
        public void Draw(uint surface, params ReadOnlySpan<uint> textures)
        {
            Assert.Equal(0, Call(_gxm, "sceGxmBeginScene", _workload.Ctx, 0u, _smallTargets.GetValueOrDefault(surface, _workload.Rt), 0u, 0u, 0u, surface, 0u));
            Invoke(_gxm, "sceGxmSetVertexProgram", _workload.Ctx, _workload.Vp);
            Invoke(_gxm, "sceGxmSetFragmentProgram", _workload.Ctx, _workload.Fp);
            Invoke(_gxm, "sceGxmSetFrontDepthFunc", _workload.Ctx, 0x00E00000u); // ALWAYS
            Invoke(_gxm, "sceGxmSetCullMode", _workload.Ctx, 0u);
            Assert.Equal(0, Call(_gxm, "sceGxmSetVertexStream", _workload.Ctx, 0u, _workload.Verts));
            foreach (uint texture in textures)
            {
                Assert.Equal(0, Call(_gxm, "sceGxmSetFragmentTexture", _workload.Ctx, 3u, texture));
                Assert.Equal(0, Call(_gxm, "sceGxmDraw", _workload.Ctx, 0u, 0u, _workload.Idx, 3u));
            }

            Assert.Equal(0, Call(_gxm, "sceGxmEndScene", _workload.Ctx, 0u, 0u));
        }

        /// <summary>Draws the textures on the output surface, presents it and waits for the GPU (a frame of a game that
        /// writes its textures between frames).</summary>
        public void Frame(params ReadOnlySpan<uint> textures)
        {
            Draw(_output, textures);
            Present();
        }

        public void Present()
        {
            _harness.Emu.Gpu.Submit(new PresentCommand { Frame = new DisplayFrame(_workload.Data, W, W, H, DisplayPixelFormat.A8B8G8R8) });
            Assert.Equal(0, Call(_gxm, "sceGxmFinish", _workload.Ctx));
            _harness.Emu.Gpu.WaitIdle();
        }

        /// <summary>The whole output surface after a frame that drew <paramref name="texture"/> over it.</summary>
        public uint[] Pixels(uint texture)
        {
            Frame(texture);
            uint[] pixels = new uint[W * H];
            for (uint i = 0; i < pixels.Length; i++)
            {
                pixels[i] = GuestMemory.R32(_workload.Data + i * 4);
            }

            return pixels;
        }

        /// <summary>The output surface's middle pixel after a frame that drew <paramref name="texture"/> over it.</summary>
        public uint Shown(uint texture)
        {
            return ShownAfter(texture);
        }

        /// <summary>The output surface's middle pixel after a frame that drew each of <paramref name="textures"/> over it
        /// in turn (the last one shows).</summary>
        public uint ShownAfter(params ReadOnlySpan<uint> textures)
        {
            Frame(textures);
            return GuestMemory.R32(_workload.Data + (H / 2 * W + W / 2) * 4);
        }

        public void Dispose()
        {
            try
            {
                _workload.Terminate();
            }
            finally
            {
                _harness.Emu.Gpu.WaitIdle();
                _harness.Emu.Gpu.Backend = null;
                Renderer.Dispose();
                _harness.Dispose();
                _driver.Dispose();
            }
        }
    }

    private static void Fill(uint data, uint pixels, uint word)
    {
        for (uint i = 0; i < pixels; i++)
        {
            GuestMemory.Write(data + i * 4, word); // marks the page written, as a CPU store does
        }
    }

    private static void AssertShows(uint expected, uint actual, string what)
    {
        Assert.True(expected == actual, string.Create(CultureInfo.InvariantCulture, $"{what}: expected {expected:X8}, shown {actual:X8}"));
    }

    /// <summary>The CPU rewrites a texture between two draws that bind it with the same descriptors: the second draw reads the
    /// new contents, whether they are uploaded into the same image (the first change) or into another one (the content
    /// cache, from the second change on). Draws without a change in between bind the kept set again.</summary>
    [SoftwareVulkanTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void ATextureRewrittenBetweenTwoDrawsShowsItsNewContents(bool persist)
    {
        using var screen = new Screen(fx, "texset-rewrite", persist);
        uint data = screen.Memory(64 * 64);
        uint texture = screen.Texture(data, 64, 64);
        uint[] contents = [Red, Green, Blue, Red, Green, Green, Blue];
        for (int i = 0; i < contents.Length; i++)
        {
            Fill(data, 64 * 64, contents[i]);
            AssertShows(contents[i], screen.Shown(texture), $"contents {i}");
            AssertShows(contents[i], screen.Shown(texture), $"contents {i}, drawn again");
        }

        Assert.Equal(persist, screen.Renderer.KeptTexSetHits > 0);
    }

    /// <summary>Draws that alternate two materials (A, B, A, B: FIFA 13 binds ~660 draws a frame from a few dozen
    /// materials) on the phone, where the kept sets are the default: each material's set is written once in the first frame
    /// and bound again from then on, and a texture rewritten before the next frame shows its new contents. Without the
    /// kept sets every draw wrote a set (the stage's set is compared only with the last one): 456 sets and 1428 descriptor
    /// writes a frame in the match. The desktop keeps the frame's pool (one set per draw here).</summary>
    [SoftwareVulkanTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void AlternatingMaterialsWriteEachSetOnceOnThePhone(bool phone)
    {
        const int Draws = 8;
        using var screen = new Screen(fx, "texset-alternate", persist: null, phone: phone);
        uint dataA = screen.Memory(16 * 16), dataB = screen.Memory(16 * 16);
        Fill(dataA, 16 * 16, Red);
        Fill(dataB, 16 * 16, Blue);
        uint textureA = screen.Texture(dataA, 16, 16), textureB = screen.Texture(dataB, 16, 16);
        uint[] alternating = new uint[Draws];
        for (int i = 0; i < Draws; i++)
        {
            alternating[i] = i % 2 == 0 ? textureA : textureB;
        }

        Assert.Equal(phone, screen.Renderer.KeepsTextureSets);
        long before = screen.Renderer.TextureSetsWritten;
        screen.Frame(alternating);
        long firstFrame = screen.Renderer.TextureSetsWritten - before;
        before = screen.Renderer.TextureSetsWritten;
        screen.Frame(alternating);
        long secondFrame = screen.Renderer.TextureSetsWritten - before;
        if (phone)
        {
            Assert.True(firstFrame == 2 && secondFrame == 0, $"{Draws} draws of materials A, B, A, B...: {firstFrame} texture sets written in the first frame (2 expected), {secondFrame} in the second (0 expected)");
        }
        else
        {
            Assert.True(firstFrame == Draws && secondFrame == Draws, $"desktop: {firstFrame} and {secondFrame} texture sets written for {Draws} alternating draws a frame ({Draws} expected: the path without kept sets)");
        }

        // A rewritten by the CPU before the next frame: its draws show the new contents, B's keep theirs
        Fill(dataA, 16 * 16, Green);
        AssertShows(Green, screen.ShownAfter(textureB, textureA, textureB, textureA), "A rewritten, drawn after B");
        AssertShows(Blue, screen.ShownAfter(textureA, textureB, textureA, textureB), "B drawn after the rewritten A");
        Assert.Contains("texture sets written", screen.Renderer.Report());
        Assert.Contains($"(kept sets {(phone ? "on" : "off")})", screen.Renderer.Report());
    }

    /// <summary>The default of the kept sets: on on the phone (Android or the desktop's phone profile) except on a
    /// Qualcomm GPU, off on the desktop; VITASHARP_TEXSET_PERSIST set wins (1 on, any other value off: env.txt =0 turns
    /// it off on the phone).</summary>
    [Theory]
    [InlineData(null, true, GpuQuirkTable.VendorArm, true)]
    [InlineData("", true, GpuQuirkTable.VendorArm, true)]
    [InlineData(" ", true, GpuQuirkTable.VendorMesa, true)]
    [InlineData(null, true, GpuQuirkTable.VendorQualcomm, false)]
    [InlineData(null, false, GpuQuirkTable.VendorArm, false)]
    [InlineData(null, false, GpuQuirkTable.VendorNvidia, false)]
    [InlineData("0", true, GpuQuirkTable.VendorArm, false)]
    [InlineData("off", true, GpuQuirkTable.VendorArm, false)]
    [InlineData("1", false, GpuQuirkTable.VendorNvidia, true)]
    [InlineData("1", true, GpuQuirkTable.VendorQualcomm, true)]
    public void KeptSetsAreOnByDefaultOnlyOnThePhone(string? value, bool phone, uint vendorId, bool expected)
    {
        Assert.Equal(expected, GpuWorkerDefaults.TexSetPersist(value, phone, vendorId));
    }

    /// <summary>The log line (F8) says which mode the renderer took and why.</summary>
    [Fact]
    public void TheLogSaysWhetherTheSetsAreKept()
    {
        Assert.Equal("Texture descriptor sets kept across submits: on (default: on on the phone, except on a Qualcomm GPU)", VulkanRenderer.KeptTexSetModeLine(kept: true, asked: false));
        Assert.Equal("Texture descriptor sets kept across submits: off (VITASHARP_TEXSET_PERSIST/option)", VulkanRenderer.KeptTexSetModeLine(kept: false, asked: true));
        Assert.Equal("; texture sets written 456.0/frame (kept sets off)", VulkanRenderer.TextureSetsWrittenReport(4560, 10, kept: false));
        Assert.Equal("; texture sets written 2.5/frame (kept sets on)", VulkanRenderer.TextureSetsWrittenReport(5, 2, kept: true));
    }

    /// <summary>A scene renders into the memory of a texture that was sampled from guest memory earlier in the same frame:
    /// the next draw of that texture samples the surface.</summary>
    [SoftwareVulkanTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void ATextureRenderedOverInTheSameFrameShowsTheSurface(bool persist)
    {
        using var screen = new Screen(fx, "texset-over", persist);
        uint data = screen.Memory(64 * 64), source = screen.Memory(64 * 64), scratch = screen.Memory(64 * 64);
        uint texture = screen.Texture(data, 64, 64), sourceTexture = screen.Texture(source, 64, 64);
        Fill(data, 64 * 64, Red);
        Fill(source, 64 * 64, Blue);
        AssertShows(Red, screen.Shown(texture), "read from memory");
        screen.Draw(screen.Surface(scratch, 64, 64), texture); // checked in this frame, before the surface exists
        screen.Draw(screen.Surface(data, 64, 64), sourceTexture);
        AssertShows(Blue, screen.Shown(texture), "after a scene rendered into its memory");
    }

    /// <summary>Two surfaces share memory and a texture lies in both: the one rendered last is sampled, also when the texture
    /// was drawn from the older one before.</summary>
    [SoftwareVulkanTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void ATextureInTwoSurfacesShowsTheOneRenderedLast(bool persist)
    {
        using var screen = new Screen(fx, "texset-two", persist);
        uint data = screen.Memory(64 * 64), red = screen.Memory(64 * 64), blue = screen.Memory(64 * 64);
        uint inner = data + 64 * 16 * 4;
        uint texture = screen.Texture(inner, 64, 16), redTexture = screen.Texture(red, 64, 64), blueTexture = screen.Texture(blue, 64, 64);
        Fill(red, 64 * 64, Red);
        Fill(blue, 64 * 64, Blue);
        uint whole = screen.Surface(data, 64, 64), part = screen.Surface(inner, 64, 16);
        screen.Draw(whole, redTexture);
        AssertShows(Red, screen.Shown(texture), "the 64x64 surface");
        AssertShows(Red, screen.Shown(texture), "the 64x64 surface, drawn again");
        screen.Draw(part, blueTexture);
        AssertShows(Blue, screen.Shown(texture), "the 64x16 surface rendered over it");
        screen.Draw(whole, redTexture);
        AssertShows(Red, screen.Shown(texture), "the 64x64 surface rendered last");
        AssertShows(Red, screen.Shown(texture), "the 64x64 surface rendered last, drawn again");
    }

    /// <summary>A texture sampled from a small surface at its start, whose memory the CPU then fills (99Vidas loads its logo
    /// over an 8x8 surface): the next draw reads what the CPU wrote.</summary>
    [SoftwareVulkanTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void ATextureLoadedOverASurfaceItSampledShowsTheMemory(bool persist)
    {
        using var screen = new Screen(fx, "texset-load", persist);
        uint data = screen.Memory(64 * 64), source = screen.Memory(64 * 64);
        uint texture = screen.Texture(data, 64, 64), sourceTexture = screen.Texture(source, 64, 64);
        Fill(source, 64 * 64, Blue);
        screen.Draw(screen.Surface(data, 64, 4), sourceTexture);
        screen.Frame(texture);
        screen.Frame(texture);
        Fill(data, 64 * 64, Green);
        AssertShows(Green, screen.Shown(texture), "after the CPU filled the texture's memory");
    }

    /// <summary>
    /// The CPU fills a texture over the memory of a surface that a scene rendered and the renderer wrote back (a render
    /// target freed, its memory allocated again for a texture): the GPU reads memory, so the draw shows the texture. The
    /// renderer kept showing the surface's image, because its own writeback marks the same pages as a CPU store. With
    /// only the lower half filled, the upper half still shows the rendering, which is in memory too. The expected frame is
    /// the same contents in memory no scene ever rendered into.
    /// </summary>
    [SoftwareVulkanTheory]
    [InlineData(true, 0)]
    [InlineData(true, 32)]
    [InlineData(false, 0)]
    [InlineData(false, 32)]
    public void ATextureFilledOverAWrittenBackSurfaceShowsTheMemory(bool persist, int firstRow)
    {
        using var screen = new Screen(fx, "texset-reused", persist);
        uint data = screen.Memory(64 * 64), source = screen.Memory(64 * 64), plain = screen.Memory(64 * 64);
        uint texture = screen.Texture(data, 64, 64), sourceTexture = screen.Texture(source, 64, 64), plainTexture = screen.Texture(plain, 64, 64);
        uint start = (uint)firstRow * 64, count = 64 * 64 - start;
        Fill(source, 64 * 64, Blue);
        Fill(plain, 64 * 64, Blue);
        Fill(plain + start * 4, count, Green);
        uint[] expected = screen.Pixels(plainTexture);
        Assert.Contains(Green, expected);
        Assert.Equal(firstRow != 0, expected.Contains(Blue));

        screen.Draw(screen.Surface(data, 64, 64), sourceTexture);
        AssertShows(Blue, screen.Shown(texture), "the surface as rendered");
        Fill(data + start * 4, count, Green);
        Assert.Equal(expected, screen.Pixels(texture));
        Assert.Equal(expected, screen.Pixels(texture)); // drawn again without a change
    }

    /// <summary>A surface the CPU did not write, or wrote only next to, is still sampled from its image: the renderer's own
    /// writeback is not a CPU write. The same draw after a fill reads memory.</summary>
    [SoftwareVulkanFact]
    public void ASurfaceTheCpuDidNotWriteIsSampledFromItsImage()
    {
        using var screen = new Screen(fx, "texset-image", persist: false);
        uint data = screen.Memory(64 * 64 + 1024), source = screen.Memory(64 * 64);
        uint texture = screen.Texture(data, 64, 64), sourceTexture = screen.Texture(source, 64, 64);
        uint surface = screen.Surface(data, 64, 64);
        Fill(source, 64 * 64, Blue);
        for (int frame = 0; frame < 3; frame++)
        {
            screen.Draw(surface, sourceTexture);
            AssertShows(Blue, screen.Shown(texture), "the surface as rendered");
            AssertShows(Blue, screen.Shown(texture), "the surface as rendered, drawn again");
        }

        Fill(data + 64 * 64 * 4, 1024, Green);
        AssertShows(Blue, screen.Shown(texture), "after a write past the surface's end");
        Assert.Equal(0, screen.Renderer.TexturesReadOverTargets);
        Fill(data, 64 * 64, Green);
        AssertShows(Green, screen.Shown(texture), "after the CPU filled it");
        Assert.True(screen.Renderer.TexturesReadOverTargets > 0);
    }

    /// <summary>The rule: pixels that are only on the GPU are never given up, and a partial write is only trusted in the
    /// layout the writeback stores.</summary>
    [Theory]
    [InlineData(CpuSurfaceWrite.None, true, true, false)]
    [InlineData(CpuSurfaceWrite.Whole, true, true, true)]
    [InlineData(CpuSurfaceWrite.Whole, true, false, true)]
    [InlineData(CpuSurfaceWrite.Whole, false, true, false)]
    [InlineData(CpuSurfaceWrite.Part, true, true, true)]
    [InlineData(CpuSurfaceWrite.Part, true, false, false)]
    [InlineData(CpuSurfaceWrite.Part, false, true, false)]
    public void ATextureReadsTheCpusWriteOnlyWhenMemoryHoldsTheRest(CpuSurfaceWrite write, bool pixelsInMemory, bool linear, bool expected)
    {
        Assert.Equal(expected, VulkanRenderer.TextureReadsCpuWrite(write, pixelsInMemory, linear));
    }

    /// <summary>The neighbour: the surface is rendered again after the CPU filled its memory, in the same frame as a draw that
    /// read the filled memory. The last write is the scene's, so the next draw shows the rendering, not the memory the
    /// earlier draw read.</summary>
    [SoftwareVulkanTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void ASurfaceRenderedAfterTheCpuFilledItShowsTheRendering(bool persist)
    {
        using var screen = new Screen(fx, "texset-again", persist);
        uint data = screen.Memory(64 * 64), blue = screen.Memory(64 * 64), red = screen.Memory(64 * 64), scratch = screen.Memory(64 * 64);
        uint texture = screen.Texture(data, 64, 64), blueTexture = screen.Texture(blue, 64, 64), redTexture = screen.Texture(red, 64, 64);
        uint surface = screen.Surface(data, 64, 64), other = screen.Surface(scratch, 64, 64);
        Fill(blue, 64 * 64, Blue);
        Fill(red, 64 * 64, Red);
        screen.Draw(surface, blueTexture);
        AssertShows(Blue, screen.Shown(texture), "the surface as rendered");
        Fill(data, 64 * 64, Green);
        screen.Draw(other, texture); // reads the filled memory, in the frame that renders the surface again
        screen.Draw(surface, redTexture);
        AssertShows(Red, screen.Shown(texture), "the surface rendered after the CPU filled it");
        AssertShows(Red, screen.Shown(texture), "the surface rendered after the CPU filled it, drawn again");
    }

    /// <summary>The file the child test host writes the heap's growth to; set only for the child of
    /// <see cref="ThousandsOfFramesOfChangingTexturesDoNotGrowTheManagedHeap"/>.</summary>
    private const string HeapGrowthVariable = "VitaSharpTests_TexSetHeapGrowth";

    /// <summary>The bytes of the objects the managed heap holds with nothing left to finalize: objects waiting for their
    /// finalizer keep what they point at for one more collection. The free space between the objects is left out: a
    /// collection that sweeps without compacting leaves the frames' dead objects as holes in generation 2, and
    /// <see cref="GC.GetTotalMemory"/> counted them on the macOS runner (12 KB per frame, until a collection compacted the
    /// heap) while the objects stayed the same to within 20 KB over 8,700 frames.</summary>
    private static long LiveHeapBytes()
    {
        for (int i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GCMemoryInfo collection = GC.GetGCMemoryInfo(GCKind.FullBlocking);
        return collection.HeapSizeBytes - collection.FragmentedBytes;
    }

    /// <summary>Thousands of frames whose textures keep changing: the sets that exist stop growing after the first frames, and
    /// the draws of unchanged textures still bind kept sets. Every set written for a changed texture stayed in the pool
    /// until it was full (4096), then the whole pool was dropped for a new one. The managed heap is measured when this
    /// test is alone in its process (<see cref="ThousandsOfFramesOfChangingTexturesDoNotGrowTheManagedHeap"/>).</summary>
    [SoftwareVulkanFact]
    public void ThousandsOfFramesOfChangingTexturesKeepTheSameNumberOfSets()
    {
        const int Textures = 12, WarmFrames = 300, Frames = 3000;
        using var screen = new Screen(fx, "texset-long", persist: true);
        // The content cache keeps the images of contents a texture no longer shows, one record each, up to a budget of GPU
        // memory (48 MB: ~50,000 images of this size, 150 bytes of heap per frame until then). A small budget is full before
        // the heap is measured, so what still grows after the warm-up is a leak.
        screen.Renderer.ContentCacheBudgetBytes = 64 << 10;
        uint[] data = new uint[Textures], textures = new uint[Textures];
        for (int i = 0; i < Textures; i++)
        {
            data[i] = screen.Memory(16 * 16);
            textures[i] = screen.Texture(data[i], 16, 16);
            Fill(data[i], 16 * 16, Red);
        }

        string? heapGrowthFile = Environment.GetEnvironmentVariable(HeapGrowthVariable);
        int setsAfterWarmUp = 0;
        long heapAfterWarmUp = 0;
        for (int frame = 0; frame < Frames; frame++)
        {
            if (frame == WarmFrames)
            {
                setsAfterWarmUp = screen.Renderer.KeptTexSetCount;
                heapAfterWarmUp = heapGrowthFile != null ? LiveHeapBytes() : 0;
            }

            // a texture changes in two frames of three (each change replaces a view: every kept set is written again)
            if (frame % 3 != 0)
            {
                Fill(data[frame % Textures], 16 * 16, 0xFF000000u | (uint)frame * 0x9E3779B1u >> 8);
            }

            screen.Frame(textures);
        }

        if (heapGrowthFile != null)
        {
            File.WriteAllText(heapGrowthFile, (LiveHeapBytes() - heapAfterWarmUp).ToString(CultureInfo.InvariantCulture));
        }

        int sets = screen.Renderer.KeptTexSetCount;
        Assert.True(sets == setsAfterWarmUp && sets <= 8 * (Textures + 1), $"{setsAfterWarmUp} kept sets after {WarmFrames} frames, {sets} after {Frames}");
        Assert.True(screen.Renderer.KeptTexSetHits >= Frames / 3 * Textures, $"{screen.Renderer.KeptTexSetHits} draws bound a kept set");
        // the F8 capture's renderer line has the same numbers
        string report = screen.Renderer.Report() ?? "";
        Assert.Contains("kept texture sets (VITASHARP_TEXSET_PERSIST)", report);
        Assert.Contains($"{sets} of {VulkanRenderer.KeptTexSetLimit} sets exist", report);
    }

    /// <summary>The managed heap does not grow with the frames of
    /// <see cref="ThousandsOfFramesOfChangingTexturesKeepTheSameNumberOfSets"/>, run in a child test host with nothing else
    /// in it: the heap is the whole process's, and in the suite it also holds the sessions, threads and finalizers of the
    /// tests before (on the macOS runner 7 ended sessions, and 1.5 MB more after the frames than before them).</summary>
    [SoftwareVulkanFact]
    public void ThousandsOfFramesOfChangingTexturesDoNotGrowTheManagedHeap()
    {
        string folder = Path.Combine(Path.GetTempPath(), "vitasharp-texsetheap-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string growthFile = Path.Combine(folder, "growth.txt");
            string dotnet = Environment.ProcessPath is { } host && Path.GetFileNameWithoutExtension(host) == "dotnet"
                ? host
                : Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
            var start = new ProcessStartInfo(dotnet)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                WorkingDirectory = folder,
            };
            start.ArgumentList.Add("test");
            start.ArgumentList.Add(typeof(RendererTexSetPersistTests).Assembly.Location);
            start.ArgumentList.Add("--filter");
            start.ArgumentList.Add($"FullyQualifiedName={typeof(RendererTexSetPersistTests).FullName}.{nameof(ThousandsOfFramesOfChangingTexturesKeepTheSameNumberOfSets)}");
            start.Environment[HeapGrowthVariable] = growthFile;
            start.Environment["DOTNET_DbgEnableMiniDump"] = "0";
            using Process child = Process.Start(start)!;
            Task<string> errors = child.StandardError.ReadToEndAsync();
            string output = child.StandardOutput.ReadToEnd() + errors.GetAwaiter().GetResult();
            child.WaitForExit();
            Assert.True(child.ExitCode == 0 && File.Exists(growthFile), $"the child test host ended with {child.ExitCode}:\n{output}");
            long heapGrowth = long.Parse(File.ReadAllText(growthFile), CultureInfo.InvariantCulture);
            Assert.True(heapGrowth < 512 << 10, $"the managed heap grew {heapGrowth} bytes in the frames after the warm-up");
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    /// <summary>More textures than kept sets: the pool never grows past its size, every draw still shows its own texture, and
    /// the textures drawn after the pool filled up get kept sets too.</summary>
    [SoftwareVulkanFact]
    public void AFullPoolOfKeptSetsStillShowsEveryTexture()
    {
        const int Limit = 8, Textures = 24;
        using var screen = new Screen(fx, "texset-full", persist: true, keptSets: Limit);
        uint[] textures = new uint[Textures];
        for (int i = 0; i < Textures; i++)
        {
            uint data = screen.Memory(16 * 16);
            Fill(data, 16 * 16, 0xFF000000u | (uint)(i + 1) * 0x0A0B0Cu);
            textures[i] = screen.Texture(data, 16, 16);
        }

        for (int round = 0; round < 4; round++)
        {
            for (int i = 0; i < Textures; i++)
            {
                AssertShows(0xFF000000u | (uint)(i + 1) * 0x0A0B0Cu, screen.Shown(textures[i]), $"texture {i}, round {round}");
                Assert.True(screen.Renderer.KeptTexSetCount <= Limit, $"{screen.Renderer.KeptTexSetCount} kept sets exist, the pool holds {Limit}");
            }
        }

        // the last texture alone, until its set is kept
        for (int i = 0; i < 16; i++)
        {
            screen.Frame(textures[^1]);
        }

        long hits = screen.Renderer.KeptTexSetHits;
        screen.Frame(textures[^1]);
        Assert.True(screen.Renderer.KeptTexSetHits > hits, "a texture drawn in every frame never got a kept set once the pool had been full");
    }
}
