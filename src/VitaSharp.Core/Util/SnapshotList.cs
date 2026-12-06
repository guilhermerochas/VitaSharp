namespace VitaSharp.Core.Util;

/// <summary>
/// A list that one thread changes while another walks a copy of it: the processes a process started
/// (<see cref="Emulator"/>), which a process's end removes on its own host task while the system's stop walks them.
/// </summary>
internal sealed class SnapshotList<T>
    where T : class
{
    private readonly List<T> _items = new();

    public void Add(T item)
    {
        _items.Add(item);
    }

    public bool Remove(T item)
    {
        return _items.Remove(item);
    }

    /// <summary>The items at one moment: never a null entry, whatever the other threads add or remove meanwhile.</summary>
    public T[] Snapshot()
    {
        return _items.ToArray();
    }
}
