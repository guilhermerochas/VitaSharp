using System.Buffers.Binary;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Renderer.Vulkan;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// "What a program writes, the framebuffer fetch reads back": a programmable-blending program that outputs the colour
/// it read (no instructions: the output registers start as the fetched pixel) must leave every bit of the surface as it
/// was, for every output register format the surface stores unconverted (raw words: same size as the pixel) and for
/// 8-bit surfaces in every swizzle (unorm8 survives the float round trip). Each surface starts with words whose halves
/// and floats are NaNs with payloads, infinities, -0, denormals and packed bytes; one draw of two overlapping triangles
/// (the second reads what the first wrote) runs in two scenes (the second loads what the first stored).
/// <para>The neighbour of fix/codblue 09c87e9b: Call of Duty: Black Ops Declassified's decals write U32 output words
/// to an F16F16F16F16 G-buffer and read them back; the float copy canonicalised the NaN halves the packed bytes form.
/// A write path changed without a test of the read path of the same pixel.</para>
/// </summary>
[Collection("guest")]
public sealed class RendererFetchRoundTripTests(GuestMemoryFixture fx)
{
    private const int W = 64, H = 64;

    // SCE_GXM_OUTPUT_REGISTER_FORMAT_*
    private const uint Uchar4 = 1, Half4 = 5, Half2 = 6, Float2 = 7, Float1 = 8;

    // SCE_GXM_COLOR_FORMAT_* (base | swizzle)
    private const uint U8U8U8U8Abgr = 0x00000000, U8U8U8U8Argb = 0x00100000, U8U8U8U8Rgba = 0x00200000, U8U8U8U8Bgra = 0x00300000;
    private const uint F16F16Gr = 0x00800000, F16x4Abgr = 0x01000000, F32R = 0x10800000, F32F32Gr = 0x11000000;

    /// <summary>The words each surface starts with, repeated over its pixels: as halves, as floats and as bytes they
    /// hold NaNs with payloads (quiet and signalling), both infinities, -0, a denormal, the largest half and packed bytes
    /// whose halves are NaNs (alpha 0xFF).</summary>
    private static readonly uint[] s_words =
    [
        0xFFFF7C00, // half NaN 0xFFFF, half +Inf; a float NaN
        0x7E01FC00, // half NaN with payload, half -Inf
        0x80003C00, // half -0, half 1.0
        0x00017BFF, // half denormal, the largest half
        0xFF8040C0, // packed bytes C0 40 80 FF: half NaN 0xFF80
        0x7C01FFFE, // half signalling NaN, half NaN
        0x7F800001, // float signalling NaN
        0xFFC00000, // float quiet NaN, sign set
        0x7F800000, // float +Inf
        0x00000001, // float denormal
        0x12345678,
        0x3555AAAA,
    ];

    /// <summary>One surface and the output register format its programs are created with.</summary>
    /// <param name="OpenBug">changes bits on every read path (an open bug): not asserted until its fix lands, listed in
    /// the test output. The F16 pairs and the multisampled F32 copy were such bugs until fix/r96b; none is open now</param>
    /// <param name="LoadStoreBug">changes bits already in a scene that writes nothing (the surface's load or store,
    /// not the fetch): open bug, not asserted in the control either</param>
    /// <param name="OutputType">the identity program's declared output type (half4 unless a pair says otherwise)</param>
    /// <param name="OutputComponents">its declared output component count</param>
    public readonly record struct Pair(string Name, uint ColorFormat, int PixelBytes, uint OutputFormat, bool OpenBug = false, bool LoadStoreBug = false,
        ParamType OutputType = ParamType.F16, byte OutputComponents = 4);

    /// <summary>Call of Duty: Black Ops Declassified's decal program as the identity: declared U32x2 (two raw output
    /// words), on the F16F16F16F16 G-buffer, created with FLOAT2 (the register exactly the size of the pixel).</summary>
    internal static readonly Pair s_callOfDutyWordsPair = new("U32x2 program on F16F16F16F16 (Call of Duty)", F16x4Abgr, 8, Float2,
        OutputType: ParamType.U32, OutputComponents: 2);

    /// <summary>The round trip of the given pairs on one single-sampled read path, asserted for every pair (for the
    /// game scenarios).</summary>
    internal List<string> SingleSampledFailures(string? gpuQuirks, Pair[] pairs) => Run(gpuQuirks, 0, fragmentEnabled: true, pairs);

    private static readonly Pair[] s_pairs =
    [
        new("UCHAR4 on U8U8U8U8 ABGR", U8U8U8U8Abgr, 4, Uchar4),
        // ARGB (bytes B,G,R,A: A8R8G8B8 packed, gxm.h) renders into a B8G8R8A8 image, the memory order: loaded and
        // stored as they are (the store swapped bytes 0 and 2 until fix/argbswap: FFFF7C00 -> FF007CFF)
        new("UCHAR4 on U8U8U8U8 ARGB", U8U8U8U8Argb, 4, Uchar4),
        new("UCHAR4 on U8U8U8U8 RGBA", U8U8U8U8Rgba, 4, Uchar4),
        new("UCHAR4 on U8U8U8U8 BGRA", U8U8U8U8Bgra, 4, Uchar4),
        new("UCHAR4 on F16F16 (U32 word on halves)", F16F16Gr, 4, Uchar4),
        new("HALF2 on F16F16", F16F16Gr, 4, Half2),
        new("FLOAT on F16F16 (U32 word on halves)", F16F16Gr, 4, Float1),
        new("HALF4 on F16F16F16F16", F16x4Abgr, 8, Half4),
        new("FLOAT2 on F16F16F16F16 (U32 words on halves, Call of Duty)", F16x4Abgr, 8, Float2),
        new("UCHAR4 on F32", F32R, 4, Uchar4),
        new("HALF2 on F32", F32R, 4, Half2),
        new("FLOAT on F32", F32R, 4, Float1),
        new("HALF4 on F32F32", F32F32Gr, 8, Half4),
        new("FLOAT2 on F32F32", F32F32Gr, 8, Float2),
    ];

    /// <summary>
    /// Every pair keeps its bits through the fetch. Read paths: the device's default (rasterization-order attachment
    /// access where the device has it, else the fetch pass's copy: a float copy, or the unsigned view for raw words), the
    /// fetch-pass copy forced (rasterization order masked), and a 4X multisampled scene (the multisampled copy).
    /// </summary>
    [SoftwareVulkanTheory]
    [InlineData(null, (ushort)0)]
    [InlineData("-RasterizationOrderColor", (ushort)0)]
    [InlineData(null, (ushort)2)]
    public void TheFetchedPixelWrittenBackKeepsItsBits(string? gpuQuirks, ushort multisample) => AssertBitsKept(gpuQuirks, multisample, direct: false);

    /// <summary>The same with the SPIR-V the translator writes itself.</summary>
    [SoftwareVulkanTheory]
    [InlineData(null, (ushort)0)]
    [InlineData("-RasterizationOrderColor", (ushort)0)]
    [InlineData("+TileBased", (ushort)0)]
    [InlineData(null, (ushort)2)]
    [InlineData("+TileBased", (ushort)2)]
    public void TheDirectModulesKeepTheBitsOfTheFetchedPixel(string? gpuQuirks, ushort multisample) => AssertBitsKept(gpuQuirks, multisample, direct: true);

    private void AssertBitsKept(string? gpuQuirks, ushort multisample, bool direct)
    {
        List<string> failures = Run(gpuQuirks, multisample, fragmentEnabled: true, pairs: null, out _, direct);
        Assert.True(failures.Count == 0, string.Join(" | ", failures));
    }

    /// <summary>The control: scenes whose draw writes nothing (fragment program disabled) load and store every surface
    /// unchanged, so a change in the round trip comes from the fetch or the write, not from the scene's load/store.</summary>
    [SoftwareVulkanFact]
    public void ASceneThatWritesNothingKeepsTheSurfaceBits()
    {
        List<string> failures = Run(null, 0, fragmentEnabled: false);
        Assert.True(failures.Count == 0, string.Join(" | ", failures));
    }

    /// <summary>
    /// An MSAA scene that starts with a programmable-blending draw begins its rendering (the sample load) before the
    /// draw: the raw mode the previous scene's draws left on another surface must not choose the view. A FLOAT scene on
    /// F32 (raw words through an R32_UINT view) then a FLOAT2 scene on F32F32: an R32_UINT view of the R32G32_SFLOAT
    /// sample image (texel sizes 4 and 8, invalid in Vulkan) aborted MoltenVK on macos-latest (CI of main d7912e05c);
    /// SwiftShader and lavapipe accept it, so the renderer counts such renderings and the test asserts none.
    /// </summary>
    [SoftwareVulkanFact]
    public void AnMsaaSceneNeverRendersThroughTheRawFormatOfThePreviousSurface()
    {
        Pair[] pairs =
        [
            new("FLOAT on F32", F32R, 4, Float1),
            new("FLOAT2 on F32F32", F32F32Gr, 8, Float2),
            new("HALF4 on F16F16F16F16", F16x4Abgr, 8, Half4),
            new("FLOAT on F32 again", F32R, 4, Float1),
        ];
        Run(null, 2, fragmentEnabled: true, pairs, out int foreignRawRenderings);
        Assert.Equal(0, foreignRawRenderings);
    }

    /// <summary>Which integer formats are views of which surface formats: only the ones of the same texel size.</summary>
    [Fact]
    public void ARawFormatBelongsOnlyToSurfacesOfItsTexelSize()
    {
        Assert.True(VulkanRenderer.IsRawFormatOf(Silk.NET.Vulkan.Format.R32G32Sfloat, Silk.NET.Vulkan.Format.R32G32Uint));
        Assert.False(VulkanRenderer.IsRawFormatOf(Silk.NET.Vulkan.Format.R32G32Sfloat, Silk.NET.Vulkan.Format.R32Uint));
        Assert.True(VulkanRenderer.IsRawFormatOf(Silk.NET.Vulkan.Format.R32Sfloat, Silk.NET.Vulkan.Format.R32Uint));
        Assert.False(VulkanRenderer.IsRawFormatOf(Silk.NET.Vulkan.Format.R32Sfloat, Silk.NET.Vulkan.Format.R32G32Uint));
        Assert.True(VulkanRenderer.IsRawFormatOf(Silk.NET.Vulkan.Format.R16G16B16A16Sfloat, Silk.NET.Vulkan.Format.R16G16B16A16Uint));
        Assert.True(VulkanRenderer.IsRawFormatOf(Silk.NET.Vulkan.Format.R16G16Sfloat, Silk.NET.Vulkan.Format.R16G16Uint));
        Assert.False(VulkanRenderer.IsRawFormatOf(Silk.NET.Vulkan.Format.R16G16Sfloat, Silk.NET.Vulkan.Format.R16G16B16A16Uint));
        Assert.True(VulkanRenderer.IsRawFormatOf(Silk.NET.Vulkan.Format.R8G8B8A8Unorm, Silk.NET.Vulkan.Format.R8G8B8A8Uint));
        Assert.False(VulkanRenderer.IsRawFormatOf(Silk.NET.Vulkan.Format.R8G8B8A8Unorm, Silk.NET.Vulkan.Format.Undefined));
    }

    /// <summary>The host-driver signature the control tolerates on llvmpipe only: every changed half was a signalling
    /// NaN and came back with its quiet bit set, nothing else.</summary>
    [Fact]
    public void OnlyQuietedSignallingHalvesMatchTheLlvmpipeSignature()
    {
        Assert.True(OnlyHalfSignallingNansQuieted(0x7C01FFFE, 0x7E01FFFE));
        Assert.True(OnlyHalfSignallingNansQuieted(0xFC017C01, 0xFE017E01));
        Assert.False(OnlyHalfSignallingNansQuieted(0x7E01FC00, 0x7E01FC01));   // a quiet NaN's payload changed
        Assert.False(OnlyHalfSignallingNansQuieted(0x7C01FFFE, 0x7E010000));   // the other half changed too
        Assert.False(OnlyHalfSignallingNansQuieted(0x7C00FFFE, 0x7E00FFFE));   // +Inf is not a NaN
        Assert.False(OnlyHalfSignallingNansQuieted(0x7F800001, 0x7FC00001));   // a float NaN quieted: not halves
    }

    /// <summary>The host-driver signature the multisampled run tolerates on SwiftShader only: the word was a signalling
    /// 32-bit float NaN and came back with its quiet bit set, nothing else.</summary>
    [Fact]
    public void OnlyQuietedSignallingFloatsMatchTheSwiftShaderSignature()
    {
        Assert.True(OnlyFloatSignallingNanQuieted(0x7F800001, 0x7FC00001));
        Assert.True(OnlyFloatSignallingNanQuieted(0xFF8040C0, 0xFFC040C0));
        Assert.False(OnlyFloatSignallingNanQuieted(0x7FC00001, 0x7FC00001));   // already quiet: no change to tolerate
        Assert.False(OnlyFloatSignallingNanQuieted(0x7F800000, 0x7FC00000));   // +Inf is not a NaN
        Assert.False(OnlyFloatSignallingNanQuieted(0x7F800001, 0x7FC00000));   // the payload changed too
        Assert.False(OnlyFloatSignallingNanQuieted(0x7C01FFFE, 0x7E01FFFE));   // halves quieted: not a float NaN
    }

    // SCE_GXM_COLOR_BASE_FORMAT_U5U6U5 / U1U5U5U5 / U4U4U4U4 with their swizzles (bits 20-21)
    private static readonly Pair[] s_packedPairs =
    [
        new("U4U4U4U4 ABGR", 0x50000000, 2, Uchar4),
        new("U4U4U4U4 ARGB", 0x50100000, 2, Uchar4),
        new("U4U4U4U4 RGBA", 0x50200000, 2, Uchar4),
        new("U4U4U4U4 BGRA", 0x50300000, 2, Uchar4),
        new("U5U6U5 BGR", 0x30000000, 2, Uchar4),
        new("U5U6U5 RGB", 0x30100000, 2, Uchar4),
        new("U1U5U5U5 ABGR", 0x40000000, 2, Uchar4),
        new("U1U5U5U5 ARGB", 0x40100000, 2, Uchar4),
        new("U5U5U5U1 RGBA", 0x40200000, 2, Uchar4),
        new("U5U5U5U1 BGRA", 0x40300000, 2, Uchar4),
    ];

    /// <summary>The control's neighbours: the 16-bit packed surfaces in every swizzle also load and store their bits
    /// unchanged in a scene that writes nothing (each field the guest wrote comes back: 4-bit fields survive the RGBA8
    /// image of a GPU that cannot render their order, n * 17 then rounded back).</summary>
    [SoftwareVulkanFact]
    public void ASceneThatWritesNothingKeepsEveryPackedSurface()
    {
        List<string> failures = Run(null, 0, fragmentEnabled: false, s_packedPairs);
        Assert.True(failures.Count == 0, string.Join(" | ", failures));
    }

    /// <summary>
    /// The memory path of every U8U8U8U8 swizzle (gxm.h SCE_GXM_COLOR_SWIZZLE4_*; ABGR bytes R,G,B,A, ARGB = A8R8G8B8
    /// packed: bytes B,G,R,A): the store is the inverse of the load, so a surface no draw writes keeps its bytes. ABGR
    /// and ARGB render into images in the memory order (R8G8B8A8, B8G8R8A8: raw both ways); RGBA and BGRA into R8G8B8A8
    /// holding logical components (reordered both ways). The words F8 writes into targets.txt, checked without a device.
    /// </summary>
    [Fact]
    public void EveryEightBitSwizzleStoresTheInverseOfItsLoad()
    {
        Assert.Equal("load Raw store None", VulkanRenderer.SurfaceMemoryPath(U8U8U8U8Abgr, Silk.NET.Vulkan.Format.R8G8B8A8Unorm));
        Assert.Equal("load Raw store None", VulkanRenderer.SurfaceMemoryPath(U8U8U8U8Argb, Silk.NET.Vulkan.Format.B8G8R8A8Unorm));
        Assert.Equal("load LogicalOrder store ReverseBytes", VulkanRenderer.SurfaceMemoryPath(U8U8U8U8Rgba, Silk.NET.Vulkan.Format.R8G8B8A8Unorm));
        Assert.Equal("load LogicalOrder store LogicalToBgra", VulkanRenderer.SurfaceMemoryPath(U8U8U8U8Bgra, Silk.NET.Vulkan.Format.R8G8B8A8Unorm));
        // the neighbours: F16/F32 raw words both ways
        Assert.Equal("load Raw store None", VulkanRenderer.SurfaceMemoryPath(F16F16Gr, Silk.NET.Vulkan.Format.R16G16Sfloat));
        Assert.Equal("load Raw store None", VulkanRenderer.SurfaceMemoryPath(F16x4Abgr, Silk.NET.Vulkan.Format.R16G16B16A16Sfloat));
        Assert.Equal("load Raw store None", VulkanRenderer.SurfaceMemoryPath(F32R, Silk.NET.Vulkan.Format.R32Sfloat));
        Assert.Equal("load Raw store None", VulkanRenderer.SurfaceMemoryPath(F32F32Gr, Silk.NET.Vulkan.Format.R32G32Sfloat));
    }

    /// <summary>The same on the pixel-interlock path (a device with interlock and rasterization order masked; skipped
    /// without one, as on SwiftShader).</summary>
    [SoftwareVulkanInterlockFact]
    public void TheFetchedPixelWrittenBackKeepsItsBitsThroughPixelInterlock()
    {
        List<string> failures = Run("-RasterizationOrderColor", 0, fragmentEnabled: true);
        Assert.True(failures.Count == 0, string.Join(" | ", failures));
    }

    /// <summary>The identity program of each pair reads the pixel (frag colour used) and outputs it unconverted when
    /// the register and the pixel have the same size: the generator's raw-word paths, checked without a device.</summary>
    [Fact]
    public void TheIdentityProgramReadsAndWritesTheSurface()
    {
        foreach (Pair pair in s_pairs)
        {
            GeneratedShader shader = ShaderGenerator.Generate(new GxpProgram(IdentityGxp(), 0x81000000), new ShaderHints([], [], pair.ColorFormat, false, pair.OutputFormat));
            Assert.True(shader.Glsl.Contains("last_frag", StringComparison.Ordinal) || shader.Glsl.Contains("subpassLoad", StringComparison.Ordinal)
                || shader.Glsl.Contains("imageLoad", StringComparison.Ordinal), $"{pair.Name}: the program does not read the surface");
        }
    }

    /// <summary>A native-colour fragment program that reads the surface colour and has no instructions: its output
    /// registers are the fetched pixel, written back as they are (declared half4, the output format set at creation).</summary>
    internal static byte[] IdentityGxp() => IdentityGxp(ParamType.F16, 4);

    /// <summary>The identity program declared with the given output type and component count.</summary>
    internal static byte[] IdentityGxp(ParamType outputType, byte outputComponents)
    {
        byte[] d = new byte[0x100];
        void W32(int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(offset), value);
        W32(0, 0x00505847);
        W32(8, (uint)d.Length);
        W32(0x14, GxpProgram.FlagFragment | GxpProgram.FlagNativeColorUsed | GxpProgram.FlagFragColorUsed);
        W32(0x2C, 0x60 - 0x2C);     // varyings at 0x60
        d[0x60 + 10] = (byte)outputType;
        d[0x60 + 11] = outputComponents;
        W32(0x3C, 0);
        W32(0x40, 0x100 - 0x40);
        return d;
    }

    private List<string> Run(string? gpuQuirks, ushort multisample, bool fragmentEnabled, Pair[]? pairs = null) =>
        Run(gpuQuirks, multisample, fragmentEnabled, pairs, out _);

    private List<string> Run(string? gpuQuirks, ushort multisample, bool fragmentEnabled, Pair[]? pairs, out int foreignRawRenderings, bool direct = false)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        var failures = new List<string>();
        string directPath = "";
        VulkanRenderer renderer = new(new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false, GpuQuirks = gpuQuirks, SpirvDirect = direct });
        using (HleHarness harness = new(fx, "fetchroundtrip"))
        {
            try
            {
                harness.Emu.Gpu.Backend = renderer;
                // llvmpipe (Mesa's software rasterizer, lavapipe on Linux) converts half-float colour attachments
                // through 32-bit floats even where the draw writes nothing (colour write mask 0), which sets the quiet
                // bit of signalling half NaNs (7C01 -> 7E01; x86 F16C conversion); the bit-exact transfer copies of the
                // load and store are not involved (F32 surfaces and every other half keep their bits). A host-driver
                // defect, tolerated with exactly that signature and on llvmpipe only (CI ubuntu-latest, main d7912e05c)
                bool quietsHalfSnans = renderer.DeviceName.Contains("llvmpipe", StringComparison.OrdinalIgnoreCase);
                // SwiftShader's 4X path sets the quiet bit of signalling 32-bit float NaNs on F32 / F32F32 surfaces
                // (7F800001 -> 7FC00001) with the raw integer copies, views and SAMPLE_ZERO resolve the renderer uses
                // (fix/r96b); the NVIDIA driver keeps them (the same test, VK_DRIVER_FILES=nv-vk64.json, all bits kept)
                // and the half surfaces keep every bit on both. A host-driver defect, tolerated with exactly that
                // signature, on SwiftShader's multisampled scenes only
                bool quietsFloatSnans = multisample != 0 && renderer.DeviceName.Contains("SwiftShader", StringComparison.OrdinalIgnoreCase);
                var workload = new RendererTextureTests.Workload(harness, multisample, scaleMode: multisample != 0 ? 1u : 0u);
                try
                {
                    Gxm gxm = harness.Module<Gxm>();
                    byte[] gxp = IdentityGxp();
                    foreach (Pair pair in pairs ?? s_pairs)
                    {
                        byte[] pairGxp = pair.OutputType == ParamType.F16 && pair.OutputComponents == 4 ? gxp : IdentityGxp(pair.OutputType, pair.OutputComponents);
                        string? mismatch = RoundTrip(harness, gxm, workload, pair, workload.CreateFragmentProgram(pairGxp, pair.OutputFormat), multisample != 0 ? 1u : 0u, fragmentEnabled, quietsHalfSnans, quietsFloatSnans);
                        if (mismatch == null)
                        {
                            continue;
                        }

                        if (mismatch.StartsWith(HostQuietedHalves, StringComparison.Ordinal) || mismatch.StartsWith(HostQuietedFloats, StringComparison.Ordinal))
                        {
                            Console.WriteLine($"host driver defect, not asserted: {pair.Name}: {mismatch}");
                            continue;
                        }

                        if ((pair.OpenBug && fragmentEnabled) || pair.LoadStoreBug)
                        {
                            Console.WriteLine($"open bug, not asserted: {pair.Name}: {mismatch}");
                        }
                        else
                        {
                            failures.Add($"{pair.Name}: {mismatch}");
                        }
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
                directPath = renderer.DescribeForDiagnostics();
                foreignRawRenderings = renderer.ForeignRawFormatRenderings;
                renderer.Dispose();
            }
        }

        Assert.Matches(direct ? @"shader path: direct \(\d+ direct, 0 by GLSL\)" : "shader path: glsl;", directPath);
        return failures;
    }

    /// <summary>Two scenes of the identity draw over a surface filled with <see cref="s_words"/>; null when the memory
    /// after them is the memory before, else the first differing words.</summary>
    /// <summary>Prefix of a mismatch made only of signalling half NaNs the host driver quieted (see Run).</summary>
    private const string HostQuietedHalves = "host quieted signalling half NaNs: ";

    /// <summary>Prefix of a mismatch made only of signalling 32-bit float NaNs the host driver quieted (see Run).</summary>
    private const string HostQuietedFloats = "host quieted signalling float NaNs: ";

    /// <summary>Whether <paramref name="actual"/> is the signalling float NaN <paramref name="expected"/> (exponent all
    /// ones, mantissa non-zero, quiet bit 0x00400000 clear) with its quiet bit set, and nothing else changed.</summary>
    private static bool OnlyFloatSignallingNanQuieted(uint expected, uint actual)
    {
        bool signalling = (expected & 0x7F800000) == 0x7F800000 && (expected & 0x007FFFFF) != 0 && (expected & 0x00400000) == 0;
        return signalling && actual == (expected | 0x00400000);
    }

    /// <summary>Whether every half of <paramref name="actual"/> equals the one of <paramref name="expected"/> or is that
    /// signalling NaN (exponent all ones, mantissa non-zero, quiet bit 0x0200 clear) with its quiet bit set.</summary>
    private static bool OnlyHalfSignallingNansQuieted(uint expected, uint actual)
    {
        bool quieted = false;
        for (int shift = 0; shift < 32; shift += 16)
        {
            uint expectedHalf = (expected >> shift) & 0xFFFF;
            uint actualHalf = (actual >> shift) & 0xFFFF;
            if (expectedHalf == actualHalf)
            {
                continue;
            }

            bool signalling = (expectedHalf & 0x7C00) == 0x7C00 && (expectedHalf & 0x03FF) != 0 && (expectedHalf & 0x0200) == 0;
            if (!signalling || actualHalf != (expectedHalf | 0x0200))
            {
                return false;
            }

            quieted = true;
        }

        return quieted;
    }

    private static string? RoundTrip(HleHarness harness, Gxm gxm, RendererTextureTests.Workload workload, Pair pair, uint program, uint scaleMode, bool fragmentEnabled, bool quietsHalfSnans,
        bool quietsFloatSnans = false)
    {
        int bytes = W * H * pair.PixelBytes;
        uint data = harness.Alloc((uint)bytes);
        byte[] before = new byte[bytes];
        for (int i = 0; i < bytes / 4; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(before.AsSpan(i * 4), s_words[i % s_words.Length]);
        }

        before.CopyTo(GuestMemory.Span(data, bytes));
        uint surface = harness.Alloc(0x40);
        Assert.Equal(0, Call(gxm, "sceGxmColorSurfaceInit", surface, pair.ColorFormat, 0u, scaleMode, 0u, (uint)W, (uint)H, (uint)W, data));
        workload.Color = surface;
        for (int scene = 0; scene < 2; scene++)
        {
            Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, surface, 0u));
            Invoke(gxm, "sceGxmSetVertexProgram", workload.Ctx, workload.Vp);
            Invoke(gxm, "sceGxmSetFragmentProgram", workload.Ctx, program);
            Invoke(gxm, "sceGxmSetFrontDepthFunc", workload.Ctx, 0x01C00000u); // SCE_GXM_DEPTH_FUNC_ALWAYS
            Invoke(gxm, "sceGxmSetCullMode", workload.Ctx, 0u);
            Invoke(gxm, "sceGxmSetFrontFragmentProgramEnable", workload.Ctx, fragmentEnabled ? 0u : 0x00200000u); // SCE_GXM_FRAGMENT_PROGRAM_DISABLED
            Assert.Equal(0, Call(gxm, "sceGxmSetVertexStream", workload.Ctx, 0u, workload.Verts));
            Assert.Equal(0, Call(gxm, "sceGxmDraw", workload.Ctx, 0u, 0u, workload.IdxPair, 6u));
            Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
            Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
        }

        harness.Emu.Gpu.WaitIdle();
        byte[] after = GuestMemory.ReadSpan(data, bytes).ToArray();
        if (after.AsSpan().SequenceEqual(before))
        {
            return null;
        }

        var differences = new List<string>();
        int count = 0;
        bool hostSignature = quietsHalfSnans && !fragmentEnabled && pair.ColorFormat is F16F16Gr or F16x4Abgr;
        bool hostFloatSignature = quietsFloatSnans && pair.ColorFormat is F32R or F32F32Gr;
        for (int i = 0; i < bytes / 4; i++)
        {
            uint expected = BinaryPrimitives.ReadUInt32LittleEndian(before.AsSpan(i * 4));
            uint actual = BinaryPrimitives.ReadUInt32LittleEndian(after.AsSpan(i * 4));
            if (expected != actual)
            {
                hostSignature = hostSignature && OnlyHalfSignallingNansQuieted(expected, actual);
                hostFloatSignature = hostFloatSignature && OnlyFloatSignallingNanQuieted(expected, actual);
                count++;
                if (differences.Count < 4)
                {
                    differences.Add($"word {i}: {expected:X8} -> {actual:X8}");
                }
            }
        }

        string changed = $"{count} words changed ({string.Join(", ", differences)})";
        return hostSignature ? HostQuietedHalves + changed : hostFloatSignature ? HostQuietedFloats + changed : changed;
    }
}
