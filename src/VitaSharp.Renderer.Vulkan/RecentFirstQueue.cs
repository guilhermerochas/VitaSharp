namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// The queue of the work predicted when the game creates a program (VulkanRenderer.ProgramLoad.cs): items come in
/// batches (one per program created, or per surface met), the newest batch is served first and each batch in its own
/// order. A program is drawn soon after the game creates it (Killzone Mercenary: 10-30 ms), while the predictions of
/// the programs created before it may never be drawn: in one FIFO a new program's pipelines sat behind 2791 older
/// predictions (82 s of work) and the GPU thread built 151 of them itself. DXVK serves the shaders a draw needs ahead
/// of the ones only registered (dxvk_pipemanager.cpp, requestCompileShader); among the registered ones, here the most
/// recent is the most likely to be drawn next. Thread-safe (a lock: a few hundred items per game load).
/// </summary>
/// <typeparam name="T">the queued item</typeparam>
internal sealed class RecentFirstQueue<T>
{
    private readonly List<(long Batch, Queue<T> Items)> _batches = new();
    private readonly object _lock = new();
    private int _count;

    public int Count => Volatile.Read(ref _count);

    public bool IsEmpty => Count == 0;

    /// <summary>Adds <paramref name="item"/> to <paramref name="batch"/>: a batch newer than every queued one goes in
    /// front of them, an existing batch keeps its place (and the item goes last in it).</summary>
    public void Enqueue(T item, long batch)
    {
        lock (_lock)
        {
            int index = _batches.FindLastIndex(b => b.Batch == batch);
            if (index < 0)
            {
                index = _batches.FindIndex(b => b.Batch > batch);
                if (index < 0)
                {
                    index = _batches.Count;
                }

                _batches.Insert(index, (batch, new Queue<T>()));
            }

            _batches[index].Items.Enqueue(item);
            _count++;
        }
    }

    /// <summary>The first item of the newest batch, or false when empty.</summary>
    public bool TryDequeue(out T? item)
    {
        lock (_lock)
        {
            for (int i = _batches.Count - 1; i >= 0; i--)
            {
                Queue<T> items = _batches[i].Items;
                if (items.TryDequeue(out item))
                {
                    if (items.Count == 0)
                    {
                        _batches.RemoveAt(i);
                    }

                    _count--;
                    return true;
                }

                _batches.RemoveAt(i);
            }

            item = default;
            return false;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _batches.Clear();
            _count = 0;
        }
    }
}
