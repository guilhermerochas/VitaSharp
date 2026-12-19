using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;

namespace VitaSharp.Tests;

/// <summary>
/// Render targets reinterpreted with a smaller texel above native resolution (Resistance's F16x4 G-buffer read as
/// U8x4): the texture's hint carries the target's scale and texels per pixel in bits no GXM format uses, and the
/// shader reads it through a texelFetch helper at the native texel mapping.
/// </summary>
public class RtReinterpretTests
{
    [Theory]
    [InlineData(2, 2)]
    [InlineData(3, 2)]
    [InlineData(4, 4)]
    [InlineData(1, 2)]
    public void HintBitsLeaveTheFormatAlone(int k, int ratio)
    {
        uint hint = ShaderGenerator.RtReinterpretHint(k, ratio);
        Assert.Equal(0u, hint & ~ShaderGenerator.RtReinterpretBits);
        Assert.NotEqual(0u, hint & ShaderGenerator.RtReinterpretFlag);
        uint fmt = 0x0C000000 | 0x1000; // U8U8U8U8 with a swizzle
        Assert.Equal(GxmFormats.TextureComponentType(fmt), GxmFormats.TextureComponentType(fmt | hint));
        Assert.Equal(GxmFormats.TextureComponentCount(fmt), GxmFormats.TextureComponentCount(fmt | hint));
        Assert.Equal(GxmFormats.BaseOf(fmt), GxmFormats.BaseOf(fmt | hint));
    }

    /// <summary>The module of a program that samples a target reinterpreted at scale <paramref name="scale"/>.</summary>
    private static SpirvReader Module(int scale, int ratio)
    {
        byte[] gxp = TextureReadPrograms.Fragment([TextureReadPrograms.Smp()], halves: false);
        return SpirvModules.Read(new GxpProgram(gxp, 0x81000000), TextureReadPrograms.Hints(0x0C000000 | ShaderGenerator.RtReinterpretHint(scale, ratio)));
    }

    [Fact]
    public void TheReadFetchesTheNativeTexelsCopy()
    {
        SpirvReader scaled = Module(3, 2);
        SpirvInstruction fetch = Assert.Single(scaled.Find(SpirvOp.ImageFetch));
        Assert.DoesNotContain(scaled.Instructions, instruction => instruction.Op is >= SpirvOp.ImageSampleImplicitLod and <= SpirvOp.ImageSampleProjImplicitLod);
        Assert.NotEmpty(scaled.Find(SpirvOp.DPdx));
        Assert.NotEmpty(scaled.Find(SpirvOp.DPdy));
        // the size of the native surface: the texture's over the scale
        Assert.Contains(scaled.Find(SpirvOp.SDiv), size => scaled.Describe(size.Result) is string text
            && text.Contains("ImageQuerySizeLod(", StringComparison.Ordinal) && text.Contains("int2(3)", StringComparison.Ordinal));
        // texel.x / 2 * 3 + sub.x, times 2, plus texel.x % 2
        string texel = scaled.Describe(fetch.Operands[1], depth: 100);
        foreach (string part in new[] { "SMod(", ", 2), 3)", "SDiv(" })
        {
            Assert.Contains(part, texel, StringComparison.Ordinal);
        }

        // a native-size alias read by a scaled scene: only the native texel
        SpirvReader native = Module(1, 2);
        Assert.Single(native.Find(SpirvOp.ImageFetch));
        Assert.DoesNotContain(native.Instructions, instruction => instruction.Op is >= SpirvOp.ImageSampleImplicitLod and <= SpirvOp.ImageSampleProjImplicitLod);
        Assert.Empty(native.Find(SpirvOp.SMod));
    }
}
