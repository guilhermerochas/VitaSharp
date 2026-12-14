using Silk.NET.Vulkan;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Util;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>How a GXM texture base format is uploaded: either directly or converted on the CPU to RGBA8.</summary>
/// <summary>AstcFromBc / AstcFromPvrtc: the level is transcoded to ASTC 4x4 blocks (AstcTranscoder).</summary>
public enum TexConvert
{
    None, Rgb8ToRgba8, Srgb8ToRgba8, Palette4, Palette8, U8U3U3U2, Yuv420P2, Yuv420P3, Yuv422, Pvrtc, U2F10F10F10, S5S5U6, X8U24, BcSoftware, AstcFromBc, AstcFromPvrtc, Etc1
}

public readonly record struct TexFormatInfo(Format Format, int BitsPerPixel, int BlockW, int BlockH, int BlockBytes, TexConvert Convert)
{
    public bool Compressed => BlockW > 1;
}

public static class Formats
{
    private static ComponentMapping M(ComponentSwizzle r, ComponentSwizzle g, ComponentSwizzle b, ComponentSwizzle a) => new(r, g, b, a);
    private const ComponentSwizzle R = ComponentSwizzle.R, G = ComponentSwizzle.G, B = ComponentSwizzle.B, A = ComponentSwizzle.A,
        Z = ComponentSwizzle.Zero, O = ComponentSwizzle.One, I = ComponentSwizzle.Identity;

    private static readonly ComponentMapping s_identity = M(I, I, I, I);

    private static TexFormatInfo Unknown(TexBase texBase)
    {
        VitaSharp.Core.Util.Log.WarnOnce($"texfmt{texBase}", $"[gpu] texture base format {texBase} (0x{(uint)texBase:X8}) is not supported: treated as RGBA8");
        return new(Format.R8G8B8A8Unorm, 32, 1, 1, 0, TexConvert.None);
    }

    public static TexFormatInfo Texture(TexBase texBase) => texBase switch
    {
        TexBase.U8 => new(Format.R8Unorm, 8, 1, 1, 0, TexConvert.None),
        TexBase.S8 => new(Format.R8SNorm, 8, 1, 1, 0, TexConvert.None),
        TexBase.U16 => new(Format.R16Unorm, 16, 1, 1, 0, TexConvert.None),
        TexBase.S16 => new(Format.R16SNorm, 16, 1, 1, 0, TexConvert.None),
        TexBase.F16 => new(Format.R16Sfloat, 16, 1, 1, 0, TexConvert.None),
        // 32-bit integer texels go to the shader registers as raw bits (the shader generator samples every texture
        // through a float sampler and keeps the word as F32 bits): a float image holds them bit for bit, where an
        // integer view under a float sampler is undefined in Vulkan (lavapipe crashed, VUID-vkCmdDrawIndexed-format-07753)
        TexBase.U32 => new(Format.R32Sfloat, 32, 1, 1, 0, TexConvert.None),
        TexBase.S32 => new(Format.R32Sfloat, 32, 1, 1, 0, TexConvert.None),
        TexBase.F32 or TexBase.F32M => new(Format.R32Sfloat, 32, 1, 1, 0, TexConvert.None),
        TexBase.X8U24 => new(Format.R32Sfloat, 32, 1, 1, 0, TexConvert.X8U24), // 24-bit depth, read normalised
        TexBase.U8U8 => new(Format.R8G8Unorm, 16, 1, 1, 0, TexConvert.None),
        TexBase.S8S8 => new(Format.R8G8SNorm, 16, 1, 1, 0, TexConvert.None),
        TexBase.U16U16 => new(Format.R16G16Unorm, 32, 1, 1, 0, TexConvert.None),
        TexBase.S16S16 => new(Format.R16G16SNorm, 32, 1, 1, 0, TexConvert.None),
        TexBase.F16F16 => new(Format.R16G16Sfloat, 32, 1, 1, 0, TexConvert.None),
        TexBase.U32U32 => new(Format.R32G32Sfloat, 64, 1, 1, 0, TexConvert.None),
        TexBase.F32F32 => new(Format.R32G32Sfloat, 64, 1, 1, 0, TexConvert.None),
        TexBase.U8U8U8U8 => new(Format.R8G8B8A8Unorm, 32, 1, 1, 0, TexConvert.None),
        TexBase.S8S8S8S8 => new(Format.R8G8B8A8SNorm, 32, 1, 1, 0, TexConvert.None),
        TexBase.X8S8S8U8 => new(Format.R8G8B8A8SNorm, 32, 1, 1, 0, TexConvert.None),
        TexBase.U16U16U16U16 => new(Format.R16G16B16A16Unorm, 64, 1, 1, 0, TexConvert.None),
        TexBase.S16S16S16S16 => new(Format.R16G16B16A16SNorm, 64, 1, 1, 0, TexConvert.None),
        TexBase.F16F16F16F16 => new(Format.R16G16B16A16Sfloat, 64, 1, 1, 0, TexConvert.None),
        TexBase.U5U6U5 => new(Format.R5G6B5UnormPack16, 16, 1, 1, 0, TexConvert.None),
        TexBase.S5S5U6 => new(Format.R8G8B8A8SNorm, 16, 1, 1, 0, TexConvert.S5S5U6),
        TexBase.F11F11F10 => new(Format.B10G11R11UfloatPack32, 32, 1, 1, 0, TexConvert.None),
        TexBase.SE5M9M9M9 => new(Format.E5B9G9R9UfloatPack32, 32, 1, 1, 0, TexConvert.None),
        TexBase.U4U4U4U4 => new(Format.R4G4B4A4UnormPack16, 16, 1, 1, 0, TexConvert.None),
        TexBase.U1U5U5U5 => new(Format.A1R5G5B5UnormPack16, 16, 1, 1, 0, TexConvert.None),
        // U2U10U10U10_ABGR is "A2B10G10R10" (vita-headers gxm.h): red in the low 10 bits, as U8U8U8U8_ABGR has red in
        // the low byte; the swizzle then reorders it like every other four-component format
        TexBase.U2U10U10U10 => new(Format.A2B10G10R10UnormPack32, 32, 1, 1, 0, TexConvert.None),
        TexBase.U2F10F10F10 => new(Format.R16G16B16A16Sfloat, 32, 1, 1, 0, TexConvert.U2F10F10F10),
        TexBase.U8U8U8 => new(Format.R8G8B8A8Unorm, 24, 1, 1, 0, TexConvert.Rgb8ToRgba8),
        TexBase.S8S8S8 => new(Format.R8G8B8A8SNorm, 24, 1, 1, 0, TexConvert.Srgb8ToRgba8),
        TexBase.U8U3U3U2 => new(Format.R8G8B8A8Unorm, 16, 1, 1, 0, TexConvert.U8U3U3U2),
        TexBase.P4 => new(Format.R8G8B8A8Unorm, 4, 1, 1, 0, TexConvert.Palette4),
        TexBase.P8 => new(Format.R8G8B8A8Unorm, 8, 1, 1, 0, TexConvert.Palette8),
        TexBase.UBC1 => new(Format.BC1RgbaUnormBlock, 4, 4, 4, 8, TexConvert.None),
        TexBase.UBC2 => new(Format.BC2UnormBlock, 8, 4, 4, 16, TexConvert.None),
        TexBase.UBC3 => new(Format.BC3UnormBlock, 8, 4, 4, 16, TexConvert.None),
        TexBase.UBC4 => new(Format.BC4UnormBlock, 4, 4, 4, 8, TexConvert.None),
        TexBase.SBC4 => new(Format.BC4SNormBlock, 4, 4, 4, 8, TexConvert.None),
        TexBase.UBC5 => new(Format.BC5UnormBlock, 8, 4, 4, 16, TexConvert.None),
        TexBase.SBC5 => new(Format.BC5SNormBlock, 8, 4, 4, 16, TexConvert.None),
        TexBase.PVRT2BPP or TexBase.PVRTII2BPP => new(Format.R8G8B8A8Unorm, 2, 8, 4, 8, TexConvert.Pvrtc),
        TexBase.PVRT4BPP or TexBase.PVRTII4BPP => new(Format.R8G8B8A8Unorm, 4, 4, 4, 8, TexConvert.Pvrtc),
        TexBase.ETC1 => new(Format.R8G8B8A8Unorm, 4, 4, 4, 8, TexConvert.Etc1), // decoded on the CPU (Etc1)
        TexBase.YUV420P2 => new(Format.R8G8B8A8Unorm, 12, 1, 1, 0, TexConvert.Yuv420P2),
        TexBase.YUV420P3 => new(Format.R8G8B8A8Unorm, 12, 1, 1, 0, TexConvert.Yuv420P3),
        TexBase.YUV422 => new(Format.R8G8B8A8Unorm, 16, 1, 1, 0, TexConvert.Yuv422),
        _ => Unknown(texBase),
    };

    private static readonly bool s_swizzle1Legacy = Environment.GetEnvironmentVariable(EnvVars.Swz1) != "B"; // RGBA-order reading opt-in until verified

    public static ComponentMapping TextureSwizzle(uint format)
    {
        TexBase texBase = GxmFormats.BaseOf(format);
        uint s = GxmFormats.SwizzleOf(format) >> 12;
        switch (texBase)
        {
            case TexBase.U8:
            case TexBase.S8:
            case TexBase.U16:
            case TexBase.S16:
            case TexBase.F16:
            case TexBase.U32:
            case TexBase.S32:
            case TexBase.F32:
            case TexBase.F32M:
            case TexBase.UBC4:
            case TexBase.SBC4:
                // SCE_GXM_TEXTURE_SWIZZLE1_{R,000R,111R,RRRR,0RRR,1RRR,R000,R111}: names list the result in RGBA order
                // (R111 = (R,1,1,1)); the legacy ABGR-order reading is kept behind VITASHARP_SWZ1=A for comparison
                if (s_swizzle1Legacy)
                {
                    return s switch
                    {
                        0 => M(R, Z, Z, O),
                        1 => M(R, Z, Z, Z),
                        2 => M(R, O, O, O),
                        3 => M(R, R, R, R),
                        4 => M(R, R, R, Z),
                        5 => M(R, R, R, O),
                        6 => M(Z, Z, Z, R),
                        _ => M(O, O, O, R),
                    };
                }

                return s switch
                {
                    0 => M(R, Z, Z, O),
                    1 => M(Z, Z, Z, R),
                    2 => M(O, O, O, R),
                    3 => M(R, R, R, R),
                    4 => M(Z, R, R, R),
                    5 => M(O, R, R, R),
                    6 => M(R, Z, Z, Z),
                    _ => M(R, O, O, O),
                };
            case TexBase.U8U8:
            case TexBase.S8S8:
            case TexBase.U16U16:
            case TexBase.S16S16:
            case TexBase.F16F16:
            case TexBase.U32U32:
            case TexBase.F32F32:
            case TexBase.UBC5:
            case TexBase.SBC5:
                return s switch
                {
                    0 => M(R, G, Z, O),
                    1 => M(R, G, Z, Z),
                    2 => M(R, R, R, G),
                    3 => M(G, G, G, R),
                    4 => M(R, G, R, G),
                    5 => M(G, R, Z, Z),
                    _ => s_identity,
                };
            case TexBase.X8U24:
                return s_identity;
            case TexBase.U8U8U8:
            case TexBase.S8S8S8:
            case TexBase.F11F11F10:
            case TexBase.SE5M9M9M9:
                return s == 0 ? M(R, G, B, O) : M(B, G, R, O);
            case TexBase.U5U6U5:
                return s == 0 ? M(B, G, R, O) : M(R, G, B, O);
            case TexBase.U4U4U4U4:
                return s switch
                {
                    0 => M(A, B, G, R),
                    1 => M(G, B, A, R),
                    2 => M(R, G, B, A),
                    3 => M(B, G, R, A),
                    // X4U4U4U4_1BGR / _1RGB (the X nibble on top) and U4U4U4X4_RGB1 / _BGR1 (the X nibble at the bottom):
                    // the colour nibbles as in ABGR / ARGB / RGBA / BGRA, alpha 1 (gxm.h)
                    4 => M(A, B, G, O),
                    5 => M(G, B, A, O),
                    6 => M(R, G, B, O),
                    _ => M(B, G, R, O),
                };
            case TexBase.U1U5U5U5:
                // uploaded as A1R5G5B5 (A in bit 15, then 5-bit fields from the top). GXM names the fields from the most
                // significant bit, so ABGR is A1B5G5R5 and ARGB is A1R5G5B5; the U5U5U5U1 variants (RGBA, BGRA, RGB1,
                // BGR1) get their 1-bit field moved to bit 15 on upload (TextureDecoder) and become ARGB/ABGR/1RGB/1BGR
                // (Vita3K translate_swizzle4_a1r5g5b5)
                return s switch
                {
                    0 or 3 => M(B, G, R, A),
                    1 or 2 => M(R, G, B, A),
                    4 or 7 => M(B, G, R, O),
                    _ => M(R, G, B, O),
                };
            case TexBase.YUV420P2:
            case TexBase.YUV420P3:
            case TexBase.YUV422:
                return s_identity;
            default:
                return s switch
                {
                    0 => M(R, G, B, A),
                    1 => M(B, G, R, A),
                    2 => M(A, B, G, R),
                    3 => M(G, B, A, R),
                    4 => M(R, G, B, O),
                    5 => M(B, G, R, O),
                    6 => M(A, B, G, O),
                    _ => M(G, B, A, O),
                };
        }
    }

    /// <summary>The sRGB variant of an 8-bit UNORM format (texture/surface gamma), or the format itself.</summary>
    public static Format Srgb(Format f) => f switch
    {
        Format.R8G8B8A8Unorm => Format.R8G8B8A8Srgb,
        Format.B8G8R8A8Unorm => Format.B8G8R8A8Srgb,
        Format.A8B8G8R8UnormPack32 => Format.A8B8G8R8SrgbPack32,
        Format.R8G8B8Unorm => Format.R8G8B8Srgb,
        Format.R8G8Unorm => Format.R8G8Srgb,
        Format.R8Unorm => Format.R8Srgb,
        Format.BC1RgbaUnormBlock => Format.BC1RgbaSrgbBlock,
        Format.BC1RgbUnormBlock => Format.BC1RgbSrgbBlock,
        Format.BC2UnormBlock => Format.BC2SrgbBlock,
        Format.BC3UnormBlock => Format.BC3SrgbBlock,
        Format.BC7UnormBlock => Format.BC7SrgbBlock,
        _ => f,
    };

    // ---------------------------------------------------------------- colour surfaces

    public static Format ColorFormat(uint colorFormat) => (colorFormat & 0xF1800000) switch
    {
        0x80800000 => Format.R8Unorm,
        0x90800000 => Format.R8SNorm,
        0x40800000 => Format.R16Unorm,
        0x20800000 => Format.R16SNorm,
        0xF0000000 => Format.R16Sfloat,
        0x10800000 => Format.R32Sfloat,
        0xB0800000 => Format.R8G8Unorm,
        0xC0800000 => Format.R8G8SNorm,
        0x50800000 => Format.R16G16Unorm,
        0x30800000 => Format.R16G16SNorm,
        0x00800000 => Format.R16G16Sfloat,
        0x11000000 => Format.R32G32Sfloat,
        0x00000000 => Format.R8G8B8A8Unorm,
        0xE0800000 => Format.R8G8B8A8SNorm,
        0x01000000 => Format.R16G16B16A16Sfloat,
        0x30000000 => ((colorFormat >> 20) & 3) == 0 ? Format.B5G6R5UnormPack16 : Format.R5G6B5UnormPack16,
        0x21000000 => Format.B10G11R11UfloatPack32,
        0x31000000 => Format.E5B9G9R9UfloatPack32,
        0x10000000 => Format.R8G8B8A8Unorm,
        0x40000000 => ((colorFormat >> 20) & 3) switch
        {
            2 => Format.R5G5B5A1UnormPack16,
            3 => Format.B5G5R5A1UnormPack16,
            _ => Format.A1R5G5B5UnormPack16, // ABGR too: A1B5G5R5 is an extension's format (VK_KHR_maintenance5); its fields are reordered
        },
        0x50000000 => ((colorFormat >> 20) & 3) switch
        {
            0 => Format.A4B4G4R4UnormPack16,
            1 => Format.A4R4G4B4UnormPack16,
            2 => Format.R4G4B4A4UnormPack16,
            _ => Format.B4G4R4A4UnormPack16,
        },
        0x60800000 => Format.A2B10G10R10UnormPack32, // U2U10U10U10_ABGR = A2B10G10R10 (gxm.h), the memory order
        0x41000000 => Format.R16G16B16A16Sfloat,
        _ => Format.R8G8B8A8Unorm,
    };

    /// <summary>
    /// The component swizzle (0 ABGR, 1 ARGB, 2 RGBA, 3 BGRA) of a U8U8U8U8 colour surface whose image holds the
    /// program's output in logical order although guest memory does not: RGBA (memory bytes A,B,G,R) and BGRA (bytes
    /// A,R,G,B) render into R8G8B8A8 images, so that blending finds alpha in the alpha channel. ABGR is already the
    /// memory order and ARGB uses a B8G8R8A8 image (also the memory order). 0 for every other surface.
    /// </summary>
    public static uint LogicalOrderSwizzle(uint colorFormat) =>
        (colorFormat & 0xF1800000) == 0 && ((colorFormat >> 20) & 3) is 2 or 3 ? (colorFormat >> 20) & 3 : 0;

    /// <summary>
    /// The view mapping that shows a logical-order surface image (<see cref="LogicalOrderSwizzle"/>) in the guest
    /// memory's byte order (RGBA: bytes A,B,G,R; BGRA: bytes A,R,G,B), so that what is defined on memory (a texture
    /// swizzle, the display) can be applied on top of it. Identity for every other surface.
    /// </summary>
    public static ComponentMapping SurfaceMemoryOrder(uint colorFormat) => LogicalOrderSwizzle(colorFormat) switch
    {
        2 => M(A, B, G, R),
        3 => M(A, R, G, B),
        _ => s_identity,
    };

    /// <summary>A U4U4U4U4 colour surface.</summary>
    public static bool IsFourBitSurface(uint colorFormat) => (colorFormat & 0xF1800000) == 0x50000000;

    /// <summary>The bit each 4-bit component starts at in a U4U4U4U4 pixel of component order 0 ABGR, 1 ARGB, 2 RGBA or
    /// 3 BGRA (gxm.h names the fields from the top bits down: ABGR has alpha in bits 12-15 and red in bits 0-3).</summary>
    public static (int Red, int Green, int Blue, int Alpha) FourBitShifts(uint order) => order switch
    {
        0 => (0, 4, 8, 12),
        1 => (8, 4, 0, 12),
        2 => (12, 8, 4, 0),
        _ => (4, 8, 12, 0),
    };

    /// <summary>The component order (<see cref="FourBitShifts"/>) of a 4-bit host format, or null for any other format.</summary>
    public static uint? FourBitOrder(Format format) => format switch
    {
        Format.A4B4G4R4UnormPack16 => 0,
        Format.A4R4G4B4UnormPack16 => 1,
        Format.R4G4B4A4UnormPack16 => 2,
        Format.B4G4R4A4UnormPack16 => 3,
        _ => null,
    };

    /// <summary>
    /// The view mapping that shows a U4U4U4U4 surface image (logical components, whatever its host format) as a
    /// U4U4U4U4 texture's upload does, the top field in red, for <see cref="TextureSwizzle"/> to be applied on top.
    /// </summary>
    public static ComponentMapping FourBitMemoryOrder(uint colorFormat) => ((colorFormat >> 20) & 3) switch
    {
        0 => M(A, B, G, R),
        1 => M(A, R, G, B),
        2 => M(R, G, B, A),
        _ => M(B, G, R, A),
    };

    /// <summary>Where the fields of a 16-bit pixel with 5-bit red and blue start, and the width of the other two
    /// (<see cref="AlphaBits"/> 0: no alpha).</summary>
    public readonly record struct FiveBitFields(int Red, int Green, int Blue, int Alpha, int GreenBits, int AlphaBits);

    /// <summary>
    /// A U5U6U5 or U1U5U5U5 colour surface in an order other than RGB and ARGB, the ones R5G6B5 and A1R5G5B5 hold (gxm.h
    /// names the fields from the top bits down): U5U6U5_BGR, U1U5U5U5_ABGR, U5U5U5U1_RGBA and U5U5U5U1_BGRA.
    /// </summary>
    public static bool IsReorderedFiveBitSurface(uint colorFormat) => (colorFormat & 0xF1800000) switch
    {
        0x30000000 => ((colorFormat >> 20) & 3) == 0,
        0x40000000 => ((colorFormat >> 20) & 3) != 1,
        _ => false,
    };

    /// <summary>The fields of an <see cref="IsReorderedFiveBitSurface"/> surface's pixel.</summary>
    public static FiveBitFields FiveBitFieldsOf(uint colorFormat) => (colorFormat & 0xF1800000) == 0x30000000
        ? new(0, 5, 11, 0, 6, 0)
        : ((colorFormat >> 20) & 3) switch
        {
            0 => new(0, 5, 10, 15, 5, 1),
            2 => new(11, 6, 1, 0, 5, 1),
            _ => new(1, 6, 11, 0, 5, 1),
        };

    /// <summary>Whether an image of <paramref name="hostFormat"/> holds an <see cref="IsReorderedFiveBitSurface"/> surface in
    /// the RGB or ARGB order: its 16-bit pixels are the surface's with red and blue (and alpha) elsewhere.</summary>
    public static bool HoldsFiveBitReordered(uint colorFormat, Format hostFormat) =>
        hostFormat is Format.R5G6B5UnormPack16 or Format.A1R5G5B5UnormPack16 && IsReorderedFiveBitSurface(colorFormat);

    /// <summary>The fields R5G6B5 (no alpha) and A1R5G5B5 have, for <see cref="HoldsFiveBitReordered"/> images.</summary>
    public static FiveBitFields HostFiveBitFields(uint colorFormat) =>
        (colorFormat & 0xF1800000) == 0x30000000 ? new(11, 5, 0, 0, 6, 0) : new(10, 5, 0, 15, 5, 1);

    /// <summary>
    /// The view mapping that shows an <see cref="IsReorderedFiveBitSurface"/> image (logical components, whatever its
    /// host format) as the upload of the same memory as a texture of <paramref name="texFormat"/> does, for
    /// <see cref="TextureSwizzle"/> to be applied on top. Null when the texture cuts the pixel into other fields (another
    /// base format, or the 1-bit field at the other end).
    /// </summary>
    public static ComponentMapping? FiveBitMemoryOrder(uint colorFormat, uint texFormat)
    {
        TexBase texBase = GxmFormats.BaseOf(texFormat);
        if ((colorFormat & 0xF1800000) == 0x30000000)
        {
            return texBase == TexBase.U5U6U5 ? M(B, G, R, O) : null;
        }

        uint order = (colorFormat >> 20) & 3;
        if (texBase != TexBase.U1U5U5U5 || TextureDecoder.IsU5U5U5U1(texFormat) != order >= 2)
        {
            return null;
        }

        return order == 2 ? M(R, G, B, A) : M(B, G, R, A);
    }

    /// <summary>The view mapping that applies <paramref name="outer"/> to the image as seen through <paramref name="inner"/>.</summary>
    public static ComponentMapping Compose(ComponentMapping inner, ComponentMapping outer)
    {
        ComponentSwizzle Pick(ComponentSwizzle componentSwizzle, ComponentSwizzle own) => (componentSwizzle == I ? own : componentSwizzle) switch
        {
            R => inner.R == I ? R : inner.R,
            G => inner.G == I ? G : inner.G,
            B => inner.B == I ? B : inner.B,
            A => inner.A == I ? A : inner.A,
            var other => other,
        };
        return M(Pick(outer.R, R), Pick(outer.G, G), Pick(outer.B, B), Pick(outer.A, A));
    }

    /// <summary>Swizzle applied when the colour surface is sampled/presented (the shader writes logical RGBA).</summary>
    public static ComponentMapping ColorSwizzle(uint colorFormat)
    {
        uint s = (colorFormat >> 20) & 3;
        return (colorFormat & 0xF1800000) switch
        {
            0x00000000 or 0xE0800000 or 0x01000000 or 0x60800000 or 0x41000000 =>
                s switch
                {
                    0 => M(R, G, B, A),
                    1 => M(B, G, R, A),
                    2 => M(A, B, G, R),
                    _ => M(G, B, A, R)
                },
            _ => s_identity,
        };
    }

    public static int ColorBytesPerPixel(uint colorFormat) => (colorFormat & 0xF1800000) switch
    {
        0x80800000 or 0x90800000 => 1,
        0x40800000 or 0x20800000 or 0xF0000000 or 0xB0800000 or 0xC0800000 or 0x30000000 or 0x40000000 or 0x50000000 or 0x60000000 or 0xA0800000 => 2,
        0x10000000 => 3,
        0x01000000 or 0x11000000 => 8,
        _ => 4,
    };

    // ---------------------------------------------------------------- vertex attributes

    /// <summary>Every vertex format <see cref="Attribute"/> can return (the capability report checks them).</summary>
    public static IEnumerable<Format> AllAttributeFormats()
    {
        var all = new List<Format>();
        for (byte g = 0; g <= 10; g++)
        {
            foreach (char k in "fiu")
            {
                for (int c = 1; c <= 4; c++)
                {
                    Format f = Attribute(g, c, k).Format;
                    if (!all.Contains(f))
                    {
                        all.Add(f);
                    }
                }
            }
        }

        return all;
    }

    public static (Format Format, int Size) Attribute(byte gxmFormat, int count, char kind)
    {
        count = Math.Clamp(count, 1, 4);
        int ci = count - 1;
        bool integer = kind is 'i' or 'u';
        Format[] row = gxmFormat switch
        {
            0 => integer ? [Format.R8Uint, Format.R8G8Uint, Format.R8G8B8Uint, Format.R8G8B8A8Uint] : [Format.R8Uscaled, Format.R8G8Uscaled, Format.R8G8B8Uscaled, Format.R8G8B8A8Uscaled],
            1 => integer ? [Format.R8Sint, Format.R8G8Sint, Format.R8G8B8Sint, Format.R8G8B8A8Sint] : [Format.R8Sscaled, Format.R8G8Sscaled, Format.R8G8B8Sscaled, Format.R8G8B8A8Sscaled],
            2 => integer ? [Format.R16Uint, Format.R16G16Uint, Format.R16G16B16Uint, Format.R16G16B16A16Uint] : [Format.R16Uscaled, Format.R16G16Uscaled, Format.R16G16B16Uscaled, Format.R16G16B16A16Uscaled],
            3 => integer ? [Format.R16Sint, Format.R16G16Sint, Format.R16G16B16Sint, Format.R16G16B16A16Sint] : [Format.R16Sscaled, Format.R16G16Sscaled, Format.R16G16B16Sscaled, Format.R16G16B16A16Sscaled],
            4 => integer ? [Format.R8Uint, Format.R8G8Uint, Format.R8G8B8Uint, Format.R8G8B8A8Uint] : [Format.R8Unorm, Format.R8G8Unorm, Format.R8G8B8Unorm, Format.R8G8B8A8Unorm],
            5 => integer ? [Format.R8Sint, Format.R8G8Sint, Format.R8G8B8Sint, Format.R8G8B8A8Sint] : [Format.R8SNorm, Format.R8G8SNorm, Format.R8G8B8SNorm, Format.R8G8B8A8SNorm],
            6 => integer ? [Format.R16Uint, Format.R16G16Uint, Format.R16G16B16Uint, Format.R16G16B16A16Uint] : [Format.R16Unorm, Format.R16G16Unorm, Format.R16G16B16Unorm, Format.R16G16B16A16Unorm],
            7 => integer ? [Format.R16Sint, Format.R16G16Sint, Format.R16G16B16Sint, Format.R16G16B16A16Sint] : [Format.R16SNorm, Format.R16G16SNorm, Format.R16G16B16SNorm, Format.R16G16B16A16SNorm],
            8 => [Format.R16Sfloat, Format.R16G16Sfloat, Format.R16G16B16Sfloat, Format.R16G16B16A16Sfloat],
            9 => kind == 'u' ? [Format.R32Uint, Format.R32G32Uint, Format.R32G32B32Uint, Format.R32G32B32A32Uint]
                : kind == 'i' ? [Format.R32Sint, Format.R32G32Sint, Format.R32G32B32Sint, Format.R32G32B32A32Sint]
                : [Format.R32Sfloat, Format.R32G32Sfloat, Format.R32G32B32Sfloat, Format.R32G32B32A32Sfloat],
            _ => kind == 'f' ? [Format.R32Sfloat, Format.R32G32Sfloat, Format.R32G32B32Sfloat, Format.R32G32B32A32Sfloat]
                : kind == 'i' ? [Format.R32Sint, Format.R32G32Sint, Format.R32G32B32Sint, Format.R32G32B32A32Sint]
                : [Format.R32Uint, Format.R32G32Uint, Format.R32G32B32Uint, Format.R32G32B32A32Uint],
        };
        int compSize = gxmFormat switch
        {
            0 or 1 or 4 or 5 => 1,
            2 or 3 or 6 or 7 or 8 => 2,
            _ => 4
        };
        return (row[ci], compSize * count);
    }

    // ---------------------------------------------------------------- blending / misc

    public static BlendFactor Factor(byte f) => f switch
    {
        0 => BlendFactor.Zero,
        1 => BlendFactor.One,
        2 => BlendFactor.SrcColor,
        3 => BlendFactor.OneMinusSrcColor,
        4 => BlendFactor.SrcAlpha,
        5 => BlendFactor.OneMinusSrcAlpha,
        6 => BlendFactor.DstColor,
        7 => BlendFactor.OneMinusDstColor,
        8 => BlendFactor.DstAlpha,
        9 => BlendFactor.OneMinusDstAlpha,
        10 => BlendFactor.SrcAlphaSaturate,
        11 => BlendFactor.DstAlpha,
        _ => BlendFactor.One,
    };

    public static BlendOp Op(byte f) => f switch
    {
        2 => BlendOp.Subtract,
        3 => BlendOp.ReverseSubtract,
        4 => BlendOp.Min,
        5 => BlendOp.Max,
        _ => BlendOp.Add,
    };

    public static ColorComponentFlags Mask(byte gxmMask)
    {
        ColorComponentFlags colorComponentFlags = 0;
        if ((gxmMask & 1) != 0)
        {
            colorComponentFlags |= ColorComponentFlags.ABit;
        }

        if ((gxmMask & 2) != 0)
        {
            colorComponentFlags |= ColorComponentFlags.RBit;
        }

        if ((gxmMask & 4) != 0)
        {
            colorComponentFlags |= ColorComponentFlags.GBit;
        }

        if ((gxmMask & 8) != 0)
        {
            colorComponentFlags |= ColorComponentFlags.BBit;
        }

        return colorComponentFlags;
    }

    public static PrimitiveTopology Topology(byte prim) => prim switch
    {
        1 => PrimitiveTopology.LineList,
        2 => PrimitiveTopology.PointList,
        3 => PrimitiveTopology.TriangleStrip,
        4 => PrimitiveTopology.TriangleFan,
        _ => PrimitiveTopology.TriangleList,
    };

    /// <summary>The topology a GXM primitive is drawn with on a device: fans become lists when the device draws them
    /// as lists (<see cref="TriangleFanIndices"/>; the index buffer is rewritten on upload).</summary>
    public static PrimitiveTopology Topology(byte prim, bool fansAsLists)
    {
        PrimitiveTopology topology = Topology(prim);
        return fansAsLists && topology == PrimitiveTopology.TriangleFan ? PrimitiveTopology.TriangleList : topology;
    }

    public static PolygonMode Polygon(byte mode) => mode switch
    {
        1 or 5 => PolygonMode.Line,
        2 or 3 or 4 or 6 => PolygonMode.Point,
        _ => PolygonMode.Fill,
    };

    /// <summary>samplerMirrorClampToEdge (Vulkan 1.2 feature) is optional; set by VkCore at device creation.</summary>
    public static bool MirrorClampToEdgeSupported = true;

    public static SamplerAddressMode Address(uint m) => m switch
    {
        0 => SamplerAddressMode.Repeat,
        1 => SamplerAddressMode.MirroredRepeat,
        2 => SamplerAddressMode.ClampToEdge,
        3 => MirrorClampToEdgeSupported ? SamplerAddressMode.MirrorClampToEdge : SamplerAddressMode.MirroredRepeat,
        4 => SamplerAddressMode.Repeat,
        _ => SamplerAddressMode.ClampToBorder,
    };
}
