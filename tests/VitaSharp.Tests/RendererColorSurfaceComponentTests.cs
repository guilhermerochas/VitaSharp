using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Renderer.Vulkan;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// Single-component colour surfaces store the component their SWIZZLE1 bit names (vita-headers gxm.h:
/// SCE_GXM_COLOR_SWIZZLE1_R = 0, SCE_GXM_COLOR_SWIZZLE1_G = SCE_GXM_COLOR_SWIZZLE1_A = 0x00100000): U8_A keeps the
/// fragment alpha, F16_G/U16_G the green, U8_R the red; the stored component keeps its own mask bit and blend (alpha:
/// the alpha equation). ModNation Racers: Road Trip draws its shadow mask into a U8_A surface with a program that writes
/// (0, 0, 0, shadow), and keeps it with draws whose mask leaves alpha out: stored from red, the mask was 0 and the
/// whole track around the kart was dark. Each case renders a random RGBA8 texture into the surface and compares the
/// stored bytes with the same texture rendered into a U8U8U8U8 surface (GxmColorSurface).
/// </summary>
[Collection("guest")]
public sealed class RendererColorSurfaceComponentTests(GuestMemoryFixture fx)
{
    private const int W = 64, H = 64;
    private const uint U8U8U8U8 = 0x00000000, U8R = 0x80800000, U8A = 0x80900000, F16R = 0xF0000000, F16G = 0xF0100000, U16G = 0x40900000;

    // SceGxmBlendInfo words: mask | colour func << 8 | alpha func << 12 | colour src << 16 | colour dst << 20 | alpha src << 24 | alpha dst << 28
    private const uint MaskRgbOnly = 0xE;
    private const uint ColourSourceAlphaKept = 0xF | 1u << 8 | 1u << 12 | 1u << 16 | 0u << 20 | 0u << 24 | 1u << 28;
    private const uint AlphaTimesDestinationAlpha = 0xF | 1u << 8 | 1u << 12 | 1u << 16 | 0u << 20 | 0u << 24 | 8u << 28;

    /// <summary>The surfaces' memory after each step: the reference RGBA8 surface, then each single-component surface
    /// after the plain draw of texture A, and the U8_A surface after each blended draw of texture B over it.</summary>
    private sealed record Result(byte[] Reference, Dictionary<uint, byte[]> Plain, Dictionary<uint, byte[]> AfterBlend);

    private Result Run(string tag, uint[] formats, uint[] blends)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        var plain = new Dictionary<uint, byte[]>();
        var afterBlend = new Dictionary<uint, byte[]>();
        byte[] reference;
        VulkanRenderer renderer = new(new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false });
        using (HleHarness harness = new(fx, tag))
        {
            try
            {
                harness.Emu.Gpu.Backend = renderer;
                var workload = new RendererTextureTests.Workload(harness);
                try
                {
                    Gxm gxm = harness.Module<Gxm>();
                    int first = workload.TextureFormats.IndexOf(TexBase.U8U8U8U8);
                    uint textureA = workload.Textures[first];
                    uint textureB = workload.Textures[first + 1];
                    reference = Draw(harness, gxm, workload, U8U8U8U8, 4, workload.Fp, textureA);
                    foreach (uint format in formats)
                    {
                        plain[format] = Draw(harness, gxm, workload, format, Bytes(format), workload.Fp, textureA);
                    }

                    foreach (uint blend in blends)
                    {
                        uint surface = Surface(harness, gxm, U8A, out uint data);
                        workload.Color = surface;
                        workload.RunWith(workload.Fp, textureA);
                        workload.RunWith(workload.CreateBlendedProgram(blend), textureB);
                        afterBlend[blend] = GuestMemory.ReadSpan(data, W * H).ToArray();
                    }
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
        return new Result(reference, plain, afterBlend);
    }

    private static int Bytes(uint format) => (format & GxmColorSurface.BaseMask) == 0x80800000 ? 1 : format == U8U8U8U8 ? 4 : 2;

    private static uint Surface(HleHarness harness, Gxm gxm, uint format, out uint data)
    {
        uint surface = harness.Alloc(0x40);
        data = harness.Alloc(W * H * 4);
        // memory first holds a pattern unlike any texel, so an untouched surface shows
        GuestMemory.Fill(data, 0x5A, W * H * 4);
        Assert.Equal(0, Call(gxm, "sceGxmColorSurfaceInit", surface, format, 0u, 0u, 0u, (uint)W, (uint)H, (uint)W, data));
        return surface;
    }

    private static byte[] Draw(HleHarness harness, Gxm gxm, RendererTextureTests.Workload workload, uint format, int bytes, uint program, uint texture)
    {
        workload.Color = Surface(harness, gxm, format, out uint data);
        workload.RunWith(program, texture);
        harness.Emu.Gpu.WaitIdle();
        return GuestMemory.ReadSpan(data, W * H * bytes).ToArray();
    }

    /// <summary>Component <paramref name="component"/> (0 red .. 3 alpha) of every pixel of the reference surface.</summary>
    private static byte[] Channel(byte[] rgba, int component) => Enumerable.Range(0, W * H).Select(i => rgba[i * 4 + component]).ToArray();

    private static double Mean(byte[] values) => values.Average(v => (double)v);

    /// <summary>The stored byte each pixel of a sampling draw reads: the workload's texture coordinate is the clip
    /// position, clamped, over a 64x64 texture whose rows run opposite to the clip y.</summary>
    private static byte[] TexelsReadByTheDraw(byte[] stored)
    {
        byte[] read = new byte[W * H];
        for (int y = 0; y < H; y++)
        {
            for (int x = 0; x < W; x++)
            {
                int column = Math.Clamp(2 * x - (W - 1), 0, W - 1);
                int row = Math.Clamp(H - 1 - 2 * y, 0, H - 1);
                read[y * W + x] = stored[row * W + column];
            }
        }

        return read;
    }

    private static void Near(byte[] expected, byte[] actual, int tolerance, string what)
    {
        int differ = 0;
        for (int i = 0; i < expected.Length; i++)
        {
            if (Math.Abs(expected[i] - actual[i]) > tolerance)
            {
                differ++;
            }
        }

        Assert.True(differ == 0, $"{what}: {differ} of {expected.Length} pixels differ (first expected {expected[0]}, stored {actual[0]})");
    }

    private const uint TextureU8Luminance = 0x00005000, TextureU8Alpha = 0x00006000; // SCE_GXM_TEXTURE_FORMAT_U8_1RRR, U8_R000

    /// <summary>
    /// A one-component surface sampled as a one-component texture: the texture swizzle applies to the stored
    /// component (vita-headers gxm.h, SCE_GXM_TEXTURE_SWIZZLE1_1RRR = luminance, R000 = alpha only), as it does to the
    /// same bytes in memory. ModNation Racers: Road Trip samples its per-piece light maps (U8_R) as U8_1RRR and its
    /// shadow mask (U8_A) as U8_R000; read as (R,0,0,1), the maps lost green and blue and the mask gave alpha 1
    /// everywhere: the whole track was dark. Returns the RGBA8 surface each sampling draw rendered.
    /// </summary>
    private Dictionary<(uint Surface, uint Texture), byte[]> SampleSurfaces(string tag, (uint Surface, uint Texture)[] cases, out Dictionary<(uint Surface, uint Texture), byte[]> fromMemory, out Dictionary<uint, byte[]> stored)
    {
        fromMemory = new Dictionary<(uint Surface, uint Texture), byte[]>();
        stored = new Dictionary<uint, byte[]>();
        using IDisposable driver = SoftwareVulkan.Use();
        var sampled = new Dictionary<(uint, uint), byte[]>();
        VulkanRenderer renderer = new(new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false });
        using (HleHarness harness = new(fx, tag))
        {
            try
            {
                harness.Emu.Gpu.Backend = renderer;
                var workload = new RendererTextureTests.Workload(harness);
                try
                {
                    Gxm gxm = harness.Module<Gxm>();
                    uint textureA = workload.Textures[workload.TextureFormats.IndexOf(TexBase.U8U8U8U8)];
                    foreach ((uint surfaceFormat, uint textureFormat) in cases)
                    {
                        workload.Color = Surface(harness, gxm, surfaceFormat, out uint data);
                        workload.RunWith(workload.Fp, textureA);
                        harness.Emu.Gpu.WaitIdle();
                        stored[surfaceFormat] = GuestMemory.ReadSpan(data, W * H).ToArray();
                        uint texture = harness.Alloc(16);
                        Assert.Equal(0, Call(gxm, "sceGxmTextureInitLinear", texture, data, textureFormat, (uint)W, (uint)H, 1u));
                        sampled[(surfaceFormat, textureFormat)] = Draw(harness, gxm, workload, U8U8U8U8, 4, workload.Fp, texture);
                        // the same bytes copied where no surface ever rendered: that texture reads them from memory
                        uint copy = harness.Alloc(W * H);
                        GuestMemory.ReadSpan(data, W * H).CopyTo(GuestMemory.Span(copy, W * H));
                        uint copyTexture = harness.Alloc(16);
                        Assert.Equal(0, Call(gxm, "sceGxmTextureInitLinear", copyTexture, copy, textureFormat, (uint)W, (uint)H, 1u));
                        fromMemory[(surfaceFormat, textureFormat)] = Draw(harness, gxm, workload, U8U8U8U8, 4, workload.Fp, copyTexture);
                    }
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
        return sampled;
    }

    [SoftwareVulkanFact]
    public void AOneComponentSurfaceSampledAsATextureGetsTheTextureSwizzle()
    {
        Dictionary<(uint, uint), byte[]> sampled = SampleSurfaces("vkswz1-sample", [(U8R, TextureU8Luminance), (U8A, TextureU8Alpha)], out Dictionary<(uint, uint), byte[]> fromMemory, out Dictionary<uint, byte[]> storedBytes);
        // the value, not only the shape: on the Vita the texture is the bytes the surface stored. Pixel (x, y) of a
        // sampling draw is NOT texel (x, y): the texture coordinate is the clip position (-1..1, clamped), so it reads
        // texel (clamp(2x - 63), clamp(63 - 2y)) exactly (the 75 read where the byte below is 199 is another texel).
        // A conversion of the surface's image (sRGB/gamma, scale, wrong component) changes these values.
        Near(TexelsReadByTheDraw(storedBytes[U8R]), Channel(sampled[(U8R, TextureU8Luminance)], 0), 1, "U8_R surface sampled as 1RRR against its stored bytes");
        Near(TexelsReadByTheDraw(storedBytes[U8A]), Channel(sampled[(U8A, TextureU8Alpha)], 3), 1, "U8_A surface sampled as R000 against its stored bytes");
        // and what a copy of the same bytes in memory (never a surface) samples as
        Near(fromMemory[(U8R, TextureU8Luminance)], sampled[(U8R, TextureU8Luminance)], 1, "U8_R surface sampled as 1RRR against its bytes in memory");
        Near(fromMemory[(U8A, TextureU8Alpha)], sampled[(U8A, TextureU8Alpha)], 1, "U8_A surface sampled as R000 against its bytes in memory");
        byte[] zero = new byte[W * H], opaque = Enumerable.Repeat((byte)0xFF, W * H).ToArray();
        byte[] luminance = sampled[(U8R, TextureU8Luminance)];
        byte[] stored = Channel(luminance, 0);
        // the texture's red varies, so a constant read (a lost component) shows
        Assert.True(stored.Distinct().Count() > 8, $"the U8_R surface sampled as 1RRR is constant ({stored[0]})");
        // U8_1RRR over the red a U8_R surface stores: (R, R, R, 1); read as (R, 0, 0, 1) green and blue were 0
        Near(stored, Channel(luminance, 1), 0, "1RRR green");
        Near(stored, Channel(luminance, 2), 0, "1RRR blue");
        Near(opaque, Channel(luminance, 3), 0, "1RRR alpha");
        byte[] alphaOnly = sampled[(U8A, TextureU8Alpha)];
        byte[] storedAlpha = Channel(alphaOnly, 3);
        // U8_R000 over the alpha a U8_A surface stores: (0, 0, 0, A); read as (A, 0, 0, 1) the alpha was 1 everywhere
        Assert.True(storedAlpha.Distinct().Count() > 8, $"the U8_A surface sampled as R000 has a constant alpha ({storedAlpha[0]})");
        Near(zero, Channel(alphaOnly, 0), 0, "R000 red");
        Near(zero, Channel(alphaOnly, 1), 0, "R000 green");
        Near(zero, Channel(alphaOnly, 2), 0, "R000 blue");
    }

    private const uint U5U6U5 = 0x30000000; // SCE_GXM_COLOR_FORMAT_U5U6U5_BGR

    /// <summary>
    /// The F8 capture's (and --trace-draws') targets.txt shows a one-channel target's host format and the value its
    /// image holds, like any other target: the R8 and R5G6B5 images were not read back (dumped black) and every mean
    /// was summed onto an unzeroed stackalloc (SkipLocalsInit), printed as garbage such as 1.9E-316.
    /// </summary>
    [SoftwareVulkanFact]
    public void TheCaptureShowsTheValueOfOneChannelAndRgb565Targets()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        VulkanRenderer renderer = new(new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false });
        using (HleHarness harness = new(fx, "vkswz1-capture"))
        {
            try
            {
                harness.Emu.Gpu.Backend = renderer;
                var workload = new RendererTextureTests.Workload(harness);
                try
                {
                    Gxm gxm = harness.Module<Gxm>();
                    uint textureA = workload.Textures[workload.TextureFormats.IndexOf(TexBase.U8U8U8U8)];
                    byte[] red = Draw(harness, gxm, workload, U8R, 1, workload.Fp, textureA);
                    byte[] rgb565 = Draw(harness, gxm, workload, U5U6U5, 2, workload.Fp, textureA);
                    string capture = Path.Combine(harness.Root, "capture");
                    DiagnosticCaptureResult? result = null;
                    using var done = new ManualResetEventSlim();
                    Assert.True(renderer.RequestDiagnosticCapture(capture, res =>
                    {
                        result = res;
                        done.Set();
                    }));
                    // the capture arms at one present and dumps the targets at the next
                    Draw(harness, gxm, workload, U8U8U8U8, 4, workload.Fp, textureA);
                    Draw(harness, gxm, workload, U8U8U8U8, 4, workload.Fp, textureA);
                    Draw(harness, gxm, workload, U8U8U8U8, 4, workload.Fp, textureA);
                    Assert.True(done.Wait(60_000), "the capture did not complete");
                    Assert.Null(result!.Error);
                    string[] lines = File.ReadAllLines(Path.Combine(capture, "targets", "targets.txt"));
                    string redLine = Assert.Single(lines, l => l.Contains($"fmt 0x{U8R:X8}"));
                    Assert.Contains("R8Unorm", redLine);
                    Assert.InRange(MeanOf(redLine, 'r') * 255 - Mean(red), -1.0, 1.0);
                    string rgbLine = Assert.Single(lines, l => l.Contains($"fmt 0x{U5U6U5:X8}"));
                    Assert.Contains("R5G6B5UnormPack16", rgbLine);
                    // the host image holds red in bits 11-15 and blue in bits 0-4 of each 16-bit pixel
                    ushort[] pixels = Enumerable.Range(0, W * H).Select(i => (ushort)(rgb565[i * 2] | rgb565[i * 2 + 1] << 8)).ToArray();
                    double[] fives = [pixels.Average(v => (v >> 11) * 255 / 31), pixels.Average(v => (v & 31) * 255 / 31)];
                    double[] shown = [MeanOf(rgbLine, 'r') * 255, MeanOf(rgbLine, 'b') * 255];
                    Array.Sort(fives);
                    Array.Sort(shown);
                    Assert.InRange(shown[0] - fives[0], -1.0, 1.0);
                    Assert.InRange(shown[1] - fives[1], -1.0, 1.0);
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
    }

    /// <summary>The mean of channel <paramref name="channel"/> on a targets.txt line (" r[min..max mean M]").</summary>
    private static double MeanOf(string line, char channel)
    {
        int start = line.IndexOf($" {channel}[", StringComparison.Ordinal);
        Assert.True(start >= 0, line);
        int mean = line.IndexOf("mean ", start, StringComparison.Ordinal) + 5;
        int end = line.IndexOf(']', mean);
        return double.Parse(line[mean..end], System.Globalization.CultureInfo.CurrentCulture);
    }

    /// <summary>The swizzle a one-component surface's image is read with, for each one-component texture swizzle
    /// (the same mapping <see cref="Formats.TextureSwizzle"/> gives memory), and none for a texture of more components.</summary>
    [Theory]
    [InlineData(0x00000000u, "R001")]
    [InlineData(0x00002000u, "R111")]
    [InlineData(0x00003000u, "RRRR")]
    [InlineData(0x00004000u, "RRR0")]
    [InlineData(0x00005000u, "RRR1")]
    [InlineData(0x00006000u, "000R")]
    [InlineData(0x00007000u, "111R")]
    public void AOneChannelTargetIsReadWithTheTextureSwizzle(uint textureFormat, string expected)
    {
        Silk.NET.Vulkan.ComponentMapping mapping = VulkanRenderer.RtSwizzle(Silk.NET.Vulkan.Format.R8Unorm, U8R, textureFormat);
        Assert.Equal(expected, Name(mapping));
        Silk.NET.Vulkan.ComponentMapping alphaSurface = VulkanRenderer.RtSwizzle(Silk.NET.Vulkan.Format.R8Unorm, U8A, textureFormat);
        Assert.Equal(expected, Name(alphaSurface));
    }

    private static string Name(Silk.NET.Vulkan.ComponentMapping mapping)
    {
        static char One(Silk.NET.Vulkan.ComponentSwizzle swizzle, char identity) => swizzle switch
        {
            Silk.NET.Vulkan.ComponentSwizzle.Identity => identity,
            Silk.NET.Vulkan.ComponentSwizzle.R => 'R',
            Silk.NET.Vulkan.ComponentSwizzle.Zero => '0',
            Silk.NET.Vulkan.ComponentSwizzle.One => '1',
            _ => '?',
        };

        return $"{One(mapping.R, 'R')}{One(mapping.G, '0')}{One(mapping.B, '0')}{One(mapping.A, '1')}";
    }

    [SoftwareVulkanFact]
    public void AOneComponentSurfaceStoresTheComponentItsSwizzleNames()
    {
        Result r = Run("vkswz1-plain", [U8R, U8A, F16R, F16G, U16G], []);
        // the texture's channels differ, so storing the wrong one shows
        Assert.True(Channel(r.Reference, 3).Zip(Channel(r.Reference, 0)).Count(p => Math.Abs(p.First - p.Second) > 8) > W * H / 2, "the texture's red and alpha are alike");
        Near(Channel(r.Reference, 0), r.Plain[U8R], 1, "U8_R stores red");
        Near(Channel(r.Reference, 3), r.Plain[U8A], 1, "U8_A stores alpha");
        Near(Channel(r.Reference, 0), Halves(r.Plain[F16R]), 1, "F16_R stores red");
        Near(Channel(r.Reference, 1), Halves(r.Plain[F16G]), 1, "F16_G stores green");
        Near(Channel(r.Reference, 1), Unorm16(r.Plain[U16G]), 1, "U16_G stores green");
    }

    [SoftwareVulkanFact]
    public void AnAlphaSurfaceKeepsTheAlphaMaskBitAndTheAlphaBlend()
    {
        Result r = Run("vkswz1-blend", [], [MaskRgbOnly, ColourSourceAlphaKept, AlphaTimesDestinationAlpha]);
        byte[] alpha = Channel(r.Reference, 3);
        // a draw whose mask leaves alpha out does not touch the surface (ModNation's stencil reset over the shadow mask)
        Near(alpha, r.AfterBlend[MaskRgbOnly], 1, "mask RGB");
        // the colour equation writes the source, the alpha equation keeps the destination: the alpha one applies
        Near(alpha, r.AfterBlend[ColourSourceAlphaKept], 1, "alpha blend keeps the destination");
        // DST_ALPHA reads the stored alpha
        byte[] squared = alpha.Select(a => (byte)Math.Round(a * a / 255.0)).ToArray();
        Near(squared, r.AfterBlend[AlphaTimesDestinationAlpha], 2, "alpha * destination alpha");
    }

    [Fact]
    public void TheStoredComponentFollowsTheSwizzleOfOneComponentFormatsOnly()
    {
        Assert.Equal(GxmColorSurface.Red, GxmColorSurface.StoredComponent(U8R));
        Assert.Equal(GxmColorSurface.Alpha, GxmColorSurface.StoredComponent(U8A));
        Assert.Equal(GxmColorSurface.Alpha, GxmColorSurface.StoredComponent(0x90900000)); // S8_A
        Assert.Equal(GxmColorSurface.Green, GxmColorSurface.StoredComponent(F16G));
        Assert.Equal(GxmColorSurface.Green, GxmColorSurface.StoredComponent(U16G));
        Assert.Equal(GxmColorSurface.Green, GxmColorSurface.StoredComponent(0x20900000)); // S16_G
        Assert.Equal(GxmColorSurface.Red, GxmColorSurface.StoredComponent(F16R));
        Assert.Equal(GxmColorSurface.Red, GxmColorSurface.StoredComponent(0x10800000)); // F32_R
        // four-component swizzles (ARGB 0x00100000) and two-component ones are not single-component swizzles
        Assert.Equal(GxmColorSurface.Red, GxmColorSurface.StoredComponent(0x00100000));
        Assert.Equal(GxmColorSurface.Red, GxmColorSurface.StoredComponent(0xB0900000)); // U8U8 RG
        Assert.Equal(GxmColorSurface.Red, GxmColorSurface.StoredComponent(0x80A00000)); // U8 with swizzle 2: not a SWIZZLE1 value
    }

    [Fact]
    public void TheStoredComponentsBlendMovesToTheHostRedChannel()
    {
        // alpha: the alpha bit and the alpha equation, destination-alpha factors read from the stored value
        var blend = new GxmBlendInfo(0x1, 2, 1, 4, 5, 8, 9);
        (byte mask, GxmBlendInfo? host) = GxmColorSurface.HostBlend(GxmColorSurface.Alpha, 0x1, blend);
        Assert.Equal(0x2, mask);
        Assert.Equal(new GxmBlendInfo(0x2, 1, 1, 6, 7, 6, 7), host);
        Assert.Equal(0, GxmColorSurface.HostBlend(GxmColorSurface.Alpha, 0xE, null).Mask);
        // a NONE alpha function stores the source
        Assert.Equal(new GxmBlendInfo(0x2, 1, 1, 1, 0, 1, 0), GxmColorSurface.HostBlend(GxmColorSurface.Alpha, 0xF, new GxmBlendInfo(0xF, 1, 0, 4, 5, 4, 5)).Blend);
        // green: the green bit and the colour equation
        (mask, host) = GxmColorSurface.HostBlend(GxmColorSurface.Green, 0x4, new GxmBlendInfo(0x4, 1, 0, 4, 5, 1, 0));
        Assert.Equal(0x2, mask);
        Assert.Equal(new GxmBlendInfo(0x2, 1, 1, 4, 5, 4, 5), host);
        Assert.Equal(0, GxmColorSurface.HostBlend(GxmColorSurface.Green, 0xB, null).Mask);
        // red surfaces are unchanged
        Assert.Equal(((byte)0xF, (GxmBlendInfo?)blend), GxmColorSurface.HostBlend(GxmColorSurface.Red, 0xF, blend));
    }

    private static byte[] Halves(byte[] data) => Enumerable.Range(0, W * H)
        .Select(i => (byte)Math.Round(Math.Clamp((float)BitConverter.ToHalf(data, i * 2), 0f, 1f) * 255f)).ToArray();

    private static byte[] Unorm16(byte[] data) => Enumerable.Range(0, W * H)
        .Select(i => (byte)Math.Round(BitConverter.ToUInt16(data, i * 2) / 257.0)).ToArray();
}
