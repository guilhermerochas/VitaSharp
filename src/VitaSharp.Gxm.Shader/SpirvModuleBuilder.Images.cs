namespace VitaSharp.Core.Gxm.Shader;

internal sealed partial class SpirvModuleBuilder
{
    /// <summary>The image type of a sampler2D or samplerCube.</summary>
    public uint ImageType(bool cube)
    {
        const uint TwoDimensional = 1, Cube = 3, ReadWithSampler = 1, UnknownFormat = 0;
        return ImageType('f', cube ? Cube : TwoDimensional, multisampled: false, ReadWithSampler, UnknownFormat);
    }

    /// <summary>An image type without depth comparison or layers; the numbers are the operands of OpTypeImage.</summary>
    public uint ImageType(char kind, uint dimensionality, bool multisampled, uint sampled, uint format)
    {
        const uint NotDepth = 0, NotArrayed = 0;
        uint samples = multisampled ? 1u : 0u, texel = Type(kind, 1);
        var declaration = new Declaration(SpirvOp.TypeImage, 0, texel, dimensionality | samples << 8 | sampled << 9 | format << 16);
        return Declare(declaration, texel, dimensionality, NotDepth, NotArrayed, samples, sampled, format);
    }

    /// <summary>The type of a sampler2D or samplerCube: the image with its sampler.</summary>
    public uint SampledImageType(bool cube) => SampledImageType(ImageType(cube));

    public uint SampledImageType(uint image) => Declare(new Declaration(SpirvOp.TypeSampledImage, 0, image), image);
}
