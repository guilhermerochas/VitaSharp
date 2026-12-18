using System.Runtime.InteropServices;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Renderer.Vulkan;
using static VitaSharp.Tests.HleHarness;
using static VitaSharp.Tests.TextureReadPrograms;

namespace VitaSharp.Tests;

/// <summary>Texture reads: every GLSL function the translator samples with, over textures with mipmaps.</summary>
public sealed partial class SpirvDirectParityTests
{
    /// <param name="Function">the GLSL it is there for</param>
    /// <param name="Z">z of the triangle, the third texture coordinate</param>
    /// <param name="Ws">w of its vertices, the fourth</param>
    private sealed record TextureCase(string Name, string Function, byte[] Gxp, TexBase Format = TexBase.U8U8U8U8, bool Cube = false, float Z = 0.5f, float[]? Ws = null,
        bool InVertex = false)
    {
        public Drawing Drawing => new(Gxp, Format, Cube, Z, Ws ?? [1, 1, 1], InVertex);
    }

    /// <summary>pa0 in F32x4, or the four values of a type in halves.</summary>
    private static byte[] Read(ulong smp, bool cube = false) => Fragment([smp], halves: false, cube);

    private static byte[] Read(ulong smp, uint type, uint register = 0, bool cube = false) => Fragment([smp, ToHalves(type, register)], halves: true, cube);

    private static readonly TextureCase[] s_textureCases =
    [
        new("2D", "texture(", Read(Smp())),
        new("2D in halves", "texture(", Read(Smp(format: 2), TextureReadPrograms.F16)),
        new("2D in unsigned bytes", "texture(", Read(Smp(format: 0), TextureReadPrograms.U8)),
        new("2D in signed bytes", "texture(", Read(Smp(format: 0), S8), TexBase.S8S8S8S8),
        new("2D in unsigned shorts", "texture(", Read(Smp(format: 0), TextureReadPrograms.U16), TexBase.U16U16U16U16),
        new("2D in signed shorts", "texture(", Read(Smp(format: 0), TextureReadPrograms.S16), TexBase.S16S16S16S16),
        new("2D of halves", "texture(", Read(Smp(format: 0), TextureReadPrograms.F16), TexBase.F16F16F16F16),
        new("2D of one component", "texture(", Read(Smp()), TexBase.U8),
        new("1D", ", 0.0)", Read(Smp(dimensions: 1))),
        new("bias", ", pa[0].z)", Read(Smp(level: 1, levelRegister: 2)), Z: 1.3f, Ws: [2, 3, 2.5f]),
        new("level", "textureLod(", Read(Smp(level: 2, levelRegister: 2)), Z: 1.3f, Ws: [2, 3, 2.5f]),
        new("gradients", "textureGrad(", Read(Smp(level: 3)), Z: 0.01f, Ws: [0.02f, 0.1f, 0.05f]),
        new("cube", "texture(", Read(Smp(dimensions: 3), cube: true), Cube: true),
        new("cube level", "textureLod(", Read(Smp(dimensions: 3, level: 2, levelRegister: 2), cube: true), Cube: true, Z: 1.3f, Ws: [2, 3, 2.5f]),
        new("cube gradients", "textureGrad(", Read(Smp(dimensions: 3, level: 3), cube: true), Cube: true, Z: 0.01f, Ws: [0.02f, 0.1f, 0.05f]),
        new("cube with two coordinates", ", 1.0)", Read(Smp(), cube: true), Cube: true),
        new("gather", "textureGather(", Read(Smp(mode: 1))),
        new("gather of one component", "textureGather(", Read(Smp(mode: 1, format: 2), TextureReadPrograms.F16), TexBase.U8),
        new("gather from a cube", "textureGather(", Read(Smp(dimensions: 3, mode: 1), cube: true), Cube: true),
        new("gather weights", "textureSize(", Read(Smp(mode: 3, format: 2), TextureReadPrograms.F16, register: 2), TexBase.U8, Ws: [1, 3, 2]),
        new("level query", "textureQueryLod(", Read(Smp(mode: 2), TextureReadPrograms.U8), Ws: [1, 3, 2]),
        new("level query of a cube", "textureQueryLod(", Read(Smp(dimensions: 3, mode: 2), TextureReadPrograms.U8, cube: true), Cube: true, Z: 1.3f, Ws: [2, 3, 2.5f]),
        new("input read", "texture(", Fragment([], halves: false, input: 0xF000)),
        new("input read in halves", "texture(", Fragment([], halves: true, input: 0xF000, storeType: 2)),
        new("input read in bytes", "texture(", Fragment([ToHalves(TextureReadPrograms.U8, 0)], halves: true, input: 0xF000, storeType: 0)),
        new("input read over w", "textureProj(", Fragment([], halves: false, input: 0xF200), Ws: [1, 3, 2]),
        new("input read over z", "textureProj(", Fragment([], halves: false, input: 0xF300)),
        new("input read of a cube", "texture(", Fragment([], halves: false, cube: true, input: 0xF000), Cube: true),
        new("vertex program", "texture(", Vertex(), InVertex: true),
    ];

    private static GeneratedShader Translate(TextureCase read) => ShaderGenerator.Generate(new GxpProgram(read.Gxp, 0x81000000), Hints((uint)read.Format), s_options, spirvDirect: true);

    /// <summary>What the two compilers must agree on besides the pixels: capabilities, the samplers' decorations and
    /// storage, and the texture instructions with their image operands.</summary>
    private static string[] Interface(byte[] module)
    {
        const uint Binding = 33, DescriptorSet = 34, RelaxedPrecision = 0, UniformConstant = 0;
        var found = new List<string>();
        ReadOnlySpan<uint> words = MemoryMarshal.Cast<byte, uint>(module)[5..];
        while (words.Length > 0)
        {
            int length = (int)(words[0] >> 16);
            var op = (SpirvOp)(words[0] & 0xFFFF);
            switch (op)
            {
                case SpirvOp.Capability:
                case SpirvOp.Decorate when words[2] is Binding or DescriptorSet or RelaxedPrecision:
                    found.Add($"{op} {string.Join(' ', words[(op == SpirvOp.Capability ? 1 : 2)..length].ToArray())}");
                    break;
                case SpirvOp.TypeImage:
                    found.Add($"{op} {string.Join(' ', words[3..length].ToArray())}");
                    break;
                case SpirvOp.Variable when words[3] == UniformConstant:
                    found.Add($"{op} {words[3]}");
                    break;
                case >= SpirvOp.ImageSampleImplicitLod and <= SpirvOp.ImageQueryLod:
                    found.Add($"{op} {(op is SpirvOp.ImageSampleImplicitLod or SpirvOp.ImageSampleExplicitLod && length > 5 ? words[5] : 0)}");
                    break;
            }

            words = words[length..];
        }

        return [.. found.Order(StringComparer.Ordinal)];
    }

    [ShadercFact]
    public void EveryTextureReadIsWrittenAsGlslangWritesIt()
    {
        string? validator = Validator();
        using var compiler = new ShaderCompiler(null);
        foreach (TextureCase read in s_textureCases)
        {
            GeneratedShader shader = Translate(read);
            Assert.True(shader.Spirv != null, $"{read.Name}: {shader.GlslReason}\n{shader.Glsl}");
            Assert.Contains(read.Function, shader.Glsl[shader.Glsl.IndexOf("void main", StringComparison.Ordinal)..]);
            byte[]? glslang = compiler.Compile(shader.Glsl, shader.IsVertex, out string? compileError);
            Assert.True(glslang != null, $"{read.Name}: {compileError}");
            Assert.Equal((read.Name, string.Join('\n', Interface(glslang))), (read.Name, string.Join('\n', Interface(shader.Spirv))));
            string error = validator == null ? "" : Validate(validator, shader.Spirv);
            Assert.True(error.Length == 0, $"{read.Name}: {error}");
        }
    }

    /// <summary>What GLSL has no overload for, and what still needs a helper function or a built-in, keeps the GLSL.</summary>
    [Fact]
    public void TheOtherTextureReadsStayGlslWithTheirReason()
    {
        static string? Reason(byte[] gxp, uint format = (uint)TexBase.U8U8U8U8)
        {
            GeneratedShader shader = ShaderGenerator.Generate(new GxpProgram(gxp, 0x81000000), Hints(format), s_options, spirvDirect: true);
            Assert.Null(shader.Spirv);
            return shader.GlslReason;
        }

        Assert.Equal("instruction SMP", Reason(Read(Smp(dimensions: 3))));
        Assert.Equal("instruction SMP", Reason(Read(Smp(level: 3), cube: true)));
        Assert.Equal("texture read at the point coordinate", Reason(Fragment([], halves: false, input: 0xF400)));
        uint alias = (uint)TexBase.U8U8U8U8 | ShaderGenerator.RtReinterpretHint(2, 2);
        Assert.Equal(UsseTranslator.AliasRead, Reason(Read(Smp()), alias));
        Assert.Equal(UsseTranslator.AliasRead, Reason(Fragment([], halves: false, input: 0xF000), alias));
    }

    [SoftwareVulkanFact]
    public void TheTextureReadsDrawThePixelsOfTheGlsl()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        Drawing[] drawings = [.. s_textureCases.Select(read => read.Drawing)];
        List<byte[]> glsl = Render(drawings, direct: false, out _), spirv = Render(drawings, direct: true, out string report);
        AssertDirect(report, drawings.Length + 2); // the programs, the vertex program and the fragment program of the one in a vertex program
        for (int i = 0; i < drawings.Length; i++)
        {
            Assert.True(glsl[i].SequenceEqual(spirv[i]), $"{s_textureCases[i].Name} draws other pixels");
            Assert.True(glsl[i].Distinct().Count() > 3, $"{s_textureCases[i].Name} draws no picture");
        }
    }

    /// <summary>A 64x64 texture of random texels with four mipmaps, filtered linearly in and between them.</summary>
    private static uint Texture(HleHarness harness, Gxm gxm, TexBase format, bool cube)
    {
        const uint Size = 64, Mipmaps = 4, Bytes = Size * Size * 8 * 2 * 6;
        uint texture = harness.Alloc(16), texels = harness.Alloc(Bytes);
        var random = new Random(7);
        for (uint offset = 0; offset < Bytes; offset += 2)
        {
            ushort bits = format == TexBase.F16F16F16F16 ? BitConverter.HalfToUInt16Bits((Half)random.NextDouble()) : (ushort)random.Next(0x10000);
            GuestMemory.Write(texels + offset, bits);
        }

        Assert.Equal(0, Call(gxm, cube ? "sceGxmTextureInitCube" : "sceGxmTextureInitLinear", texture, texels, (uint)format, Size, Size, Mipmaps));
        foreach (string filter in new[] { "sceGxmTextureSetMinFilter", "sceGxmTextureSetMagFilter", "sceGxmTextureSetMipFilter" })
        {
            Assert.Equal(0, Call(gxm, filter, texture, 1u));
        }

        return texture;
    }
}
