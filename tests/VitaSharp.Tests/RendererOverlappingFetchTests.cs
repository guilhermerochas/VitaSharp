using System.Buffers.Binary;
using System.Reflection;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Renderer.Vulkan;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// Programmable blending over overlapping primitives of ONE draw: on the Vita every fragment that reads the framebuffer
/// colour sees what the earlier primitives of the same draw wrote (the ISP/USSE process a tile's primitives in order).
/// The program here XORs an immediate into the fetched colour (the TestGame's gfx/fetch_* reader), and the draw is the
/// same full-surface triangle an even number of times: in primitive order the XORs cancel out and the surface keeps its
/// colour; a read of the colour from before the draw (a copy) gives colour ^ immediate everywhere, an unordered
/// input-attachment read gives either, per pixel.
/// <para>Small draws (up to 256 primitives) are drawn piece by piece with a barrier in between on every device, so they
/// must be exact on every device (the neighbour). Large draws read the colour in order only through rasterization-order
/// attachment access or fragment-shader interlock (VulkanRenderer.Interlock.cs): the renderer reports, per render
/// target, which colour-read path its draws took (interlock, order, undefined), and that report must be true: a
/// surface reported "interlock" or "order" is exact, "undefined (copy before the draw)" is colour ^ immediate, and a
/// device with the interlock features each case needs (pixel interlock; sample interlock and multisampled storage
/// images for MSAA) takes the interlock path. Cases: one-sample RGBA8, one-sample RGBA8 with surface gamma (sRGB),
/// one-sample F16F16F16F16 (half4 program: raw words), 4X MSAA RGBA8.</para>
/// </summary>
[Collection("guest")]
public sealed class RendererOverlappingFetchTests(GuestMemoryFixture fx)
{
    private const int W = 64, H = 64;

    /// <summary>Triangles of the large draw: more than the 256 pieces a draw is split into (FetchSplit), even.</summary>
    private const int LargeTriangles = 300;

    /// <summary>Triangles of the small draw (drawn piece by piece with a barrier between the pieces), even.</summary>
    private const int SmallTriangles = 2;

    // SCE_GXM_COLOR_FORMAT_U8U8U8U8_ABGR, SCE_GXM_COLOR_FORMAT_F16F16F16F16_ABGR
    private const uint U8U8U8U8Abgr = 0x00000000, F16x4Abgr = 0x01000000;

    // SCE_GXM_OUTPUT_REGISTER_FORMAT_UCHAR4 / HALF4
    private const uint Uchar4 = 1, Half4 = 5;

    /// <summary>One surface kind of the test.</summary>
    /// <param name="Background">every word of the surface before the draw (first word of the pixel)</param>
    /// <param name="Xor">the immediate the program XORs into its first output word</param>
    public readonly record struct Case(string Name, uint ColorFormat, int PixelBytes, uint OutputFormat, ParamType OutputType, uint Background, ushort Xor,
        bool Gamma = false, ushort Multisample = 0);

    // bytes 00 and FF only, so the sRGB case is exact through the linear conversion (decode(00) = 0, decode(FF) = 1)
    private static readonly Case s_rgba8 = new("RGBA8 1x", U8U8U8U8Abgr, 4, Uchar4, ParamType.U8, 0xFF000000, 0xFFFF);
    private static readonly Case s_srgb = new("RGBA8 1x sRGB", U8U8U8U8Abgr, 4, Uchar4, ParamType.U8, 0xFF000000, 0xFFFF, Gamma: true);
    // halves 0 and 1.0 (3C00) only: exact as halves and as floats
    private static readonly Case s_f16 = new("F16F16F16F16 1x", F16x4Abgr, 8, Half4, ParamType.F16, 0x00000000, 0x3C00);
    private static readonly Case s_msaa = new("RGBA8 MSAA 4X", U8U8U8U8Abgr, 4, Uchar4, ParamType.U8, 0xFF000000, 0xFFFF, Multisample: 2);

    public static TheoryData<string> Cases() => new() { s_rgba8.Name, s_srgb.Name, s_f16.Name, s_msaa.Name };

    private static Case ByName(string name) => new[] { s_rgba8, s_srgb, s_f16, s_msaa }.First(c => c.Name == name);

    /// <summary>
    /// The small draw is exact on every device; the large draw is exact wherever the renderer reports an ordered read
    /// (interlock or rasterization order), the copy from before the draw where it reports that, and goes through
    /// interlock on a device with the features the case needs.
    /// </summary>
    [SoftwareVulkanTheory]
    [MemberData(nameof(Cases))]
    public void OverlappingPrimitivesOfOneDrawReadWhatTheEarlierOnesWrote(string caseName) => AssertOrdered(caseName, direct: false);

    /// <summary>The same with the SPIR-V the translator writes itself (the surface with gamma falls back to GLSL).</summary>
    [SoftwareVulkanTheory]
    [MemberData(nameof(Cases))]
    public void OverlappingPrimitivesAreOrderedInTheDirectModules(string caseName) => AssertOrdered(caseName, direct: true);

    private void AssertOrdered(string caseName, bool direct)
    {
        Case c = ByName(caseName);
        (Result small, Result large, DeviceFeatures device) = Run(c, direct);

        uint keep = c.Background;
        uint once = c.Background ^ c.Xor;
        Assert.True(small.Mismatches(keep) == 0, $"{c.Name}, {SmallTriangles} overlapping triangles (pieces): {small.Describe(keep)}; path {small.Path ?? "(not reported)"}");

        bool interlockExpected = device.PixelInterlock && (c.Multisample == 0 || device.SampleInterlockMultisample);
        if (interlockExpected && large.Path != null)
        {
            Assert.True(large.Path.StartsWith("interlock", StringComparison.Ordinal),
                $"{c.Name}: the device has the interlock features of this case, the large draw took {large.Path}");
        }

        if (large.Path != null && large.Path.StartsWith("undefined (copy", StringComparison.Ordinal))
        {
            Assert.False(interlockExpected, $"{c.Name}: reported {large.Path} on a device with interlock");
            Assert.True(large.Mismatches(once) == 0, $"{c.Name}: reported {large.Path}, but the surface is not the colour read before the draw: {large.Describe(once)}");
        }
        else if (large.Path != null && large.Path.StartsWith("undefined", StringComparison.Ordinal))
        {
            Assert.False(interlockExpected, $"{c.Name}: reported {large.Path} on a device with interlock");
        }
        else
        {
            // interlock / order, or nothing reported: the primitives of the draw are ordered
            Assert.True(large.Mismatches(keep) == 0, $"{c.Name}, {LargeTriangles} overlapping triangles in one draw: {large.Describe(keep)}; path {large.Path ?? "(not reported)"}");
        }
    }

    /// <summary>
    /// A device without interlock and without rasterization-order access (SwiftShader, the CI's device): the large draw
    /// (more pieces than a small draw has) is still exact, piece by piece with a barrier in between, and the renderer
    /// reports an ordered read, not the copy from before the draw (TestGame gfx/fetch_overlap_large and _srgb read
    /// FF00FFFF on the CI).
    /// </summary>
    [SoftwareVulkanTheory]
    [MemberData(nameof(Cases))]
    public void ALargeDrawIsExactWithoutInterlock(string caseName)
    {
        Case c = ByName(caseName);
        Result large = WithWorkload(c, direct: false, (harness, gxm, workload, renderer, program) => Draw(harness, gxm, workload, renderer, c, program, LargeTriangles),
            NoOrderedReadFeatures);
        Assert.True(large.Mismatches(c.Background) == 0,
            $"{c.Name}, {LargeTriangles} overlapping triangles in one draw without interlock: {large.Describe(c.Background)}; path {large.Path ?? "(not reported)"}");
        Assert.False(large.Path?.StartsWith("undefined", StringComparison.Ordinal) == true, $"{c.Name}: reported {large.Path}");
    }

    /// <summary>The F8 draws.txt line of a draw drawn piece by piece names its pieces, and says when it is a large one.</summary>
    [Fact]
    public void TheFetchLineNamesThePiecesOfASplitDraw()
    {
        Assert.Equal("[fetch] id=7 pieces=4", VulkanRenderer.FetchPiecesLine(7, 4));
        Assert.Equal("[fetch] id=7 pieces=256", VulkanRenderer.FetchPiecesLine(7, 256));
        Assert.Equal("[fetch] id=9 pieces=300 (large: past 256, a barrier between every two)", VulkanRenderer.FetchPiecesLine(9, 300));
    }

    /// <summary>The device features that order a draw's reads of its own colour, all masked.</summary>
    private const string NoOrderedReadFeatures = "-RasterizationOrderColor,-FragmentShaderPixelInterlock,-FragmentShaderSampleInterlock";

    /// <summary>
    /// The TestGame's rectangle: two triangles that share the diagonal and do not overlap, so one copy XORs every pixel
    /// once (the diagonal included) and two copies give the colour back. Both draws are small: exact on every device.
    /// </summary>
    [SoftwareVulkanTheory]
    [MemberData(nameof(Cases))]
    public void ARectangleOfTwoTrianglesIsReadOncePerCopy(string caseName)
    {
        Case c = ByName(caseName);
        (Result one, Result two) = WithWorkload(c, direct: false, (harness, gxm, workload, renderer, program) =>
        {
            uint rectangle = harness.Alloc(64);
            float[] corners = [-1, 1, 0.5f, 1, 1, 1, 0.5f, 1, -1, -1, 0.5f, 1, 1, -1, 0.5f, 1];
            for (int i = 0; i < corners.Length; i++)
            {
                GuestMemory.Write(rectangle + (uint)i * 4, corners[i]);
            }

            return (Draw(harness, gxm, workload, renderer, c, program, 2, rectangle), Draw(harness, gxm, workload, renderer, c, program, 4, rectangle));
        });
        uint once = c.Background ^ c.Xor;
        Assert.True(one.Mismatches(once) == 0, $"{c.Name}, one copy: {one.Describe(once)}; path {one.Path ?? "(not reported)"}");
        Assert.True(two.Mismatches(c.Background) == 0, $"{c.Name}, two copies: {two.Describe(c.Background)}; path {two.Path ?? "(not reported)"}");
    }

    /// <summary>What the device offers for the interlock path.</summary>
    private readonly record struct DeviceFeatures(bool PixelInterlock, bool SampleInterlockMultisample);

    /// <summary>The surface words after a draw and the colour-read path the renderer reported for the surface.</summary>
    private readonly record struct Result(uint[] Words, int PixelWords, string? Path)
    {
        public int Mismatches(uint wanted)
        {
            int count = 0;
            for (int i = 0; i < Words.Length; i += PixelWords)
            {
                if (Words[i] != wanted)
                {
                    count++;
                }
            }

            return count;
        }

        public string Describe(uint wanted)
        {
            int count = Mismatches(wanted);
            var samples = new List<string>();
            for (int i = 0; i < Words.Length && samples.Count < 4; i += PixelWords)
            {
                if (Words[i] != wanted)
                {
                    samples.Add($"pixel {i / PixelWords}: {Words[i]:X8}");
                }
            }

            return $"{count} of {Words.Length / PixelWords} pixels are not {wanted:X8} ({string.Join(", ", samples)})";
        }
    }

    private (Result Small, Result Large, DeviceFeatures Device) Run(Case c, bool direct) =>
        WithWorkload(c, direct, (harness, gxm, workload, renderer, program) =>
        {
            Result small = Draw(harness, gxm, workload, renderer, c, program, SmallTriangles);
            Result large = Draw(harness, gxm, workload, renderer, c, program, LargeTriangles);
            return (small, large, Features(renderer));
        });

    /// <summary>Runs <paramref name="draws"/> on a new renderer with the workload and the XOR program of the case.</summary>
    private T WithWorkload<T>(Case c, bool direct, Func<HleHarness, Gxm, RendererTextureTests.Workload, VulkanRenderer, uint, T> draws, string quirks = "-RasterizationOrderColor")
    {
        using IDisposable driver = SoftwareVulkan.Use();
        // rasterization-order access masked: a device with it and with interlock (Mesa's lavapipe) takes the interlock
        // path, as NVIDIA and Intel desktop do; SwiftShader has neither
        VulkanRenderer renderer = new(new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false, GpuQuirks = quirks, SpirvDirect = direct });
        using HleHarness harness = new(fx, "overlapfetch");
        try
        {
            harness.Emu.Gpu.Backend = renderer;
            var workload = new RendererTextureTests.Workload(harness, c.Multisample, scaleMode: c.Multisample != 0 ? 1u : 0u);
            try
            {
                Gxm gxm = harness.Module<Gxm>();
                uint program = workload.CreateFragmentProgram(XorGxp(c.OutputType, c.Xor), c.OutputFormat);
                return draws(harness, gxm, workload, renderer, program);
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

    private static DeviceFeatures Features(VulkanRenderer renderer)
    {
        object core = typeof(VulkanRenderer).GetField("_core", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(renderer)!;
        bool Flag(string name) => core.GetType().GetField(name) is { } f && (bool)f.GetValue(core)!;
        return new DeviceFeatures(Flag("PixelInterlock"), Flag("SampleInterlock") && Flag("StorageImageMultisample"));
    }

    /// <summary>The colour-read path the renderer reports for the surface at <paramref name="address"/>
    /// (<c>VulkanRenderer.ColourReadPathOf</c>, the F8 targets.txt column), or null when the renderer reports none.</summary>
    private static string? ReportedPath(VulkanRenderer renderer, uint address) =>
        typeof(VulkanRenderer).GetMethod("ColourReadPathOf", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.Invoke(renderer, [address]) as string;

    /// <summary>One scene on a new surface filled with the case's background: one draw of <paramref name="triangles"/>
    /// copies of the full-surface triangle with the XOR program, or of the two triangles of <paramref name="rectangle"/>
    /// (four vertices: top left, top right, bottom left, bottom right) in turn.</summary>
    private static Result Draw(HleHarness harness, Gxm gxm, RendererTextureTests.Workload workload, VulkanRenderer renderer, Case c, uint program, int triangles, uint rectangle = 0)
    {
        int bytes = W * H * c.PixelBytes;
        uint data = harness.Alloc((uint)bytes);
        Span<byte> memory = GuestMemory.Span(data, bytes);
        memory.Clear();
        for (int i = 0; i < bytes; i += c.PixelBytes)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(memory[i..], c.Background);
        }

        ReadOnlySpan<ushort> pattern = rectangle != 0 ? [0, 1, 2, 1, 3, 2] : [0, 1, 2];
        uint indices = harness.Alloc((uint)(triangles * 3 * 2));
        for (int i = 0; i < triangles * 3; i++)
        {
            GuestMemory.Write(indices + (uint)i * 2, pattern[i % pattern.Length]);
        }

        uint surface = harness.Alloc(0x40);
        Assert.Equal(0, Call(gxm, "sceGxmColorSurfaceInit", surface, c.ColorFormat, 0u, c.Multisample != 0 ? 1u : 0u, 0u, (uint)W, (uint)H, (uint)W, data));
        if (c.Gamma)
        {
            Assert.Equal(0, Call(gxm, "sceGxmColorSurfaceSetGammaMode", surface, 0x1000u)); // SCE_GXM_COLOR_SURFACE_GAMMA_R
        }

        workload.Color = surface;
        Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, surface, 0u));
        Invoke(gxm, "sceGxmSetVertexProgram", workload.Ctx, workload.Vp);
        Invoke(gxm, "sceGxmSetFragmentProgram", workload.Ctx, program);
        Invoke(gxm, "sceGxmSetFrontDepthFunc", workload.Ctx, 0x01C00000u); // SCE_GXM_DEPTH_FUNC_ALWAYS
        Invoke(gxm, "sceGxmSetCullMode", workload.Ctx, 0u);
        Assert.Equal(0, Call(gxm, "sceGxmSetVertexStream", workload.Ctx, 0u, rectangle != 0 ? rectangle : workload.Verts));
        Assert.Equal(0, Call(gxm, "sceGxmDraw", workload.Ctx, 0u, 0u, indices, (uint)(triangles * 3)));
        Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
        Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
        harness.Emu.Gpu.WaitIdle();
        byte[] after = GuestMemory.ReadSpan(data, bytes).ToArray();
        uint[] words = new uint[bytes / 4];
        for (int i = 0; i < words.Length; i++)
        {
            words[i] = BinaryPrimitives.ReadUInt32LittleEndian(after.AsSpan(i * 4));
        }

        return new Result(words, c.PixelBytes / 4, ReportedPath(renderer, data));
    }

    /// <summary>VBW XOR, 32-bit: o0 ^= <paramref name="value"/> (the TestGame's usse_xor_output: source 1 and the
    /// destination in the output bank, source 2 an immediate), end of program.</summary>
    internal static ulong VbwXorOutput0(ushort value) =>
        (1ul << 62) | (3ul << 59) | (1ul << 50) | (1ul << 48) | ((((ulong)value >> 14) & 3ul) << 36) | (1ul << 32) | (1ul << 30) | (2ul << 28)
        | ((((ulong)value >> 7) & 0x7Ful) << 14) | ((ulong)value & 0x7Ful);

    /// <summary>A native-colour fragment program with the fragment-colour flag (its output registers start as the
    /// fetched pixel), declared <paramref name="outputType"/> x4, whose only instruction is <see cref="VbwXorOutput0"/>.</summary>
    internal static byte[] XorGxp(ParamType outputType, ushort value)
    {
        byte[] bytes = new byte[0x108];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0), 0x00505847);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8), (uint)bytes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0x14), GxpProgram.FlagFragment | GxpProgram.FlagNativeColorUsed | GxpProgram.FlagFragColorUsed);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0x2C), 0x60 - 0x2C); // varyings at 0x60
        bytes[0x60 + 10] = (byte)outputType;
        bytes[0x60 + 11] = 4;
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0x3C), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0x40), 0x100 - 0x40); // primary program at 0x100
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(0x100), VbwXorOutput0(value));
        return bytes;
    }

    /// <summary>The program's GLSL reads the surface and XORs the immediate into its first output word.</summary>
    [Fact]
    public void TheXorProgramReadsTheSurfaceAndXorsTheImmediate()
    {
        GeneratedShader shader = ShaderGenerator.Generate(new GxpProgram(XorGxp(ParamType.U8, 0xFFFF), 0x81000000), new ShaderHints([], [], U8U8U8U8Abgr, false, Uchar4));
        Assert.True(shader.Glsl.Contains("last_frag", StringComparison.Ordinal) || shader.Glsl.Contains("subpassLoad", StringComparison.Ordinal),
            "the program does not read the surface");
        Assert.Contains("65535u", shader.Glsl);
        Assert.Contains("^", shader.Glsl);
        Assert.Empty(shader.Warnings);
    }

    /// <summary>The F8 targets.txt note of the colour-read paths: the path's name alone, or each path with its count;
    /// nothing for a surface no draw read.</summary>
    [Fact]
    public void TheTargetsNoteNamesEachColourReadPath()
    {
        Assert.Equal("", VulkanRenderer.ColourReadNote(null));
        Assert.Equal("", VulkanRenderer.ColourReadNote([0, 0, 0, 0]));
        Assert.Equal(" (colour read in the draw: interlock)", VulkanRenderer.ColourReadNote([3, 0, 0, 0]));
        Assert.Equal(" (colour read in the draw: undefined (copy before the draw))", VulkanRenderer.ColourReadNote([0, 0, 1, 0]));
        Assert.Equal(" (colour read in the draw: order 2, undefined (input attachment without order) 1)", VulkanRenderer.ColourReadNote([0, 2, 0, 1]));
        // the classification of one draw
        Assert.Equal(VulkanRenderer.ColourReadPath.Interlock, VulkanRenderer.ClassifyColourRead(interlock: true, ordered: false, inputAttachment: false));
        Assert.Equal(VulkanRenderer.ColourReadPath.Order, VulkanRenderer.ClassifyColourRead(interlock: false, ordered: true, inputAttachment: true));
        Assert.Equal(VulkanRenderer.ColourReadPath.UndefinedUnordered, VulkanRenderer.ClassifyColourRead(interlock: false, ordered: false, inputAttachment: true));
        Assert.Equal(VulkanRenderer.ColourReadPath.UndefinedCopy, VulkanRenderer.ClassifyColourRead(interlock: false, ordered: false, inputAttachment: false));
    }
}
