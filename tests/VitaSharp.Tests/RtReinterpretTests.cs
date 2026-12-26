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

    private const string TextureSize = "ImageQuerySizeLod(Image(set2.b3), 0)";

    /// <summary>The native size along <paramref name="axis"/>, and where the coordinate falls on it.</summary>
    private static string NativeSize(char axis, int scale) => $"ConvertSToF(SDiv({TextureSize}.{axis}, {scale}))";
    private static string Place(char axis, int scale) => $"FMul(local0.{axis}, {NativeSize(axis, scale)})";

    /// <summary>The place moved back to the centre of the native pixel the fragment belongs to.</summary>
    private static string Centre(char axis, int scale)
    {
        string multiplier = $"rinfo[{(int)RenderInfoField.ResMultiplier}]";
        string place = Place(axis, scale);
        string across = $"FMul(DPdx({place}), FSub(Fract(FDiv(FragCoord.x, {multiplier})), 0.5))";
        string down = $"FMul(DPdy({place}), FSub(Fract(FDiv(FragCoord.y, {multiplier})), 0.5))";
        return $"FSub({place}, FMul(FAdd({across}, {down}), {multiplier}))";
    }

    /// <summary>The texel the hardware reads for that pixel (<c>texel</c>).</summary>
    private static string NativeTexel(char axis, int scale) =>
        $"SClamp(ConvertFToS(Floor({Centre(axis, scale)})), 0, ISub(ConvertFToS({NativeSize(axis, scale)}), 1))";

    /// <summary>Which of its copies the fragment is on (<c>sub</c>).</summary>
    private static string Copy(char axis, int scale, int texelsPerPixel) =>
        $"SClamp(ConvertFToS(Floor(FMul(FAdd(FDiv(FSub({Place(axis, scale)}, {Centre(axis, scale)}), {texelsPerPixel}), 0.5), {scale}))), 0, {scale - 1})";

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
        // x: (texel.x / 2 * 3 + sub.x) * 2 + texel.x % 2, y: texel.y * 3 + sub.y, inside the texture
        const int Scale = 3, Ratio = 2;
        string x = $"IAdd(IMul(IAdd(IMul(SDiv({NativeTexel('x', Scale)}, {Ratio}), {Scale}), {Copy('x', Scale, Ratio)}), {Ratio}), SMod({NativeTexel('x', Scale)}, {Ratio}))";
        string y = $"IAdd(IMul({NativeTexel('y', Scale)}, {Scale}), {Copy('y', Scale, 1)})";
        Assert.Equal($"SClamp(int2({x}, {y}), int2(0), ISub({TextureSize}, int2(1)))", scaled.Describe(fetch.Operands[1], depth: 100));
        Assert.Equal("0", scaled.Describe(fetch.Operands[^1])); // the level

        // a native-size alias read by a scaled scene: only the native texel
        SpirvReader native = Module(1, 2);
        Assert.Single(native.Find(SpirvOp.ImageFetch));
        Assert.DoesNotContain(native.Instructions, instruction => instruction.Op is >= SpirvOp.ImageSampleImplicitLod and <= SpirvOp.ImageSampleProjImplicitLod);
        Assert.Empty(native.Find(SpirvOp.SMod));
    }
}
