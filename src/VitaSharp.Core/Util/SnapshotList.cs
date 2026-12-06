namespace VitaSharp.Core.Util;

/// <summary>
/// A list that one thread changes while another walks a copy of it: the processes a process started
/// (<see cref="Emulator"/>), which a process's end removes on its own host task while the system's stop walks them.
/// A plain list copied during a removal can give a copy with a null entry (the removal shifts the items and clears the
/// last slot while the copy reads them); every change and every copy here holds the list's lock.
/// </summary>
internal sealed class SnapshotList<T>
    where T : class
{
    private readonly List<T> _items = new();

    public void Add(T item)
    {
        lock (_items)
        {
            _items.Add(item);
        }
    }

    public bool Remove(T item)
    {
        lock (_items)
        {
            return _items.Remove(item);
        }
    }

    /// <summary>The items at one moment: never a null entry, whatever the other threads add or remove meanwhile.</summary>
    public T[] Snapshot()
    {
        lock (_items)
        {
            return _items.ToArray();
        }
    }
}
