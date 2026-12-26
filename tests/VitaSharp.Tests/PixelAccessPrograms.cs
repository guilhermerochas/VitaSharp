using VitaSharp.Core.Gxm.Shader;

namespace VitaSharp.Tests;

/// <summary>Programs that read the pixel they shade, in every form the renderer asks for, and every colour output.</summary>
internal static class PixelAccessPrograms
{
    // colour surfaces and output register formats, as GXM numbers them
    private const uint Bytes = 0, Halves = 0x01000000, TwoHalves = 0x00800000, TwoFloats = 0x11000000, OneFloat = 0x10800000;
    private const uint GreenOnly = 0xF0100000, SmallFloats = 0x41000000;
    private const uint Uchar4 = 1, Half4 = 5, Float1 = 8;

    /// <summary>The colour whose green is in the three components, whatever value it is.</summary>
    private const string GreenThreeTimes = @"^(out0|private0) = float4\((\S+\.y), \2, \2, ";

    /// <param name="Shown">what it is there for: texts the lines of <see cref="Access"/> must have</param>
    /// <param name="Pattern">a line of them, when the text depends on the module</param>
    internal sealed record PixelCase(string Name, string[] Shown, byte[] Gxp, ShaderHints Hints, string Pattern = "")
    {
        public override string ToString() => Name;
    }

    /// <summary>What a module declares and does (<see cref="SpirvModules.Lines"/>), its images of the pixel and the store of the
    /// pixel interlock.</summary>
    internal static string[] Access(GeneratedShader shader)
    {
        var module = PixelModule.Of(shader);
        bool writes = module.Reader.Find(SpirvOp.ImageWrite).Any();
        return [.. module.Reader.Lines(), .. module.Images, .. writes ? new[] { module.PixelWrite } : []];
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
            new("copy", [PixelModule.OneSampleCopy], s_fetching, bytes),
            new("input", ["ImageRead(set3.b2, int2(0))"], s_fetching, bytes with { FetchInputAttachment = true, FetchInputSingleSample = true }),
            new("input of samples", ["ImageRead(set3.b2, int2(0), 64, "], s_fetching, bytes with { FetchInputAttachment = true }),
            new("interlock", ["ExecutionMode 9"], s_fetching, bytes with { FetchInterlock = true }),
            new("interlock and discard", ["Kill"], SpirvDirectParityTests.DiscardingGxp(GxpProgram.FlagFragColorUsed), bytes with { FetchInterlock = true }),
            new("interlock and clip planes", ["if FOrdLessThan(in14, 0)", "Kill"], s_fetching, bytes with { FetchInterlock = true, FragmentClip = ShaderGenerator.FragmentClipFar }),
            new("bytes of a copy", ["Round(FMul(FClamp(", PixelModule.OneSampleCopy], identity, native),
            new("bytes of an input", ["Round(FMul(FClamp("], identity, native with { FetchInputAttachment = true, FetchInputSingleSample = true }),
            new("bytes by interlock", ["Round(FMul(FClamp("], identity, native with { FetchInterlock = true }),
            new("two words", [PixelModule.WholeWords(PixelModule.OneSampleCopy)], identity, Pixel(TwoFloats, Half4)),
            new("one word", [PixelModule.WholeWords(PixelModule.OneSampleCopy)], identity, Pixel(OneFloat, Float1)),
            new("words of halves", [PixelModule.PackedHalves(PixelModule.OneSampleCopy)], RendererFetchRoundTripTests.IdentityGxp(ParamType.U32, 2), Pixel(Halves)),
            new("word of halves", [PixelModule.PackedHalves(PixelModule.OneSampleCopy)], RendererFetchRoundTripTests.IdentityGxp(ParamType.U32, 1), Pixel(TwoHalves)),
            new("tile word of a copy", [$"ImageFetch(Image(set3.b4), {PixelModule.Here}, 2, 0).x"], reader, native with { TileWord1 = true }),
            new("tile word of an input", ["ImageRead(set3.b3, int2(0), 64, "], reader, native with { TileWord1 = true, FetchInputAttachment = true }),
            new("tile word written", ["out1 = Bitcast<uint>(o[0].y)"], RendererTileWordTests.WriterGxp(), native with { TileWord1 = true }),
            new("words of an input", ["set3.b2: uint subpass", "Bitcast<float"], identity, Pixel(TwoFloats, Half4) with { FetchInputAttachment = true, FetchInputSingleSample = true }),
            new("words of halves of an input", ["set3.b2: uint subpass", "ShiftLeftLogical(ImageRead(set3.b2, int2(0)).y, 16)"], words, Pixel(Halves) with { FetchInputAttachment = true, FetchInputSingleSample = true }),
            new("halves by interlock", ["set3.b6: coherent float 2D, rgba16f"], s_fetching, Pixel(Halves) with { FetchInterlock = true }),
            new("words of halves by interlock", ["set3.b6: coherent uint 2D, rgba16ui", $"set3.b6, {PixelModule.Here}, private0"], words, Pixel(Halves) with { FetchInterlock = true }),
            new("bytes by interlock of samples", ["set3.b6: coherent float 2D of samples, rgba8", "private0, 64, SampleId"], identity, native with { FetchInterlock = true, InterlockSamples = true }),
            new("halves by interlock of samples", ["set3.b6: coherent float 2D of samples, rgba16f"], s_fetching, Pixel(Halves) with { FetchInterlock = true, InterlockSamples = true }),
            new("words of halves by interlock of samples", ["set3.b6: coherent uint 2D of samples, rgba16ui", "private0, 64, SampleId"], words, Pixel(Halves) with { FetchInterlock = true, InterlockSamples = true }),
            new("raw floats", ["Output uint4 out0", "out0 = local"], Output(ParamType.U32, 2), Pixel(TwoFloats)),
            new("raw halves", ["Output uint4 out0", "out0 = uint4(BitwiseAnd(local", "65535u"], Output(ParamType.U32, 2), Pixel(Halves)),
            new("raw bytes", ["Output uint4 out0", "out0 = uint4(BitwiseAnd(local", "255u", ", 24))"], Output(ParamType.U32, 1), Pixel(Bytes)),
            new("float bits", ["out0 = Bitcast<uint4>("], Output(ParamType.F32, 4), Pixel(TwoFloats) with { FloatBitsOutput = true }),
            new("one component", [], Output(ParamType.F32, 4), Pixel(GreenOnly), Pattern: GreenThreeTimes),
            new("one component by interlock", [], s_fetching, Pixel(GreenOnly) with { FetchInterlock = true }, Pattern: GreenThreeTimes),
            new("no negative colour", ["out0 = float4(FMax(pa[0].x, 0), "], Output(ParamType.F32, 4), Pixel(SmallFloats)),
        ];
    }

    private static byte[] Output(ParamType type, byte components) => RendererTextureTests.SamplingFragmentGxp(output: type, outputComponents: components);
}
