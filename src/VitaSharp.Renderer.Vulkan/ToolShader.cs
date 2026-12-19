using System.Buffers.Binary;
using System.Text;
using VitaSharp.Core.Gxm.Shader;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// A translated shader as the developer tools take it (vitasharp-perf mali-cost and bench, the shadertest command): the
/// module the translator wrote, which is the one the emulator draws with, and the GLSL for the shaders without one.
/// </summary>
/// <param name="Spirv">the translator's module, or null: the GLSL has to be compiled</param>
/// <param name="Glsl">the shader's GLSL; empty when its translation failed</param>
/// <param name="GlslReason">why there is no module, when one was asked for</param>
public sealed record ToolShader(byte[]? Spirv, string Glsl, string? GlslReason, bool IsVertex)
{
    /// <summary>The shader of a translation.</summary>
    public static ToolShader Of(GeneratedShader shader) => new(shader.Spirv, shader.Glsl, shader.GlslReason, shader.IsVertex);

    /// <summary>The shader of a translation, or null for one read from a shader pack, which keeps neither the module nor
    /// the GLSL with it.</summary>
    public static ToolShader? OfTranslated(GeneratedShader? shader) =>
        shader != null && (shader.Spirv != null || !string.IsNullOrEmpty(shader.Glsl)) ? Of(shader) : null;

    /// <summary>The module, or the GLSL's text.</summary>
    public byte[] Content => Spirv ?? Encoding.UTF8.GetBytes(Glsl);

    /// <summary><paramref name="name"/> with the extension of <see cref="Content"/>: .vert.spv, .frag.spv, or .vert, .frag for
    /// GLSL (the names malioc and the bench's variants go by).</summary>
    public string FileName(string name) => name + (IsVertex ? ".vert" : ".frag") + (Spirv != null ? ".spv" : "");

    /// <summary>The module writes clip distances (it declares their capability).</summary>
    public bool WritesClipDistance => Spirv != null && Declares(Spirv, ClipDistanceCapability);

    /// <summary>
    /// malioc gets the module. Not when the caller changes the text (<paramref name="editsText"/>: the fp16 what-if, whose base
    /// has to come from the same compiler as its variants), nor when the shader writes clip distances: malioc
    /// crashes on them and they are only taken out of the text.
    /// </summary>
    public bool MaliocTakesTheModule(bool editsText) => Spirv != null && !editsText && !WritesClipDistance;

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
