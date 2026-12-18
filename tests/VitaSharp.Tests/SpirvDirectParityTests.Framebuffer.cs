using System.Runtime.InteropServices;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// Programs that read the pixel they shade, in every form the renderer asks for, and every colour output. The software GPU
/// draws them in RendererTileWordTests and RendererFetchRoundTripTests (all but the pixel interlock, which it lacks); here
/// the modules are compared with glslang's.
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

    [ShadercFact]
    public void EveryPixelReadAndColourOutputIsWrittenAsGlslangWritesIt()
    {
        string? validator = Validator();
        using var compiler = new ShaderCompiler(null);
        foreach (PixelAccessPrograms.PixelCase pixel in PixelAccessPrograms.Cases())
        {
            foreach (bool perSample in new[] { true, false })
            {
                GeneratedShader shader = Direct(pixel.Gxp, pixel.Hints, s_options with { PerSampleFramebufferFetch = perSample });
                Assert.True(shader.Spirv != null, $"{pixel}: {shader.GlslReason}\n{shader.Glsl}");
                Assert.Contains(pixel.Glsl, shader.Glsl, StringComparison.Ordinal);
                byte[]? glslang = compiler.Compile(shader.Glsl, vertex: false, out string? compileError);
                Assert.True(glslang != null, $"{pixel}: {compileError}");
                Assert.Equal($"{pixel}\n{PixelAccess(glslang)}", $"{pixel}\n{PixelAccess(shader.Spirv)}");
                string error = validator == null ? "" : Validate(validator, shader.Spirv);
                Assert.True(error.Length == 0, $"{pixel}: {error}");
            }
        }
    }

    /// <summary>The conversions of a surface with gamma are GLSL functions: the direct path gives the shader to glslang, with
    /// the same text as without it.</summary>
    [ShadercTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheInterlockOfASurfaceWithGammaIsCompiledFromGlsl(bool samples)
    {
        var hints = new ShaderHints([0, 0, 0, 0x0C000000], [], 0, FetchInterlock: true, InterlockSrgb: true, InterlockSamples: samples);
        byte[] gxp = RendererTextureTests.SamplingFragmentGxp(fragColor: true);
        GeneratedShader shader = Direct(gxp, hints, s_options);

        Assert.Null(shader.Spirv);
        Assert.Equal("pixel interlock on a surface with gamma", shader.GlslReason);
        Assert.Equal(ShaderGenerator.Generate(new GxpProgram(gxp, 0x81000000), hints, s_options).Glsl, shader.Glsl);
        using var compiler = new ShaderCompiler(null);
        Assert.True(compiler.Compile(shader.Glsl, vertex: false, out string? error) != null, error);
    }
}
