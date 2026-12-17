namespace VitaSharp.Core.Gxm.Shader;

internal sealed partial class SpirvModuleBuilder
{
    /// <summary>The image type of a sampler2D or samplerCube.</summary>
    public uint ImageType(bool cube)
    {
        const uint NotDepth = 0, NotArrayed = 0, SingleSampled = 0, ReadWithSampler = 1, UnknownFormat = 0;
        uint dimensionality = cube ? 3u : 1u;
        uint texel = Type('f', 1);
        return Declare(new Declaration(SpirvOp.TypeImage, 0, texel, dimensionality), texel, dimensionality, NotDepth, NotArrayed, SingleSampled, ReadWithSampler, UnknownFormat);
    }

    /// <summary>The type of a sampler2D or samplerCube: the image with its sampler.</summary>
    public uint SampledImageType(bool cube)
    {
        uint image = ImageType(cube);
        return Declare(new Declaration(SpirvOp.TypeSampledImage, 0, image), image);
    }
}
