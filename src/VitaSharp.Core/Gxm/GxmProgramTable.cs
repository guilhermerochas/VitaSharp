using System.Collections.Concurrent;

namespace VitaSharp.Core.Gxm;

/// <summary>A vertex or fragment program made by the shader patcher.</summary>
public abstract class GxmPatchedProgram
{
    /// <summary>The number of this object among the programs created since the host process started: unlike its handle or
    /// its address, never used again (Gpu/PrefetchRequests).</summary>
    public readonly uint CreationId = GxmProgramIds.Next();
    public required uint Handle;
    public required GxmProgramInfo Info;

    private static long s_releasedCount;
    private volatile bool _released;

    /// <summary>The guest released its last reference (or a save state replaced the program): no new draw names it, and
    /// whoever keeps something per program object may let it go once the draws already submitted ran.</summary>
    public bool Released => _released;

    /// <summary>Programs released since the host process started: another value means there is something to let go.</summary>
    public static long ReleasedCount => Interlocked.Read(ref s_releasedCount);

    internal void MarkReleased()
    {
        if (!_released)
        {
            _released = true;
            Interlocked.Increment(ref s_releasedCount);
        }
    }
}

/// <summary>
/// The live programs by handle. A draw with precomputed states looks three of them up: the last program made for each slot of
/// an array is compared first, one read and no call; the dictionary answers for the others. Only the methods that change the
/// table write the array (a lookup never does), so it cannot bring back a released program. Any thread.
/// </summary>
internal sealed class GxmProgramTable<T> : ConcurrentDictionary<uint, T> where T : GxmPatchedProgram
{
    private const int SlotBits = 12;
    private readonly T?[] _recent = new T?[1 << SlotBits];

    /// <summary>Lookups the array did not answer (tests).</summary>
    internal long DictionaryLookups { get; private set; }

    internal static uint SlotIndex(uint handle) => (handle * 0x9E3779B1u) >> (32 - SlotBits);

    private ref T? Slot(uint handle) => ref _recent[SlotIndex(handle)];

    /// <summary>The live program of <paramref name="handle"/>, or null.</summary>
    public T? GetValueOrDefault(uint handle)
    {
        T? program = Slot(handle);
        return program != null && program.Handle == handle ? program : Search(handle);
    }

    private T? Search(uint handle)
    {
        DictionaryLookups++;
        return base.TryGetValue(handle, out T? program) ? program : null;
    }

    public new T this[uint handle]
    {
        get => base[handle];
        set
        {
            base[handle] = value;
            Volatile.Write(ref Slot(handle), value);
        }
    }

    public new bool TryRemove(uint handle, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out T program)
    {
        if (!base.TryRemove(handle, out program))
        {
            return false;
        }

        Interlocked.CompareExchange(ref Slot(handle), null, program);
        program.MarkReleased();
        return true;
    }

    public new void Clear()
    {
        foreach (KeyValuePair<uint, T> entry in this)
        {
            entry.Value.MarkReleased();
        }

        base.Clear();
        Array.Clear(_recent);
    }
}
