using Silk.NET.Vulkan;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Renderer.Vulkan;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The provisional ASTC mode on a GPU without BCn (the Mali profile on the software Vulkan device): a BC texture whose
/// ASTC levels are in no cache does not make the GPU thread encode or wait (Killzone walking on the phone: [hitch]
/// lines with 72-112 ms of ASTC encodes on the GPU thread). The frame is submitted with the texture uncompressed (the
/// RGBA8 decode of the same BC data), the transcoder threads encode it, and the next use uploads the ASTC version. The
/// transcoder threads are held with <c>AstcTranscoder.TestGate</c> (the order is forced, never the clock).
/// </summary>
[Collection("guest")]
public sealed class AstcProvisionalTests(GuestMemoryFixture fx, Xunit.Abstractions.ITestOutputHelper output) : IDisposable
{
    private const int Size = 64;
    private static readonly TimeSpan s_wait = TimeSpan.FromSeconds(60);
    private readonly AstcMode _mode = AstcTranscoder.Mode;
    private readonly TranscodeDiskCache? _disk = AstcTranscoder.Disk;
    private readonly long _provisionalLimit = VulkanRenderer.AstcProvisionalLimit;
    private readonly long _queueLimit = AstcTranscoder.QueuedSourceLimit;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vitasharp-astc-provisional-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        AstcTranscoder.TestGate?.Set();
        AstcTranscoder.WaitIdle(s_wait);
        AstcTranscoder.TestGate = null;
        AstcTranscoder.Mode = _mode;
        AstcTranscoder.Disk?.Flush(s_wait);
        AstcTranscoder.Disk = _disk;
        AstcTranscoder.QueuedSourceLimit = _queueLimit;
        VulkanRenderer.AstcProvisionalLimit = _provisionalLimit;
        AstcTranscoder.Reset();
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (DirectoryNotFoundException) { }
    }

    /// <summary>One renderer with the Mali profile over the texture-sampling workload, frames dumped as PNG.</summary>
    private sealed class Scene : IDisposable
    {
        private readonly HleHarness _h;
        private readonly Gxm _g;
        private readonly RendererTextureTests.Workload _w;
        private readonly string _frames;
        public readonly VulkanRenderer Renderer;

        public Scene(HleHarness h, string frames)
        {
            _h = h;
            _g = h.Module<Gxm>();
            _frames = frames;
            Directory.CreateDirectory(frames);
            _w = new RendererTextureTests.Workload(h);
            Renderer = new VulkanRenderer(new VulkanRendererOptions
            {
                VSync = false,
                AsyncShaders = false,
                AsyncPipelines = false,
                GpuProfile = "mali",
                DumpFramesDir = frames,
                DumpEvery = 1,
            });
            h.Emu.Gpu.Backend = Renderer;
        }

        /// <summary>A linear texture of <paramref name="texBase"/> over guest data at <paramref name="data"/>.</summary>
        public uint Texture(uint data, TexBase texBase, uint mips = 1)
        {
            uint texture = _h.Alloc(16);
            Assert.Equal(0, Call(_g, mips > 1 ? "sceGxmTextureInitSwizzled" : "sceGxmTextureInitLinear", texture, data, (uint)texBase, (uint)Size, (uint)Size, mips));
            Call(_g, "sceGxmTextureSetMinFilter", texture, 1u);
            Call(_g, "sceGxmTextureSetMagFilter", texture, 1u);
            return texture;
        }

        /// <summary>One frame drawing <paramref name="texture"/> over the surface; returns its pixels (RGB).</summary>
        public byte[] Draw(uint texture)
        {
            int before = Directory.GetFiles(_frames, "*.png").Length;
            _w.RunWith(_w.Fp, texture);
            _h.Emu.Gpu.WaitIdle();
            string[] files = Directory.GetFiles(_frames, "*.png").Order().ToArray();
            Assert.True(files.Length > before, "no frame was dumped");
            return ReadFrame(files[^1]);
        }

        public void Dispose()
        {
            _h.Emu.Gpu.WaitIdle();
            _h.Emu.Gpu.Backend = null;
            Renderer.Dispose();
            _w.Terminate();
        }
    }

    private static byte[] ReadFrame(string file)
    {
        using var bitmap = SkiaSharp.SKBitmap.Decode(file);
        byte[] image = new byte[bitmap.Width * bitmap.Height * 3];
        for (int y = 0; y < bitmap.Height; y++)
        {
            for (int x = 0; x < bitmap.Width; x++)
            {
                SkiaSharp.SKColor pixel = bitmap.GetPixel(x, y);
                image[(y * bitmap.Width + x) * 3] = pixel.Red;
                image[(y * bitmap.Width + x) * 3 + 1] = pixel.Green;
                image[(y * bitmap.Width + x) * 3 + 2] = pixel.Blue;
            }
        }

        return image;
    }

    private static double MeanDifference(byte[] a, byte[] b)
    {
        Assert.Equal(a.Length, b.Length);
        long sum = 0;
        for (int i = 0; i < a.Length; i++)
        {
            sum += Math.Abs(a[i] - b[i]);
        }

        return sum / (double)a.Length;
    }

    /// <summary>Smooth opaque BC1 data (four-colour blocks with nearby endpoints, as a game's texture): the ASTC
    /// encode stays close to it, so a frame with the ASTC version looks like the frame with the uncompressed one.</summary>
    private static void WriteBc1(uint data, int seed, uint bytes)
    {
        var rng = new Random(seed);
        int baseR = rng.Next(4, 28), baseG = rng.Next(8, 56), baseB = rng.Next(4, 28);
        for (uint i = 0; i < bytes; i += 8)
        {
            int r = Math.Clamp(baseR + rng.Next(-2, 3), 0, 31), g = Math.Clamp(baseG + rng.Next(-3, 4), 0, 63), b = Math.Clamp(baseB + rng.Next(-2, 3), 0, 31);
            ushort c0 = (ushort)((r << 11) | (g << 5) | b);
            ushort c1 = (ushort)(Math.Max(c0 - 0x0841, 0));
            if (c0 <= c1)
            {
                (c0, c1) = ((ushort)(c1 + 1), c0);
            }

            GuestMemory.Write(data + i, c0);
            GuestMemory.Write(data + i + 2, c1);
            GuestMemory.W32(data + i + 4, (uint)rng.Next());
        }

        DirtyPages.MarkRange(data, bytes);
    }

    private const uint Bc1Bytes = Size / 4 * (Size / 4) * 8;

    private static void Begin(AstcMode mode)
    {
        AstcTranscoder.WaitIdle(s_wait);
        AstcTranscoder.Reset();
        AstcTranscoder.Disk = null;
        AstcTranscoder.Mode = mode;
        AstcTranscoder.TestGate = new ManualResetEventSlim(false); // the transcoder threads take nothing yet
    }

    private bool Usable(Scene scene)
    {
        if (!scene.Renderer.AstcTranscodes)
        {
            output.WriteLine("the software Vulkan device samples no ASTC 4x4 here: nothing is transcoded, the test checks nothing");
            return false;
        }

        return true;
    }

    /// <summary>
    /// The texture's first frame is submitted with the uncompressed image while the transcoder threads are held: the
    /// GPU thread encoded nothing and waited for nothing. Once the encode is done the next frame uses the ASTC image,
    /// and the picture stays the same texture (within the ASTC encode's error).
    /// </summary>
    [SoftwareVulkanFact]
    public void ANewTextureIsDrawnUncompressedWhileItsAstcEncodeRuns()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        using var h = new HleHarness(fx, "astcprov1");
        using var scene = new Scene(h, Path.Combine(h.Root, "frames"));
        if (!Usable(scene))
        {
            return;
        }

        Begin(AstcMode.Provisional);
        uint data = h.Alloc(Bc1Bytes);
        WriteBc1(data, 1, Bc1Bytes);
        uint texture = scene.Texture(data, TexBase.UBC1);

        byte[] provisionalFrame = scene.Draw(texture);
        (Format format, bool provisional, int pending, ImageView _) = scene.Renderer.TextureStateAt(data)!.Value;
        Assert.Equal(Format.R8G8B8A8Unorm, format);
        Assert.True(provisional);
        Assert.Equal(1, pending);
        Assert.Equal(0, AstcTranscoder.Encoded); // nothing encoded on the GPU thread
        Assert.Equal(1, AstcTranscoder.PendingJobs);
        Assert.True(scene.Renderer.AstcProvisionalBytes >= Size * Size * 4);

        AstcTranscoder.TestGate!.Set();
        Assert.True(AstcTranscoder.WaitIdle(s_wait));
        byte[] astcFrame = scene.Draw(texture);
        (format, provisional, pending, _) = scene.Renderer.TextureStateAt(data)!.Value;
        Assert.Equal(Format.Astc4x4UnormBlock, format);
        Assert.False(provisional);
        Assert.Equal(0, pending);
        Assert.Equal(1, AstcTranscoder.BackgroundEncoded);
        Assert.Equal(1, AstcTranscoder.Encoded);
        Assert.Equal(0, scene.Renderer.AstcProvisionalBytes);
        double difference = MeanDifference(provisionalFrame, astcFrame);
        output.WriteLine($"uncompressed vs ASTC frame: mean difference {difference:F2} levels");
        Assert.InRange(difference, 0, 4);
        Assert.Contains(provisionalFrame, value => value != 0xFF); // not the white dummy texture
    }

    /// <summary>The game writes new contents while the old ones are being encoded: the new contents are shown
    /// (uncompressed, then their own ASTC), the old encode never replaces them.</summary>
    [SoftwareVulkanFact]
    public void NewContentsDuringTheEncodeAreNotReplacedByTheOldResult()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        using var h = new HleHarness(fx, "astcprov2");
        using var scene = new Scene(h, Path.Combine(h.Root, "frames"));
        if (!Usable(scene))
        {
            return;
        }

        Begin(AstcMode.Provisional);
        uint data = h.Alloc(Bc1Bytes);
        WriteBc1(data, 2, Bc1Bytes);
        uint texture = scene.Texture(data, TexBase.UBC1);
        byte[] oldFrame = scene.Draw(texture);
        WriteBc1(data, 3, Bc1Bytes); // other colours
        byte[] newFrame = scene.Draw(texture);
        Assert.True(MeanDifference(oldFrame, newFrame) > 10, "the second contents look like the first ones");
        Assert.Equal(2, AstcTranscoder.PendingJobs);
        Assert.True(scene.Renderer.TextureStateAt(data)!.Value.Provisional);

        AstcTranscoder.TestGate!.Set();
        Assert.True(AstcTranscoder.WaitIdle(s_wait));
        byte[] astcFrame = scene.Draw(texture);
        Assert.Equal(Format.Astc4x4UnormBlock, scene.Renderer.TextureStateAt(data)!.Value.ImageFormat);
        Assert.InRange(MeanDifference(newFrame, astcFrame), 0, 4);
        Assert.True(MeanDifference(oldFrame, astcFrame) > 10, "the old contents' encode was shown");
        Assert.Equal(0, scene.Renderer.AstcProvisionalBytes);
    }

    /// <summary>Every mip level is probed and queued; the ASTC upload replaces all of them at once.</summary>
    [SoftwareVulkanFact]
    public void EveryMipLevelIsEncodedInTheBackground()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        using var h = new HleHarness(fx, "astcprov3");
        using var scene = new Scene(h, Path.Combine(h.Root, "frames"));
        if (!Usable(scene))
        {
            return;
        }

        Begin(AstcMode.Provisional);
        const uint Mips = 7; // 64x64 down to 1x1
        uint bytes = 0;
        for (int level = 0; level < Mips; level++)
        {
            int side = Math.Max(Size >> level, 4); // BC levels are at least one 4x4 block
            bytes += (uint)(side / 4 * (side / 4) * 8);
        }

        uint data = h.Alloc(bytes * 2);
        WriteBc1(data, 4, bytes);
        uint texture = scene.Texture(data, TexBase.UBC1, Mips);
        scene.Draw(texture);
        (Format format, bool provisional, int pending, ImageView _) = scene.Renderer.TextureStateAt(data)!.Value;
        Assert.Equal(Format.R8G8B8A8Unorm, format);
        Assert.True(provisional);
        Assert.Equal((int)Mips, pending);
        Assert.Equal(0, AstcTranscoder.Encoded);

        AstcTranscoder.TestGate!.Set();
        Assert.True(AstcTranscoder.WaitIdle(s_wait));
        scene.Draw(texture);
        Assert.Equal(Format.Astc4x4UnormBlock, scene.Renderer.TextureStateAt(data)!.Value.ImageFormat);
        Assert.Equal((int)Mips, AstcTranscoder.BackgroundEncoded);
    }

    /// <summary>Levels already in the disk cache (a later session) go straight to ASTC: no provisional image.</summary>
    [SoftwareVulkanFact]
    public void LevelsInTheDiskCacheAreUploadedAsAstcAtOnce()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        using var h = new HleHarness(fx, "astcprov4");
        using var scene = new Scene(h, Path.Combine(h.Root, "frames"));
        if (!Usable(scene))
        {
            return;
        }

        uint data = h.Alloc(Bc1Bytes);
        WriteBc1(data, 5, Bc1Bytes);
        // an earlier session: the level encoded and written to the title's disk cache
        Begin(AstcMode.GpuThread);
        AstcTranscoder.Disk = new TranscodeDiskCache(_dir, 64 << 20);
        using (Texels encoded = AstcTranscoder.FromBc(TexBase.UBC1, GuestMemory.ReadSpan(data, (int)Bc1Bytes), Size, Size, AstcChannels.Rgba))
        {
            Assert.Equal(1, AstcTranscoder.Encoded);
        }

        Assert.True(AstcTranscoder.Disk.Flush(s_wait));
        Begin(AstcMode.Provisional);
        AstcTranscoder.Disk = new TranscodeDiskCache(_dir, 64 << 20);
        AstcTranscoder.Disk.BuildIndex();

        scene.Draw(scene.Texture(data, TexBase.UBC1));
        (Format format, bool provisional, int pending, ImageView _) = scene.Renderer.TextureStateAt(data)!.Value;
        Assert.Equal(Format.Astc4x4UnormBlock, format);
        Assert.False(provisional);
        Assert.Equal(0, pending);
        Assert.Equal(0, AstcTranscoder.Encoded);
        Assert.Equal(1, AstcTranscoder.DiskHits);
        Assert.Equal(0, AstcTranscoder.PendingJobs);
    }

    /// <summary>A texture released (evicted) before its encode is done: nothing refers to its image afterwards, its
    /// provisional memory is returned, and the finished level serves the next texture with those contents.</summary>
    [SoftwareVulkanFact]
    public void ATextureReleasedBeforeItsEncodeEndsLeavesNothingBehind()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        using var h = new HleHarness(fx, "astcprov5");
        using var scene = new Scene(h, Path.Combine(h.Root, "frames"));
        if (!Usable(scene))
        {
            return;
        }

        Begin(AstcMode.Provisional);
        uint data = h.Alloc(Bc1Bytes);
        WriteBc1(data, 6, Bc1Bytes);
        scene.Draw(scene.Texture(data, TexBase.UBC1));
        Assert.True(scene.Renderer.AstcProvisionalBytes > 0);
        scene.Renderer.ReleaseTexturesAt(data);
        Assert.Null(scene.Renderer.TextureStateAt(data));
        Assert.Equal(0, scene.Renderer.AstcProvisionalBytes);

        AstcTranscoder.TestGate!.Set();
        Assert.True(AstcTranscoder.WaitIdle(s_wait));
        Assert.Equal(1, AstcTranscoder.BackgroundEncoded);
        // the same contents again: the finished level is in memory, uploaded as ASTC at once
        scene.Draw(scene.Texture(data, TexBase.UBC1));
        Assert.Equal(Format.Astc4x4UnormBlock, scene.Renderer.TextureStateAt(data)!.Value.ImageFormat);
        Assert.Equal(1, AstcTranscoder.Encoded);
    }

    /// <summary>Memory stays bounded: over the provisional memory limit, or with the transcoder queue full, the
    /// texture is encoded on the GPU thread as before (exact ASTC at once), counted in the PERF texcache line.</summary>
    [SoftwareVulkanFact]
    public void OverTheMemoryLimitsTheTextureIsEncodedAtOnce()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        using var h = new HleHarness(fx, "astcprov6");
        using var scene = new Scene(h, Path.Combine(h.Root, "frames"));
        if (!Usable(scene))
        {
            return;
        }

        Begin(AstcMode.Provisional);
        VulkanRenderer.AstcProvisionalLimit = Size * Size; // less than one 64x64 RGBA8 image
        uint first = h.Alloc(Bc1Bytes);
        WriteBc1(first, 7, Bc1Bytes);
        scene.Draw(scene.Texture(first, TexBase.UBC1));
        Assert.Equal(Format.Astc4x4UnormBlock, scene.Renderer.TextureStateAt(first)!.Value.ImageFormat);
        Assert.Equal(1, AstcTranscoder.Encoded);
        Assert.Equal(0, AstcTranscoder.PendingJobs);

        VulkanRenderer.AstcProvisionalLimit = 64L << 20;
        AstcTranscoder.QueuedSourceLimit = 0; // no room in the transcoder queue
        uint second = h.Alloc(Bc1Bytes);
        WriteBc1(second, 8, Bc1Bytes);
        scene.Draw(scene.Texture(second, TexBase.UBC1));
        Assert.Equal(Format.Astc4x4UnormBlock, scene.Renderer.TextureStateAt(second)!.Value.ImageFormat);
        Assert.Equal(2, AstcTranscoder.Encoded);
        Assert.Equal(0, AstcTranscoder.PendingJobs);
        string report = scene.Renderer.TextureCacheReport();
        Assert.Contains("1 encoded on the GPU thread over the", report);
        Assert.Contains("1 with the transcoder queue full", report);
    }

    /// <summary>The A/B switch: VITASHARP_ASTC_ASYNC=0 (GpuThread) encodes on the GPU thread at the first use, as
    /// before the provisional mode.</summary>
    [SoftwareVulkanFact]
    public void TheGpuThreadModeStillEncodesAtTheFirstUse()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        using var h = new HleHarness(fx, "astcprov7");
        using var scene = new Scene(h, Path.Combine(h.Root, "frames"));
        if (!Usable(scene))
        {
            return;
        }

        Begin(AstcMode.GpuThread);
        uint data = h.Alloc(Bc1Bytes);
        WriteBc1(data, 9, Bc1Bytes);
        scene.Draw(scene.Texture(data, TexBase.UBC1));
        Assert.Equal(Format.Astc4x4UnormBlock, scene.Renderer.TextureStateAt(data)!.Value.ImageFormat);
        Assert.Equal(1, AstcTranscoder.Encoded);
        Assert.Equal(0, AstcTranscoder.BackgroundEncoded);
    }
}
