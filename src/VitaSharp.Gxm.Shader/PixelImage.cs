namespace VitaSharp.Core.Gxm.Shader;

/// <summary>
/// An image of descriptor set 3 through which a fragment program reads the pixel it shades (programmable blending). Which
/// one a program has depends on how its scene is rendered (<see cref="ShaderHints"/>).
/// </summary>
/// <param name="Type">its GLSL type</param>
/// <param name="Kind">f or u: what a read gives four of</param>
/// <param name="Access">how it is read</param>
/// <param name="Multisampled">a read names its sample</param>
/// <param name="Attachment">the input attachment index of a subpass input</param>
/// <param name="Format">the GLSL format of a storage image</param>
public sealed record PixelImage(string Name, int Binding, string Type, char Kind, PixelImageAccess Access, bool Multisampled, int Attachment = 0, string Format = "")
{
    /// <summary>A copy of the colour surface, one sample.</summary>
    public static PixelImage Copy { get; } = new("last_frag_tex", 0, "sampler2D", 'f', PixelImageAccess.Fetch, false);

    /// <summary>The copy as unsigned words (a surface that keeps the output register unconverted).</summary>
    public static PixelImage CopyWords { get; } = new("last_frag_words", 0, "usampler2D", 'u', PixelImageAccess.Fetch, false);

    /// <summary>The copy of a multisampled scene.</summary>
    public static PixelImage CopySamples { get; } = new("last_frag_ms", 1, "sampler2DMS", 'f', PixelImageAccess.Fetch, true);

    /// <summary>The copy of a multisampled scene as unsigned words, like <see cref="CopyWords"/>.</summary>
    public static PixelImage CopySampleWords { get; } = new("last_frag_ms", 1, "usampler2DMS", 'u', PixelImageAccess.Fetch, true);

    /// <summary>The colour attachment itself, in a render pass.</summary>
    public static PixelImage Input { get; } = new("last_frag_in", 2, "subpassInput", 'f', PixelImageAccess.Subpass, false);

    /// <summary>The attachment through the unsigned-integer view of its surface.</summary>
    public static PixelImage InputWords { get; } = new("last_frag_in", 2, "usubpassInput", 'u', PixelImageAccess.Subpass, false);

    public static PixelImage InputSamples { get; } = new("last_frag_in", 2, "subpassInputMS", 'f', PixelImageAccess.Subpass, true);

    /// <summary>The attachment that keeps the second output register word (<see cref="TileWord1Use"/>).</summary>
    public static PixelImage TileWordInput { get; } = new("tile_word1_in", 3, "usubpassInputMS", 'u', PixelImageAccess.Subpass, true, Attachment: 1);

    public static PixelImage TileWordCopy { get; } = new("tile_word1_tex", 4, "usampler2D", 'u', PixelImageAccess.Fetch, false);

    public static PixelImage TileWordCopySamples { get; } = new("tile_word1_ms", 5, "usampler2DMS", 'u', PixelImageAccess.Fetch, true);

    /// <summary>The surface as a storage image, read and written in the pixel interlock's critical section.</summary>
    /// <param name="format">its GLSL format (<see cref="ShaderGenerator.InterlockStorageFormat"/>)</param>
    /// <param name="samples">the surface is multisampled: each sample is read and written on its own</param>
    public static PixelImage Storage(string format, bool samples)
    {
        bool words = format.EndsWith("ui", StringComparison.Ordinal);
        string type = (words ? "uimage2D" : "image2D") + (samples ? "MS" : "");
        return new PixelImage("last_frag_img", ShaderGenerator.InterlockColorBinding, type, words ? 'u' : 'f', PixelImageAccess.Storage, samples, Format: format);
    }

    /// <summary>The surface as a storage image of <paramref name="format"/>.</summary>
    public static PixelImage Storage(PixelImageFormat format, bool samples)
    {
        bool words = false;
        string type = (words ? "uimage2D" : "image2D") + (samples ? "MS" : "");
        return new PixelImage("last_frag_img", ShaderGenerator.InterlockColorBinding, type, words ? 'u' : 'f', PixelImageAccess.Storage, samples, Format: GlslFormat(format));
    }

    /// <summary>GLSL's name of a storage image format.</summary>
    public static string GlslFormat(PixelImageFormat format) => format switch
    {
        PixelImageFormat.Rgba16Float => "rgba16f",
        PixelImageFormat.Rgba8 => "rgba8",
        PixelImageFormat.Rgba16Uint => "rgba16ui",
        _ => "",
    };

    /// <summary>The GLSL declaration.</summary>
    public string Declaration => Access switch
    {
        PixelImageAccess.Subpass => $"layout(input_attachment_index = {Attachment}, set = 3, binding = {Binding}) uniform {Type} {Name};",
        PixelImageAccess.Storage => $"layout(set = 3, binding = {Binding}, {Format}) uniform coherent {Type} {Name};",
        _ => $"layout(set = 3, binding = {Binding}) uniform {Type} {Name};",
    };
}

/// <summary>The format of a storage image (the values are SPIR-V's Image Format numbers).</summary>
public enum PixelImageFormat : byte
{
    /// <summary>Not a storage image.</summary>
    Unknown = 0,
    Rgba16Float = 2,
    Rgba8 = 4,
    Rgba16Uint = 31,
}

public enum PixelImageAccess : byte
{
    /// <summary>A texel fetch at the fragment's position.</summary>
    Fetch,
    Subpass,
    Storage,
}
