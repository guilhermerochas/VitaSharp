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
    /// <param name="Instruction">the texture instruction it is there for, with its image operands (<see cref="Interface"/>)</param>
    /// <param name="Z">z of the triangle, the third texture coordinate</param>
    /// <param name="Ws">w of its vertices, the fourth</param>
    /// <param name="Coordinate">how the coordinate read ends, when the program does not give all of it</param>
    private sealed record TextureCase(string Name, string Instruction, byte[] Gxp, TexBase Format = TexBase.U8U8U8U8, bool Cube = false, float Z = 0.5f, float[]? Ws = null,
        bool InVertex = false, string? Coordinate = null)
    {
        public Drawing Drawing => new(Gxp, Format, Cube, Z, Ws ?? [1, 1, 1], InVertex);
    }

    /// <summary>pa0 in F32x4, or the four values of a type in halves.</summary>
    private static byte[] Read(ulong smp, bool cube = false) => Fragment([smp], halves: false, cube);

    private static byte[] Read(ulong smp, uint type, uint register = 0, bool cube = false) => Fragment([smp, ToHalves(type, register)], halves: true, cube);

    private static readonly TextureCase[] s_textureCases =
    [
        new("2D", "ImageSampleImplicitLod 0", Read(Smp())),
        new("2D in halves", "ImageSampleImplicitLod 0", Read(Smp(format: 2), TextureReadPrograms.F16)),
        new("2D in unsigned bytes", "ImageSampleImplicitLod 0", Read(Smp(format: 0), TextureReadPrograms.U8)),
        new("2D in signed bytes", "ImageSampleImplicitLod 0", Read(Smp(format: 0), S8), TexBase.S8S8S8S8),
        new("2D in unsigned shorts", "ImageSampleImplicitLod 0", Read(Smp(format: 0), TextureReadPrograms.U16), TexBase.U16U16U16U16),
        new("2D in signed shorts", "ImageSampleImplicitLod 0", Read(Smp(format: 0), TextureReadPrograms.S16), TexBase.S16S16S16S16),
        new("2D of halves", "ImageSampleImplicitLod 0", Read(Smp(format: 0), TextureReadPrograms.F16), TexBase.F16F16F16F16),
        new("2D of one component", "ImageSampleImplicitLod 0", Read(Smp()), TexBase.U8),
        new("1D", "ImageSampleImplicitLod 0", Read(Smp(dimensions: 1)), Coordinate: ", 0)"),
        new("bias", "ImageSampleImplicitLod 1", Read(Smp(level: 1, levelRegister: 2)), Z: 1.3f, Ws: [2, 3, 2.5f]),
        new("level", "ImageSampleExplicitLod 2", Read(Smp(level: 2, levelRegister: 2)), Z: 1.3f, Ws: [2, 3, 2.5f]),
        new("gradients", "ImageSampleExplicitLod 4", Read(Smp(level: 3)), Z: 0.01f, Ws: [0.02f, 0.1f, 0.05f]),
        new("cube", "ImageSampleImplicitLod 0", Read(Smp(dimensions: 3), cube: true), Cube: true),
        new("cube level", "ImageSampleExplicitLod 2", Read(Smp(dimensions: 3, level: 2, levelRegister: 2), cube: true), Cube: true, Z: 1.3f, Ws: [2, 3, 2.5f]),
        new("cube gradients", "ImageSampleExplicitLod 4", Read(Smp(dimensions: 3, level: 3), cube: true), Cube: true, Z: 0.01f, Ws: [0.02f, 0.1f, 0.05f]),
        new("cube with two coordinates", "ImageSampleImplicitLod 0", Read(Smp(), cube: true), Cube: true, Coordinate: ", 1)"),
        new("gather", "ImageGather 0", Read(Smp(mode: 1))),
        new("gather of one component", "ImageGather 0", Read(Smp(mode: 1, format: 2), TextureReadPrograms.F16), TexBase.U8),
        new("gather from a cube", "ImageGather 0", Read(Smp(dimensions: 3, mode: 1), cube: true), Cube: true),
        new("gather weights", "ImageQuerySizeLod 0", Read(Smp(mode: 3, format: 2), TextureReadPrograms.F16, register: 2), TexBase.U8, Ws: [1, 3, 2]),
        new("level query", "ImageQueryLod 0", Read(Smp(mode: 2), TextureReadPrograms.U8), Ws: [1, 3, 2]),
        new("level query of a cube", "ImageQueryLod 0", Read(Smp(dimensions: 3, mode: 2), TextureReadPrograms.U8, cube: true), Cube: true, Z: 1.3f, Ws: [2, 3, 2.5f]),
        new("input read", "ImageSampleImplicitLod 0", Fragment([], halves: false, input: 0xF000)),
        new("input read in halves", "ImageSampleImplicitLod 0", Fragment([], halves: true, input: 0xF000, storeType: 2)),
        new("input read in bytes", "ImageSampleImplicitLod 0", Fragment([ToHalves(TextureReadPrograms.U8, 0)], halves: true, input: 0xF000, storeType: 0)),
        new("input read over w", "ImageSampleProjImplicitLod 0", Fragment([], halves: false, input: 0xF200), Ws: [1, 3, 2]),
        new("input read over z", "ImageSampleProjImplicitLod 0", Fragment([], halves: false, input: 0xF300)),
        new("input read of a cube", "ImageSampleImplicitLod 0", Fragment([], halves: false, cube: true, input: 0xF000), Cube: true),
        new("vertex program", "ImageSampleExplicitLod 2", Vertex(), InVertex: true),
    ];

    private static GeneratedShader Translate(TextureCase read) => ShaderGenerator.Generate(new GxpProgram(read.Gxp, 0x81000000), Hints((uint)read.Format), s_options, spirvDirect: true);

    private const string TextureFamily = "textures", TexturesDrawn = "textures", TextureStructure = "texture structure";

    /// <summary>The scene of a case: a scene has a program once, so the same program over another texture format is in a
    /// second one.</summary>
    private static string TextureSceneOf(string scene, TextureCase read)
    {
        int before = s_textureCases.TakeWhile(one => one != read).Count(one => one.Gxp.AsSpan().SequenceEqual(read.Gxp));
        return before == 0 ? scene : $"{scene} {before + 1}";
    }

    /// <summary>The programs whose frozen modules are the family "textures".</summary>
    internal static FrozenShaders.Case[] TextureCases =>
    [
        .. s_textureCases.Select(read => new FrozenShaders.Case(TextureSceneOf(TexturesDrawn, read), read.Name, read.Gxp)),
        .. s_textureCases.Select(read => TextureSceneOf(TexturesDrawn, read)).Distinct()
            .Select(scene => new FrozenShaders.Case(scene, FrozenShaders.VertexCase, RendererTextureTests.VertexGxp())),
        .. s_textureCases.Select(read => new FrozenShaders.Case(TextureSceneOf(TextureStructure, read), read.Name, read.Gxp)),
    ];

    private static FrozenShaders.Scene TextureReference(string scene) =>
        FrozenShaders.Load(TextureFamily).SceneOf(scene, TextureCases, s_options, FrozenShaders.RecordsNow ? FrozenShaders.Compile : null);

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

    [Fact]
    [Trait("ShaderReference", TextureFamily)]
    public void EveryTextureReadIsWrittenAsTheFrozenModule()
    {
        string? validator = Validator();
        foreach (IGrouping<string, TextureCase> reads in s_textureCases.GroupBy(read => TextureSceneOf(TextureStructure, read)))
        {
            FrozenShaders.Scene scene = TextureReference(reads.Key);
            var modules = new List<(TextureCase Read, byte[]? Frozen, GeneratedShader Shader)>();
            foreach (TextureCase read in reads)
            {
                GeneratedShader shader = Translate(read);
                Assert.True(shader.Spirv != null, $"{read.Name}: {shader.NoModuleReason}");
                Assert.Contains(read.Instruction, Interface(shader.Spirv));
                if (read.Coordinate != null)
                {
                    SpirvReader module = Reader(shader);
                    SpirvInstruction sample = Assert.Single(module.Find(SpirvOp.ImageSampleImplicitLod));
                    Assert.EndsWith(read.Coordinate, module.Source(sample.Operands[1]), StringComparison.Ordinal);
                }

                modules.Add((read, scene.Spirv(new GxpProgram(read.Gxp, 0x81000000), Hints((uint)read.Format), shader), shader));
            }

            Assert.Empty(scene.Problems());
            foreach ((TextureCase read, byte[]? frozen, GeneratedShader shader) in modules)
            {
                Assert.Equal((read.Name, string.Join('\n', Interface(frozen!))), (read.Name, string.Join('\n', Interface(shader.Spirv!))));
                string error = validator == null ? "" : Validate(validator, shader.Spirv!);
                Assert.True(error.Length == 0, $"{read.Name}: {error}");
            }

            scene.Keep();
        }
    }

    /// <summary>What GLSL has no overload for was left to it, and lost: both reads are written now. Three coordinates without
    /// symbols are a plain cube read; a cube read with two coordinates and gradients says what was made up.</summary>
    [Fact]
    public void TheOtherTextureReadsStayGlslWithTheirReason()
    {
        static string Warnings(byte[] gxp)
        {
            GeneratedShader shader = ShaderGenerator.Generate(new GxpProgram(gxp, 0x81000000), Hints((uint)TexBase.U8U8U8U8), s_options, spirvDirect: true);
            AssertValid(shader);
            Assert.Null(shader.NoModuleReason);
            Assert.Contains(Interface(shader.Spirv!), line => line.StartsWith("TypeImage 3 ", StringComparison.Ordinal)); // a cube
            return string.Join("; ", shader.Warnings);
        }

        Assert.Equal("", Warnings(Read(Smp(dimensions: 3))));
        Assert.Equal("cube sampled with 2D coords", Warnings(Read(Smp(level: 3), cube: true)));
    }

    [SoftwareVulkanFact]
    [Trait("ShaderReference", TextureFamily)]
    public void TheTextureReadsDrawThePixelsOfTheFrozenModules()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        foreach (IGrouping<string, TextureCase> reads in s_textureCases.GroupBy(read => TextureSceneOf(TexturesDrawn, read)))
        {
            FrozenShaders.Scene scene = TextureReference(reads.Key);
            (List<byte[]> frozen, List<byte[]> direct) = RenderBoth([.. reads.Select(read => read.Drawing)], scene);
            Assert.Empty(scene.Problems());
            foreach ((TextureCase read, int i) in reads.Select((read, i) => (read, i)))
            {
                Assert.True(frozen[i].SequenceEqual(direct[i]), $"{read.Name} draws other pixels");
                Assert.True(frozen[i].Distinct().Count() > 3, $"{read.Name} draws no picture");
            }

            scene.Keep();
        }
    }

    /// <summary>The comparison sees a module in the place of another: the two reads that swapped theirs, and only they, differ.</summary>
    [SoftwareVulkanFact]
    public void TheTextureModuleOfAnotherCaseDrawsOtherPixels()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        string[] names = ["level", "gather", "gradients"];
        var swapped = FrozenShaders.Load(TextureFamily);
        swapped.Swap(TexturesDrawn, names[0], names[1]);
        FrozenShaders.Case[] cases = [.. TextureCases.Where(one => one.Name == FrozenShaders.VertexCase || names.Contains(one.Name))];
        FrozenShaders.Scene scene = swapped.SceneOf(TexturesDrawn, cases, s_options, compile: null);
        (List<byte[]> frozen, List<byte[]> direct) = RenderBoth([.. names.Select(name => s_textureCases.Single(read => read.Name == name).Drawing)], scene);
        Assert.DoesNotContain(scene.Problems(), problem => !problem.StartsWith("left over", StringComparison.Ordinal)); // the cases not drawn here
        Assert.Equal([names[0], names[1]], names.Where((_, i) => !frozen[i].SequenceEqual(direct[i])));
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
