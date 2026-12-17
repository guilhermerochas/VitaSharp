namespace VitaSharp.Core.Cpu.Native;

/// <summary>
/// ARM64 code split in two: the executed part of each block goes next to the previous one's, its cold paths and literals
/// to the other end of the same chunk. A chunk is shorter than the reach of a TBZ (+-32 KiB), so every branch between the
/// two parts keeps its form; its length is not a multiple of the instruction cache's way size (16 KiB on Cortex-A76), so
/// the executed parts of successive chunks fall on different cache sets.
/// </summary>
public sealed unsafe partial class ExecutableMemory
{
    /// <summary>Bytes of a chunk (whole 4 KiB pages).</summary>
    public const int HotChunkBytes = 28 << 10;

    /// <summary>Longer blocks stay in one piece.</summary>
    public const int MaxSplitBytes = 8 << 10;

    /// <summary>No new chunk once less than this is left in the arena.</summary>
    private const int HotChunkReserve = 32 << 20;

    private int _hotNext, _coldTop; // the open chunk: the executed parts end at the first, the cold ones start at the second

    /// <summary>Chunks opened (statistics).</summary>
    public int HotChunks { get; private set; }

    /// <summary>
    /// Places position-independent ARM64 code in two parts: [0, <paramref name="hotBytes"/>) and the rest, whose literal
    /// pool starts at <paramref name="instructionBytes"/>. Nothing falls from the first part into the second. False when
    /// the code does not fit in a chunk or the arena is nearly full: nothing was placed.
    /// </summary>
    public bool TryPlaceSplit(ReadOnlySpan<byte> code, int hotBytes, int instructionBytes, out byte* hot, out byte* cold)
    {
        hot = cold = null;
        int coldBytes = code.Length - hotBytes;
        if (code.Length > MaxSplitBytes || hotBytes <= 0 || coldBytes <= 0)
        {
            return false;
        }

        int hotStart;
        int coldStart;
        lock (_lock)
        {
            if (!FitsInChunk(hotBytes, coldBytes, out hotStart, out coldStart))
            {
                int start = (_used + 4095) & ~4095;
                if (start + HotChunkBytes > ReserveSize - HotChunkReserve)
                {
                    return false;
                }

                if (_coldTop > _hotNext)
                {
                    Free(_exec + _hotNext, _coldTop - _hotNext); // what is left between the two ends of the full chunk
                }

                Claim(start, HotChunkBytes);
                _hotNext = start;
                _coldTop = start + HotChunkBytes;
                HotChunks++;
                if (!FitsInChunk(hotBytes, coldBytes, out hotStart, out coldStart))
                {
                    return false;
                }
            }

            _hotNext = (hotStart + hotBytes + 15) & ~15;
            _coldTop = coldStart & ~15;
        }

        Span<byte> moved = stackalloc byte[code.Length];
        code.CopyTo(moved);
        Relocate(moved, hotBytes, instructionBytes, coldStart - hotStart - hotBytes);
        Write(_exec + hotStart, moved[..hotBytes]);
        Write(_exec + coldStart, moved[hotBytes..]);
        hot = _exec + hotStart;
        cold = _exec + coldStart;
        return true;
    }

    /// <summary><see cref="Free"/> for code that was copied elsewhere before anything ran it: when it is still the last
    /// of the arena, the arena ends before it again. Only the precompilation places code in freed ranges, so every
    /// block the JIT compiled for the running game would otherwise take its size twice, for good.</summary>
    internal void FreePassing(byte* execAddr, int size)
    {
        lock (_lock)
        {
            int offset = (int)(execAddr - _exec);
            if (offset + size == _used)
            {
                Volatile.Write(ref _used, offset);
                return;
            }
        }

        Free(execAddr, size);
    }

    /// <summary>Where the two parts go in the open chunk; the cold one keeps its offset modulo 16 (128-bit literals).</summary>
    private bool FitsInChunk(int hotBytes, int coldBytes, out int hotStart, out int coldStart)
    {
        hotStart = _hotNext;
        coldStart = ((_coldTop - coldBytes - (hotBytes & 15)) & ~15) + (hotBytes & 15);
        return _coldTop != 0 && ((hotStart + hotBytes + 15) & ~15) <= (coldStart & ~15);
    }

    /// <summary>Corrects the PC-relative instructions of <paramref name="code"/> that reach from one part into the other
    /// for <paramref name="gap"/> more bytes between them.</summary>
    internal static void Relocate(Span<byte> code, int hotBytes, int instructionBytes, int gap)
    {
        for (int at = 0; at < instructionBytes; at += 4)
        {
            uint word = BitConverter.ToUInt32(code[at..]);
            if (!TryReach(word, out int shift, out int bits))
            {
                continue;
            }

            int reach = (int)(word << (32 - shift - bits)) >> (32 - bits); // in words
            bool adr = bits == 19 && (word & 0x9F000000) == 0x10000000;
            int target = at + reach * 4;
            bool fromHot = at < hotBytes;
            if (fromHot == target < hotBytes)
            {
                continue;
            }

            reach += fromHot ? gap / 4 : -(gap / 4);
            if (reach < -(1 << (bits - 1)) || reach >= 1 << (bits - 1) || (adr && (word & 0x60000000) != 0))
            {
                throw new InvalidOperationException("ARM64 block split out of branch range");
            }

            uint mask = ((1u << bits) - 1) << shift;
            BitConverter.TryWriteBytes(code[at..], (word & ~mask) | (((uint)reach << shift) & mask));
        }
    }

    /// <summary>The field of a PC-relative instruction that counts words: B and BL; B.cond, CBZ, LDR literal and ADR (its
    /// low two bits, bytes within a word, are 0 in the emitter's code); TBZ. ADRP is never emitted.</summary>
    private static bool TryReach(uint word, out int shift, out int bits)
    {
        if ((word & 0x7C000000) == 0x14000000)
        {
            (shift, bits) = (0, 26);
            return true;
        }

        if ((word & 0xFF000010) == 0x54000000 || (word & 0x7E000000) == 0x34000000 || (word & 0x3B000000) == 0x18000000
            || (word & 0x9F000000) == 0x10000000)
        {
            (shift, bits) = (5, 19);
            return true;
        }

        (shift, bits) = (5, 14);
        return (word & 0x7E000000) == 0x36000000;
    }
}
