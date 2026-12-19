using VitaSharp.Core.Gxm.Shader;

namespace VitaSharp.Tests;

/// <summary>What the register and memory tests ask of a module of the translator, over <see cref="SpirvReader"/>: which
/// register and buffer words it names and what it stores.</summary>
internal static class RegisterModules
{
    /// <summary>The options set now, but for three a renderer of another device may have left: half precision needs the GLSL
    /// compiler, and neither the far plane nor the Adreno index switch is what these tests check.</summary>
    private static ShaderGenerator.DeviceOptions Options => ShaderGenerator.CaptureDeviceOptions() with
    {
        RelaxHalfPrecision = false,
        FarPlane = ShaderGenerator.FarPlaneClip.ClipDistance,
        LowerDynamicIndexing = false,
    };

    public static GeneratedShader Translate(GxpProgram program, ShaderHints hints) => ShaderGenerator.Generate(program, hints, Options, spirvDirect: true);

    /// <summary>The module of a shader; one the translator leaves to the GLSL compiler fails with its reason.</summary>
    public static SpirvReader Read(GeneratedShader shader)
    {
        Assert.True(shader.Spirv != null, $"not translated: {shader.NoModuleReason}");
        return SpirvReader.Read(shader.Spirv);
    }

    public static SpirvReader Read(GxpProgram program, ShaderHints hints) => Read(Translate(program, hints));

    public static string[] VariableNames(SpirvReader module) => [.. module.Find(SpirvOp.Variable).Select(variable => module.NameOf(variable.Result))];

    /// <summary>The type of the variable <paramref name="name"/>, its only one of that name.</summary>
    public static uint VariableType(SpirvReader module, string name)
    {
        SpirvInstruction variable = Assert.Single(module.Find(SpirvOp.Variable), candidate => module.NameOf(candidate.Result) == name);
        return module.Definition(variable.Type).Operands[1];
    }

    /// <summary>The value of every store, in the order of the module.</summary>
    public static string[] StoredValues(SpirvReader module) => [.. module.Find(SpirvOp.Store).Select(store => module.Describe(store.Operands[1]))];

    /// <summary>The words, components and elements the module names, to read or to write them.</summary>
    public static string[] Places(SpirvReader module) => [.. module.Find(SpirvOp.AccessChain).Select(chain => module.Place(chain.Result))];

    /// <summary>The register words named by a computed number, each once.</summary>
    public static string[] IndexedPlaces(SpirvReader module) =>
        [.. Places(module).Where(place => place.Contains("[ShiftRightArithmetic(", StringComparison.Ordinal)).Distinct()];

    /// <summary>The word <paramref name="word"/> (a value) of a register bank.</summary>
    public static string IndexedWord(string bank, string word) => $"{bank}[ShiftRightArithmetic({word}, 2)][BitwiseAnd({word}, 3)]";

    /// <summary>The loads from the storage buffers, in the order of the module.</summary>
    public static SpirvInstruction[] BufferLoads(SpirvReader module) =>
        [.. module.Find(SpirvOp.Load).Where(load => module.Place(load.Operands[0]).StartsWith("set0.", StringComparison.Ordinal))];
}
