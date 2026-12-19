using System.Buffers.Binary;
using VitaSharp.Core.Gxm.Shader;

namespace VitaSharp.Tests;

/// <summary>
/// Colour output of native-colour fragment programs created with an explicit output register format (Tearaway: half4
/// declared, UCHAR4 output registers, colour packed to U8 by the program itself), with instructions from its menu.
/// </summary>
[Collection("guest")]
public class NativeColorOutputTests
{
    // pa0.x = VPCK.U8.F16 scaled (pa0.z, pa0.w); pa0.y = VPCK.F16 sa0; o0..o1 = VMOV.F16 pa0..pa1 (fs A726102642A48D16)
    private static readonly ulong[] s_packedBytes = [0x40810A3EA01D8100, 0x40810B52E0000000, 0x3880042185000000];
    // o0..o1 = VPCK.F16.U8 scaled r0 (fs 124F80244364D367, the final full-screen pass)
    private static readonly ulong[] s_halfColour = [0x4081017D201D8000];

    // LittleBigPlanet UI blend tail (fs 57824E964A7FD2D2, declared uchar4, created with HALF4): pa0 = VPCK.U8.F16
    // scaled pa0..pa1, r0 = SOP2 blend of pa0 over the framebuffer colour o0 (packed bytes), o0 = VBW r0
    private static readonly ulong[] s_byteBlend = [0x40850A3EA01D8000, 0x8180821C90000000, 0x50A1000920000000];

    /// <summary>A native-colour fragment GXP declaring an F16x4 output (or <paramref name="output"/>), running <paramref name="code"/>.</summary>
    private static GxpProgram Program(ulong[] code, uint extraFlags = 0, ParamType output = ParamType.F16, byte components = 4)
    {
        byte[] d = new byte[0x100 + code.Length * 8];
        void W32(int o, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(o), v);
        W32(0x14, GxpProgram.FlagFragment | GxpProgram.FlagNativeColorUsed | extraFlags);
        W32(0x2C, 0x60 - 0x2C); // varyings
        d[0x60 + 10] = (byte)output; // output parameter type
        d[0x60 + 11] = components; // output components
        W32(0x3C, (uint)code.Length);
        W32(0x40, 0x100 - 0x40); // primary program
        for (int i = 0; i < code.Length; i++)
        {
            W32(0x100 + i * 8, (uint)code[i]);
            W32(0x104 + i * 8, (uint)(code[i] >> 32));
        }
        var p = new GxpProgram(d, 0x81000000);
        // the reader must give back the instructions in the order written
        Assert.Equal(code[0], p.ReadInstruction(p.PrimaryProgramStart, 0));
        return p;
    }

    private static PixelModule Generate(ulong[] code, uint outputFormat) => GenerateOn(code, 0x00000000, outputFormat);

    /// <summary>The single-sampled and the multisampled copy of the pixel, as images of words or of floats.</summary>
    private static readonly string[] s_wordCopies = ["set3.b0: uint 2D", "set3.b1: uint 2D of samples"];
    private static readonly string[] s_floatCopies = ["set3.b0: float 2D", "set3.b1: float 2D of samples"];

    private static readonly (string, string) s_fetchedWords = (PixelModule.WholeWords(PixelModule.OneSampleCopy), PixelModule.WholeWords(PixelModule.SamplesCopy));
    private static readonly (string, string) s_fetchedHalves = (PixelModule.PackedHalves(PixelModule.OneSampleCopy), PixelModule.PackedHalves(PixelModule.SamplesCopy));
    private static readonly (string, string) s_fetchedColour = (PixelModule.OneSampleCopy, PixelModule.SamplesCopy);

    /// <summary>No store to the word packs a pair of floats into halves.</summary>
    private static void AssertNeverPackedAsHalves(PixelModule module, string word)
    {
        string[] values = [.. module.Reader.StoresTo(word).Select(store => module.Reader.Describe(store.Operands[1]))];
        Assert.NotEmpty(values);
        Assert.DoesNotContain(values, value => value.Contains("PackHalf2x16", StringComparison.Ordinal));
    }

    [Fact]
    public void PackedBytesInO0AreTheColourWithUchar4()
    {
        Assert.Equal(PixelModule.BytesColour, Generate(s_packedBytes, 1).Colour);
    }

    [Fact]
    public void HalfColourInO0IsConvertedWithUchar4()
    {
        Assert.Equal(PixelModule.HalvesColour, Generate(s_halfColour, 1).Colour);
    }

    [Fact]
    public void DeclaredOutputFormatKeepsTheDeclaredType()
    {
        Assert.Equal(PixelModule.HalvesColour, Generate(s_packedBytes, 0).Colour);
    }

    [Fact]
    public void DeclaredBytesStayBytesWithHalf4()
    {
        var module = PixelModule.Of(Program(s_byteBlend, GxpProgram.FlagFragColorUsed, ParamType.U8), new ShaderHints([], [], 0x00000000, false, 5));
        // the framebuffer colour is preloaded as packed bytes and the blended bytes are the colour
        Assert.Equal(PixelModule.BytesColour, module.Colour);
        Assert.Contains("BitFieldInsert", module.Fetched("o[0].x"), StringComparison.Ordinal);
        AssertNeverPackedAsHalves(module, "o[0].x");
    }

    [Fact]
    public void UnconditionalF16MoveCopiesBits()
    {
        // through unpackHalf2x16/packHalf2x16 the packed bytes forming half NaNs would be canonicalised
        PixelModule module = Generate(s_packedBytes, 1);
        foreach (string component in new[] { "x", "y" })
        {
            AssertNeverPackedAsHalves(module, $"o[0].{component}");
            // each half of the word is inserted as it is in the source, with no conversion on the way
            string bits = $"Bitcast<uint>({module.Reader.SourceOf($"pa[0].{component}", depth: 100)})";
            string low = $"BitFieldInsert(Bitcast<uint>(o[0].{component}), BitFieldUExtract({bits}, 0, 16), 0, 16)";
            string both = $"Bitcast<float>(BitFieldInsert({low}, BitFieldUExtract({bits}, 16, 16), 16, 16))";
            Assert.Equal(both, module.Reader.SourceOf($"o[0].{component}", depth: 100));
        }
    }

    // what the framebuffer-fetch preload gives o0.x (programmable blending)
    private static string FetchPreload(ulong[] code, uint flags)
    {
        var module = PixelModule.Of(Program(code, flags), new ShaderHints([], [], 0x00000000, false, 1));
        Assert.Equal(s_fetchedColour, module.FetchedCopies("o[0].x"));
        return module.Fetched("o[0].x");
    }

    [Fact]
    public void FragColourIsFetchedAsPackedBytesWithUchar4()
    {
        // Tearaway's blend programs copy o0 and unpack it as bytes (VBW + SOP2): the fetch packs the pixel into o0.x
        string fetch = FetchPreload(s_halfColour, GxpProgram.FlagFragColorUsed);
        Assert.Contains("BitFieldInsert", fetch, StringComparison.Ordinal);
        Assert.DoesNotContain("PackHalf2x16", fetch, StringComparison.Ordinal);
    }

    [Fact]
    public void FragColourIsFetchedInTheDeclaredTypeWithFlag4()
    {
        // fs FBCBF73FF511C077 (pause cross-fade) / CED46C72A7EE1040 (intro camera sky) blend o0 with F16 instructions
        string fetch = FetchPreload(s_halfColour, GxpProgram.FlagFragColorUsed | GxpProgram.FlagFragColorDeclared);
        Assert.Contains("PackHalf2x16", fetch, StringComparison.Ordinal);
        Assert.DoesNotContain("BitFieldInsert", fetch, StringComparison.Ordinal);
    }

    // Assassin's Creed III Liberation G-buffer tail (fs 256C5AF9CD46C573, declared half4, created with HALF4, F32F32
    // surface): pa0.x = VPCK.U8.F16 albedo, pa0.y = two VPCK.S8.F16 normal halves, o0..o1 = VMOV pa0..pa1
    private static readonly ulong[] s_gbufferWords = [0x40810A3EA01D8000, 0x40810A4EA0250100, 0x40810A72A0270102, 0x3880054183000000];

    private static PixelModule GenerateOn(ulong[] code, uint colorFormat, uint outputFormat) =>
        PixelModule.Of(Program(code), new ShaderHints([], [], colorFormat, false, outputFormat));

    /// <summary>The output is an unsigned one and gets the first <paramref name="words"/> output register words as they are,
    /// in components of <paramref name="bits"/> bits.</summary>
    private static void AssertRawColour(PixelModule module, int words, int bits)
    {
        Assert.Equal(bits, module.Shader.RawColorBits);
        Assert.Equal(["uint4 out0"], module.Outputs);
        Assert.Equal(PixelModule.RawWords(words, bits), module.Colour);
    }

    /// <summary>The output is a float one and gets the colour <paramref name="colour"/>, converted from the registers.</summary>
    private static void AssertConvertedColour(PixelModule module, string colour)
    {
        Assert.Equal(0, module.Shader.RawColorBits);
        Assert.Equal(["float4 out0"], module.Outputs);
        Assert.Equal(colour, module.Colour);
    }

    /// <summary>The rule of this class, its two sides on one program: the packed words go out as they are where the surface
    /// keeps the register, and as the colour they hold where it does not.</summary>
    [Fact]
    public void RawWordsReachTheOutputWithoutAConversion()
    {
        AssertRawColour(GenerateOn(s_gbufferWords, 0x11000000, 5), words: 2, bits: 32);
        AssertRawColour(GenerateOn(s_gbufferWords, 0x01000000, 5), words: 2, bits: 16);
        AssertConvertedColour(GenerateOn(s_gbufferWords, 0x00000000, 5), PixelModule.BytesColour);
        AssertConvertedColour(GenerateOn(s_halfColour, 0x01000000, 5), PixelModule.HalvesColour);
    }

    /// <summary>The native-colour program without instructions of RendererFetchRoundTripTests (declared half4): with
    /// <paramref name="readsPixel"/> its output registers start as the fetched pixel.</summary>
    private static GxpProgram IdentityProgram(bool readsPixel)
    {
        byte[] bytes = RendererFetchRoundTripTests.IdentityGxp();
        if (!readsPixel)
        {
            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(0x14)) & ~GxpProgram.FlagFragColorUsed;
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0x14), flags);
        }

        return new GxpProgram(bytes, 0x81000000);
    }

    [Fact]
    public void PackedWordsOnF32F32SurfaceAreStoredAsRawBits()
    {
        // the 64-bit output register goes to the 8-byte pixel unconverted: the game samples the surface back as
        // U8U8U8U8 albedo at +0 and S8S8S8S8 normal at +4. Read as bytes of o0.x into a float view, the albedo became
        // two floats and the normal was dropped (cyan/yellow noise over the whole scene)
        AssertRawColour(GenerateOn(s_gbufferWords, 0x11000000, 5), words: 2, bits: 32);
    }

    [Fact]
    public void FetchedWordsOnF32F32SurfaceAreTheRawRegisterWords()
    {
        // the decal blend programs of the same G-buffer (fs E75AC07A68CC79A1) read the pixel and SOP2 its packed
        // bytes: the fetch must give back o0.x/o0.y as the surface's words, not as four halves, and the blended words
        // go out raw too (the bushes/decals were blue-green noise)
        var module = PixelModule.Of(Program(s_gbufferWords, GxpProgram.FlagFragColorUsed), new ShaderHints([], [], 0x11000000, false, 5));
        Assert.Equal(s_fetchedWords, module.FetchedWords(2));
        AssertRawColour(module, words: 2, bits: 32);
    }

    [Theory]
    [InlineData(0x11000000u, 5u)] // HALF4 on F32F32 (the decal programs)
    [InlineData(0x11000000u, 7u)] // FLOAT2 on F32F32
    [InlineData(0x10800000u, 1u)] // UCHAR4 on F32
    [InlineData(0x10800000u, 8u)] // FLOAT on F32
    public void FetchedRawWordsAreReadThroughAnIntegerImage(uint colorFormat, uint outputFormat)
    {
        // packed bytes are denormal/NaN float patterns (an RGBA8 albedo word with alpha 0 is a denormal): through the
        // R32G32_SFLOAT copy a float texel fetch may flush or canonicalise them, and the decals of fs E75AC07A68CC79A1
        // wrote the altered words back where their alpha test kept the pixel (blue/green noise on the ground). The
        // single-sampled copy is an unsigned-integer image whose words become the registers' bits unchanged
        var module = PixelModule.Of(Program(s_gbufferWords, GxpProgram.FlagFragColorUsed), new ShaderHints([], [], colorFormat, false, outputFormat));
        int words = colorFormat == 0x11000000 ? 2 : 1;
        Assert.True(module.Shader.FetchesRawWords);
        Assert.Equal(s_wordCopies, module.Images);
        Assert.Equal(s_fetchedWords, module.FetchedWords(words));
        AssertRawColour(module, words, bits: 32);
    }

    [Theory]
    [InlineData(0x11000000u, 1u)] // UCHAR4 on F32F32: converted colour
    [InlineData(0x00000000u, 5u)] // U8U8U8U8 surface
    [InlineData(0x11000000u, 0u)] // no explicit register format
    // half-float surfaces whose pixel is not the register's size, or swizzled (HALF4 on F16F16F16F16 was here until
    // fix/r96b: it reads the halves unconverted, FetchingProgramOnAHalfSurfaceOfItsRegisterSizeKeepsTheHalves)
    [InlineData(0x01000000u, 6u)] // HALF2 (4 bytes) on F16F16F16F16 (8 bytes)
    [InlineData(0x00800000u, 5u)] // HALF4 (8 bytes) on F16F16 (4 bytes)
    [InlineData(0x01100000u, 5u)] // swizzled F16F16F16F16 surface
    public void ConvertedColourFetchKeepsTheFloatCopy(uint colorFormat, uint outputFormat)
    {
        var module = PixelModule.Of(Program(s_gbufferWords, GxpProgram.FlagFragColorUsed), new ShaderHints([], [], colorFormat, false, outputFormat));
        Assert.False(module.Shader.FetchesRawWords);
        Assert.Equal(s_floatCopies, module.Images);
        Assert.Equal(s_fetchedColour, module.FetchedCopies("o[0].x"));
    }

    /// <summary>
    /// A native-colour program that reads the pixel of a half-float surface whose pixel is exactly its output register
    /// (the register format it was created with, or the declared half4 / half2) gets the halves unconverted and stores
    /// them back the same way, as the Vita's tile buffer does: through the float copy and the converted output, +Inf
    /// came back 7FFF on SwiftShader, NaN signs and payloads 7FFF on SwiftShader and the NVIDIA driver, and UCHAR4 words
    /// on F16F16 FF000000 (RendererFetchRoundTripTests). Both copies are unsigned images (16-bit components).
    /// </summary>
    [Theory]
    [InlineData(0x01000000u, 5u, 2)] // HALF4 on F16F16F16F16
    [InlineData(0x01000000u, 7u, 2)] // FLOAT2 on F16F16F16F16
    [InlineData(0x01000000u, 0u, 2)] // declared half4 on F16F16F16F16
    [InlineData(0x00800000u, 1u, 1)] // UCHAR4 on F16F16
    [InlineData(0x00800000u, 6u, 1)] // HALF2 on F16F16
    [InlineData(0x00800000u, 8u, 1)] // FLOAT on F16F16
    public void FetchingProgramOnAHalfSurfaceOfItsRegisterSizeKeepsTheHalves(uint colorFormat, uint outputFormat, int words)
    {
        var module = PixelModule.Of(IdentityProgram(readsPixel: true), new ShaderHints([], [], colorFormat, false, outputFormat));
        Assert.True(module.Shader.FetchesRawWords);
        Assert.Equal(s_wordCopies, module.Images);
        Assert.Equal(s_fetchedHalves, module.FetchedWords(words));
        Assert.False(module.Uses(GlslStd450.PackHalf2x16));
        AssertRawColour(module, words, bits: 16);
    }

    /// <summary>The neighbours of the one above that keep the float copy: a declared half4 on F16F16 (8 bytes on 4), a
    /// program that does not read the pixel, and the multisampled input-attachment variant (the renderer reads a raw
    /// program's pixel there through a copy). The pixel-interlock variant reads the halves unconverted too, through the
    /// surface's 16-bit unsigned storage view (feat/msaareal: before, the renderer never took interlock for such a
    /// program and the variant converted).</summary>
    [Fact]
    public void HalfSurfaceProgramsOutsideThatCaseKeepTheirPath()
    {
        var declaredOnHalf2 = PixelModule.Of(IdentityProgram(readsPixel: true), new ShaderHints([], [], 0x00800000, false, 0));
        Assert.False(declaredOnHalf2.Shader.FetchesRawWords);
        Assert.Equal(s_floatCopies, declaredOnHalf2.Images);
        AssertConvertedColour(declaredOnHalf2, PixelModule.HalvesColour);
        var noFetch = PixelModule.Of(IdentityProgram(readsPixel: false), new ShaderHints([], [], 0x01000000, false, 5));
        Assert.False(noFetch.Shader.FetchesRawWords);
        Assert.Empty(noFetch.Images);
        AssertConvertedColour(noFetch, PixelModule.HalvesColour);
        var interlock = PixelModule.Of(IdentityProgram(readsPixel: true), new ShaderHints([], [], 0x01000000, false, 5) with { FetchInterlock = true });
        Assert.True(interlock.Shader.FetchesRawWords);
        Assert.Equal(16, interlock.Shader.RawColorBits);
        Assert.Equal(["set3.b6: coherent uint 2D, rgba16ui"], interlock.Images);
        Assert.Equal($"set3.b6, {PixelModule.Here}, private0", interlock.PixelWrite);
        Assert.Equal(PixelModule.RawWords(2, 16), interlock.LastValue("private0"));
        Assert.Empty(interlock.Outputs);
        var interlockOnHalf2 = PixelModule.Of(IdentityProgram(readsPixel: true), new ShaderHints([], [], 0x00800000, false, 0) with { FetchInterlock = true });
        Assert.False(interlockOnHalf2.Shader.FetchesRawWords);
        Assert.Equal(0, interlockOnHalf2.Shader.RawColorBits);
        Assert.Equal(PixelModule.HalvesColour, interlockOnHalf2.LastValue("private0"));
        var input = PixelModule.Of(IdentityProgram(readsPixel: true), new ShaderHints([], [], 0x01000000, false, 5) with { FetchInputAttachment = true });
        Assert.False(input.Shader.FetchesRawWords);
        Assert.Equal(["set3.b2: float subpass of samples"], input.Images);
        AssertConvertedColour(input, PixelModule.HalvesColour);
    }

    [Theory]
    [InlineData(0x11000000u, 7u, 2)] // FLOAT2 on F32F32: two words
    [InlineData(0x10800000u, 1u, 1)] // UCHAR4 on F32: one word
    [InlineData(0x10800000u, 6u, 1)] // HALF2 on F32: one word
    [InlineData(0x10800000u, 8u, 1)] // FLOAT on F32: one word
    public void RegisterThatFillsAFloatChannelPixelIsStoredAsRawBits(uint colorFormat, uint outputFormat, int words)
    {
        AssertRawColour(GenerateOn(s_gbufferWords, colorFormat, outputFormat), words, bits: 32);
    }

    [Theory]
    [InlineData(0x11000000u, 1u)] // UCHAR4 (4 bytes) on F32F32 (8 bytes): sizes differ
    [InlineData(0x10800000u, 5u)] // HALF4 (8 bytes) on F32 (4 bytes)
    [InlineData(0x00000000u, 5u)] // U8U8U8U8 surface: converted colour, as before
    [InlineData(0x01000000u, 6u)] // HALF2 (4 bytes) on F16F16F16F16 (8 bytes): sizes differ
    [InlineData(0x00800000u, 5u)] // HALF4 (8 bytes) on F16F16 (4 bytes)
    [InlineData(0x01100000u, 5u)] // swizzled F16F16F16F16 surface: host layout differs
    [InlineData(0x11000000u, 0u)] // not created with an explicit register format: declared type, as before
    [InlineData(0x01000000u, 0u)] // F16F16F16F16 without an explicit register format: declared type
    public void OtherSurfacesAndRegisterSizesKeepTheConvertedColour(uint colorFormat, uint outputFormat)
    {
        // with a register format the program's packed bytes are the colour; without one, the declared halves (read as
        // floats on F32F32, OutputType)
        string declared = colorFormat == 0x11000000 ? PixelModule.FloatsColour : PixelModule.HalvesColour;
        AssertConvertedColour(GenerateOn(s_gbufferWords, colorFormat, outputFormat), outputFormat != 0 ? PixelModule.BytesColour : declared);
    }

    [Fact]
    public void PackedWordsOnF16x4SurfaceAreStoredAsRawBits()
    {
        // HELLDIVERS G-buffer (fs 5CA57D88E2153AF0, declared half4, created with HALF4, 960x544 F16F16F16F16 surface):
        // the 64-bit output register goes to the pixel unconverted and the surface is sampled back as U8U8U8U8 albedo
        // at +0 and S8S8S8S8 normal at +4. Read as the bytes of o0.x into the half view, the albedo became four halves
        // and the normal was dropped (green, saturated ships and planet on the title screen)
        PixelModule module = GenerateOn(s_gbufferWords, 0x01000000, 5);
        AssertRawColour(module, words: 2, bits: 16);
        Assert.Equal(0, (int)module.Shader.TileWord1);
    }

    [Theory]
    [InlineData(1u)] // UCHAR4 on F16F16
    [InlineData(6u)] // HALF2 on F16F16
    public void PackedWordOnF16F16SurfaceIsStoredAsRawBits(uint outputFormat)
    {
        AssertRawColour(GenerateOn(s_gbufferWords, 0x00800000, outputFormat), words: 1, bits: 16);
    }

    [Theory]
    [InlineData(0x01000000u, 2)] // U32x2 on F16F16F16F16: two words
    [InlineData(0x00800000u, 1)] // U32 on F16F16: one word
    public void FetchedU32WordsOnHalfSurfaceAreReadThroughAnIntegerImage(uint colorFormat, int words)
    {
        // Call of Duty: Black Ops Declassified's bullet-hole decals (fs 0FB56AA17769C0EA, declared U32x2, F16F16F16F16
        // G-buffer sampled back as a 1440-wide U8U8U8U8 texture) read the pixel and blend its packed bytes. Read
        // through the R16G16B16A16_SFLOAT copy, the halves that packed bytes form as NaNs (alpha 0xFF) came back
        // canonicalised: the albedo's blue byte was lost and the decal quad showed as a blue-purple square with pink
        // dots. The copy is read as unsigned 16-bit components and packed into the register words unchanged
        var module = PixelModule.Of(Program(s_gbufferWords, GxpProgram.FlagFragColorUsed, ParamType.U32, (byte)words),
            new ShaderHints([], [], colorFormat, false, 0));
        Assert.True(module.Shader.FetchesRawWords);
        Assert.Equal(s_wordCopies, module.Images);
        Assert.Equal(s_fetchedHalves, module.FetchedWords(words)); // only the words of the pixel: one on F16F16
        AssertRawColour(module, words, bits: 16);
    }

    [Theory]
    [InlineData(0x00000000u, 1)] // U32 on U8U8U8U8: 8-bit raw output, float copy as before
    [InlineData(0x01000000u, 1)] // U32 (4 bytes) on F16F16F16F16 (8 bytes): converted
    [InlineData(0x01100000u, 2)] // swizzled F16F16F16F16 surface: host layout differs
    public void OtherU32FetchesKeepTheFloatCopy(uint colorFormat, int words)
    {
        var module = PixelModule.Of(Program(s_gbufferWords, GxpProgram.FlagFragColorUsed, ParamType.U32, (byte)words),
            new ShaderHints([], [], colorFormat, false, 0));
        Assert.False(module.Shader.FetchesRawWords);
        Assert.Equal(s_floatCopies, module.Images);
        Assert.Equal(s_fetchedColour, module.FetchedCopies("o[0].x"));
    }

    [Fact]
    public void U32WordsOnHalfSurfaceWithoutFetchHaveNoFetchBindings()
    {
        // the G-buffer programs that only write (fs B67606CF980BA135) are unchanged: raw halves out, nothing read
        var module = PixelModule.Of(Program(s_gbufferWords, 0, ParamType.U32, 2), new ShaderHints([], [], 0x01000000, false, 0));
        AssertRawColour(module, words: 2, bits: 16);
        Assert.False(module.Shader.FetchesRawWords);
        Assert.Empty(module.Images);
    }

    [Fact]
    public void HalfColourOnF16x4SurfaceKeepsTheConvertedColour()
    {
        // a real half colour in o0 (VPCK.F16.U8) is the colour the float attachment receives, and keeps blending
        AssertConvertedColour(GenerateOn(s_halfColour, 0x01000000, 5), PixelModule.HalvesColour);
    }

    [Fact]
    public void OutputFormatChangesTheHintKeyOnlyWhenSet()
    {
        var plain = new ShaderHints([0x0C000000], [], 0);
        Assert.Equal(plain.Key(), (plain with
        {
            OutputRegisterFormat = 0
        }).Key());
        Assert.NotEqual(plain.Key(), (plain with
        {
            OutputRegisterFormat = 1
        }).Key());
        Assert.NotEqual((plain with
        {
            OutputRegisterFormat = 1
        }).Key(), (plain with
        {
            OutputRegisterFormat = 5
        }).Key());
    }
}
