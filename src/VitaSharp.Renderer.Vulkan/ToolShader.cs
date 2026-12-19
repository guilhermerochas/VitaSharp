using System.Buffers.Binary;
using VitaSharp.Core.Gxm.Shader;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// A translated shader as the developer tools take it (vitasharp-perf mali-cost and bench, the shadertest command): the
/// module the translator wrote, which is the one the emulator draws with.
/// </summary>
/// <param name="Spirv">the translator's module, or null</param>
/// <param name="Reason">why there is no module</param>
public sealed record ToolShader(byte[]? Spirv, string? Reason, bool IsVertex)
{
    /// <summary>The shader of a translation.</summary>
    public static ToolShader Of(GeneratedShader shader) => new(shader.Spirv, shader.NoModuleReason, shader.IsVertex);

    /// <summary>The shader of a translation, or null for one read from a shader pack, which does not keep the
    /// module with it.</summary>
    public static ToolShader? OfTranslated(GeneratedShader? shader) =>
        shader?.Spirv != null ? Of(shader) : null;

    /// <summary><paramref name="name"/> with the extension of the module, .vert.spv or .frag.spv (the names malioc and the
    /// bench's variants go by).</summary>
    public string FileName(string name) => name + (IsVertex ? ".vert.spv" : ".frag.spv");

    /// <summary>The module writes clip distances (it declares their capability).</summary>
    public bool WritesClipDistance => Spirv != null && Declares(Spirv, ClipDistanceCapability);

    /// <summary>Why malioc does not get the shader, or null: there is no module, or it writes clip distances, which malioc
    /// crashes on (a Mali has none: the modules of the mali profile never do).</summary>
    public string? MaliocRefusal => Spirv == null ? $"not translated: {Reason ?? "no reason given"}"
        : WritesClipDistance ? "writes clip distances, which no Mali has (use --gpu-profile mali)" : null;

    private const uint ClipDistanceCapability = 32;

    /// <summary>A module starts with five words of header, then its OpCapability instructions.</summary>
    private static bool Declares(ReadOnlySpan<byte> module, uint capability)
    {
        const int HeaderWords = 5, CapabilityWords = 2;
        const uint CapabilityInstruction = CapabilityWords << 16 | 17;
        for (int at = HeaderWords * sizeof(uint); at + CapabilityWords * sizeof(uint) <= module.Length; at += CapabilityWords * sizeof(uint))
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(module[at..]) != CapabilityInstruction)
            {
                return false;
            }

            if (BinaryPrimitives.ReadUInt32LittleEndian(module[(at + sizeof(uint))..]) == capability)
            {
                return true;
            }
        }

        return false;
    }
}
