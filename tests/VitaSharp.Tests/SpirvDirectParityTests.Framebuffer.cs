using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using VitaSharp.Core.Gxm.Shader;

namespace VitaSharp.Tests;

/// <summary>
/// Programs that read the pixel they shade, in every form the renderer asks for, and every colour output. The software GPU
/// draws them in RendererTileWordTests and RendererFetchRoundTripTests (all but the pixel interlock, which it lacks); here
/// the modules are compared with the ones glslang wrote (the family "framebuffer" of <see cref="FrozenShaders"/>).
/// </summary>
public sealed partial class SpirvDirectParityTests
{
    /// <summary>The module's pixel access: its capabilities, extensions, execution modes, image types and the variables'
    /// decorations in alphabetical order, then the image and interlock instructions in their own, with their operands that
    /// are not numbers of the module.</summary>
    private static string PixelAccess(byte[] module)
    {
        const uint Block = 2, DescriptorSet = 34, InputAttachmentIndex = 43;
        // SPIR-V opcodes
        const uint Extension = 10, ExecutionMode = 16, Capability = 17, TypeImage = 25, Decorate = 71;
        const uint ImageFetch = 95, ImageRead = 98, ImageWrite = 99, Kill = 252, BeginInterlock = 5364, EndInterlock = 5365;
        var declared = new List<string>();
        var instructions = new List<string>();
        ReadOnlySpan<uint> words = MemoryMarshal.Cast<byte, uint>(module)[5..];
        while (words.Length > 0)
        {
            int length = (int)(words[0] >> 16);
            uint op = words[0] & 0xFFFF;
            string Operands(ReadOnlySpan<uint> operands) => $"{op}: {string.Join(' ', operands.ToArray())}";
            switch (op)
            {
                case Capability or Extension:
                    declared.Add(Operands(words[1..length]));
                    break;
                case ExecutionMode:
                    declared.Add(Operands(words[2..length]));
                    break;
                case Decorate when words[2] is (<= DescriptorSet and not Block) or InputAttachmentIndex:
                    declared.Add(Operands(words[2..length]));
                    break;
                case TypeImage:
                    declared.Add(Operands(words[3..length]));
                    break;
                case ImageFetch or ImageRead:
                    instructions.Add($"{op}: {(length > 5 ? words[5] : 0)}");
                    break;
                case ImageWrite or BeginInterlock or EndInterlock or Kill:
                    instructions.Add($"{op}");
                    break;
            }

            words = words[length..];
        }

        return string.Join('\n', declared.Order(StringComparer.Ordinal).Concat(instructions));
    }

    private const string FramebufferFamily = "framebuffer", FrozenFragment = "fragment";

    /// <summary>The scene of one module: the same program with other hints or options is another module.</summary>
    private static string PixelScene(PixelAccessPrograms.PixelCase pixel, bool perSample) => $"{pixel}, {(perSample ? "each sample" : "one sample")}";

    private static string GammaScene(bool samples) => samples ? "interlock with gamma of samples" : "interlock with gamma";

    private static readonly byte[] s_gammaGxp = RendererTextureTests.SamplingFragmentGxp(fragColor: true);

    /// <summary>The programs whose frozen modules are the family "framebuffer".</summary>
    internal static FrozenShaders.Case[] FramebufferCases =>
    [
        .. PixelAccessPrograms.Cases().SelectMany(pixel => new[] { true, false }.Select(perSample => new FrozenShaders.Case(PixelScene(pixel, perSample), FrozenFragment, pixel.Gxp))),
        .. new[] { false, true }.Select(samples => new FrozenShaders.Case(GammaScene(samples), FrozenFragment, s_gammaGxp)),
    ];

    /// <summary>The frozen module of the only program of a scene, found by the key of the program, its hints and its options;
    /// the scene is kept by the caller after the comparison.</summary>
    private static (FrozenShaders.Scene Scene, byte[] Module) FrozenPixelAccess(FrozenShaders family, string name, byte[] gxp, ShaderHints hints,
        in ShaderGenerator.DeviceOptions options, GeneratedShader shader)
    {
        FrozenShaders.Scene scene = family.SceneOf(name, [new(name, FrozenFragment, gxp)], options, FrozenShaders.RecordsNow ? FrozenShaders.Compile : null);
        byte[]? module = scene.Spirv(new GxpProgram(gxp, 0x81000000), hints, shader);
        Assert.Empty(scene.Problems());
        return (scene, module!);
    }

    [Fact]
    [Trait("ShaderReference", FramebufferFamily)]
    public void EveryPixelReadIsWrittenAsTheFrozenModule()
    {
        string? validator = Validator();
        var family = FrozenShaders.Load(FramebufferFamily);
        foreach (PixelAccessPrograms.PixelCase pixel in PixelAccessPrograms.Cases())
        {
            foreach (bool perSample in new[] { true, false })
            {
                ShaderGenerator.DeviceOptions options = s_options with { PerSampleFramebufferFetch = perSample };
                GeneratedShader shader = Direct(pixel.Gxp, pixel.Hints, options);
                Assert.True(shader.Spirv != null, $"{pixel}: {shader.NoModuleReason}");
                string[] access = PixelAccessPrograms.Access(shader);
                string[] missing = [.. pixel.Shown.Where(text => !access.Any(line => line.Contains(text, StringComparison.Ordinal)))];
                Assert.True(missing.Length == 0, $"{pixel}: no {string.Join("; ", missing)} in\n{string.Join('\n', access)}");
                Assert.True(access.Any(line => Regex.IsMatch(line, pixel.Pattern)), $"{pixel}: no {pixel.Pattern} in\n{string.Join('\n', access)}");
                string name = PixelScene(pixel, perSample);
                (FrozenShaders.Scene scene, byte[] frozen) = FrozenPixelAccess(family, name, pixel.Gxp, pixel.Hints, options, shader);
                Assert.Equal($"{name}\n{PixelAccess(frozen)}", $"{name}\n{PixelAccess(shader.Spirv)}");
                string error = validator == null ? "" : Validate(validator, shader.Spirv);
                Assert.True(error.Length == 0, $"{name}: {error}");
                scene.Keep();
            }
        }
    }

    /// <summary>The comparison sees a module in the place of another: each way to reach the pixel is described apart.</summary>
    [Fact]
    public void TheFrozenModulesOfEachWayToReachThePixelDiffer()
    {
        string[] ways =
        [
            "copy", "input", "input of samples", "interlock", "interlock and discard", "two words", "tile word of a copy", "tile word of an input",
            "halves by interlock", "words of halves by interlock", "halves by interlock of samples", "words of halves by interlock of samples",
        ];
        var family = FrozenShaders.Load(FramebufferFamily);
        ILookup<string, string> described = ways.ToLookup(way => PixelAccess(family.Module(way + ", each sample", FrozenFragment)), StringComparer.Ordinal);
        Assert.Empty(described.Where(same => same.Count() > 1).Select(same => string.Join(" = ", same)));
    }

    /// <summary>The conversions of a surface with gamma: the curves' instructions are the ones glslang wrote, and the GLSL is
    /// the one without the direct path.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("ShaderReference", FramebufferFamily)]
    public void TheInterlockOfASurfaceWithGammaIsWrittenAsGlslangWritesIt(bool samples)
    {
        var hints = new ShaderHints([0, 0, 0, 0x0C000000], [], 0, FetchInterlock: true, InterlockSrgb: true, InterlockSamples: samples);
        GeneratedShader shader = Direct(s_gammaGxp, hints, s_options);

        AssertValid(shader);
        Assert.Equal(ShaderGenerator.Generate(new GxpProgram(s_gammaGxp, 0x81000000), hints, s_options).Glsl, shader.Glsl);
        (FrozenShaders.Scene scene, byte[] frozen) = FrozenPixelAccess(FrozenShaders.Load(FramebufferFamily), GammaScene(samples), s_gammaGxp, hints, s_options, shader);
        Assert.Equal(PixelAccess(frozen), PixelAccess(shader.Spirv!));
        Assert.Equal(Curves(frozen), Curves(shader.Spirv!));
        scene.Keep();
    }

    /// <summary>The instructions of GLSL.std.450 in their order, and the float constants of the curves.</summary>
    private static string Curves(byte[] module)
    {
        const uint ExtInst = 12, Constant = 43;
        float[] curves = [12.92f, 0.055f, 1.055f, 2.4f, 0.04045f, (float)(1.0 / 2.4), 0.0031308f];
        IEnumerable<float> constants = Operands(module, Constant).Select(operands => BitConverter.UInt32BitsToSingle(operands[2]));
        return string.Join(' ', Operands(module, ExtInst).Select(operands => operands[3])) + " | " + string.Join(' ', constants.Where(curves.Contains).Order());
    }
}
