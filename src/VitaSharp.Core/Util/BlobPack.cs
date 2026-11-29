using Microsoft.Win32.SafeHandles;
using System.Buffers.Binary;
using System.IO.Hashing;

namespace VitaSharp.Core.Util;

/// <summary>
/// Append-only key → blob store in a single file (one file per cache instead of thousands of small ones, which is
/// much cheaper on mobile storage). Only the index (key → offset) lives in memory; blobs are read on demand.
/// Every record carries its own checksum, so a write torn by a crash or a killed process only loses that record:
/// the truncated tail is cut off on the next open and later appends stay aligned.
/// Thread-safe: reads are positional and may run concurrently with an append.
/// <para>Concurrent sessions: the first session to open a pack owns it for writing; another one (another process, or
/// another open in this process) gets a read-only view (<see cref="IsReadOnly"/>): it reads what was complete at open
/// time, never truncates or resets the file (a version mismatch just reads as empty), and its <see cref="Add"/> calls
/// are no-ops. Ownership is an exclusive open (FileShare.None) of a "&lt;pack&gt;.lock" file next to the pack, held
/// until <see cref="Dispose"/>: a sharing lock on Windows and an flock(LOCK_EX) on Unix, so it holds on every host -
/// unlike the sharing modes of the pack itself, which .NET only maps to shared flock locks on Unix (a second writer is
/// never refused there). The lock file stays in place: deleting it on close would race with a session locking it.</para>
/// </summary>
public sealed class BlobPack : IDisposable
{
    private const uint FileMagic = 0x50535356; // "VSSP"
    private const uint RecordMagic = 0x31434552; // "REC1"
    private const int FileHeaderSize = 16, RecordHeaderSize = 24;
    private const int MaxBlob = 16 << 20;

    private readonly FileStream _fs;
    private readonly FileStream? _owner; // the exclusive lock on "<pack>.lock" (null: read-only view)
    private readonly SafeFileHandle _handle;
    private readonly Dictionary<ulong, (long Offset, int Length)> _index = new();
    private readonly List<ulong> _order = new();
    private readonly object _lock = new();
    private long _end;
    private bool _disposed;

    public string Path { get; }
    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _index.Count;
            }
        }
    }
    /// <summary>Another session owns the pack for writing: this view only reads.</summary>
    public bool IsReadOnly => _owner == null;

    private BlobPack(string path, FileStream fs, FileStream? owner)
    {
        Path = path;
        _fs = fs;
        _owner = owner;
        _handle = fs.SafeFileHandle;
    }

    /// <summary>Opens (or creates) a pack. A pack written with another <paramref name="version"/> is discarded.
    /// Falls back to a read-only view when another session owns the pack; returns null when it cannot be opened at
    /// all (read-only storage).</summary>
    public static BlobPack? Open(string path, uint version)
    {
        FileStream fs;
        FileStream? owner = null;
        string lockPath = path + ".lock";
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            try
            {
                owner = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1);
            }
            catch (IOException) when (File.Exists(lockPath)) { } // locked: another session owns this pack
            // the owner still opens the pack with FileShare.Read: a session of an older build, which only relied on
            // the sharing mode, then cannot write it at the same time on Windows (one of the two falls back below)
            fs = owner != null
                ? new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, 1, FileOptions.RandomAccess)
                : OpenReadOnly(path);
        }
        catch (IOException e) when (owner != null && File.Exists(path))
        {
            // sharing violation on the pack itself: a session that does not use the lock file writes it
            owner.Dispose();
            owner = null;
            try
            {
                fs = OpenReadOnly(path);
            }
            catch (Exception e2)
            {
                Log.Warn($"[shadercache] cannot open {path}: {e.Message} / {e2.Message}");
                return null;
            }
        }
        catch (Exception e)
        {
            owner?.Dispose();
            Log.Warn($"[shadercache] cannot open {path}: {e.Message}");
            return null;
        }
        if (owner == null)
        {
            Log.Info($"[shadercache] {System.IO.Path.GetFileName(path)} is in use by another session: read-only");
        }

        var pack = new BlobPack(path, fs, owner);
        try
        {
            pack.Load(version);
        }
        catch (Exception e)
        {
            Log.Warn($"[shadercache] {path} unreadable ({e.Message}), starting over");
            if (pack.IsReadOnly)
            {
                pack._index.Clear();
                pack._order.Clear();
                return pack;
            }
            try
            {
                pack.Reset(version);
            }
            catch
            {
                pack.Dispose();
                return null;
            }
        }
        return pack;
    }

    /// <summary>A read-only view of a pack another session owns (which may not have created the file yet: it then
    /// reads as empty).</summary>
    private static FileStream OpenReadOnly(string path) =>
        new(path, FileMode.OpenOrCreate, FileAccess.Read, FileShare.ReadWrite, 1, FileOptions.RandomAccess);

    /// <summary>The version a pack file was written with, or null (missing, unreadable, not a pack). Never modifies it.</summary>
    public static uint? PeekVersion(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
            Span<byte> hdr = stackalloc byte[FileHeaderSize];
            if (fs.Read(hdr) != FileHeaderSize || BinaryPrimitives.ReadUInt32LittleEndian(hdr) != FileMagic)
            {
                return null;
            }

            return BinaryPrimitives.ReadUInt32LittleEndian(hdr[4..]);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void Load(uint version)
    {
        long len = RandomAccess.GetLength(_handle);
        Span<byte> hdr = stackalloc byte[RecordHeaderSize];
        if (len < FileHeaderSize)
        {
            if (!IsReadOnly)
            {
                Reset(version);
            }

            return;
        }
        RandomAccess.Read(_handle, hdr[..FileHeaderSize], 0);
        if (BinaryPrimitives.ReadUInt32LittleEndian(hdr) != FileMagic || BinaryPrimitives.ReadUInt32LittleEndian(hdr[4..]) != version)
        {
            if (!IsReadOnly)
            {
                Reset(version);
            }

            return;
        }
        long pos = FileHeaderSize;
        while (pos + RecordHeaderSize <= len)
        {
            if (RandomAccess.Read(_handle, hdr, pos) != RecordHeaderSize)
            {
                break;
            }

            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(hdr);
            int size = BinaryPrimitives.ReadInt32LittleEndian(hdr[4..]);
            ulong key = BinaryPrimitives.ReadUInt64LittleEndian(hdr[8..]);
            if (magic != RecordMagic || size < 0 || size > MaxBlob || pos + RecordHeaderSize + size > len)
            {
                break;
            }

            if (_index.TryAdd(key, (pos + RecordHeaderSize, size)))
            {
                _order.Add(key);
            }
            else
            {
                _index[key] = (pos + RecordHeaderSize, size);
            }

            pos += RecordHeaderSize + size;
        }
        if (pos != len && !IsReadOnly) // (read-only: the writer may be appending that tail right now)
        {
            Log.Warn($"[shadercache] {System.IO.Path.GetFileName(Path)}: dropped {len - pos} bytes of a torn record");
            _fs.SetLength(pos);
        }
        _end = pos;
    }

    private void Reset(uint version)
    {
        _index.Clear();
        _order.Clear();
        _fs.SetLength(0);
        Span<byte> hdr = stackalloc byte[FileHeaderSize];
        hdr.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(hdr, FileMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[4..], version);
        RandomAccess.Write(_handle, hdr, 0);
        _end = FileHeaderSize;
    }

    public bool Contains(ulong key)
    {
        lock (_lock)
        {
            return _index.ContainsKey(key);
        }
    }

    /// <summary>Keys in insertion order (first-seen first).</summary>
    public ulong[] Keys()
    {
        lock (_lock)
        {
            return _order.ToArray();
        }
    }

    /// <summary>Reads and verifies a blob; a corrupted record counts as missing.</summary>
    public byte[]? TryRead(ulong key)
    {
        long offset;
        int length;
        lock (_lock)
        {
            if (_disposed || !_index.TryGetValue(key, out (long Offset, int Length) e))
            {
                return null;
            }

            (offset, length) = e;
        }
        try
        {
            Span<byte> hdr = stackalloc byte[RecordHeaderSize];
            if (RandomAccess.Read(_handle, hdr, offset - RecordHeaderSize) != RecordHeaderSize)
            {
                return null;
            }

            byte[] data = new byte[length];
            if (RandomAccess.Read(_handle, data, offset) != length)
            {
                return null;
            }

            if (XxHash64.HashToUInt64(data) != BinaryPrimitives.ReadUInt64LittleEndian(hdr[16..]))
            {
                return null;
            }

            return data;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>Appends a blob (no-op when the key is already stored).</summary>
    public void Add(ulong key, ReadOnlySpan<byte> data)
    {
        Append(key, data, replace: false);
    }

    /// <summary>Appends a blob that takes the place of the key's current one, if any (the older record stays in the
    /// file, unreferenced: the last record of a key wins when the pack is opened).</summary>
    public void Replace(ulong key, ReadOnlySpan<byte> data)
    {
        Append(key, data, replace: true);
    }

    private void Append(ulong key, ReadOnlySpan<byte> data, bool replace)
    {
        if (data.Length > MaxBlob || IsReadOnly)
        {
            return;
        }

        lock (_lock)
        {
            bool known = _index.ContainsKey(key);
            if (_disposed || (known && !replace))
            {
                return;
            }

            Span<byte> hdr = stackalloc byte[RecordHeaderSize];
            BinaryPrimitives.WriteUInt32LittleEndian(hdr, RecordMagic);
            BinaryPrimitives.WriteInt32LittleEndian(hdr[4..], data.Length);
            BinaryPrimitives.WriteUInt64LittleEndian(hdr[8..], key);
            BinaryPrimitives.WriteUInt64LittleEndian(hdr[16..], XxHash64.HashToUInt64(data));
            try
            {
                // payload first, header last: a crash in between leaves a tail that fails the magic check
                RandomAccess.Write(_handle, data, _end + RecordHeaderSize);
                RandomAccess.Write(_handle, hdr, _end);
            }
            catch (Exception e)
            {
                Log.WarnOnce("blobpack-write", $"[shadercache] write to {System.IO.Path.GetFileName(Path)} failed: {e.Message}");
                return;
            }
            _index[key] = (_end + RecordHeaderSize, data.Length);
            if (!known)
            {
                _order.Add(key);
            }

            _end += RecordHeaderSize + data.Length;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _fs.Dispose();
            _owner?.Dispose(); // last: the next owner only starts writing once this session has stopped
        }
    }
}
