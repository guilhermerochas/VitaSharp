using System.Buffers.Binary;
using System.Numerics;

namespace VitaSharp.Core.Util;

/// <summary>
/// SHA-256 (FIPS 180-4) whose state between two blocks can be taken out and put back, which .NET's does not offer: the
/// eight words and the bytes hashed so far.
/// </summary>
internal sealed class Sha256State
{
    public const int BlockSize = 64, DigestSize = 32;

    /// <summary>The state as bytes: the eight words, then the 64-bit count, little-endian.</summary>
    public const int Size = DigestSize + 8;

    private static readonly uint[] s_initial =
    [
        0x6A09E667, 0xBB67AE85, 0x3C6EF372, 0xA54FF53A, 0x510E527F, 0x9B05688C, 0x1F83D9AB, 0x5BE0CD19,
    ];

    private static readonly uint[] s_round =
    [
        0x428A2F98, 0x71374491, 0xB5C0FBCF, 0xE9B5DBA5, 0x3956C25B, 0x59F111F1, 0x923F82A4, 0xAB1C5ED5,
        0xD807AA98, 0x12835B01, 0x243185BE, 0x550C7DC3, 0x72BE5D74, 0x80DEB1FE, 0x9BDC06A7, 0xC19BF174,
        0xE49B69C1, 0xEFBE4786, 0x0FC19DC6, 0x240CA1CC, 0x2DE92C6F, 0x4A7484AA, 0x5CB0A9DC, 0x76F988DA,
        0x983E5152, 0xA831C66D, 0xB00327C8, 0xBF597FC7, 0xC6E00BF3, 0xD5A79147, 0x06CA6351, 0x14292967,
        0x27B70A85, 0x2E1B2138, 0x4D2C6DFC, 0x53380D13, 0x650A7354, 0x766A0ABB, 0x81C2C92E, 0x92722C85,
        0xA2BFE8A1, 0xA81A664B, 0xC24B8B70, 0xC76C51A3, 0xD192E819, 0xD6990624, 0xF40E3585, 0x106AA070,
        0x19A4C116, 0x1E376C08, 0x2748774C, 0x34B0BCB5, 0x391C0CB3, 0x4ED8AA4A, 0x5B9CCA4F, 0x682E6FF3,
        0x748F82EE, 0x78A5636F, 0x84C87814, 0x8CC70208, 0x90BEFFFA, 0xA4506CEB, 0xBEF9A3F7, 0xC67178F2,
    ];

    private readonly uint[] _words;
    private ulong _length;

    public Sha256State()
    {
        _words = [.. s_initial];
    }

    /// <summary>The state <see cref="Save"/> wrote.</summary>
    public Sha256State(ReadOnlySpan<byte> saved)
    {
        _words = new uint[s_initial.Length];
        for (int i = 0; i < _words.Length; i++)
        {
            _words[i] = BinaryPrimitives.ReadUInt32LittleEndian(saved[(i * 4)..]);
        }

        _length = BinaryPrimitives.ReadUInt64LittleEndian(saved[DigestSize..]);
    }

    /// <summary>The bytes the state counts: those hashed, and those of a last part <see cref="Save"/> was told were not.</summary>
    public ulong Length => _length;

    /// <param name="saved">Where the state goes (<see cref="Size"/> bytes).</param>
    /// <param name="notHashed">The bytes of a last part <see cref="Update"/> left out: they are counted, so a hash that
    /// goes on from this state sees that its <see cref="Length"/> is not whole blocks.</param>
    public void Save(Span<byte> saved, int notHashed = 0)
    {
        for (int i = 0; i < _words.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(saved[(i * 4)..], _words[i]);
        }

        BinaryPrimitives.WriteUInt64LittleEndian(saved[DigestSize..], _length + (ulong)notHashed);
    }

    /// <summary>Hashes the whole blocks of <paramref name="data"/>; what is left of a last block is not hashed.</summary>
    public void Update(ReadOnlySpan<byte> data)
    {
        while (data.Length >= BlockSize)
        {
            HashBlock(data[..BlockSize]);
            _length += BlockSize;
            data = data[BlockSize..];
        }
    }

    /// <summary>Hashes the last part of the message, of any size, and gives the digest of the whole message.</summary>
    public byte[] Finish(ReadOnlySpan<byte> data)
    {
        Update(data);
        ReadOnlySpan<byte> rest = data[(data.Length / BlockSize * BlockSize)..];

        // the rest, the bit 1, zeros and the size of the message in bits (big-endian) at the end of one or two blocks
        byte[] tail = new byte[rest.Length + 9 <= BlockSize ? BlockSize : BlockSize * 2];
        rest.CopyTo(tail);
        tail[rest.Length] = 0x80;
        BinaryPrimitives.WriteUInt64BigEndian(tail.AsSpan(tail.Length - 8), (_length + (ulong)rest.Length) * 8);
        Update(tail);

        byte[] digest = new byte[DigestSize];
        for (int i = 0; i < _words.Length; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(digest.AsSpan(i * 4), _words[i]);
        }

        return digest;
    }

    private void HashBlock(ReadOnlySpan<byte> block)
    {
        Span<uint> schedule = stackalloc uint[64];
        for (int i = 0; i < 16; i++)
        {
            schedule[i] = BinaryPrimitives.ReadUInt32BigEndian(block[(i * 4)..]);
        }

        for (int i = 16; i < schedule.Length; i++)
        {
            uint near = schedule[i - 2], far = schedule[i - 15];
            uint nearMix = BitOperations.RotateRight(near, 17) ^ BitOperations.RotateRight(near, 19) ^ (near >> 10);
            uint farMix = BitOperations.RotateRight(far, 7) ^ BitOperations.RotateRight(far, 18) ^ (far >> 3);
            schedule[i] = schedule[i - 16] + farMix + schedule[i - 7] + nearMix;
        }

        uint a = _words[0], b = _words[1], c = _words[2], d = _words[3], e = _words[4], f = _words[5], g = _words[6], h = _words[7];
        for (int i = 0; i < schedule.Length; i++)
        {
            uint mixE = BitOperations.RotateRight(e, 6) ^ BitOperations.RotateRight(e, 11) ^ BitOperations.RotateRight(e, 25);
            uint first = h + mixE + ((e & f) ^ (~e & g)) + s_round[i] + schedule[i];
            uint mixA = BitOperations.RotateRight(a, 2) ^ BitOperations.RotateRight(a, 13) ^ BitOperations.RotateRight(a, 22);
            uint second = mixA + ((a & b) ^ (a & c) ^ (b & c));
            h = g;
            g = f;
            f = e;
            e = d + first;
            d = c;
            c = b;
            b = a;
            a = first + second;
        }

        _words[0] += a;
        _words[1] += b;
        _words[2] += c;
        _words[3] += d;
        _words[4] += e;
        _words[5] += f;
        _words[6] += g;
        _words[7] += h;
    }
}
