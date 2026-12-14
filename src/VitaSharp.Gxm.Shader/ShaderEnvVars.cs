namespace VitaSharp.Core.Gxm.Shader;

/// <summary>
/// The environment variables the translator reads. The registry of every variable stays
/// VitaSharp.Core.Util.EnvVars (src/VitaSharp.Core/Util/EnvVars.cs), whose entries for these take their value from
/// here: this project cannot reference VitaSharp.Core.
/// </summary>
public static class ShaderEnvVars
{
    public const string DebugFs = "VITASHARP_DEBUG_FS";
    public const string DebugNan = "VITASHARP_DEBUG_NAN";
    public const string DebugTex0 = "VITASHARP_DEBUG_TEX0";
    public const string G16 = "VITASHARP_G16";
    public const string GlobalPixel = "VITASHARP_GLOBAL_PIXEL";
    public const string GeneratorVersionSalt = "VITASHARP_GENERATOR_VERSION_SALT";
    public const string ShaderUniformLoop = "VITASHARP_SHADER_UNIFORM_LOOP";
    public const string StoreEarlyTests = "VITASHARP_STORE_EARLY_TESTS";
    public const string UbUnbounded = "VITASHARP_UB_UNBOUNDED";
}
