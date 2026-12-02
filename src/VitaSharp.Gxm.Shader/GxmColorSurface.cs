namespace VitaSharp.Core.Gxm;

/// <summary>
/// The component a single-component colour surface stores. A GXM colour format with a one-component base (U8, S8,
/// U16, S16, F16, F32) keeps one component of the fragment colour, chosen by its SWIZZLE1 bit (vita-headers gxm.h:
/// <c>SCE_GXM_COLOR_SWIZZLE1_R = 0</c>, <c>SCE_GXM_COLOR_SWIZZLE1_G = SCE_GXM_COLOR_SWIZZLE1_A = 0x00100000</c>):
/// <c>U8_R</c>/<c>S8_R</c> store red and <c>U8_A</c>/<c>S8_A</c> alpha; <c>U16_R</c>/<c>S16_R</c>/<c>F16_R</c> red and
/// <c>U16_G</c>/<c>S16_G</c>/<c>F16_G</c> green; <c>F32_R</c> only red. The stored component keeps that component's
/// blend (the alpha equation for alpha) and its colour-mask bit.
/// <para>The host renders such a surface into a one-channel image (R8, R16, R16F, R32F), whose only channel is red:
/// the generated fragment shader moves the stored component into red (<see cref="Shader.ShaderGenerator"/>) and
/// <see cref="HostBlend"/> moves its blend and mask bit onto the red channel. ModNation Racers: Road Trip draws its
/// shadow mask into a 128x128 <c>U8_A</c> surface with a program that writes only alpha (0, 0, 0, shadow), keeps it
/// with a draw whose mask leaves alpha out (stencil reset, mask RGB) and projects it on the track: stored from red, the
/// mask stayed 0 and the whole track near the kart was in shadow.</para>
/// </summary>
public static class GxmColorSurface
{
    /// <summary>The base format bits of a colour format.</summary>
    public const uint BaseMask = 0xF1800000;

    /// <summary>The colour swizzle field (bits 20-21); for a one-component base, SWIZZLE1 R (0) or G/A (1).</summary>
    public const uint SwizzleMask = 0x00300000;

    /// <summary>Red, green and alpha as <see cref="StoredComponent"/> returns them.</summary>
    public const int Red = 0, Green = 1, Alpha = 3;

    /// <summary>The fragment colour component (0 red, 1 green, 3 alpha) the surface of <paramref name="colorFormat"/>
    /// stores in its only channel; red for every surface with more than one component.</summary>
    public static int StoredComponent(uint colorFormat)
    {
        if ((colorFormat & SwizzleMask) != 0x00100000)
        {
            return Red;
        }

        return (colorFormat & BaseMask) switch
        {
            0x80800000 or 0x90800000 => Alpha,              // U8_A, S8_A
            0x40800000 or 0x20800000 or 0xF0000000 => Green, // U16_G, S16_G, F16_G
            _ => Red,
        };
    }

    /// <summary>The GLSL component letter of <see cref="StoredComponent"/>.</summary>
    public static char ComponentLetter(int component) => component switch
    {
        Green => 'g',
        Alpha => 'a',
        _ => 'r',
    };

    /// <summary>
    /// The write mask and blend that apply the guest's <paramref name="mask"/> and <paramref name="blend"/> of the stored
    /// component to the red channel of the host's one-channel image (the shader writes that component to red). For
    /// alpha: the alpha mask bit becomes the red bit, and the alpha function and factors become the colour ones, with
    /// the destination alpha factors read from the destination colour (the stored value) and the alpha-saturate factor,
    /// whose alpha is 1, as one. For green: the green bit becomes the red bit and the colour blend stays. A blend
    /// function of NONE stores the source (one, zero). Red surfaces are returned unchanged.
    /// </summary>
    public static (byte Mask, GxmBlendInfo? Blend) HostBlend(int component, byte mask, GxmBlendInfo? blend)
    {
        if (component == Red)
        {
            return (mask, blend);
        }

        byte guestBit = component == Alpha ? (byte)1 : (byte)4;
        byte hostMask = (mask & guestBit) != 0 ? (byte)2 : (byte)0;
        if (blend is not { } b)
        {
            return (hostMask, null);
        }

        byte func = component == Alpha ? b.AlphaFunc : b.ColorFunc;
        byte src = component == Alpha ? AlphaFactorOnColor(b.AlphaSrc) : b.ColorSrc;
        byte dst = component == Alpha ? AlphaFactorOnColor(b.AlphaDst) : b.ColorDst;
        if (func == 0)
        {
            (func, src, dst) = (1, 1, 0);
        }

        return (hostMask, new GxmBlendInfo(hostMask, func, func, src, dst, src, dst));
    }

    // an alpha-equation factor applied by the colour equation of a one-channel image: the destination alpha is the
    // stored value (the destination colour there); the alpha of SRC_ALPHA_SATURATE (10) is 1. The source factors read
    // the shader's output, whose red and alpha both carry the stored alpha.
    private static byte AlphaFactorOnColor(byte factor) => factor switch
    {
        8 => 6,  // DST_ALPHA -> DST_COLOR
        9 => 7,  // ONE_MINUS_DST_ALPHA -> ONE_MINUS_DST_COLOR
        10 => 1, // SRC_ALPHA_SATURATE: alpha 1
        11 => 6, // read as DST_ALPHA by Formats.Factor
        _ => factor,
    };
}
