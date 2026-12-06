using System.Buffers.Binary;
using System.Security.Cryptography;
using VitaSharp.Core.Package;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// The PSM runtime's edata library (type 1, "ICV &amp; crypto") checks the ICV of each 0x8000-byte block of a PSSE file
/// before it decrypts it, and fails the Read with 0x808F03A5 on a mismatch: HMAC-SHA256 under the key set's first 16
/// bytes over the encrypted block as it is in the file, then the block number (u32 little-endian) and 12 zero bytes.
/// The table holds 16 entries of 0x20 bytes per group of 16 blocks: group 0 at 0x280 (inside the 0x680-byte header),
/// group g at g*0x80000 (the start of the 0x400-byte signature, which the block's HMAC does not cover). Block 0 is
/// 0x680..0x8000; the last block is the rest of the plain file rounded up to 16. Geometry and HMAC from the runtime
/// (libmono_bridge 2.01, edata reader); synthetic keys and files, no title's data. The expected ICVs are computed here
/// from fixed file offsets, independently of <see cref="PsseFile"/>.
/// </summary>
public sealed class PsseFileTests
{
    private const string ContentId = "EP0000-NPXX99998_00-0000000000000001";
    private const int SmallSize = 351;
    private const int ThreeBlockSize = 0x7980 + 0x8000 + 0x123;
    private const int GroupOneSize = 0x90000;

    private static readonly byte[] s_icvKey = Enumerable.Range(0x00, 16).Select(i => (byte)i).ToArray();
    private static readonly byte[] s_contentKey = Enumerable.Range(0x10, 16).Select(i => (byte)i).ToArray();
    private static readonly byte[] s_fileIv = Enumerable.Range(0x20, 16).Select(i => (byte)i).ToArray();

    private static byte[] Plain(int size)
    {
        byte[] plain = new byte[size];
        new Random(size).NextBytes(plain);
        return plain;
    }

    private static byte[] Encrypt(int size) => PsseFile.Encrypt(Plain(size), s_contentKey, s_icvKey, ContentId, s_fileIv);

    /// <summary>HMAC-SHA256(icv key, encrypted block || u32 LE block || 12 zeros), the runtime's check.</summary>
    private static byte[] ExpectedIcv(byte[] file, int start, int length, int block)
    {
        byte[] message = new byte[length + 16];
        file.AsSpan(start, length).CopyTo(message);
        BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(length), (uint)block);
        return HMACSHA256.HashData(s_icvKey, message);
    }

    private static void AssertIcv(byte[] file, int start, int length, int block, int icvAt)
    {
        Assert.Equal(Convert.ToHexString(ExpectedIcv(file, start, length, block)), Convert.ToHexString(file.AsSpan(icvAt, 0x20)));
    }

    [Fact]
    public void EncryptWritesTheEdataIcvOfEachBlock()
    {
        byte[] small = Encrypt(SmallSize);
        Assert.Equal(0x680 + 0x160, small.Length);
        AssertIcv(small, 0x680, 0x160, 0, 0x280); // the only block: 351 rounded up to 16

        byte[] three = Encrypt(ThreeBlockSize);
        Assert.Equal(0x10000 + 0x130, three.Length);
        AssertIcv(three, 0x680, 0x7980, 0, 0x280);
        AssertIcv(three, 0x8000, 0x8000, 1, 0x2A0);
        AssertIcv(three, 0x10000, 0x130, 2, 0x2C0);
        Assert.Equal(new byte[0x680 - 0x2E0], three.AsSpan(0x2E0, 0x680 - 0x2E0).ToArray()); // unused entries stay zero

        byte[] group = Encrypt(GroupOneSize);
        AssertIcv(group, 0x680, 0x7980, 0, 0x280);
        AssertIcv(group, 0x78000, 0x8000, 15, 0x280 + 15 * 0x20);
        AssertIcv(group, 0x80400, 0x7C00, 16, 0x80000); // group 1: the table at the signature, which the HMAC skips
        AssertIcv(group, 0x88000, 0x8000, 17, 0x80020);
        Assert.Equal(PsseFile.HeaderSize + GroupOneSize + 0x400, group.Length);
        int last = 0x90000 / 0x8000; // block 18: the 0x400 the signature took from block 16, plus the header's 0x680
        AssertIcv(group, last * 0x8000, group.Length - last * 0x8000, last, 0x80000 + (last % 16) * 0x20);

        foreach (byte[] file in new[] { small, three, group })
        {
            Assert.Equal(-1, PsseFile.FindBadIcvBlock(file, s_icvKey));
        }
    }

    [Fact]
    public void TheIcvKeyIsNotTheContentKeyAndTheFileStillDecrypts()
    {
        byte[] plain = Plain(ThreeBlockSize);
        byte[] file = PsseFile.Encrypt(plain, s_contentKey, s_icvKey, ContentId, s_fileIv);

        Assert.Equal(plain, PsseFile.Decrypt(file, s_contentKey));
        Assert.Equal(0, PsseFile.FindBadIcvBlock(file, s_contentKey)); // the AES half does not open the ICV
        byte[] withoutIcv = PsseFile.Encrypt(plain, s_contentKey, ContentId, s_fileIv);
        Assert.Equal(new byte[0x200], withoutIcv.AsSpan(0x280, 0x200).ToArray());
        Assert.Equal(0, PsseFile.FindBadIcvBlock(withoutIcv, s_icvKey)); // the runtime's 0x808F03A5 on the first block
        Assert.Equal(file.AsSpan(0x680).ToArray(), withoutIcv.AsSpan(0x680).ToArray()); // same encrypted data
    }

    [Theory]
    [InlineData(ThreeBlockSize, 0, 0x680)]
    [InlineData(ThreeBlockSize, 1, 0x8000 + 0x7FFF)]
    [InlineData(ThreeBlockSize, 2, 0x10000 + 0x12F)]
    [InlineData(GroupOneSize, 16, 0x80400)]
    [InlineData(GroupOneSize, 18, 0x90000 + 0x10)]
    public void AChangedBlockFailsItsOwnIcvOnly(int size, int block, int offset)
    {
        byte[] file = Encrypt(size);
        file[offset] ^= 0x40;

        Assert.Equal(block, PsseFile.FindBadIcvBlock(file, s_icvKey));
    }

    [Theory]
    [InlineData(ThreeBlockSize, 1, 0x2A0)]
    [InlineData(GroupOneSize, 17, 0x80020)]
    public void AChangedIcvEntryFailsItsBlock(int size, int block, int icvAt)
    {
        byte[] file = Encrypt(size);
        file[icvAt + 0x1F] ^= 1;

        Assert.Equal(block, PsseFile.FindBadIcvBlock(file, s_icvKey));
    }
}
