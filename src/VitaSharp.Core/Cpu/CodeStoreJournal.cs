using System.Buffers;
using System.IO.Hashing;
using Microsoft.Win32.SafeHandles;

namespace VitaSharp.Core.Cpu;

/// <summary>
/// The records of the blocks a session translated, until <see cref="CodeStore"/> writes the modules' files: kept in a
/// temporary file, not in memory (a large game's first session translates ~90 MB of code). The translating threads only
/// copy a record into a chunk; a thread of the pool writes the full chunks. The file has no index: a process that ends
/// leaves nothing another one could use.
/// </summary>
internal sealed class CodeStoreJournal : IDisposable
{
    public const string Extension = ".vsjn-log";

    private const int ChunkBytes = 512 * 1024;

    /// <summary>Chunks waiting for the disk: with more than these the translating thread writes its own.</summary>
    private const int MaxPendingChunks = 8;

    private static int s_sequence;

    /// <summary>Where a block's record is.</summary>
    public readonly record struct Entry(long Offset, int Length, ulong Hash);

    private readonly object _lock = new();
    private readonly Dictionary<ulong, Entry> _entries = [];
    private readonly SafeFileHandle _handle;
    private readonly long _maxBytes;
    private byte[] _chunk = ArrayPool<byte>.Shared.Rent(ChunkBytes);
    private int _chunkUsed;
    private long _chunkOffset;
    private int _pendingChunks;
    private bool _closed;

    /// <summary>Test point: a chunk is about to go to the disk.</summary>
    internal Action? ChunkBeforeWrite { get; set; }

    /// <param name="directory">Where the temporary file goes.</param>
    /// <param name="maxBytes">What the file may hold: further blocks are not kept.</param>
    public CodeStoreJournal(string directory, long maxBytes)
    {
        Directory.CreateDirectory(directory);
        _maxBytes = maxBytes;
        string path = Path.Combine(directory, $"{Environment.ProcessId:x}-{Interlocked.Increment(ref s_sequence):x}{Extension}");
        _handle = File.OpenHandle(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None, FileOptions.DeleteOnClose);
    }

    /// <summary>Keeps a block's record, instead of the one the block had; false when there is no more room or the disk failed.</summary>
    public bool Add(ulong key, ReadOnlySpan<byte> record)
    {
        ulong hash = XxHash64.HashToUInt64(record);
        lock (_lock)
        {
            if (_closed || record.Length > ChunkBytes || _chunkOffset + _chunkUsed + record.Length > _maxBytes)
            {
                return false;
            }

            if (_chunkUsed + record.Length > ChunkBytes)
            {
                HandOver();
            }

            record.CopyTo(_chunk.AsSpan(_chunkUsed));
            _entries[key] = new Entry(_chunkOffset + _chunkUsed, record.Length, hash);
            _chunkUsed += record.Length;
            return true;
        }
    }

    /// <summary>Gives the current chunk to the writer (under the lock).</summary>
    private void HandOver()
    {
        byte[] chunk = _chunk;
        int used = _chunkUsed;
        long offset = _chunkOffset;
        _chunk = ArrayPool<byte>.Shared.Rent(ChunkBytes);
        _chunkOffset += used;
        _chunkUsed = 0;
        _pendingChunks++;
        if (_pendingChunks > MaxPendingChunks)
        {
            Write(chunk, used, offset);
            return;
        }

        ThreadPool.UnsafeQueueUserWorkItem(_ => Write(chunk, used, offset), null);
    }

    private void Write(byte[] chunk, int used, long offset)
    {
        ChunkBeforeWrite?.Invoke();
        bool failed = false;
        try
        {
            RandomAccess.Write(_handle, chunk.AsSpan(0, used), offset);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            failed = true; // a full disk: the session goes on without keeping more
        }

        ArrayPool<byte>.Shared.Return(chunk);
        lock (_lock)
        {
            _closed |= failed;
            _pendingChunks--;
            Monitor.PulseAll(_lock);
        }
    }

    /// <summary>The blocks kept so far, all of them on the disk.</summary>
    public KeyValuePair<ulong, Entry>[] Snapshot()
    {
        lock (_lock)
        {
            if (_chunkUsed > 0)
            {
                HandOver();
            }

            // taken before the wait, which lets other threads add: their blocks are in a chunk that is not on the disk
            KeyValuePair<ulong, Entry>[] entries = [.. _entries];
            while (_pendingChunks > 0)
            {
                Monitor.Wait(_lock);
            }

            return entries;
        }
    }

    /// <summary>Reads a record back into <paramref name="buffer"/>; false when the disk does not give what was written.</summary>
    public bool Read(in Entry entry, ref byte[] buffer)
    {
        if (buffer.Length < entry.Length)
        {
            buffer = new byte[Math.Max(entry.Length, 2 * buffer.Length)];
        }

        Span<byte> record = buffer.AsSpan(0, entry.Length);
        int read = 0;
        while (read < record.Length)
        {
            int now = RandomAccess.Read(_handle, record[read..], entry.Offset + read);
            if (now <= 0)
            {
                return false;
            }

            read += now;
        }

        return XxHash64.HashToUInt64(record) == entry.Hash;
    }

    /// <summary>Forgets records that are in a module's file now, unless the block was translated again since.</summary>
    public void Forget(IEnumerable<KeyValuePair<ulong, Entry>> written)
    {
        lock (_lock)
        {
            foreach (KeyValuePair<ulong, Entry> record in written)
            {
                if (_entries.TryGetValue(record.Key, out Entry now) && now == record.Value)
                {
                    _entries.Remove(record.Key);
                }
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _closed = true;
            while (_pendingChunks > 0)
            {
                Monitor.Wait(_lock);
            }

            _entries.Clear();
            _handle.Dispose();
        }
    }
}
