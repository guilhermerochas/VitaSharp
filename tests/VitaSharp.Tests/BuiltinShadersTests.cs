using Silk.NET.Shaderc;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// The renderer's own shaders come as SPIR-V embedded in the assembly: each one, at each optimisation level, without
/// shaderc and with the bytes shaderc makes of today's GLSL. A failure here after a change to a built-in shader's GLSL
/// means the files must be written again (docs/development.md).
/// </summary>
public sealed class BuiltinShadersTests
{
    private const string WriteAgain = ": run VitaSharp.Desktop builtin-shaders src/VitaSharp.Renderer.Vulkan/Shaders";

    public static TheoryData<OptimizationLevel> Levels => [.. BuiltinShaders.Levels];

    /// <summary>The compiler the renderer uses, at every level a setting can ask for, never reaches shaderc for a built-in
    /// shader; a GLSL that has no file still compiles there, and is counted.</summary>
    [ShadercTheory]
    [MemberData(nameof(Levels))]
    public void NoBuiltinShaderGoesThroughShaderc(OptimizationLevel level)
    {
        using var compiler = new ShaderCompiler(null, level);
        IReadOnlyList<BuiltinShader> shaders = BuiltinShaders.All();
        long embedded = BuiltinShaders.Embedded;
        foreach (BuiltinShader shader in shaders)
        {
            Assert.NotNull(compiler.CompileBuiltin(shader.Glsl, shader.Kind, out string? error));
            Assert.Null(error);
        }

        // the totals are the process's: other tests may add to them meanwhile
        Assert.False(compiler.UsedShaderc);
        Assert.InRange(BuiltinShaders.Embedded, embedded + shaders.Count, long.MaxValue);

        long compiled = BuiltinShaders.Compiled;
        Assert.NotNull(compiler.CompileBuiltin("#version 450\nvoid main() { gl_Position = vec4(0.25); }\n", ShaderKind.VertexShader, out _));
        Assert.True(compiler.UsedShaderc);
        Assert.InRange(BuiltinShaders.Compiled, compiled + 1, long.MaxValue);
        Assert.Matches(@"^built-in shaders: \d+ from the embedded SPIR-V, \d+ without it \(shaderc\)$", BuiltinShaders.Describe());
    }

    /// <summary>Compiled again now, every variant gives the embedded bytes.</summary>
    [ShadercTheory]
    [MemberData(nameof(Levels))]
    public void TheEmbeddedSpirvIsWhatShadercMakes(OptimizationLevel level)
    {
        using var compiler = new ShaderCompiler(null, level);
        foreach (BuiltinShader shader in BuiltinShaders.All())
        {
            string file = BuiltinShaders.FileName(shader, level);
            byte[]? embedded = BuiltinShaders.Find(shader.Glsl, shader.Kind, level);
            Assert.True(embedded != null, file + " is missing" + WriteAgain);
            byte[]? now = compiler.Compile(shader.Glsl, shader.Kind, out string? error);
            Assert.True(now != null, $"{file}: {error}");
            Assert.True(now.AsSpan().SequenceEqual(embedded), file + " differs from what shaderc makes now" + WriteAgain);
        }
    }

    /// <summary>The folder holds the files of today's shaders and no others.</summary>
    [Fact]
    public void TheFolderHasNoLeftoverFile()
    {
        string folder = Path.Combine(TestRepoRoot.Get(), "src", "VitaSharp.Renderer.Vulkan", "Shaders");
        IEnumerable<string> expected = BuiltinShaders.All().SelectMany(shader => BuiltinShaders.Levels.Select(level => BuiltinShaders.FileName(shader, level)));
        Assert.Equal(expected.Order(StringComparer.Ordinal), Directory.GetFiles(folder, "*.spv").Select(path => Path.GetFileName(path)).Order(StringComparer.Ordinal));
    }

    /// <summary>A checkout with other line ends finds the same file; another stage does not give this one.</summary>
    [Fact]
    public void LineEndsDoNotChangeTheFile()
    {
        BuiltinShader shader = BuiltinShaders.All()[0];
        string unix = shader.Glsl.ReplaceLineEndings("\n");
        byte[]? spirv = BuiltinShaders.Find(unix, shader.Kind, OptimizationLevel.Zero);
        Assert.NotNull(spirv);
        Assert.Equal(spirv, BuiltinShaders.Find(unix.ReplaceLineEndings("\r\n"), shader.Kind, OptimizationLevel.Zero));
        Assert.Null(BuiltinShaders.Find(unix, ShaderKind.FragmentShader, OptimizationLevel.Zero));
    }
}
