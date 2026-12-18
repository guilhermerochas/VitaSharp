using VitaSharp.Core.Gxm.Shader;

namespace VitaSharp.Tests;

/// <summary>Programs that read the pixel they shade, in every form the renderer asks for, and every colour output.</summary>
internal static class PixelAccessPrograms
{
    // colour surfaces and output register formats, as GXM numbers them
    private const uint Bytes = 0, Halves = 0x01000000, TwoHalves = 0x00800000, TwoFloats = 0x11000000, OneFloat = 0x10800000;
    private const uint GreenOnly = 0xF0100000, SmallFloats = 0x41000000;
    private const uint Uchar4 = 1, Half4 = 5, Float1 = 8;

    /// <param name="Glsl">the GLSL it is there for</param>
    internal sealed record PixelCase(string Name, string Glsl, byte[] Gxp, ShaderHints Hints)
    {
        public override string ToString() => Name;
    }

    private static readonly byte[] s_fetching = RendererTextureTests.SamplingFragmentGxp(fragColor: true);

    private static ShaderHints Pixel(uint surface, uint registers = 0) => new([0, 0, 0, 0x0C000000], [], surface, false, registers);

    public static PixelCase[] Cases()
    {
        ShaderHints bytes = Pixel(Bytes), native = Pixel(Bytes, Uchar4);
        byte[] identity = RendererFetchRoundTripTests.IdentityGxp(), reader = RendererTileWordTests.ReaderGxp();
        byte[] words = RendererFetchRoundTripTests.IdentityGxp(ParamType.U32, 2);
        return
        [
            new("copy", ": texelFetch(last_frag_tex, ivec2(gl_FragCoord.xy), 0))", s_fetching, bytes),
            new("input", "subpassLoad(last_frag_in)", s_fetching, bytes with { FetchInputAttachment = true, FetchInputSingleSample = true }),
            new("input of samples", "subpassLoad(last_frag_in, ", s_fetching, bytes with { FetchInputAttachment = true }),
            new("interlock", "layout(early_fragment_tests) in;", s_fetching, bytes with { FetchInterlock = true }),
            new("interlock and discard", " discard;", SpirvDirectParityTests.DiscardingGxp(GxpProgram.FlagFragColorUsed), bytes with { FetchInterlock = true }),
            new("interlock and clip planes", "if (clippedFragment()) discard;", s_fetching, bytes with { FetchInterlock = true, FragmentClip = ShaderGenerator.FragmentClipFar }),
            new("bytes of a copy", "round(clamp(", identity, native),
            new("bytes of an input", "round(clamp(", identity, native with { FetchInputAttachment = true, FetchInputSingleSample = true }),
            new("bytes by interlock", "round(clamp(", identity, native with { FetchInterlock = true }),
            new("two words", ": uintBitsToFloat(texelFetch(last_frag_words, ", identity, Pixel(TwoFloats, Half4)),
            new("one word", ": uintBitsToFloat(texelFetch(last_frag_words, ", identity, Pixel(OneFloat, Float1)),
            new("words of halves", ": lastFragHalfWords(", RendererFetchRoundTripTests.IdentityGxp(ParamType.U32, 2), Pixel(Halves)),
            new("word of halves", ": lastFragHalfWords(", RendererFetchRoundTripTests.IdentityGxp(ParamType.U32, 1), Pixel(TwoHalves)),
            new("tile word of a copy", ": texelFetch(tile_word1_tex, ivec2(gl_FragCoord.xy), 0).x)", reader, native with { TileWord1 = true }),
            new("tile word of an input", "subpassLoad(tile_word1_in, ", reader, native with { TileWord1 = true, FetchInputAttachment = true }),
            new("tile word written", "out_tile_word1 = floatBitsToUint(o[0].y);", RendererTileWordTests.WriterGxp(), native with { TileWord1 = true }),
            new("words of an input", "uintBitsToFloat(subpassLoad(last_frag_in))", identity, Pixel(TwoFloats, Half4) with { FetchInputAttachment = true, FetchInputSingleSample = true }),
            new("words of halves of an input", "lastFragHalfWords(subpassLoad(last_frag_in))", words, Pixel(Halves) with { FetchInputAttachment = true, FetchInputSingleSample = true }),
            new("halves by interlock", "rgba16f) uniform coherent image2D ", s_fetching, Pixel(Halves) with { FetchInterlock = true }),
            new("words of halves by interlock", "gl_FragCoord.xy), out_raw);", words, Pixel(Halves) with { FetchInterlock = true }),
            new("bytes by interlock of samples", "gl_SampleID, out_color);", identity, native with { FetchInterlock = true, InterlockSamples = true }),
            new("halves by interlock of samples", "rgba16f) uniform coherent image2DMS ", s_fetching, Pixel(Halves) with { FetchInterlock = true, InterlockSamples = true }),
            new("words of halves by interlock of samples", "gl_SampleID, out_raw);", words, Pixel(Halves) with { FetchInterlock = true, InterlockSamples = true }),
            new("raw floats", "out_raw = raw_words;", Output(ParamType.U32, 2), Pixel(TwoFloats)),
            new("raw halves", "raw_words.y >> 16);", Output(ParamType.U32, 2), Pixel(Halves)),
            new("raw bytes", "(raw_words.x >> 16) & 0xFFu, raw_words.x >> 24);", Output(ParamType.U32, 1), Pixel(Bytes)),
            new("float bits", "out_raw = floatBitsToUint(out_color);", Output(ParamType.F32, 4), Pixel(TwoFloats) with { FloatBitsOutput = true }),
            new("one component", "out_color = vec4(out_color.ggg, out_color.a);", Output(ParamType.F32, 4), Pixel(GreenOnly)),
            new("one component by interlock", "out_color = vec4(out_color.ggg, out_color.a);", s_fetching, Pixel(GreenOnly) with { FetchInterlock = true }),
            new("no negative colour", "out_color = vec4(max(out_color.rgb, vec3(0.0)), out_color.a);", Output(ParamType.F32, 4), Pixel(SmallFloats)),
        ];
    }

    private static byte[] Output(ParamType type, byte components) => RendererTextureTests.SamplingFragmentGxp(output: type, outputComponents: components);
}
