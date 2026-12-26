using Silk.NET.Shaderc;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>Writes the modules of the renderer's own shaders (<see cref="BuiltinShaders"/>) from their GLSL: what
/// build/builtin-shaders runs (docs/notes/builtin-shaders.md).</summary>
internal static class BuiltinShaderModules
{
    /// <summary>The one folder of the renderer's own shaders: modules, GLSL and the hashes.</summary>
    internal static string Folder => Path.Combine(TestRepoRoot.Get(), "src", "VitaSharp.Renderer.Vulkan", "Shaders");

    /// <summary>Every built-in shader with its GLSL, read from its file when it has one.</summary>
    internal static IReadOnlyList<BuiltinShader> Sources() =>
        [.. BuiltinShaders.All().Select(shader => shader.Glsl != null ? shader : shader with { Glsl = File.ReadAllText(Path.Combine(Folder, BuiltinShaders.SourceFileName(shader))) })];

    /// <summary>Compiles every built-in shader into <paramref name="folder"/>, in place of the .spv files there, and writes
    /// the hashes of their sources; returns how many modules it wrote. A shader that does not compile leaves the folder as
    /// it was.</summary>
    public static int Write(string folder)
    {
        IReadOnlyList<BuiltinShader> shaders = Sources();
        Dictionary<string, byte[]> modules = [];
        using var compiler = new GlslCompiler(OptimizationLevel.Zero);
        foreach (BuiltinShader shader in shaders)
        {
            modules[BuiltinShaders.FileName(shader)] = Compile(compiler, shader);
        }

        Directory.CreateDirectory(folder);
        foreach (string old in Directory.GetFiles(folder, "*.spv"))
        {
            File.Delete(old);
        }

        foreach ((string file, byte[] spirv) in modules)
        {
            File.WriteAllBytes(Path.Combine(folder, file), spirv);
        }

        File.WriteAllText(Path.Combine(folder, BuiltinShaders.SourcesFile), BuiltinShaders.DescribeSources(shaders));
        return modules.Count;
    }

    /// <summary>The module the compiler makes of a built-in shader's GLSL.</summary>
    internal static byte[] Compile(GlslCompiler compiler, BuiltinShader shader)
    {
        ShaderKind kind = shader.Stage switch
        {
            BuiltinShaderStage.Vertex => ShaderKind.VertexShader,
            BuiltinShaderStage.Compute => ShaderKind.ComputeShader,
            _ => ShaderKind.FragmentShader,
        };
        return compiler.Compile(shader.Glsl!, kind, out string? error) ?? throw new InvalidOperationException($"{shader.Name}: {error}");
    }
}
