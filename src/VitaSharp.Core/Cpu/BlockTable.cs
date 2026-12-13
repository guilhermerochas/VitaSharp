namespace VitaSharp.Core.Cpu;

/// <summary>
/// The blocks of a <see cref="BlockCache"/> by start address and mode: an open-addressing hash table over one array of
/// block references (linear probing, Fibonacci hashing on the cache key). It replaces a
/// <c>ConcurrentDictionary&lt;ulong, Block&gt;</c>, which kept one node object per block: a large game's code cache
/// holds 150-200k blocks, so the nodes were ~150-200k more objects on the managed heap for every full GC to mark, and
/// each insert stored a new node into the old bucket array (a dirty card for the next young GC to scan). Here a block
/// is the only object per entry, and the key is the block's own <see cref="Block.Start"/> and <see cref="Block.Thumb"/>
/// (they never change once built).
/// <para>
/// Lookups take no lock: they read the current slot array once and probe it with volatile reads; a writer (under the
/// table's lock) publishes a slot with a volatile write after the block is complete, and a resize builds a new array
/// before publishing it. A lookup that runs concurrently with an insert or a removal sees the table either before or
/// after it, as with the dictionary (the cache's own generation check covers a block decoded across an invalidation).
/// Removed entries leave a tombstone, so probe chains stay intact; a resize drops them.
/// </para>
/// </summary>
internal sealed class BlockTable
{
    /// <summary>Marks a removed entry (never a real block: it is in no cache).</summary>
    private static readonly Block s_tombstone = new() { Start = uint.MaxValue, End = uint.MaxValue };

    private const int MinimumBits = 10;

    private Block?[] _slots = new Block?[1 << MinimumBits];
    private int _shift = 64 - MinimumBits;
    private int _count;

    /// <summary>Entries plus tombstones: the table grows (or is rebuilt) before this reaches half its slots, so a
    /// probe always ends at an empty slot.</summary>
    private int _used;

    private readonly object _lock = new();

    /// <summary>The cache key of a block: its address and mode, multiplied by an odd constant (Fibonacci hashing). The
    /// top bits index the table: block starts share their low bits (4-byte ARM code, aligned functions).</summary>
    internal static ulong Key(uint pc, bool thumb) => (pc | (thumb ? 1ul << 32 : 0)) * 0x9E3779B97F4A7C15UL;

    public int Count => Volatile.Read(ref _count);

    /// <summary>The cached block that starts at <paramref name="pc"/> in that mode.</summary>
    public bool TryGetValue(uint pc, bool thumb, out Block? block)
    {
        Block?[] slots = Volatile.Read(ref _slots);
        int mask = slots.Length - 1;
        int index = (int)(Key(pc, thumb) >> (64 - System.Numerics.BitOperations.Log2((uint)slots.Length)));
        while (true)
        {
            Block? candidate = Volatile.Read(ref slots[index]);
            if (candidate == null)
            {
                block = null;
                return false;
            }

            if (candidate.Start == pc && candidate.Thumb == thumb && !ReferenceEquals(candidate, s_tombstone))
            {
                block = candidate;
                return true;
            }

            index = (index + 1) & mask;
        }
    }

    /// <summary>The cached block with <paramref name="block"/>'s start and mode, adding <paramref name="block"/> when
    /// there is none.</summary>
    public Block GetOrAdd(Block block)
    {
        lock (_lock)
        {
            if (FindSlot(_slots, block.Start, block.Thumb, out int free) is { } existing)
            {
                return existing;
            }

            if ((_used + 1) * 2 > _slots.Length)
            {
                Resize();
                FindSlot(_slots, block.Start, block.Thumb, out free);
            }

            if (_slots[free] == null)
            {
                _used++;
            }

            _count++;
            Volatile.Write(ref _slots[free], block);
            return block;
        }
    }

    /// <summary>Removes <paramref name="block"/> if it is still the table's entry for its start and mode.</summary>
    public bool TryRemove(Block block)
    {
        lock (_lock)
        {
            Block?[] slots = _slots;
            int mask = slots.Length - 1;
            int index = (int)(Key(block.Start, block.Thumb) >> _shift);
            while (true)
            {
                Block? candidate = slots[index];
                if (candidate == null)
                {
                    return false;
                }

                if (ReferenceEquals(candidate, block))
                {
                    Volatile.Write(ref slots[index], s_tombstone);
                    _count--;
                    return true;
                }

                index = (index + 1) & mask;
            }
        }
    }

    /// <summary>Removes every block.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            Volatile.Write(ref _slots, new Block?[1 << MinimumBits]);
            _shift = 64 - MinimumBits;
            _count = 0;
            _used = 0;
        }
    }

    /// <summary>A copy of the cached blocks (the table may change meanwhile).</summary>
    public Block[] Snapshot()
    {
        var blocks = new List<Block>(Count);
        foreach (Block block in this)
        {
            blocks.Add(block);
        }

        return blocks.ToArray();
    }

    /// <summary>Walks the slots of the current array (no copy): a block added or removed meanwhile may or may not be
    /// seen, as with the dictionary's enumerator.</summary>
    public Enumerator GetEnumerator() => new(Volatile.Read(ref _slots));

    public struct Enumerator
    {
        private readonly Block?[] _slots;
        private int _index;

        internal Enumerator(Block?[] slots)
        {
            _slots = slots;
            _index = -1;
            Current = null!;
        }

        public Block Current { get; private set; }

        public bool MoveNext()
        {
            while (++_index < _slots.Length)
            {
                Block? block = Volatile.Read(ref _slots[_index]);
                if (block != null && !ReferenceEquals(block, s_tombstone))
                {
                    Current = block;
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>Under the lock: the entry for (pc, thumb), or null with <paramref name="free"/> the slot to put it in
    /// (the first tombstone of its probe chain, or the empty slot that ended it).</summary>
    private Block? FindSlot(Block?[] slots, uint pc, bool thumb, out int free)
    {
        int mask = slots.Length - 1;
        int index = (int)(Key(pc, thumb) >> _shift);
        free = -1;
        while (true)
        {
            Block? candidate = slots[index];
            if (candidate == null)
            {
                if (free < 0)
                {
                    free = index;
                }

                return null;
            }

            if (ReferenceEquals(candidate, s_tombstone))
            {
                if (free < 0)
                {
                    free = index;
                }
            }
            else if (candidate.Start == pc && candidate.Thumb == thumb)
            {
                return candidate;
            }

            index = (index + 1) & mask;
        }
    }

    /// <summary>Under the lock: a new array, twice as large when the live entries need it (else the same size, without
    /// the tombstones), published once filled.</summary>
    private void Resize()
    {
        int length = _slots.Length;
        while (_count * 4 > length)
        {
            length *= 2;
        }

        var slots = new Block?[length];
        int shift = 64 - System.Numerics.BitOperations.Log2((uint)length);
        int mask = length - 1;
        foreach (Block? block in _slots)
        {
            if (block == null || ReferenceEquals(block, s_tombstone))
            {
                continue;
            }

            int index = (int)(Key(block.Start, block.Thumb) >> shift);
            while (slots[index] != null)
            {
                index = (index + 1) & mask;
            }

            slots[index] = block;
        }

        _shift = shift;
        _used = _count;
        Volatile.Write(ref _slots, slots);
    }
}
