using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Gpu;

/// <summary>
/// VITASHARP_INDEX_RANGE_MEMO=1: the kick of a held scene keeps the lowest and highest index it found for each index buffer
/// and reads the buffer again only when its pages may have been written since. The models of a game are drawn from the same
/// index buffers in every frame, and several times in one (shadow, depth and colour passes).
///
/// The range is the one of the indices in guest memory when it is asked for: <see cref="DirtyPages.FindWritten"/> answers
/// at every draw, with a stamp taken before the indices were read. It counts the pages marked now and not swept yet, the
/// page before (a store across the page end), the pages handed out to the HLE and the mirrors; a save state load marks all
/// it writes. While the record of handed-out pages is off it flags every page, so every buffer is read, as without the
/// switch; also while a GPU dump records, because it stores the memory that is read.
/// </summary>
public sealed partial class GeometrySnapshot
{
    /// <summary><see cref="EnvVars.IndexRangeMemo"/> at start (tests switch it).</summary>
    public static bool RememberIndexRanges { get; set; } = Environment.GetEnvironmentVariable(EnvVars.IndexRangeMemo)?.Trim() == "1";

    /// <summary>The kicking thread's index buffers. Open addressing; forgotten whole when half full.</summary>
    private sealed class IndexMemo
    {
        private const int SlotBits = 12;
        private const int Slots = 1 << SlotBits;

        private struct Entry
        {
            public uint Address, Count; // Count 0: a free slot
            public int Space;
            public bool Index32;
            public uint Stamp, Lowest, Highest;
        }

        private readonly Entry[] _entries = new Entry[Slots];
        private int _count, _generation = -1;

        /// <summary>The draw's index range, read from guest memory unless it is known to be the same.</summary>
        public (uint Lowest, uint Highest) Find(DrawCommand draw, uint indexBytes)
        {
            uint address = draw.IndexAddress;
            if (indexBytes / 2 < draw.IndexCount || (ulong)address + indexBytes > uint.MaxValue)
            {
                return ReadIndexRange(draw); // a size past 4 GB: not a buffer to keep
            }

            if (_generation != DirtyPages.HandedOutGeneration || _count >= Slots / 2)
            {
                Array.Clear(_entries);
                _count = 0;
                _generation = DirtyPages.HandedOutGeneration;
            }

            int space = AddressSpace.Current?.Id ?? 0;
            ref Entry entry = ref Slot(address, draw.IndexCount, draw.Index32, space);
            if (entry.Count != 0 && !MayBeWritten(address, address + indexBytes, entry.Stamp))
            {
                IndexRangeStats.Known(indexBytes);
                return (entry.Lowest, entry.Highest);
            }

            if (entry.Count == 0)
            {
                _count++;
            }

            uint stamp = DirtyPages.Epoch; // before the first index is read
            (uint lowest, uint highest) = ReadIndexRange(draw);
            entry = new Entry
            {
                Address = address,
                Count = draw.IndexCount,
                Space = space,
                Index32 = draw.Index32,
                Stamp = stamp,
                Lowest = lowest,
                Highest = highest,
            };
            return (lowest, highest);
        }

        private ref Entry Slot(uint address, uint count, bool index32, int space)
        {
            uint slot = (((address >> 1) ^ (count * 0x85EBCA77u)) * 0x9E3779B1u) >> (32 - SlotBits);
            while (true)
            {
                ref Entry entry = ref _entries[slot];
                if (entry.Count == 0 || (entry.Address == address && entry.Count == count && entry.Index32 == index32 && entry.Space == space))
                {
                    return ref entry;
                }

                slot = (slot + 1) & (Slots - 1);
            }
        }

        private static bool MayBeWritten(uint start, uint end, uint stamp)
        {
            const int MostPages = 256; // 1 MB of indices; a larger buffer is read
            int pages = DirtyPages.PageCount(start, end);
            if (pages > MostPages)
            {
                return true;
            }

            Span<byte> written = stackalloc byte[pages];
            DirtyPages.FindWritten(new ReadOnlySpan<uint>(in start), new ReadOnlySpan<uint>(in end), [0], stamp, written);
            return written.IndexOfAnyExcept((byte)0) >= 0;
        }
    }

    [ThreadStatic]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE1006",
        Justification = "[ThreadStatic]: t_camelCase; .editorconfig cannot select the attribute")]
    private static IndexMemo? t_indexMemo;

    private static (uint Lowest, uint Highest) FindIndexRange(DrawCommand draw, uint indexBytes) =>
        RememberIndexRanges && !GpuDumpRecorder.TapEnabled
            ? (t_indexMemo ??= new IndexMemo()).Find(draw, indexBytes)
            : ReadIndexRange(draw);

    private static (uint Lowest, uint Highest) ReadIndexRange(DrawCommand draw)
    {
        IndexRangeStats.ReadAtKick(draw.IndexCount * (draw.Index32 ? 4u : 2u));
        if (draw.Index32)
        {
            return MinMax(GuestMemory.ReadSpan<uint>(draw.IndexAddress, (int)draw.IndexCount));
        }

        (ushort lowest, ushort highest) = MinMax(GuestMemory.ReadSpan<ushort>(draw.IndexAddress, (int)draw.IndexCount));
        return (lowest, highest);
    }
}
