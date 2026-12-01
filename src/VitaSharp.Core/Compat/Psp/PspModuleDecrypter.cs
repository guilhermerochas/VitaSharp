using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;

namespace VitaSharp.Core.Compat.Psp;

/// <summary>Why a <c>~PSP</c> module did not decrypt (the F8 word).</summary>
public enum PspModuleDecryptProblem
{
    /// <summary>Decrypted.</summary>
    None,

    /// <summary>Shorter than the header and one block of data.</summary>
    TooShort,

    /// <summary>Not a <c>~PSP</c> module.</summary>
    NotModule,

    /// <summary>The header's decrypted size does not fit the file.</summary>
    BadSize,

    /// <summary>The tag key is not 16 bytes (the 0x90-byte keys belong to the older scheme, not done).</summary>
    UnsupportedKey,

    /// <summary>The user's kirk.txt has no kirk1 key.</summary>
    NoKirk1,

    /// <summary>The user's kirk.txt has no kirk7 key seed.</summary>
    NoSeedKey,

    /// <summary>No seed of the user's kirk.txt passes the header's SHA-1 with this tag key (wrong key, wrong file, or
    /// the tag's seed is not in kirk.txt).</summary>
    HeaderCheckFailed,

    /// <summary>The inner KIRK command 1 block failed (its CMACs, mode or signed variant).</summary>
    KirkFailed,
}

/// <summary>The result of one decryption: the plain bytes, or the problem and why.</summary>
/// <param name="Plain">The decrypted module (its header's decrypted size), null on a problem.</param>
/// <param name="Problem">The problem, <see cref="PspModuleDecryptProblem.None"/> when decrypted.</param>
/// <param name="Seed">The kirk7 key seed that opened the header (when one did).</param>
/// <param name="Detail">The problem or the result in words (never a key byte).</param>
public readonly record struct PspModuleDecryption(byte[]? Plain, PspModuleDecryptProblem Problem, uint Seed, string Detail)
{
    /// <summary>True when the module decrypted.</summary>
    public bool Ok => Problem == PspModuleDecryptProblem.None;
}

/// <summary>
/// Decrypts a PSP kernel <c>~PSP</c> module whose tag has a 16-byte key, the way the PSP kernel's memlmd does it with
/// the KIRK engine (the scheme of the 6.xx kernel tags; the Vita's pcff modules use it, tag 0x4C94A1F0): the tag key
/// is spread over nine blocks (the first byte of block i is i) and decrypted with the kirk7 key of the tag's seed
/// (command 7); the 0x150-byte header is reordered; its 0x5C..0xBC part is decrypted with the same seed and carries
/// the header's SHA-1 (command 11 over 0x14C bytes) and, mixed with the scrambled tag key, the command 1 header's
/// wrapped keys and CMACs; the data is then decrypted by KIRK command 1 (<see cref="PspKirk.DecryptPrivateBlock"/>),
/// which checks both CMACs. On a console this runs on the PSP side (the pcbc's own loader, then memlmd) against KIRK
/// hardware; VitaSharp runs it on the host for the open boot's stages. The keys are the user's: the tag key from
/// <c>keys/pspemu.txt</c> and the KIRK keys from <c>keys/kirk.txt</c>; the tag's seed is the one of the user's
/// kirk7 seeds that passes the header's SHA-1 (the check memlmd itself makes). Sources: the KIRK command set
/// documented by the PSP scene, the PRX decryption flow as PPSSPP's PrxDecrypter documents it (own C#, no code
/// copied).
/// </summary>
public static class PspModuleDecrypter
{
    /// <summary>The <c>~PSP</c> header's size; the data follows it.</summary>
    public const int HeaderSize = 0x150;

    /// <summary>The header's word holding the decrypted size (the command 1 data size).</summary>
    public const int PlainSizeOffset = 0xB0;

    /// <summary>The tag key's size of this scheme.</summary>
    public const int TagKeySize = 0x10;

    /// <summary>The scrambled tag key: nine blocks.</summary>
    public const int ScrambledKeySize = 0x90;

    /// <summary>The length the KIRK SHA-1 covers (the header from byte 4).</summary>
    public const int HashedLength = 0x14C;

    private const uint PspMagic = 0x5053507E; // "~PSP", fixed by the format

    /// <summary>Decrypts <paramref name="module"/> with the user's <paramref name="tagKey"/> and KIRK keys.</summary>
    public static PspModuleDecryption Decrypt(ReadOnlySpan<byte> module, ReadOnlySpan<byte> tagKey, KirkKeys kirk)
    {
        if (module.Length < HeaderSize + 0x10)
        {
            return Fail(PspModuleDecryptProblem.TooShort, string.Create(CultureInfo.InvariantCulture, $"0x{module.Length:X} bytes, less than the header and one block"));
        }

        if (BinaryPrimitives.ReadUInt32LittleEndian(module) != PspMagic)
        {
            return Fail(PspModuleDecryptProblem.NotModule, "no ~PSP magic");
        }

        int plainSize = BinaryPrimitives.ReadInt32LittleEndian(module[PlainSizeOffset..]);
        if (plainSize <= 0 || plainSize > module.Length - HeaderSize)
        {
            return Fail(PspModuleDecryptProblem.BadSize, string.Create(CultureInfo.InvariantCulture, $"decrypted size 0x{plainSize:X} does not fit 0x{module.Length:X} bytes"));
        }

        if (tagKey.Length != TagKeySize)
        {
            return Fail(PspModuleDecryptProblem.UnsupportedKey, string.Create(CultureInfo.InvariantCulture, $"tag key of 0x{tagKey.Length:X} bytes: only the 16-byte scheme is done"));
        }

        byte[]? kirk1 = kirk.Kirk1;
        if (kirk1 == null)
        {
            return Fail(PspModuleDecryptProblem.NoKirk1, $"keys/{KirkKeys.FileName} has no kirk1");
        }

        IReadOnlyList<uint> seeds = kirk.Seeds();
        if (seeds.Count == 0)
        {
            return Fail(PspModuleDecryptProblem.NoSeedKey, $"keys/{KirkKeys.FileName} has no kirk7.XX key");
        }

        foreach (uint seed in seeds)
        {
            PspModuleDecryption result = DecryptWithSeed(module, plainSize, tagKey, kirk.ForSeed(seed)!, seed, kirk1);
            if (result.Problem != PspModuleDecryptProblem.HeaderCheckFailed)
            {
                return result;
            }
        }

        return Fail(PspModuleDecryptProblem.HeaderCheckFailed, string.Create(CultureInfo.InvariantCulture, $"the header's SHA-1 fails with the tag key under each of the {seeds.Count} kirk7 seeds of keys/{KirkKeys.FileName}"));
    }

    /// <summary>The problem's word in the F8.</summary>
    public static string ProblemName(PspModuleDecryptProblem problem)
    {
        return problem switch
        {
            PspModuleDecryptProblem.None => "ok",
            PspModuleDecryptProblem.TooShort => "too-short",
            PspModuleDecryptProblem.NotModule => "not-module",
            PspModuleDecryptProblem.BadSize => "bad-size",
            PspModuleDecryptProblem.UnsupportedKey => "unsupported-key",
            PspModuleDecryptProblem.NoKirk1 => "no-kirk1",
            PspModuleDecryptProblem.NoSeedKey => "no-kirk7-key",
            PspModuleDecryptProblem.HeaderCheckFailed => "header-check-failed",
            PspModuleDecryptProblem.KirkFailed => "kirk-failed",
            _ => problem.ToString(),
        };
    }

    /// <summary>The tag key spread over nine blocks and decrypted with the seed's key: the scrambled key.</summary>
    internal static byte[] ScrambleTagKey(ReadOnlySpan<byte> tagKey, byte[] seedKey)
    {
        byte[] blocks = new byte[ScrambledKeySize];
        for (int i = 0; i < ScrambledKeySize / 16; i++)
        {
            tagKey.CopyTo(blocks.AsSpan(i * 16));
            blocks[i * 16] = (byte)i;
        }

        AesIv0(seedKey, blocks, encrypt: false);
        return blocks;
    }

    /// <summary>AES-128-CBC with IV 0 in place (KIRK commands 4 and 7).</summary>
    internal static void AesIv0(byte[] key, Span<byte> data, bool encrypt)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        Span<byte> iv = stackalloc byte[16];
        iv.Clear();
        if (encrypt)
        {
            aes.EncryptCbc(data, iv, data, PaddingMode.None);
        }
        else
        {
            aes.DecryptCbc(data, iv, data, PaddingMode.None);
        }
    }

    private static PspModuleDecryption DecryptWithSeed(ReadOnlySpan<byte> module, int plainSize, ReadOnlySpan<byte> tagKey, byte[] seedKey, uint seed, byte[] kirk1)
    {
        byte[] scrambled = ScrambleTagKey(tagKey, seedKey);
        byte[] work = new byte[module.Length];
        module[HeaderSize..].CopyTo(work.AsSpan(HeaderSize));

        // the header's parts in memlmd's order
        module.Slice(0xD0, 0x5C).CopyTo(work.AsSpan(0x00));
        module.Slice(0x140, 0x10).CopyTo(work.AsSpan(0x5C));
        module.Slice(0x12C, 0x14).CopyTo(work.AsSpan(0x6C));
        module.Slice(0x80, 0x30).CopyTo(work.AsSpan(0x80));
        module.Slice(0xC0, 0x10).CopyTo(work.AsSpan(0xB0));
        module.Slice(0xB0, 0x10).CopyTo(work.AsSpan(0xC0));
        module.Slice(0x00, 0x80).CopyTo(work.AsSpan(0xD0));

        AesIv0(seedKey, work.AsSpan(0x5C, 0x60), encrypt: false);
        Span<byte> expectedHash = stackalloc byte[20];
        work.AsSpan(0x6C, 20).CopyTo(expectedHash);
        work.AsSpan(0x5C, 0x10).CopyTo(work.AsSpan(0x70));
        work.AsSpan(0x18, 0x58).Clear();
        work.AsSpan(0, 4).CopyTo(work.AsSpan(4));
        BinaryPrimitives.WriteUInt32LittleEndian(work, HashedLength);
        scrambled.AsSpan(0, 0x10).CopyTo(work.AsSpan(8));

        Span<byte> hash = stackalloc byte[20];
        SHA1.HashData(work.AsSpan(4, HashedLength), hash);
        if (!hash.SequenceEqual(expectedHash))
        {
            return Fail(PspModuleDecryptProblem.HeaderCheckFailed, "header SHA-1");
        }

        // the command 1 header's wrapped keys and CMACs
        Span<byte> mixed = work.AsSpan(0x80, 0x40);
        Xor(mixed, scrambled.AsSpan(0x10, 0x40));
        AesIv0(seedKey, mixed, encrypt: false);
        Xor(mixed, scrambled.AsSpan(0x50, 0x40));
        mixed.CopyTo(work.AsSpan(0x40));

        work.AsSpan(0x80, 0x30).Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(work.AsSpan(0xA0), PspKirk.ModeCommand1);
        work.AsSpan(0xC0, 0x10).CopyTo(work.AsSpan(0xB0));
        work.AsSpan(0xC0, 0x10).Clear();

        Span<byte> block = work.AsSpan(0x40);
        uint result = PspKirk.DecryptPrivateBlock(block, kirk1, decrypt: true);
        if (result != PspKirk.ResultSuccess)
        {
            return new PspModuleDecryption(null, PspModuleDecryptProblem.KirkFailed, seed,
                string.Create(CultureInfo.InvariantCulture, $"KIRK command 1 result {result} (kirk7 seed 0x{seed:X2} opened the header)"));
        }

        uint dataOffset = BinaryPrimitives.ReadUInt32LittleEndian(block[0x74..]);
        byte[] plain = block.Slice(PspKirk.Command1HeaderSize + (int)dataOffset, plainSize).ToArray();
        return new PspModuleDecryption(plain, PspModuleDecryptProblem.None, seed,
            string.Create(CultureInfo.InvariantCulture, $"kirk7 seed 0x{seed:X2}, 0x{plainSize:X} bytes"));
    }

    private static PspModuleDecryption Fail(PspModuleDecryptProblem problem, string detail)
    {
        return new PspModuleDecryption(null, problem, 0, detail);
    }

    private static void Xor(Span<byte> target, ReadOnlySpan<byte> other)
    {
        for (int i = 0; i < target.Length; i++)
        {
            target[i] ^= other[i];
        }
    }
}
