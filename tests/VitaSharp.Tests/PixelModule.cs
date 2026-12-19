using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using VitaSharp.Core.Gxm.Shader;

namespace VitaSharp.Tests;

/// <summary>The module the translator writes for a fragment program, read for the tests of its colour: what the program
/// reads of its pixel, what leaves it and how (<see cref="SpirvReader"/>).</summary>
internal sealed partial class PixelModule
{
    // SPIR-V execution modes and capabilities
    public const uint EarlyFragmentTests = 9, PixelInterlockOrdered = 5366, SampleInterlockOrdered = 5368;
    public const uint StorageImageMultisample = 27, FragmentShaderSampleInterlock = 5363, FragmentShaderPixelInterlock = 5378;

    public const string InterlockExtension = "SPV_EXT_fragment_shader_interlock";

    /// <summary><c>ivec2(gl_FragCoord.xy)</c>.</summary>
    public const string Here = "ConvertFToS(float2(FragCoord.x, FragCoord.y))";

    // the two words of the output register, and the colour made of them: four bytes over 255, four halves, four floats
    private const string FirstWord = "Bitcast<uint>(o[0].x)", SecondWord = "Bitcast<uint>(o[0].y)";
    public const string BytesColour = $"FDiv(ConvertUToF(uint4(BitFieldUExtract({FirstWord}, 0, 8), BitFieldUExtract({FirstWord}, 8, 8), "
        + $"BitFieldUExtract({FirstWord}, 16, 8), BitFieldUExtract({FirstWord}, 24, 8))), float4(255))";
    public const string HalvesColour = $"float4(UnpackHalf2x16({FirstWord}).x, UnpackHalf2x16({FirstWord}).y, UnpackHalf2x16({SecondWord}).x, UnpackHalf2x16({SecondWord}).y)";
    public const string FloatsColour = "float4(o[0].x, o[0].y, o[0].z, o[0].w)";

    private PixelModule(GeneratedShader shader)
    {
        Assert.True(shader.Spirv != null, $"not translated: {shader.NoModuleReason}");
        Shader = shader;
        Reader = SpirvReader.Read(shader.Spirv);
    }

    public GeneratedShader Shader { get; }

    public SpirvReader Reader { get; }

    /// <summary>Translates as <see cref="ShaderGenerator.Generate(GxpProgram, ShaderHints)"/> does, with the module.</summary>
    public static PixelModule Of(GxpProgram program, ShaderHints hints) =>
        new(ShaderGenerator.Generate(program, hints, ShaderGenerator.CaptureDeviceOptions(), spirvDirect: true));

    /// <summary>The module of a program already translated.</summary>
    public static PixelModule Of(GeneratedShader shader) => new(shader);

    /// <summary>The first <paramref name="words"/> words of the output register, unconverted, as the raw output of a surface
    /// with components of <paramref name="bits"/> bits (32 or 16).</summary>
    public static string RawWords(int words, int bits)
    {
        string second = words == 2 ? SecondWord : "0u";
        return bits == 32
            ? $"uint4({FirstWord}, {second}, 0u, 0u)"
            : $"uint4(BitwiseAnd({FirstWord}, 65535u), ShiftRightLogical({FirstWord}, 16), BitwiseAnd({second}, 65535u), ShiftRightLogical({second}, 16))";
    }

    // ------------------------------------------------------------------ what it declares

    /// <summary>The outputs with a location and their types: <c>float4 out0</c>.</summary>
    public string[] Outputs =>
        [.. Variables(SpirvStorage.Output).Where(output => Reader.NameOf(output.Result).StartsWith("out", StringComparison.Ordinal))
            .Select(output => $"{Reader.TypeName(Pointee(output))} {Reader.NameOf(output.Result)}")];

    /// <summary>The images of the pixel (set 3) in the order of their bindings: <c>set3.b0: uint 2D</c>,
    /// <c>set3.b6: coherent float 2D of samples, rgba8</c>.</summary>
    public string[] Images =>
        [.. Variables(SpirvStorage.UniformConstant).Where(image => Reader.NameOf(image.Result).StartsWith("set3.", StringComparison.Ordinal))
            .Select(ImageText).Order(StringComparer.Ordinal)];

    /// <summary>An image of the pixel is read, and the first register word starts with it.</summary>
    public bool ReadsThePixel
    {
        get
        {
            bool reads = Reader.Find(SpirvOp.ImageFetch).Concat(Reader.Find(SpirvOp.ImageRead)).Any(read => Reader.Describe(read.Result).Contains("set3.", StringComparison.Ordinal));
            string fetched = Fetched("o[0].x");
            return reads && (Choice().IsMatch(fetched) || fetched.Contains("set3.", StringComparison.Ordinal));
        }
    }

    public bool HasMode(uint mode) => Reader.Find(SpirvOp.ExecutionMode).Any(declared => declared.Operands[1] == mode);

    public bool HasCapability(uint capability) => Reader.Find(SpirvOp.Capability).Any(declared => declared.Operands[0] == capability);

    public string[] Extensions =>
        [.. Reader.Find(SpirvOp.Extension).Select(extension => Encoding.UTF8.GetString(MemoryMarshal.AsBytes(extension.Words.Span)).TrimEnd('\0'))];

    public bool Uses(GlslStd450 instruction) => Reader.Find(SpirvOp.ExtInst).Any(used => used.Operands[1] == (uint)instruction);

    private IEnumerable<SpirvInstruction> Variables(SpirvStorage storage) =>
        Reader.Find(SpirvOp.Variable).Where(variable => variable.Operands[0] == (uint)storage);

    private uint Pointee(SpirvInstruction variable) => Reader.Definition(variable.Type).Operands[1];

    private string ImageText(SpirvInstruction variable)
    {
        const uint Coherent = 23, Subpass = 6;
        SpirvInstruction type = Reader.Definition(Pointee(variable));
        if (type.Op == SpirvOp.TypeSampledImage)
        {
            type = Reader.Definition(type.Operands[0]);
        }

        // texel, dimensions, depth, layers, samples, sampled, format
        ReadOnlySpan<uint> image = type.Operands;
        string coherent = Reader.Decoration(variable.Result, Coherent) != null ? "coherent " : "";
        string format = image[6] switch
        {
            0 => "",
            2 => ", rgba16f",
            4 => ", rgba8",
            31 => ", rgba16ui",
            _ => $", format {image[6]}",
        };
        return $"{Reader.NameOf(variable.Result)}: {coherent}{Reader.TypeName(image[0])} {(image[1] == Subpass ? "subpass" : "2D")}{(image[4] != 0 ? " of samples" : "")}{format}";
    }

    // ------------------------------------------------------------------ the pixel it reads

    /// <summary>What the first store to a register word gives it: the fetched pixel, before the program's instructions.</summary>
    public string Fetched(string word) => Reader.Source(Reader.StoresTo(word).First().Operands[1], depth: 100);

    /// <summary>The program starts with the words of its pixel, component by component: the first
    /// <paramref name="count"/> register words are those components of one value, whose two sources (the one-sample copy
    /// and the multisampled one) are given.</summary>
    public (string OneSample, string Samples) FetchedWords(int count)
    {
        string choice = CopyName(Fetched("o[0].x"));
        for (int word = 0; word < count; word++)
        {
            char component = "xyzw"[word];
            Assert.Equal($"merge({choice}.{component})", Fetched($"o[0].{component}"));
        }

        Assert.DoesNotContain(Reader.StoresTo($"o[0].{"xyzw"[count]}"), store => Reader.Source(store.Operands[1], depth: 100).Contains(choice + ".", StringComparison.Ordinal));
        return CopiesOf(choice);
    }

    /// <summary>The two copies of the pixel a converted fetch chooses from.</summary>
    public (string OneSample, string Samples) FetchedCopies(string word) => CopiesOf(CopyName(Fetched(word)));

    private static string CopyName(string fetched)
    {
        Match choice = Choice().Match(fetched);
        Assert.True(choice.Success, $"not a choice of the pixel's copies: {fetched}");
        return choice.Groups[1].Value;
    }

    private (string OneSample, string Samples) CopiesOf(string choice)
    {
        SpirvInstruction[] copies = [.. Reader.StoresTo(choice)];
        Assert.Equal(2, copies.Length);
        return (Reader.Source(copies[1].Operands[1]), Reader.Source(copies[0].Operands[1])); // samples ? multisampled : one-sample
    }

    /// <summary>A read of the one-sample copy (set 3 binding 0).</summary>
    public const string OneSampleCopy = $"ImageFetch(Image(set3.b0), {Here}, 2, 0)"; // 2: with a level

    /// <summary>A read of the multisampled copy (set 3 binding 1), per sample.</summary>
    public const string SamplesCopy = $"ImageFetch(Image(set3.b1), {Here}, 64, SampleId)"; // 64: with a sample

    /// <summary>Words of 32 bits as the registers' floats.</summary>
    public static string WholeWords(string read) => $"Bitcast<float4>({read})";

    /// <summary>Halves packed two by two into the registers' words.</summary>
    public static string PackedHalves(string read) =>
        $"Bitcast<float4>(uint4(BitwiseOr({read}.x, ShiftLeftLogical({read}.y, 16)), BitwiseOr({read}.z, ShiftLeftLogical({read}.w, 16)), 0u, 0u))";

    // ------------------------------------------------------------------ the colour that leaves it

    /// <summary>The value written to the colour output, as an expression of the output registers.</summary>
    public string Colour => LastValue("out0");

    /// <summary>The last value stored to <paramref name="place"/>, as an expression of the registers.</summary>
    public string LastValue(string place)
    {
        SpirvInstruction store = Reader.StoresTo(place).LastOrDefault();
        Assert.False(store.Words.IsEmpty, $"nothing is stored to {place}");
        return FromRegisters(store.Operands[1]);
    }

    /// <summary>The store of the pixel interlock, its only one: the image, the coordinate, the value and the sample.</summary>
    public string PixelWrite
    {
        get
        {
            uint[] operands = Assert.Single(Reader.Find(SpirvOp.ImageWrite)).Operands.ToArray();
            return string.Join(", ", operands.Select((operand, index) => index == 3 ? $"{operand}" : Reader.Describe(operand)));
        }
    }

    /// <summary><see cref="SpirvReader.Describe"/>, and on through the locals, each stored once.</summary>
    private string FromRegisters(uint value) => Local().Replace(Reader.Describe(value), local =>
    {
        uint stored = Assert.Single(Reader.StoresTo(local.Groups[1].Value)).Operands[1];
        if (!local.Groups[2].Success)
        {
            return FromRegisters(stored);
        }

        SpirvInstruction vector = Reader.Definition(stored);
        Assert.Equal(SpirvOp.CompositeConstruct, vector.Op);
        return FromRegisters(vector.Operands["xyzw".IndexOf(local.Groups[2].Value[0], StringComparison.Ordinal)]);
    });

    [GeneratedRegex(@"\b(local\d+)(?:\.([xyzw]))?")]
    private static partial Regex Local();

    [GeneratedRegex(@"merge\((local\d+)\.[xyzw]\)")]
    private static partial Regex Choice();
}

public sealed partial class SpirvDirectParityTests
{
    /// <summary>The module is valid for Vulkan (where spirv-val is installed).</summary>
    internal static void AssertValidModule(GeneratedShader shader) => AssertValid(shader);
}
