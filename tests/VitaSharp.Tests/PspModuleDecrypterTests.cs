using System.Buffers.Binary;
using System.Security.Cryptography;
using VitaSharp.Core.Compat.Psp;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// The decryption of a PSP kernel <c>~PSP</c> module with the user's 16-byte tag key and KIRK keys
/// (Compat/Psp/PspModuleDecrypter.cs), as memlmd does it: every key and module here is SYNTHETIC, made in the test
/// with random keys by the inverse of the scheme (<see cref="Encrypt"/>), never a console's key.
/// </summary>
public sealed class PspModuleDecrypterTests
{
    internal const uint KernelTag = 0x4C94A1F0;

    /// <summary>A synthetic key set: random kirk1, a random key for seed <paramref name="seed"/> (and one decoy seed
    /// tried first), a random tag key.</summary>
    internal sealed record SyntheticKeys(byte[] Kirk1, uint Seed, byte[] SeedKey, byte[] TagKey, KirkKeys Kirk)
    {
        public string KirkText => $"kirk1 = {Convert.ToHexString(Kirk1)}\nkirk7.{Seed:X2} = {Convert.ToHexString(SeedKey)}\n";

        public string TagKeyText => $"tag.{KernelTag:X8} = {Convert.ToHexString(TagKey)}\n";
    }

    internal static SyntheticKeys NewKeys(uint seed = 0x5A, bool decoySeed = false)
    {
        byte[] kirk1 = RandomNumberGenerator.GetBytes(16);
        byte[] seedKey = RandomNumberGenerator.GetBytes(16);
        byte[] tagKey = RandomNumberGenerator.GetBytes(16);
        KirkKeys kirk = KirkKeys.Empty;
        kirk.Set("kirk1", kirk1);
        kirk.Set($"kirk7.{seed:X2}", seedKey);
        if (decoySeed)
        {
            kirk.Set("kirk7.02", RandomNumberGenerator.GetBytes(16));
        }

        return new SyntheticKeys(kirk1, seed, seedKey, tagKey, kirk);
    }

    /// <summary>
    /// The inverse of the memlmd scheme for a 16-byte tag key: builds the KIRK command 1 block (keys wrapped by kirk1,
    /// both CMACs, data encrypted), then mixes its first 0x40 bytes with the scrambled tag key, encrypts them and the
    /// header's SHA-1 under the seed's key and lays the parts out where the decrypter's reordering takes them from.
    /// </summary>
    internal static byte[] Encrypt(byte[] plain, uint tag, SyntheticKeys keys)
    {
        int aligned = (plain.Length + 15) & ~15;
        byte[] file = new byte[PspModuleDecrypter.HeaderSize + aligned];
        BinaryPrimitives.WriteUInt32LittleEndian(file, PcffPackage.PspMagic);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(PcffPackage.AttributeOffset), 0x1007);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(PcffPackage.DecryptedSizeOffset), (uint)plain.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(PcffPackage.FileSizeOffset), (uint)file.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(0xB0), (uint)plain.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(0xB4), 0x80);

        // the KIRK command 1 block: header, the data offset's 0x80 bytes (the file's first 0x80), the data
        byte[] dataKey = RandomNumberGenerator.GetBytes(16);
        byte[] cmacKey = RandomNumberGenerator.GetBytes(16);
        byte[] data = new byte[aligned];
        plain.CopyTo(data, 0);
        PspModuleDecrypter.AesIv0(dataKey, data, encrypt: true);
        data.CopyTo(file, PspModuleDecrypter.HeaderSize);

        byte[] header = new byte[PspKirk.Command1HeaderSize];
        dataKey.CopyTo(header, 0);
        cmacKey.CopyTo(header, 16);
        PspModuleDecrypter.AesIv0(keys.Kirk1, header.AsSpan(0, 32), encrypt: true);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x60), PspKirk.ModeCommand1);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x70), (uint)plain.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x74), 0x80);
        using (var cmac = Aes.Create())
        {
            cmac.Key = cmacKey;
            PspKirk.Cmac(cmac, header.AsSpan(0x60, 0x30), header.AsSpan(0x20, 16));
            byte[] signed = [.. header.AsSpan(0x60, 0x30), .. file.AsSpan(0, 0x80), .. data];
            PspKirk.Cmac(cmac, signed, header.AsSpan(0x30, 16));
        }

        // the header's first 0x40 bytes, mixed with the scrambled tag key and encrypted under the seed
        byte[] scrambled = PspModuleDecrypter.ScrambleTagKey(keys.TagKey, keys.SeedKey);
        byte[] mixed = header.AsSpan(0, 0x40).ToArray();
        XorInto(mixed, scrambled.AsSpan(0x50, 0x40));
        PspModuleDecrypter.AesIv0(keys.SeedKey, mixed, encrypt: true);
        XorInto(mixed, scrambled.AsSpan(0x10, 0x40));

        byte[] inner = new byte[0x60];
        RandomNumberGenerator.Fill(inner.AsSpan(0, 0x10));
        mixed.AsSpan(0, 0x3C).CopyTo(inner.AsSpan(0x24));
        mixed.AsSpan(0x3C, 4).CopyTo(file.AsSpan(0xCC));
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(PcffPackage.TagOffset), tag);

        // the header's SHA-1 as the decrypter computes it
        byte[] hashed = new byte[0x150];
        BinaryPrimitives.WriteUInt32LittleEndian(hashed.AsSpan(4), tag);
        scrambled.AsSpan(0, 0x10).CopyTo(hashed.AsSpan(8));
        inner.AsSpan(0, 0x10).CopyTo(hashed.AsSpan(0x70));
        inner.AsSpan(0x24, 0x3C).CopyTo(hashed.AsSpan(0x80));
        file.AsSpan(0xCC, 4).CopyTo(hashed.AsSpan(0xBC));
        file.AsSpan(0xB0, 0x10).CopyTo(hashed.AsSpan(0xC0));
        file.AsSpan(0, 0x80).CopyTo(hashed.AsSpan(0xD0));
        SHA1.HashData(hashed.AsSpan(4, PspModuleDecrypter.HashedLength), inner.AsSpan(0x10, 20));

        PspModuleDecrypter.AesIv0(keys.SeedKey, inner, encrypt: true);
        inner.AsSpan(0x00, 0x10).CopyTo(file.AsSpan(0x140));
        inner.AsSpan(0x10, 0x14).CopyTo(file.AsSpan(0x12C));
        inner.AsSpan(0x24, 0x30).CopyTo(file.AsSpan(0x80));
        inner.AsSpan(0x54, 0x0C).CopyTo(file.AsSpan(0xC0));
        return file;
    }

    private static void XorInto(Span<byte> target, ReadOnlySpan<byte> other)
    {
        for (int i = 0; i < target.Length; i++)
        {
            target[i] ^= other[i];
        }
    }

    /// <summary>A synthetic module decrypts back to its plain bytes, the seed is found among the user's seeds (a decoy
    /// seed tried first fails the header's SHA-1 and is skipped), sizes not a multiple of 16 included.</summary>
    [Theory]
    [InlineData(0x40)]
    [InlineData(0x1234)]
    [InlineData(0x3)]
    public void ASyntheticModuleDecryptsBack(int length)
    {
        SyntheticKeys keys = NewKeys(decoySeed: true);
        byte[] plain = RandomNumberGenerator.GetBytes(length);
        byte[] module = Encrypt(plain, KernelTag, keys);

        PspModuleDecryption result = PspModuleDecrypter.Decrypt(module, keys.TagKey, keys.Kirk);

        Assert.True(result.Ok, result.Detail);
        Assert.Equal(plain, result.Plain);
        Assert.Equal(keys.Seed, result.Seed);
        Assert.Equal($"kirk7 seed 0x5A, 0x{length:X} bytes", result.Detail);
    }

    /// <summary>The wrong tag key: no seed passes the header's SHA-1.</summary>
    [Fact]
    public void AWrongTagKeyFailsTheHeaderCheck()
    {
        SyntheticKeys keys = NewKeys();
        byte[] module = Encrypt(RandomNumberGenerator.GetBytes(0x100), KernelTag, keys);

        PspModuleDecryption result = PspModuleDecrypter.Decrypt(module, RandomNumberGenerator.GetBytes(16), keys.Kirk);

        Assert.Equal(PspModuleDecryptProblem.HeaderCheckFailed, result.Problem);
        Assert.Null(result.Plain);
        Assert.Contains("each of the 1 kirk7 seeds", result.Detail, StringComparison.Ordinal);
    }

    /// <summary>A changed data byte: the header opens, KIRK command 1's data CMAC refuses it (result 4).</summary>
    [Fact]
    public void ChangedDataFailsTheKirkDataCmac()
    {
        SyntheticKeys keys = NewKeys();
        byte[] module = Encrypt(RandomNumberGenerator.GetBytes(0x100), KernelTag, keys);
        module[PspModuleDecrypter.HeaderSize + 5] ^= 1;

        PspModuleDecryption result = PspModuleDecrypter.Decrypt(module, keys.TagKey, keys.Kirk);

        Assert.Equal(PspModuleDecryptProblem.KirkFailed, result.Problem);
        Assert.StartsWith($"KIRK command 1 result {PspKirk.ResultDataHashInvalid} (kirk7 seed 0x5A", result.Detail, StringComparison.Ordinal);
    }

    /// <summary>The user's files incomplete or of another scheme: each named, nothing decrypted.</summary>
    [Fact]
    public void MissingKeysAndOtherSchemesAreNamed()
    {
        SyntheticKeys keys = NewKeys();
        byte[] module = Encrypt(RandomNumberGenerator.GetBytes(0x100), KernelTag, keys);

        KirkKeys onlySeed = KirkKeys.Empty;
        onlySeed.Set("kirk7.5A", keys.SeedKey);
        Assert.Equal(PspModuleDecryptProblem.NoKirk1, PspModuleDecrypter.Decrypt(module, keys.TagKey, onlySeed).Problem);

        KirkKeys onlyKirk1 = KirkKeys.Empty;
        onlyKirk1.Set("kirk1", keys.Kirk1);
        Assert.Equal(PspModuleDecryptProblem.NoSeedKey, PspModuleDecrypter.Decrypt(module, keys.TagKey, onlyKirk1).Problem);

        Assert.Equal(PspModuleDecryptProblem.UnsupportedKey, PspModuleDecrypter.Decrypt(module, new byte[0x90], keys.Kirk).Problem);
        Assert.Equal(PspModuleDecryptProblem.TooShort, PspModuleDecrypter.Decrypt(module.AsSpan(0, 0x100), keys.TagKey, keys.Kirk).Problem);

        byte[] notModule = (byte[])module.Clone();
        notModule[0] = 0;
        Assert.Equal(PspModuleDecryptProblem.NotModule, PspModuleDecrypter.Decrypt(notModule, keys.TagKey, keys.Kirk).Problem);

        byte[] badSize = (byte[])module.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badSize.AsSpan(0xB0), 0x10000);
        Assert.Equal(PspModuleDecryptProblem.BadSize, PspModuleDecrypter.Decrypt(badSize, keys.TagKey, keys.Kirk).Problem);
    }

    /// <summary>The kirk7 seeds of a key file are listed in order; a name that is not a hex seed is not one.</summary>
    [Fact]
    public void KirkKeysListTheirSeeds()
    {
        KirkKeys kirk = KirkKeys.FromText("kirk1 = 00000000000000000000000000000000\nkirk7.5A = 00000000000000000000000000000000\nkirk7.03 = 00000000000000000000000000000000\nkirk7.zz = 00000000000000000000000000000000\n");

        Assert.Equal([0x03u, 0x5Au], kirk.Seeds());
    }
}
