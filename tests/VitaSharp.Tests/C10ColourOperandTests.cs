using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Renderer.Vulkan;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// C10 colour operands of the colour (SOP) instructions and the C10 iterated colour.
/// <para>The SGX colour instructions (SOP2, SOP3, SOPWM = SOP2M) take a 7-bit register number per operand; with the
/// per-operand colour format control on, its bit 6 is a format select (PowerVR SGX DDK: sgxdefs.h
/// <c>EURASIA_USE_FMTSELECT 0x40</c>; usp/hwinst.c, <c>USP_FMTCTL_U8_OR_C10</c>: set = C10, clear = U8, and the register
/// is the number without the bit). A fragment varying whose type field is 0x10000000 is a C10 ("fixed") colour: four
/// 10-bit components over two registers (Vita3K create_fragment_inputs).</para>
/// <para>Front Wars (PSM runtime PCSI00010) modulates its sprites with them: the iterated colour is C10 in pa0..pa1,
/// the texture is packed F16 to C10 in pa2..pa3, SOP2M multiplies pa0 by pa2 with both operands numbered 64 and 66
/// (bit 6 = C10) and the result is unpacked from C10 to the F16 output. Read as registers 64/66 (never written) and with
/// the colour stored as U8 in pa0, every sprite came out with alpha 0: the title screen stayed black.</para>
/// </summary>
[Collection("guest")]
public sealed class C10ColourOperandTests(GuestMemoryFixture fx)
{
    private const int W = 64, H = 64;

    /// <summary>VPCK pa2..pa3 = C10(F16 pa2..pa3) (the texture); SOP2M pa0 = pa0 * pa2 (operands 64, 66, dest 64: C10);
    /// VPCK pa0..pa1 = F16(C10 pa0..pa1) (the output). The words of Front Wars' sprite program (fs 8A9C4E93E2FCD2D8).</summary>
    internal static readonly ulong[] s_spriteCode = [0x40810BFEA0598100, 0x90807982A8002042, 0x40810F7EA01D8000];

    /// <summary>The text program's SOP2M (fs C57F36D483C4B7DD; operands the other way round, numbers 66 and 64, alpha
    /// only: pa0.a = pa2.a * pa0.a) between the sprite program's VPCKs: white text tinted by the glyph's alpha.</summary>
    internal static readonly ulong[] s_swappedCode = [0x40810BFEA0598100, 0x90800982A8002140, 0x40810F7EA01D8000];

    /// <summary>
    /// A fragment program with one varying descriptor, as Front Wars' sprite programs have: the iterated colour 0
    /// (C10 x4, two registers, pa0..pa1) and, through the same descriptor, a non-dependent read of texture coordinate 0
    /// through unit 3 stored as F16 x4 in the next two registers (pa2..pa3). Output: F16 x4 from pa0.
    /// </summary>
    internal static byte[] ColourTimesTextureGxp(ulong[] code)
    {
        byte[] d = new byte[0x180 + code.Length * 8];
        void W32(int o, uint v) => System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(o), v);
        W32(0, 0x00505847);
        W32(8, (uint)d.Length);
        W32(0x14, GxpProgram.FlagFragment);
        W32(0x2C, 0x100 - 0x2C);    // varyings at 0x100
        d[0x100 + 10] = (byte)ParamType.F16;
        d[0x100 + 11] = 4;          // output: F16x4 from pa0
        d[0x100 + 12] = 1;          // one varying descriptor
        W32(0x110, 0x20);           // descriptors at 0x130
        W32(0x130, 0x1EC0A900);     // colour 0 (0xA000), C10 (0x10000000), four components, texture coordinate 0
        W32(0x134, 3);              // texture unit 3
        W32(0x138, 0x50);           // colour: two registers; texture: two registers
        W32(0x13C, 2 << 4);         // texture stored as F16
        W32(0x3C, (uint)code.Length);
        W32(0x40, 0x180 - 0x40);    // primary program
        for (int i = 0; i < code.Length; i++)
        {
            W32(0x180 + i * 8, (uint)code[i]);
            W32(0x184 + i * 8, (uint)(code[i] >> 32));
        }
        return d;
    }

    /// <summary>The vertex program of the render test: position (o0..o3) and texture coordinate 0 (o8..o11) = the vertex
    /// (pa0..pa3), as the workload's, and colour 0 (o4..o7) = its w (1.0): white.</summary>
    /// <summary>VMOV.F32 o[dest], o[dest+1] = pa0.w, pa0.w (one repeat of two words, swizzle WWWW).</summary>
    private static ulong MovF32WwOutputFromPa0(uint destWord) => UsseEncoding.Encode("00111pppstrydecbmmaanoooiwwwwkllffgghhhhjjjjjjqqqqqquuuuuuvvvvvv",
        ('s', 1), ('o', 5 /* F32 */), ('w', 3 /* WWWW */), ('h', 3), ('l', 1 /* output bank */), ('j', destWord / 2), ('f', 2 /* primary attributes */));

    internal static byte[] WhiteColourVertexGxp()
    {
        ulong[] code =
        [
            UsseEncoding.MovF32OutputFromPa(0, 0),
            MovF32WwOutputFromPa0(4),
            MovF32WwOutputFromPa0(6),
            UsseEncoding.MovF32OutputFromPa(8, 0),
        ];
        byte[] d = RendererTextureTests.VertexGxp();
        Array.Resize(ref d, 0x100 + code.Length * 8);
        void W32(int o, uint v) => System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(o), v);
        W32(8, (uint)d.Length);
        W32(0x60 + 16, 0x800);      // vertex outputs 1: colour 0
        W32(0x3C, (uint)code.Length);
        for (int i = 0; i < code.Length; i++)
        {
            W32(0x100 + i * 8, (uint)code[i]);
            W32(0x104 + i * 8, (uint)(code[i] >> 32));
        }
        return d;
    }

    /// <summary>The input stores of a generated fragment shader: from main() to the first translated instruction.</summary>
    private static string Inputs(string glsl)
    {
        int start = glsl.IndexOf("void main()", StringComparison.Ordinal);
        return glsl[start..glsl.IndexOf("// 0:", start, StringComparison.Ordinal)];
    }

    private static string Glsl(ulong[] code) =>
        ShaderGenerator.Generate(new GxpProgram(ColourTimesTextureGxp(code), 0x81000000), new ShaderHints([], [], 0, false, 0)).Glsl;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ColourOperandsWithTheFormatBitReadTheC10Registers(bool swapped)
    {
        string glsl = Glsl(swapped ? s_swappedCode : s_spriteCode);
        // registers 64 and 66 do not exist in the program: bit 6 selects C10, the registers are pa0 and pa2
        Assert.False(glsl.Contains("pa[16]", StringComparison.Ordinal), glsl);
        Assert.Contains("vec4 pa[8] =", glsl, StringComparison.Ordinal); // the minimum: no array grown for a register 64
        // the SOP2M reads pa0 (colour) and pa2 (texture) as C10: rgb in the first word, alpha in the second
        Assert.Contains("unpackC10(pa[0].x)", glsl, StringComparison.Ordinal);
        Assert.Contains("unpackC10(pa[0].z)", glsl, StringComparison.Ordinal);
        Assert.Contains("unpackC10(pa[0].w)", glsl, StringComparison.Ordinal);
    }

    [Fact]
    public void TheC10IteratedColourFillsTwoRegisters()
    {
        string glsl = Glsl(s_spriteCode);
        // C10: rgb packed in pa0, alpha in pa1 (not four bytes in pa0)
        string inputs = Inputs(glsl);
        Assert.Contains("pa[0].x = packC10(", inputs, StringComparison.Ordinal);
        Assert.Contains("pa[0].y = packC10(", inputs, StringComparison.Ordinal);
        Assert.DoesNotContain("bitfieldInsert(", inputs, StringComparison.Ordinal);
    }

    /// <summary>
    /// The neighbours that must not change: SOP2M operands below 64 stay U8 registers of their own number, and a
    /// U8 iterated colour (type field 0) stays four bytes in one register.
    /// </summary>
    [Fact]
    public void OperandsBelow64AndU8ColoursAreUnchanged()
    {
        // SOP2M pa0 = pa0 * pa2 with the numbers 0, 2, 0 (no format bit): U8 bytes, as before
        ulong u8Sop = 0x90807982A8002042 & ~((0x40ul << 21) | (0x40ul << 7) | 0x40ul);
        string glsl = Glsl([u8Sop]);
        Assert.Contains("bitfieldExtract(floatBitsToUint(pa[0].x), 0, 8)", glsl, StringComparison.Ordinal);
        Assert.Contains("bitfieldExtract(floatBitsToUint(pa[0].z), 0, 8)", glsl, StringComparison.Ordinal);

        byte[] u8Colour = ColourTimesTextureGxp([u8Sop]);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(u8Colour.AsSpan(0x130), 0x0EC0A900);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(u8Colour.AsSpan(0x138), 0x40);
        string u8 = ShaderGenerator.Generate(new GxpProgram(u8Colour, 0x81000000), new ShaderHints([], [], 0, false, 0)).Glsl;
        string inputs = Inputs(u8);
        Assert.Contains("bitfieldInsert(t1, t0.w, 24, 8);", inputs, StringComparison.Ordinal);
        Assert.DoesNotContain("packC10(", inputs, StringComparison.Ordinal);
    }

    /// <summary>SETFC (special, MOE control, operation 5) with word 0 bit 8 clear turns the colour format control off
    /// (sgxdefs.h EURASIA_USE0_MOECTRL_SETFC_COL_SETFMTCTL): bit 6 is then part of the register number again (U8
    /// register 64); with the bit set it stays a format select. Compiled programs of other titles start with a SETFC
    /// that clears both controls (word FD10000000000000).</summary>
    [Theory]
    [InlineData(0xFD10000000000000ul, false)]
    [InlineData(0xFD10000000000100ul, true)]
    public void SetfcTurnsTheColourFormatSelectOnAndOff(ulong setfc, bool c10)
    {
        string glsl = Glsl([setfc, .. s_spriteCode]);
        // off: U8 bytes of register 64 (pa[16].x); on: no register 64 at all
        Assert.Equal(!c10, glsl.Contains("bitfieldExtract(floatBitsToUint(pa[16].x), 0, 8)", StringComparison.Ordinal));
        Assert.Equal(c10, !glsl.Contains("pa[16]", StringComparison.Ordinal));
    }

    /// <summary>
    /// F8: a program that reads a primary attribute register nothing wrote (no input fills it, no earlier instruction
    /// writes it) gets a translator warning, so the capture's shaders.tsv and report flag it instead of "ok". Front
    /// Wars' sprite programs read pa64/pa66 so before the C10 bit was decoded; here a SETFC that turns the format
    /// select off makes the same words read registers 64 and 66. The decoded program reads only written registers.
    /// </summary>
    [Fact]
    public void ReadingANeverWrittenPaRegisterIsFlaggedInTheShaderTable()
    {
        ShaderCorpusEntry flagged = ShaderCorpusTable.Evaluate("TEST00000", new GxpProgram(ColourTimesTextureGxp([0xFD10000000000000ul, .. s_spriteCode]), 0x81000000), null);
        Assert.Equal(ShaderVerdict.TranslatorWarning, flagged.Verdict);
        Assert.Contains("reads pa64 (register never written", flagged.Detail, StringComparison.Ordinal);
        Assert.Contains("reads pa66 (register never written", flagged.Detail, StringComparison.Ordinal);

        ShaderCorpusEntry sprite = ShaderCorpusTable.Evaluate("TEST00000", new GxpProgram(ColourTimesTextureGxp(s_spriteCode), 0x81000000), null);
        Assert.Equal(ShaderVerdict.Ok, sprite.Verdict);

        // the workload's programs (inputs and texture reads in pa0..pa3, vertex attribute in pa0) stay without the warning
        Assert.Equal(ShaderVerdict.Ok, ShaderCorpusTable.Evaluate("TEST00000", new GxpProgram(RendererTextureTests.SamplingFragmentGxp(), 0x81000000), null).Verdict);
        Assert.Equal(ShaderVerdict.Ok, ShaderCorpusTable.Evaluate("TEST00000", new GxpProgram(RendererTextureTests.VertexGxp(), 0x81000000), null).Verdict);
    }

    /// <summary>
    /// Rendered (SwiftShader): a white C10 colour times the texture gives the texture, alpha included; the reference is
    /// the same texture drawn by the workload's plain sampling program into the same surface format.
    /// </summary>
    [SoftwareVulkanFact]
    public void WhiteColourTimesTheTextureDrawsTheTexture()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        byte[] reference, modulated, swapped;
        VulkanRenderer renderer = new(new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false });
        using (HleHarness harness = new(fx, "c10sop"))
        {
            try
            {
                harness.Emu.Gpu.Backend = renderer;
                var workload = new RendererTextureTests.Workload(harness);
                try
                {
                    Gxm gxm = harness.Module<Gxm>();
                    uint texture = workload.Textures[workload.TextureFormats.IndexOf(TexBase.U8U8U8U8)];
                    reference = Draw(harness, gxm, workload, workload.Fp, texture);
                    workload.Vp = workload.CreateVertexProgram(WhiteColourVertexGxp());
                    modulated = Draw(harness, gxm, workload, workload.CreateFragmentProgram(ColourTimesTextureGxp(s_spriteCode), 0), texture);
                    swapped = Draw(harness, gxm, workload, workload.CreateFragmentProgram(ColourTimesTextureGxp(s_swappedCode), 0), texture);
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

        Near(reference, modulated, 2, "colour * texture");
        // the text: colour kept (white), alpha = texture alpha * colour alpha
        byte[] whiteText = (byte[])reference.Clone();
        for (int i = 0; i < whiteText.Length; i += 4)
        {
            whiteText[i] = 255;
            whiteText[i + 1] = 255;
            whiteText[i + 2] = 255;
        }

        Near(whiteText, swapped, 2, "alpha-only texture * colour");
    }

    private static byte[] Draw(HleHarness harness, Gxm gxm, RendererTextureTests.Workload workload, uint program, uint texture)
    {
        uint surface = harness.Alloc(0x40);
        uint data = harness.Alloc(W * H * 4);
        GuestMemory.Fill(data, 0x5A, W * H * 4);
        Assert.Equal(0, Call(gxm, "sceGxmColorSurfaceInit", surface, 0u, 0u, 0u, 0u, (uint)W, (uint)H, (uint)W, data));
        workload.Color = surface;
        workload.RunWith(program, texture);
        harness.Emu.Gpu.WaitIdle();
        return GuestMemory.ReadSpan(data, W * H * 4).ToArray();
    }

    private static void Near(byte[] expected, byte[] actual, int tolerance, string what)
    {
        int differ = 0;
        int first = -1;
        for (int i = 0; i < expected.Length; i++)
        {
            if (Math.Abs(expected[i] - actual[i]) > tolerance)
            {
                differ++;
                if (first < 0)
                {
                    first = i;
                }
            }
        }

        Assert.True(differ == 0,
            $"{what}: {differ} of {expected.Length} bytes differ (first at byte {first}: expected {(first < 0 ? 0 : expected[first])}, stored {(first < 0 ? 0 : actual[first])})");
    }
}
