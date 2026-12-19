using System.Reflection;
using VitaSharp.Core;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Desktop;
using VitaSharp.Libretro;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// The translator writes SPIR-V and nothing else: no type of the translator or of the renderer holds the GLSL of a shader,
/// and no assembly of the emulator refers to shaderc, so a player's computer never needs a GLSL compiler. Everything is
/// read by reflection: the test also builds on the code that still had the GLSL path.
/// </summary>
public sealed class NoGlslPathTests
{
    private const BindingFlags Declared = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    private static readonly Assembly s_translator = typeof(ShaderGenerator).Assembly;
    private static readonly Assembly s_renderer = typeof(VulkanRenderer).Assembly;

    /// <summary>The compiler only adds a reference to an assembly whose types the code uses.</summary>
    [Fact]
    public void NoEmulatorAssemblyRefersToShaderc()
    {
        Assembly[] emulator = [s_translator, s_renderer, typeof(Emulator).Assembly, typeof(ShaderCorpus).Assembly, typeof(CoreLibraries).Assembly];
        string[] found =
        [
            .. from assembly in emulator.Distinct()
               from reference in assembly.GetReferencedAssemblies()
               where reference.Name!.StartsWith("Silk.NET.Shaderc", StringComparison.Ordinal)
               select $"{assembly.GetName().Name} -> {reference.Name}",
        ];
        Assert.Empty(found);
    }

    /// <summary>The types that write, compile or look for the GLSL of a translated shader do not exist.</summary>
    [Fact]
    public void TheGlslCompilerIsNotInTheEmulator()
    {
        string[] gone = ["ShaderCompiler", "ShadercLoader", "ShadercUse", "ShadercNeed"];
        Assert.Empty(s_renderer.GetTypes().Where(type => gone.Contains(type.Name)).Select(type => type.FullName));
    }

    /// <summary>No type of the translator or the renderer keeps a shader's GLSL, and the translator's values are not text.
    /// <see cref="BuiltinShader"/> is the exception: its source is only compared with the hash its module was made from.</summary>
    [Fact]
    public void TheTranslatorWritesNoGlsl()
    {
        IEnumerable<Type> types = s_translator.GetTypes().Concat(s_renderer.GetTypes()).Where(type => type != typeof(BuiltinShader) && type != typeof(BuiltinShaders));
        string[] text =
        [
            .. from type in types
               from property in type.GetProperties(Declared)
               where property.PropertyType == typeof(string) && (property.Name.StartsWith("Glsl", StringComparison.Ordinal) || (type.Name == "Val" && property.Name == "E"))
               select $"{type.Name}.{property.Name}",
        ];
        Assert.Empty(text.Order(StringComparer.Ordinal));
        Assert.Empty(s_translator.GetTypes().Where(type => type.Name == "GlslEmitter").Select(type => type.FullName));
    }
}
