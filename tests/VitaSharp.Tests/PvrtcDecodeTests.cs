using System.Security.Cryptography;
using VitaSharp.Core.Gpu;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>The CPU decoder of the PVRTC textures (Renderer.Vulkan Pvrtc), which the GPU thread runs on every upload of one:
/// random words reach every modulation mode, hard transition and local palette.</summary>
public class PvrtcDecodeTests
{
    private static byte[] RandomWords(int bytes)
    {
        byte[] data = new byte[bytes];
        new Random(7).NextBytes(data);
        return data;
    }

    /// <summary>The hashes are of what the port of the reference decoder gives, texel by texel.</summary>
    [Theory]
    [InlineData(4, 4, false, false, "8CCF7FE78E07E381")]
    [InlineData(64, 64, false, false, "A3932A9DB1F6796F")]
    [InlineData(128, 32, false, false, "4838331C9E6BAC84")]
    [InlineData(4, 4, false, true, "78A44D436F3E1680")] // one word: PVRTC-II has no 2x2-word minimum (Pvrtc.MinWords)
    [InlineData(64, 64, false, true, "43876C06957E2D29")]
    [InlineData(32, 128, false, true, "C36FFC310ED99A57")]
    [InlineData(40, 24, false, true, "D0BE7DD1BBB98E96")]
    [InlineData(64, 64, true, false, "C75A4D86BB938C10")]
    [InlineData(128, 32, true, true, "0499B2FDA3BF7711")]
    public void EveryTexelIsTheReferenceDecoders(int width, int height, bool twoBpp, bool ii, string hash)
    {
        using Texels texels = Pvrtc.Decode(RandomWords(16384), (uint)width, (uint)height, twoBpp, ii);
        Assert.Equal(width * height * 4, texels.Span.Length);
        Assert.Equal(hash, Convert.ToHexString(SHA256.HashData(texels.Span))[..16]);
    }

    /// <summary>A swizzled square texture of the GXM base format <paramref name="baseFormat"/> with every mip level.</summary>
    private static GxmTextureDesc MipmappedTexture(uint baseFormat, int log2Size)
    {
        uint w0 = (baseFormat & 0x80000000) | ((uint)log2Size << 17); // raw mip count = levels - 1
        uint w1 = (((baseFormat >> 24) & 0x1F) << 24) | ((uint)log2Size << 16) | (uint)log2Size;
        return new GxmTextureDesc(w0, w1, 0x81000000, 0);
    }

    /// <summary>
    /// The mip chain's layout: PVRTC-II levels below one word are one word (8 bytes), PVRTC-I levels at least 2x2 words.
    /// Table Top Tanks' 64x64 PVRTC-II effect texture has the next texture 0xAC0 bytes after it (0xAB8 rounded to its
    /// alignment); with the PVRTC-I minimum its 2x2 and 1x1 levels were read 0x18 and 0x30 bytes too far, from the
    /// next texture, and the minified effect turned blue.
    /// </summary>
    [Theory]
    [InlineData(0x83000000u, new uint[] { 0, 0x800, 0xA00, 0xA80, 0xAA0, 0xAA8, 0xAB0 }, 0xAB8u)] // PVRTC-II 4 bpp
    [InlineData(0x82000000u, new uint[] { 0, 0x400, 0x500, 0x540, 0x550, 0x558, 0x560 }, 0x568u)] // PVRTC-II 2 bpp
    [InlineData(0x81000000u, new uint[] { 0, 0x800, 0xA00, 0xA80, 0xAA0, 0xAC0, 0xAE0 }, 0xB00u)] // PVRTC-I 4 bpp
    [InlineData(0x80000000u, new uint[] { 0, 0x400, 0x500, 0x540, 0x560, 0x580, 0x5A0 }, 0x5C0u)] // PVRTC-I 2 bpp
    [InlineData(0x85000000u, new uint[] { 0, 0x800, 0xA00, 0xA80, 0xAA0, 0xAA8, 0xAB0 }, 0xAB8u)] // UBC1, the same blocks
    public void SmallLevelsTakeTheFormatsMinimumOfWords(uint baseFormat, uint[] offsets, uint totalBytes)
    {
        (uint[] actual, uint total) = VulkanRenderer.MipChainForTests(MipmappedTexture(baseFormat, 6));
        Assert.Equal(offsets, actual);
        Assert.Equal(totalBytes, total);
    }

    /// <summary>A PVRTC-II level of one word (4x4 texels or less) is that word alone: every texel is its colour, and
    /// nothing past its 8 bytes is read (with the PVRTC-I minimum of 2x2 words, three of the four words came from the
    /// following bytes and the texels were blended with them).</summary>
    [Theory]
    [InlineData(4u, 4u)]
    [InlineData(2u, 2u)]
    [InlineData(1u, 1u)]
    [InlineData(4u, 2u)]
    public void AOneWordPvrtcIiLevelIsThatWordsColour(uint width, uint height)
    {
        // opaque word, colour A and B pure red (5-bit 31), modulation 0 everywhere: every texel is colour A;
        // then a word of another colour, as the next level or texture would be
        byte[] words = new byte[16];
        BitConverter.GetBytes(0u).CopyTo(words, 0);
        BitConverter.GetBytes(0xFC007C00u).CopyTo(words, 4);
        BitConverter.GetBytes(0u).CopyTo(words, 8);
        BitConverter.GetBytes(0x800003FEu).CopyTo(words, 12); // opaque, colour A green and blue, colour B black
        Assert.Equal(8, Pvrtc.LevelBytes(width, height, twoBpp: false, ii: true));
        using Texels texels = Pvrtc.Decode(words.AsSpan(0, Pvrtc.LevelBytes(width, height, false, true)), width, height, false, true);
        ReadOnlySpan<byte> span = texels.Span;
        Assert.Equal((int)(width * height * 4), span.Length);
        for (int i = 0; i < span.Length; i += 4)
        {
            Assert.True(span[i] >= 0xF0, $"texel {i / 4}: R {span[i]}");
            Assert.Equal(0, span[i + 1]);
            Assert.Equal(0, span[i + 2]);
            Assert.Equal(0xFF, span[i + 3]);
        }
    }

    /// <summary>PVRTC-I keeps its 2x2-word minimum: a 4x4 level reads 32 bytes.</summary>
    [Fact]
    public void APvrtcILevelIsAtLeastTwoByTwoWords()
    {
        Assert.Equal(32, Pvrtc.LevelBytes(4, 4, twoBpp: false, ii: false));
        Assert.Equal(32, Pvrtc.LevelBytes(1, 1, twoBpp: true, ii: false));
        Assert.Equal(8, Pvrtc.LevelBytes(8, 4, twoBpp: true, ii: true));
    }

    /// <summary>A game streams textures while it is played: garbage for each block would stop it for the collector.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADecodeAllocatesNothing(bool ii)
    {
        byte[] words = RandomWords(128 * 128 / 2);
        long allocated = 0;
        for (int i = 0; i < 3; i++) // the first ones fill the array pools
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            Pvrtc.Decode(words, 128, 128, twoBpp: false, ii).Dispose();
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        }

        Assert.Equal(0, allocated);
    }
}
