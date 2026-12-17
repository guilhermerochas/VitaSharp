using Microsoft.Win32.SafeHandles;
using System.Buffers;
using System.Buffers.Binary;
using System.IO.Hashing;

namespace VitaSharp.Core.Cpu;

/// <summary>What a file of translated code was made by and for; a difference in any of them refuses the file.</summary>
/// <param name="Build">The build of the emulator: every change of the translator is another build.</param>
/// <param name="Processor">The host processor's architecture and instruction set extensions.</param>
/// <param name="Options">The options that change the generated code.</param>
public readonly record struct CodeStoreKey(ulong Build, ulong Processor, ulong Options);

/// <summary>Why a file of translated code is not used.</summary>
public enum CodeStoreFileState
{
    Valid,
    Missing,
    /// <summary>Not a file of this format version.</summary>
    Format,
    Build,
    Processor,
    Options,
    /// <summary>Another module image, or the same one at another address.</summary>
    Module,
    /// <summary>Cut, or with a byte changed.</summary>
    Damaged,
}

/// <summary>What reading one block's record gave.</summary>
public enum CodeStoreRead
{
    Found,
    Missing,
    Damaged,
}

/// <summary>
/// The file of one module's translated code (<see cref="CodeStore"/>). Layout, little endian: a header (magic, format
/// version, <see cref="CodeStoreKey"/>, the module, where the index is and its length and hash, the file's length, the hash
/// of the header), the blocks' records, and the index: for each block its key, where its record is, its length and the
/// record's hash, in the order of the keys. The header's hash covers the index's and the index's the records', so every
/// byte is checked before it is used: the header and the index when the file is opened, a record when it is read.
/// </summary>
public sealed class CodeStoreFile : IDisposable
{
    public const uint Magic = 0x4E4A5356; // "VSJN"

    /// <summary>The layout of the file and of the records; the generated code itself is covered by the build.</summary>
    public const int FormatVersion = 1;

    public const string Extension = ".vsjn";

    /// <summary>The end of the name of a file that is being written: never opened as a store.</summary>
    public const string TemporaryExtension = ".vsjn-tmp";

    private const int HeaderBytes = 88;
    private const int HashedHeaderBytes = HeaderBytes - 8;
    private const int EntryBytes = 32;

    /// <summary>The longest record: one block's code with everything that goes with it.</summary>
    public const int MaxRecordBytes = 256 * 1024;

    private readonly SafeFileHandle _handle;
    private readonly ulong[] _keys;
    private readonly Location[] _locations;

    private readonly record struct Location(long Offset, int Length, ulong Hash);

    private CodeStoreFile(SafeFileHandle handle, long length, ulong[] keys, Location[] locations)
    {
        _handle = handle;
        Length = length;
        _keys = keys;
        _locations = locations;
    }

    public long Length { get; }

    public int Count => _keys.Length;

    public ReadOnlySpan<ulong> Keys => _keys;

    /// <summary>Opens the file at <paramref name="path"/> when all of it was written for this key and module and its header
    /// and index are whole; null and the reason otherwise.</summary>
    public static CodeStoreFile? Open(string path, in CodeStoreKey key, ulong module, out CodeStoreFileState state)
    {
        SafeFileHandle? handle = null;
        try
        {
            if (!File.Exists(path))
            {
                state = CodeStoreFileState.Missing;
                return null;
            }

            handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, FileOptions.RandomAccess);
            state = ReadIndex(handle, key, module, out long length, out ulong[] keys, out Location[] locations);
            if (state == CodeStoreFileState.Valid)
            {
                var file = new CodeStoreFile(handle, length, keys, locations);
                handle = null; // the file closes it
                return file;
            }

            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            state = CodeStoreFileState.Damaged;
            return null;
        }
        finally
        {
            handle?.Dispose();
        }
    }

    private static CodeStoreFileState ReadIndex(SafeFileHandle handle, in CodeStoreKey key, ulong module, out long length, out ulong[] keys, out Location[] locations)
    {
        keys = [];
        locations = [];
        length = RandomAccess.GetLength(handle);
        Span<byte> header = stackalloc byte[HeaderBytes];
        if (length < HeaderBytes || !ReadWhole(handle, header, 0))
        {
            return CodeStoreFileState.Damaged;
        }

        if (BinaryPrimitives.ReadUInt32LittleEndian(header) != Magic || BinaryPrimitives.ReadInt32LittleEndian(header[4..]) != FormatVersion)
        {
            return CodeStoreFileState.Format;
        }

        if (XxHash64.HashToUInt64(header[..HashedHeaderBytes]) != BinaryPrimitives.ReadUInt64LittleEndian(header[HashedHeaderBytes..]))
        {
            return CodeStoreFileState.Damaged;
        }

        if (BinaryPrimitives.ReadUInt64LittleEndian(header[8..]) != key.Build)
        {
            return CodeStoreFileState.Build;
        }

        if (BinaryPrimitives.ReadUInt64LittleEndian(header[16..]) != key.Processor)
        {
            return CodeStoreFileState.Processor;
        }

        if (BinaryPrimitives.ReadUInt64LittleEndian(header[24..]) != key.Options)
        {
            return CodeStoreFileState.Options;
        }

        if (BinaryPrimitives.ReadUInt64LittleEndian(header[32..]) != module)
        {
            return CodeStoreFileState.Module;
        }

        long indexOffset = BinaryPrimitives.ReadInt64LittleEndian(header[40..]);
        long count = BinaryPrimitives.ReadInt64LittleEndian(header[48..]);
        ulong indexHash = BinaryPrimitives.ReadUInt64LittleEndian(header[56..]);
        long wholeLength = BinaryPrimitives.ReadInt64LittleEndian(header[64..]);
        if (wholeLength != length || indexOffset < HeaderBytes || indexOffset > length || count < 0 || count > int.MaxValue / EntryBytes
            || indexOffset + (count * EntryBytes) != length)
        {
            return CodeStoreFileState.Damaged;
        }

        byte[] index = new byte[count * EntryBytes];
        if (!ReadWhole(handle, index, indexOffset) || XxHash64.HashToUInt64(index) != indexHash)
        {
            return CodeStoreFileState.Damaged;
        }

        keys = new ulong[count];
        locations = new Location[count];
        for (int i = 0; i < keys.Length; i++)
        {
            ReadOnlySpan<byte> entry = index.AsSpan(i * EntryBytes, EntryBytes);
            keys[i] = BinaryPrimitives.ReadUInt64LittleEndian(entry);
            var location = new Location(BinaryPrimitives.ReadInt64LittleEndian(entry[8..]), BinaryPrimitives.ReadInt32LittleEndian(entry[16..]),
                BinaryPrimitives.ReadUInt64LittleEndian(entry[24..]));
            if ((i > 0 && keys[i] <= keys[i - 1]) || location.Length is <= 0 or > MaxRecordBytes || location.Offset < HeaderBytes
                || location.Offset > indexOffset - location.Length)
            {
                return CodeStoreFileState.Damaged;
            }

            locations[i] = location;
        }

        return CodeStoreFileState.Valid;
    }

    private static bool ReadWhole(SafeFileHandle handle, Span<byte> bytes, long offset)
    {
        while (bytes.Length > 0)
        {
            int read = RandomAccess.Read(handle, bytes, offset);
            if (read <= 0)
            {
                return false;
            }

            bytes = bytes[read..];
            offset += read;
        }

        return true;
    }

    /// <summary>Reads a block's record into <paramref name="buffer"/> (made longer when needed) and checks its hash there:
    /// what is used is what was checked, whatever happens to the file.</summary>
    public CodeStoreRead Read(ulong key, ref byte[] buffer, out int length)
    {
        length = 0;
        int index = Array.BinarySearch(_keys, key);
        if (index < 0)
        {
            return CodeStoreRead.Missing;
        }

        Location location = _locations[index];
        if (buffer.Length < location.Length)
        {
            buffer = new byte[Math.Max(location.Length, 2 * buffer.Length)];
        }

        try
        {
            Span<byte> record = buffer.AsSpan(0, location.Length);
            if (!ReadWhole(_handle, record, location.Offset) || XxHash64.HashToUInt64(record) != location.Hash)
            {
                return CodeStoreRead.Damaged;
            }
        }
        catch (ObjectDisposedException)
        {
            return CodeStoreRead.Missing; // the file is being replaced, or the process ended
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return CodeStoreRead.Damaged;
        }

        length = location.Length;
        return CodeStoreRead.Found;
    }

    /// <summary>Reads the file at <paramref name="path"/>, the one this was opened from, from begin to end so that the system
    /// has it in its file cache; the bytes go nowhere. Through a handle of its own: this one's is for reads here and there,
    /// for which the system reads nothing ahead. Returns the bytes read; fewer when <paramref name="stop"/> says so or the
    /// file is closed or gone.</summary>
    public long ReadAhead(string path, Func<bool> stop)
    {
        long done = 0;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(256 * 1024);
        try
        {
            using SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, FileOptions.SequentialScan);
            while (!_handle.IsClosed && !stop())
            {
                int read = RandomAccess.Read(handle, buffer, done);
                if (read <= 0)
                {
                    break;
                }

                done += read;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // the records are read from the storage when they are needed
        }

        ArrayPool<byte>.Shared.Return(buffer);
        return done;
    }

    /// <summary>The length of a block's record; 0 when the file does not have the block.</summary>
    public int LengthOf(ulong key)
    {
        int index = Array.BinarySearch(_keys, key);
        return index < 0 ? 0 : _locations[index].Length;
    }

    public void Dispose() => _handle.Dispose();

    /// <summary>
    /// Writes a file beside its final place: nothing can be taken for a store until <see cref="Commit"/> wrote the header,
    /// put everything on the disk and gave the file its name in one step. A process that ends before that leaves only a
    /// temporary file, which is deleted later.
    /// </summary>
    public sealed class Writer : IDisposable
    {
        private static int s_sequence;

        private readonly CodeStoreKey _key;
        private readonly ulong _module;
        private readonly List<(ulong Key, Location Location)> _entries = [];
        private FileStream? _stream;
        private long _length = HeaderBytes;

        public Writer(string directory, in CodeStoreKey key, ulong module)
            : this(directory, key, module, static path => new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 256 * 1024))
        {
        }

        /// <param name="directory">Where the file goes.</param>
        /// <param name="key">What it is made by and for.</param>
        /// <param name="module">The module image and its addresses.</param>
        /// <param name="open">Creates the temporary file (tests: one whose disk is full).</param>
        internal Writer(string directory, in CodeStoreKey key, ulong module, Func<string, FileStream> open)
        {
            _key = key;
            _module = module;
            Directory.CreateDirectory(directory);
            TemporaryPath = Path.Combine(directory, $"{Environment.ProcessId:x}-{Interlocked.Increment(ref s_sequence):x}{TemporaryExtension}");
            _stream = open(TemporaryPath);
            Span<byte> noHeader = stackalloc byte[HeaderBytes];
            noHeader.Clear(); // stackalloc is not zeroed under SkipLocalsInit
            _stream.Write(noHeader); // until Commit: no magic
        }

        public string TemporaryPath { get; }

        /// <summary>The file's length if it were committed now.</summary>
        public long Length => _length + ((long)_entries.Count * EntryBytes);

        public int Count => _entries.Count;

        /// <summary>Adds a block's record; each key once.</summary>
        public void Add(ulong key, ReadOnlySpan<byte> record)
        {
            if (record.Length is 0 or > MaxRecordBytes)
            {
                throw new ArgumentOutOfRangeException(nameof(record));
            }

            _stream!.Write(record);
            _entries.Add((key, new Location(_length, record.Length, XxHash64.HashToUInt64(record))));
            _length += record.Length;
        }

        /// <summary>Writes the index and the header and gives the file its name, over the one that is there.</summary>
        public void Commit(string path)
        {
            _entries.Sort(static (left, right) => left.Key.CompareTo(right.Key));
            byte[] index = new byte[_entries.Count * EntryBytes];
            for (int i = 0; i < _entries.Count; i++)
            {
                Span<byte> entry = index.AsSpan(i * EntryBytes, EntryBytes);
                BinaryPrimitives.WriteUInt64LittleEndian(entry, _entries[i].Key);
                BinaryPrimitives.WriteInt64LittleEndian(entry[8..], _entries[i].Location.Offset);
                BinaryPrimitives.WriteInt32LittleEndian(entry[16..], _entries[i].Location.Length);
                BinaryPrimitives.WriteUInt64LittleEndian(entry[24..], _entries[i].Location.Hash);
            }

            Span<byte> header = stackalloc byte[HeaderBytes];
            header.Clear();
            BinaryPrimitives.WriteUInt32LittleEndian(header, Magic);
            BinaryPrimitives.WriteInt32LittleEndian(header[4..], FormatVersion);
            BinaryPrimitives.WriteUInt64LittleEndian(header[8..], _key.Build);
            BinaryPrimitives.WriteUInt64LittleEndian(header[16..], _key.Processor);
            BinaryPrimitives.WriteUInt64LittleEndian(header[24..], _key.Options);
            BinaryPrimitives.WriteUInt64LittleEndian(header[32..], _module);
            BinaryPrimitives.WriteInt64LittleEndian(header[40..], _length);
            BinaryPrimitives.WriteInt64LittleEndian(header[48..], _entries.Count);
            BinaryPrimitives.WriteUInt64LittleEndian(header[56..], XxHash64.HashToUInt64(index));
            BinaryPrimitives.WriteInt64LittleEndian(header[64..], Length);
            BinaryPrimitives.WriteUInt64LittleEndian(header[HashedHeaderBytes..], XxHash64.HashToUInt64(header[..HashedHeaderBytes]));
            FileStream stream = _stream!;
            stream.Write(index);
            stream.Flush(flushToDisk: true); // the records and the index are on the disk before the header says so
            stream.Position = 0;
            stream.Write(header);
            stream.Flush(flushToDisk: true);
            stream.Dispose();
            _stream = null;
            File.Move(TemporaryPath, path, overwrite: true);
        }

        /// <summary>Closes the file; without <see cref="Commit"/> the temporary file goes.</summary>
        public void Dispose()
        {
            try
            {
                _stream?.Dispose(); // writes what its buffer still has: fails again on a full disk
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // the handle is closed all the same, and the file goes below: its space is what the disk lacks
            }

            _stream = null;
            try
            {
                File.Delete(TemporaryPath); // nothing there after a commit
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // deleted by a later session (CodeStore.DeleteLeftovers)
            }
        }
    }
}
