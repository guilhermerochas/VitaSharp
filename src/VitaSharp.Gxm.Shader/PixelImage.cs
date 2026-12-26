namespace VitaSharp.Core.Gxm.Shader;

/// <summary>
/// An image of descriptor set 3 through which a fragment program reads the pixel it shades (programmable blending). Which
/// one a program has depends on how its scene is rendered (<see cref="ShaderHints"/>).
/// </summary>
/// <param name="Kind">f or u: what a read gives four of</param>
/// <param name="Access">how it is read</param>
/// <param name="Multisampled">a read names its sample</param>
/// <param name="Attachment">the input attachment index of a subpass input</param>
/// <param name="Format">the format of a storage image</param>
public sealed record PixelImage(int Binding, char Kind, PixelImageAccess Access, bool Multisampled, int Attachment = 0, PixelImageFormat Format = PixelImageFormat.Unknown)
{
    /// <summary>A copy of the colour surface, one sample.</summary>
    public static PixelImage Copy { get; } = new(0, 'f', PixelImageAccess.Fetch, false);

    /// <summary>The copy as unsigned words (a surface that keeps the output register unconverted).</summary>
    public static PixelImage CopyWords { get; } = new(0, 'u', PixelImageAccess.Fetch, false);

    /// <summary>The copy of a multisampled scene.</summary>
    public static PixelImage CopySamples { get; } = new(1, 'f', PixelImageAccess.Fetch, true);

    /// <summary>The copy of a multisampled scene as unsigned words, like <see cref="CopyWords"/>.</summary>
    public static PixelImage CopySampleWords { get; } = new(1, 'u', PixelImageAccess.Fetch, true);

    /// <summary>The colour attachment itself, in a render pass.</summary>
    public static PixelImage Input { get; } = new(2, 'f', PixelImageAccess.Subpass, false);

    /// <summary>The attachment through the unsigned-integer view of its surface.</summary>
    public static PixelImage InputWords { get; } = new(2, 'u', PixelImageAccess.Subpass, false);

    public static PixelImage InputSamples { get; } = new(2, 'f', PixelImageAccess.Subpass, true);

    /// <summary>The attachment that keeps the second output register word (<see cref="TileWord1Use"/>).</summary>
    public static PixelImage TileWordInput { get; } = new(3, 'u', PixelImageAccess.Subpass, true, Attachment: 1);

    public static PixelImage TileWordCopy { get; } = new(4, 'u', PixelImageAccess.Fetch, false);

    public static PixelImage TileWordCopySamples { get; } = new(5, 'u', PixelImageAccess.Fetch, true);

    /// <summary>The surface as a storage image, read and written in the pixel interlock's critical section.</summary>
    /// <param name="format">its format (<see cref="ShaderGenerator.InterlockImageFormat"/>)</param>
    /// <param name="samples">the surface is multisampled: each sample is read and written on its own</param>
    public static PixelImage Storage(PixelImageFormat format, bool samples)
    {
        char kind = format == PixelImageFormat.Rgba16Uint ? 'u' : 'f';
        return new PixelImage(ShaderGenerator.InterlockColorBinding, kind, PixelImageAccess.Storage, samples, Format: format);
    }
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
