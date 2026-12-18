using VitaSharp.Core.Memory;

namespace VitaSharp.Core.Gpu;

/// <summary>
/// The memory blocks the guest freed, with their place among the GPU commands. On the Vita the GPU has no copy of
/// memory; a backend that keeps one (what programs stored in place) drops a freed block's copy when it reaches the first
/// command submitted after the free. The commands submitted before it still see the copy, however far behind the worker
/// is, and what the CPU writes to the block's pages later plays no part.
///
/// A free only writes one entry (no command, no wake of the worker, no wait: it runs under the memory's lock). When
/// <see cref="Capacity"/> frees wait, the oldest is lost (<see cref="Lost"/>): its copy then goes when the backend sees
/// a CPU write to its pages.
/// </summary>
public sealed class ReleasedMemory(GpuQueue queue)
{
    /// <summary>A freed block: the address space it was private to (<see cref="AddressSpace.Id"/>, 0: memory every
    /// process maps) and the last command submitted before the free.</summary>
    public readonly record struct Block(uint Address, uint Size, int SpaceId, long Sequence);

    public const int Capacity = 1024;

    private readonly Block[] _blocks = new Block[Capacity];
    private readonly object _lock = new();
    private int _first;
    private int _count;
    private long _added;
    private long _lost;

    // the worker's last look: with nothing freed since, a command of the same space up to _nextDue takes nothing
    private long _checkedAdded;
    private int _checkedSpace = -1;
    private long _nextDue;

    /// <summary>Frees recorded so far.</summary>
    public long Added => Interlocked.Read(ref _added);

    /// <summary>Frees dropped because <see cref="Capacity"/> of them waited.</summary>
    public long Lost => Interlocked.Read(ref _lost);

    /// <summary>The guest freed [<paramref name="address"/>, + <paramref name="size"/>), private to
    /// <paramref name="space"/> (null: shared memory).</summary>
    internal void Add(uint address, uint size, AddressSpace? space)
    {
        lock (_lock)
        {
            if (_count == Capacity)
            {
                _first = (_first + 1) % Capacity;
                _count--;
                _lost++;
            }

            _blocks[(_first + _count) % Capacity] = new Block(address, size, space?.Id ?? 0, queue.Submitted);
            _added++;
            Volatile.Write(ref _count, _count + 1);
        }
    }

    /// <summary>GPU worker: whether <see cref="Take"/> has something to look at for <paramref name="command"/>. Without
    /// the lock: the queue hands the command over after the guest's free, so a free made before it is seen.</summary>
    public bool Due(GpuCommand command)
    {
        if (Volatile.Read(ref _count) == 0)
        {
            return false;
        }

        return Interlocked.Read(ref _added) != _checkedAdded || (command.Space?.Id ?? 0) != _checkedSpace || command.Sequence > _nextDue;
    }

    /// <summary>
    /// GPU worker, before it executes <paramref name="command"/>: takes the frees made before the command was submitted
    /// into <paramref name="taken"/>, oldest first, and returns how many (call again while it comes back full). A block
    /// private to another address space than the command's stays: that process's earlier commands may be put aside.
    /// </summary>
    public int Take(GpuCommand command, Span<Block> taken)
    {
        int spaceId = command.Space?.Id ?? 0;
        lock (_lock)
        {
            int found = 0;
            int kept = 0;
            long nextDue = long.MaxValue;
            for (int i = 0; i < _count; i++)
            {
                Block block = _blocks[(_first + i) % Capacity];
                bool concerns = block.SpaceId == 0 || spaceId == 0 || block.SpaceId == spaceId;
                if (concerns && block.Sequence < command.Sequence && found < taken.Length)
                {
                    taken[found++] = block;
                    continue;
                }

                if (concerns)
                {
                    nextDue = Math.Min(nextDue, block.Sequence);
                }

                _blocks[(_first + kept++) % Capacity] = block;
            }

            _checkedAdded = _added;
            _checkedSpace = spaceId;
            _nextDue = nextDue;
            Volatile.Write(ref _count, kept);
            return found;
        }
    }
}
