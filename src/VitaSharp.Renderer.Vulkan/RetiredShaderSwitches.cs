using VitaSharp.Core.Util;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// The switches of the GLSL path, which is gone: the translator writes every shader's SPIR-V itself. A value left in a
/// script, a recorded capture or config/env.txt is accepted and changes nothing; the log says so once per renderer. The
/// command line's <c>--shaderc-opt</c> the same way (<see cref="OptionNote"/>).
/// </summary>
public static class RetiredShaderSwitches
{
    private const string OptimizationOption = "--shaderc-opt";
    private const string NothingToOptimize = "no shader is compiled any more, and the renderer's own shaders have one set of modules in use";

    /// <summary>The line for an <c>--shaderc-opt</c> among <paramref name="options"/>, whatever its value; null without it.</summary>
    public static string? OptionNote(IEnumerable<string> options)
    {
        string? option = options.FirstOrDefault(text => text == OptimizationOption || text.StartsWith(OptimizationOption + "=", StringComparison.Ordinal));
        return option == null ? null : $"{option} has no effect: {NothingToOptimize}";
    }

    /// <summary>One line for each retired switch that <paramref name="read"/> still finds with a value that asked for something.</summary>
    public static IReadOnlyList<string> Notes(Func<string, string?> read)
    {
        var notes = new List<string>();
        void Note(string name, string value, string why) => notes.Add($"{name}={value} has no effect: {why}");
        if (read(EnvVars.DebugFs) is { Length: > 0 } expression)
        {
            Note(EnvVars.DebugFs, expression, $"it replaced the shader's GLSL, which no longer exists; {EnvVars.DebugTex0}=hash paints each fragment program its own colour");
        }

        if (read(EnvVars.ShaderUniformLoop)?.Trim() == "1")
        {
            Note(EnvVars.ShaderUniformLoop, "1", "the uniforms are always copied word by word");
        }

        if (read(EnvVars.ShaderSpirvDirect)?.Trim() is ("0" or "off") and { } direct)
        {
            Note(EnvVars.ShaderSpirvDirect, direct, "there is no GLSL path to go back to, the translator writes the SPIR-V of every shader");
        }

        if (read(EnvVars.ShaderFp16)?.Trim() == "half")
        {
            Note(EnvVars.ShaderFp16, "half", "the shaders always keep full precision");
        }

        if (read(EnvVars.ShadercWarm)?.Trim() is ("0" or "off") and { } warm)
        {
            Note(EnvVars.ShadercWarm, warm, "no shader compiler is started any more");
        }

        if (read(EnvVars.ShadercOpt)?.Trim() is { Length: > 0 } level && level.ToLowerInvariant() is not ("zero" or "o0" or "none"))
        {
            Note(EnvVars.ShadercOpt, level, NothingToOptimize);
        }

        return notes;
    }
}
