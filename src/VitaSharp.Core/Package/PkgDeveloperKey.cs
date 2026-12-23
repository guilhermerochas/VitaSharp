using System.Numerics;

namespace VitaSharp.Core.Package;

/// <summary>
/// The key SceNpDrm opens developer packages with (non-finalized .pkg files made with the SDK's tools, as many community
/// themes are). It is read from the installed firmware's SceNpDrm, never kept by the emulator.
/// </summary>
public static class PkgDeveloperKey
{
    /// <summary>The size of the key: an RSA-2048 private key in CRT form (p, q, dp, dq, qinv; 0x80 little-endian bytes
    /// each, as FW 3.74's SceNpDrm keeps it).</summary>
    public const int Size = 5 * 0x80;

    /// <summary>The key source for <see cref="PkgReader"/>: the SceNpDrm installed under <paramref name="fsRoot"/>, read
    /// when a developer package asks for it; null without that firmware.</summary>
    public static Func<byte[]?> FromFirmware(string fsRoot) => () => Hle.Modules.SystemServicesVsh.DeveloperPackageKeyFor(fsRoot);

    /// <summary>The 32 bytes a developer package keeps in <paramref name="encrypted"/> (0x100 bytes, big-endian), opened
    /// with <paramref name="key"/> (RSA-2048 by CRT, PKCS#1 v1.5 padding, as SceNpDrm does); null when they do not
    /// open.</summary>
    public static byte[]? Decrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> encrypted)
    {
        if (key.Length != Size || encrypted.Length != 0x100)
        {
            return null;
        }

        BigInteger p = Part(key, 0);
        BigInteger q = Part(key, 1);
        BigInteger exponentP = Part(key, 2);
        BigInteger exponentQ = Part(key, 3);
        BigInteger inverseQ = Part(key, 4);
        BigInteger modulus = p * q;
        var cipher = new BigInteger(encrypted, isUnsigned: true, isBigEndian: true);
        if (p.IsZero || q.IsZero || cipher >= modulus)
        {
            return null;
        }

        var byP = BigInteger.ModPow(cipher, exponentP, p);
        var byQ = BigInteger.ModPow(cipher, exponentQ, q);
        BigInteger h = (inverseQ * (byP - byQ)) % p;
        if (h.Sign < 0)
        {
            h += p;
        }

        BigInteger plain = byQ + (h * q);
        byte[] block = new byte[0x100];
        if (!plain.TryWriteBytes(block.AsSpan(0x100 - plain.GetByteCount(isUnsigned: true)), out _, isUnsigned: true, isBigEndian: true))
        {
            return null;
        }

        // 00 02, at least 8 nonzero bytes of padding, 00, the message (32 bytes: SceNpDrm wants no other size)
        int end = block.AsSpan(2).IndexOf((byte)0) + 2;
        if (block[0] != 0 || block[1] != 2 || end < 10 || block.Length - (end + 1) != 32)
        {
            return null;
        }

        return block[(end + 1)..];
    }

    /// <summary>Part <paramref name="index"/> of the key, a little-endian number.</summary>
    private static BigInteger Part(ReadOnlySpan<byte> key, int index) => new(key.Slice(index * 0x80, 0x80), isUnsigned: true, isBigEndian: false);
}
