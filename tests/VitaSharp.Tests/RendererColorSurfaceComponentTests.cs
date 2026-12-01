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
