using System.Numerics;
using VitaSharp.Core.Gpu;

namespace VitaSharp.Core.Gxm;

/// <summary>
/// The YUV -> RGB matrices of the GPU's two colour space converters. A YUV texture format names its converter (CSC0 or
/// CSC1, <see cref="CscOf"/>); the converter's matrix is the SceGxmYuvProfile the context gave it with
/// sceGxmSetYuvProfile, latched by sceGxmBeginScene. libgxm 3.74 (study of libgxm_es4.suprx) keeps one 6-word entry per
/// profile (luma scale, the four chroma terms and the per-channel offsets, 9 fraction bits) and sends the two selected
/// entries with each scene.
/// </summary>
public static class GxmYuv
{
    /// <summary>SceGxmYuvProfile.</summary>
    public const byte Bt601Standard = 0, Bt709Standard = 1, Bt601FullRange = 2, Bt709FullRange = 3;

    /// <summary>The converter a YUV texture format uses: 0 (CSC0) or 1 (CSC1). YUV420P2/P3 name it in swizzle bit 1
    /// (SCE_GXM_TEXTURE_SWIZZLE_YUV_CSC1 / YVU_CSC1), YUV422 in bit 2 (the *_CSC1 orders, 0x4000-0x7000); -1 for the
    /// other formats.</summary>
    public static int CscOf(uint textureFormat)
    {
        uint swizzle = GxmFormats.SwizzleOf(textureFormat) >> 12;
        switch (GxmFormats.BaseOf(textureFormat))
        {
            case TexBase.YUV420P2:
            case TexBase.YUV420P3:
                return (int)((swizzle >> 1) & 1);
            case TexBase.YUV422:
                return (int)((swizzle >> 2) & 1);
            default:
                return -1;
        }
    }

    /// <summary>
    /// The conversion of <paramref name="profile"/> (its low 2 bits: a higher value, which the setter takes only from
    /// programs built before SDK 2.50, indexes past libgxm's 4-entry table) in 8 fraction bits:
    /// R = Luma * (Y - LumaOffset) + RFromV * (V - 128), G = Luma * (Y - LumaOffset) - GFromU * (U - 128) - GFromV *
    /// (V - 128), B = Luma * (Y - LumaOffset) + BFromU * (U - 128). From the standards' Kr/Kb (BT.601: 0.299/0.114,
    /// BT.709: 0.2126/0.0722); standard range scales luma by 255/219 from 16 and chroma by 255/224, full range by 1.
    /// </summary>
    public static (int Luma, int LumaOffset, int RFromV, int GFromU, int GFromV, int BFromU) Coefficients(int profile)
    {
        bool bt709 = (profile & 1) != 0;
        bool fullRange = (profile & 2) != 0;
        double kr = bt709 ? 0.2126 : 0.299;
        double kb = bt709 ? 0.0722 : 0.114;
        double kg = 1 - kr - kb;
        double lumaScale = fullRange ? 1 : 255.0 / 219;
        double chromaScale = fullRange ? 1 : 255.0 / 224;
        double rFromV = 2 * (1 - kr) * chromaScale;
        double bFromU = 2 * (1 - kb) * chromaScale;
        double gFromU = bFromU * kb / kg;
        double gFromV = rFromV * kr / kg;
        return (Fixed(lumaScale), fullRange ? 0 : 16, Fixed(rFromV), Fixed(gFromU), Fixed(gFromV), Fixed(bFromU));
    }

    private static int Fixed(double value) => (int)Math.Round(value * 256, MidpointRounding.AwayFromZero);
}

/// <summary>
/// Where the chroma of a planar YUV 4:2:0 texture lies, in bytes from its luma plane. In the two-plane formats the second
/// chroma component is the odd byte of each pair (<see cref="SecondOffset"/> = <see cref="ChromaOffset"/> + 1); in the
/// three-plane ones it has a plane of its own.
/// </summary>
public readonly record struct Yuv420Planes(uint LumaPitch, uint ChromaOffset, uint SecondOffset, uint ChromaPitch, uint TotalBytes)
{
    /// <summary>The chroma right after the luma rows: textures without a mip chain (raw mip count 0xF) and strided ones.</summary>
    public static Yuv420Planes Packed(uint pitch, uint height, bool threePlanes)
    {
        uint lumaBytes = pitch * height;
        return new(pitch, lumaBytes, threePlanes ? lumaBytes + pitch / 2 * (height / 2) : lumaBytes + 1,
            threePlanes ? pitch / 2 : pitch, lumaBytes * 3 / 2);
    }

    /// <summary>The line a capture has of a movie's texture.</summary>
    public string Describe(GxmTextureDesc texture, uint width, uint height, bool threePlanes, int profile)
    {
        string order = (texture.Swizzle & 1) != 0 ? "YVU" : "YUV";
        string mips = texture.TextureType == GxmTextureDesc.TypeLinearStrided ? "strided" : $"raw mip count 0x{texture.MipCountRaw:X}";
        return $"{order}420P{(threePlanes ? 3 : 2)} {width}x{height} fmt 0x{texture.Format:X8} type 0x{texture.TextureType:X8} {mips}, luma pitch {LumaPitch}, "
            + $"chroma at +0x{ChromaOffset:X} and +0x{SecondOffset:X} pitch {ChromaPitch}, {TotalBytes} bytes, CSC{GxmYuv.CscOf(texture.Format)} profile {profile}";
    }

    /// <summary>
    /// The planes of <paramref name="texture"/>'s only level. A linear texture initialised with a mip count of 1 (raw
    /// count 0) reserves its level at the power-of-two size, as mipmapped linear textures do, and the chroma starts after
    /// it; the rows keep their own pitch, aligned to 8 samples. vitaGL, which runs on the console, writes its planar
    /// textures this way, and Vita3K reads them so; libgxm 3.74 asks for a width that is a multiple of 16 in a three-plane
    /// texture only when the mip count is 0, the one case where the chroma rows take their pitch from the luma's. Resident Evil Code: Veronica X's 320x352 movie has its chroma 512x512
    /// bytes after the luma.
    /// </summary>
    public static Yuv420Planes Of(GxmTextureDesc texture, uint width, uint height, uint pitch, bool threePlanes)
    {
        if (texture.TextureType != GxmTextureDesc.TypeLinear || texture.MipCountRaw != 0)
        {
            return Packed(pitch, height, threePlanes);
        }

        uint lumaBytes = Math.Max(BitOperations.RoundUpToPowerOf2(width), pitch) * BitOperations.RoundUpToPowerOf2(height);
        uint chromaWidth = (width + 1) / 2, chromaHeight = (height + 1) / 2;
        uint planeBytes = Math.Max(BitOperations.RoundUpToPowerOf2(chromaWidth), 8) * Math.Max(BitOperations.RoundUpToPowerOf2(chromaHeight), 8);
        uint rowSamples = (chromaWidth + 7) & ~7u;
        // the bytes end at the last chroma row: the rest of its power-of-two plane is never read
        return threePlanes
            ? new(pitch, lumaBytes, lumaBytes + planeBytes, rowSamples, lumaBytes + planeBytes + rowSamples * chromaHeight)
            : new(pitch, lumaBytes, lumaBytes + 1, rowSamples * 2, lumaBytes + rowSamples * 2 * chromaHeight);
    }
}

/// <summary>The SceGxmYuvProfile of each colour space converter (CSC0, CSC1) for a scene.</summary>
public readonly record struct GxmYuvProfiles(byte Csc0, byte Csc1)
{
    /// <summary>What sceGxmCreateContext sets (libgxm 3.74): CSC0 BT.601 standard, CSC1 BT.709 standard.</summary>
    public static GxmYuvProfiles Default => new(GxmYuv.Bt601Standard, GxmYuv.Bt709Standard);

    /// <summary>The profile (0-3) that converts a texture of <paramref name="textureFormat"/>; 0 for a format that is
    /// not YUV.</summary>
    public int ProfileOf(uint textureFormat)
    {
        int csc = GxmYuv.CscOf(textureFormat);
        if (csc < 0)
        {
            return 0;
        }

        return (csc == 0 ? Csc0 : Csc1) & 3;
    }
}
