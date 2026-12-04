namespace VitaSharp.Core.Compat.Kernel;

/// <summary>
/// One memory partition of the compat kernel (the user partition, 0x08800000..0x0A000000): blocks in address order, sizes
/// rounded up to <see cref="Granularity"/>, taken from the lowest or the highest free address that fits. Only the
/// bookkeeping: the memory is the bus's.
/// </summary>
public sealed class CompatMemoryPartition(uint start, uint size)
{
    /// <summary>The kernel gives memory in pieces of 256 bytes.</summary>
    public const uint Granularity = 0x100;

    private readonly List<(uint Start, uint Size)> _blocks = [];

    public uint Start => start;

    public uint End => start + size;

    /// <summary>The bytes of every free piece together.</summary>
    public uint FreeBytes
    {
        get
        {
            uint used = 0;
            foreach ((uint _, uint blockSize) in _blocks)
            {
                used += blockSize;
            }

            return size - used;
        }
    }

    /// <summary>The bytes of the largest free piece.</summary>
    public uint LargestFreeBytes
    {
        get
        {
            uint largest = 0;
            for (int gap = 0; gap <= _blocks.Count; gap++)
            {
                (uint gapStart, uint gapEnd) = Gap(gap);
                largest = Math.Max(largest, gapEnd - gapStart);
            }

            return largest;
        }
    }

    /// <summary>Takes <paramref name="length"/> bytes at a multiple of <paramref name="alignment"/> (a power of two)
    /// from the low or the high end; false when no free piece fits.</summary>
    public bool TryAllocate(uint length, bool high, uint alignment, out uint address)
    {
        address = 0;
        if (length == 0 || length > size)
        {
            return false;
        }

        uint rounded = RoundUp(length);
        ulong aligned = Math.Max(alignment, Granularity);
        for (int i = 0; i <= _blocks.Count; i++)
        {
            int gap = high ? _blocks.Count - i : i;
            (uint gapStart, uint gapEnd) = Gap(gap);
            if (gapEnd - gapStart < rounded)
            {
                continue;
            }

            ulong candidate = high ? (gapEnd - rounded) / aligned * aligned : (gapStart + aligned - 1) / aligned * aligned;
            if (candidate < gapStart || candidate + rounded > gapEnd)
            {
                continue;
            }

            address = (uint)candidate;
            _blocks.Insert(gap, (address, rounded));
            return true;
        }

        return false;
    }

    /// <summary>Takes <paramref name="length"/> bytes at <paramref name="address"/>; false when any of them is taken or
    /// outside the partition.</summary>
    public bool TryAllocateAt(uint address, uint length)
    {
        if (length == 0 || length > size || address < start)
        {
            return false;
        }

        uint first = address / Granularity * Granularity;
        uint rounded = RoundUp(address - first + length);
        for (int gap = 0; gap <= _blocks.Count; gap++)
        {
            (uint gapStart, uint gapEnd) = Gap(gap);
            if (first >= gapStart && (ulong)first + rounded <= gapEnd)
            {
                _blocks.Insert(gap, (first, rounded));
                return true;
            }
        }

        return false;
    }

    /// <summary>Gives the block that starts at <paramref name="address"/> back; false when there is none.</summary>
    public bool Free(uint address)
    {
        return _blocks.RemoveAll(block => block.Start == address) != 0;
    }

    internal void Transfer(CompatStateStream stream)
    {
        stream.Values(_blocks);
    }

    private static uint RoundUp(uint length)
    {
        return (length + Granularity - 1) / Granularity * Granularity;
    }

    /// <summary>The free piece before block <paramref name="index"/> (after the last one for the count).</summary>
    private (uint Start, uint End) Gap(int index)
    {
        uint gapStart = index == 0 ? start : _blocks[index - 1].Start + _blocks[index - 1].Size;
        uint gapEnd = index == _blocks.Count ? End : _blocks[index].Start;
        return (gapStart, gapEnd);
    }
}
