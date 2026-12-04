using System.Security.Cryptography;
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
    [InlineData(4, 4, false, true, "451D2D4A457637B9")]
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
