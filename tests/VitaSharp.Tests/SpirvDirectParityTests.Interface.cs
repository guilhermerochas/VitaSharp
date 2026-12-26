using VitaSharp.Core.Gxm.Shader;
using static VitaSharp.Tests.TextureReadPrograms;

namespace VitaSharp.Tests;

/// <summary>
/// The blocks, bindings, locations and types of the translator's modules are those of the modules glslang wrote before the GLSL
/// went away (<see cref="ModuleInterface"/>). Every scene of <see cref="FrozenShaders"/> compares them for each program it
/// draws, in all the families; here is what needs no GPU, and that the comparison sees a difference.
/// </summary>
public sealed partial class SpirvDirectParityTests
{
    [Fact]
    public void TheModulesDeclareWhatTheFrozenOnesDo()
    {
        var frozen = FrozenShaders.Load("base");
        var vertexHints = new ShaderHints([], [(0, 4, 9)], 0, false, 0);
        var different = new List<string>();
        foreach (FrozenShaders.Case one in BaseCases)
        {
            GeneratedShader shader = Direct(one.Gxp, one.Name == FrozenShaders.VertexCase ? vertexHints : s_noHints, s_options);
            Assert.True(shader.Spirv != null, $"{one.Name}: {shader.NoModuleReason}");
            if (ModuleInterface.Difference(frozen.Module(BaseScene, one.Name), shader.Spirv) is { } difference)
            {
                different.Add($"{one.Name}: {difference}");
            }
        }

        Assert.True(different.Count == 0, string.Join('\n', different));
    }

    /// <summary>The text has what a pipeline depends on, read from both compilers' modules of one program.</summary>
    [Fact]
    public void TheInterfaceOfAModuleIsToldInFull()
    {
        string[] expected =
        [
            "Input location 4: centroid 0 float4", "Output location 0: float4", "Uniform set 0 binding 1: buffer { uint[] every 4 at 0 read only }", "banks 8 8 8 8 8", "mode 7",
        ];
        Assert.Equal(expected, ModuleInterface.Of(FrozenShaders.Load("base").Module(BaseScene, UniformCase)));
        Assert.Equal(expected, ModuleInterface.Of(Direct(UniformFragmentGxp(), s_noHints, s_options).Spirv!));
    }

    /// <summary>A scene tells a module that declares something else than its reference: here the 2D read with the module of the
    /// cube read, the same binding with another type.</summary>
    [Fact]
    public void AModuleThatDeclaresSomethingElseIsTold()
    {
        TextureCase flat = s_textureCases.Single(read => read.Name == "2D");
        TextureCase cube = s_textureCases.Single(read => read.Name == "cube");
        GeneratedShader own = Translate(flat);
        GeneratedShader other = new() { IsVertex = false, OptionsRead = own.OptionsRead, OptionValues = own.OptionValues, Spirv = Translate(cube).Spirv };
        foreach ((GeneratedShader shader, int told) in new[] { (own, 0), (other, 1) })
        {
            FrozenShaders.Scene scene = TextureReference(TextureSceneOf(TextureStructure, flat));
            Assert.NotNull(scene.Spirv(new GxpProgram(flat.Gxp, 0x81000000), Hints((uint)flat.Format), shader));
            string[] problems = [.. scene.Problems().Where(problem => problem.StartsWith(FrozenShaders.OtherInterface, StringComparison.Ordinal))];
            Assert.Equal(told, problems.Length);
            Assert.All(problems, problem => Assert.Contains("only the translator has [UniformConstant set 2 binding 3: sampled image of float (3 ", problem, StringComparison.Ordinal));
        }
    }
}
