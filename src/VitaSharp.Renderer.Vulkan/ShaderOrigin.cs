using VitaSharp.Core.Gxm.Shader;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>How the module of a shader came to be.</summary>
internal enum ShaderOrigin
{
    /// <summary>No module: the translation failed.</summary>
    None,
    /// <summary>Translated in this session, its SPIR-V written by the translator.</summary>
    Direct,
    /// <summary>Translated in this session, its SPIR-V compiled from GLSL.</summary>
    Glsl,
    /// <summary>Loaded from the title's shader pack.</summary>
    Pack,
}

/// <summary>The origin of a shader in the log and the F8 capture.</summary>
internal static class ShaderOrigins
{
    /// <summary>Of a shader translated now.</summary>
    public static ShaderOrigin Of(GeneratedShader? translated) => translated switch
    {
        null => ShaderOrigin.None,
        { Spirv: not null } => ShaderOrigin.Direct,
        _ => ShaderOrigin.Glsl,
    };

    /// <summary>The first-use lines' word: "translated" for both ways of making the SPIR-V.</summary>
    public static string Word(bool failed, ShaderOrigin origin) => failed || origin == ShaderOrigin.None
        ? "FAILED"
        : origin == ShaderOrigin.Pack ? "from the shader pack" : "translated";

    /// <summary><see cref="Word"/> with the way the SPIR-V was made, for the capture's program files.</summary>
    public static string Describe(bool failed, ShaderOrigin origin, GeneratedShader? shader) => Word(failed, origin) + origin switch
    {
        ShaderOrigin.Direct => ", SPIR-V written directly",
        ShaderOrigin.Glsl => $", SPIR-V compiled from GLSL ({shader?.GlslReason ?? "direct SPIR-V off"})",
        _ => "",
    };
}
