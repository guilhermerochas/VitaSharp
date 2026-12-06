using System.Collections.Concurrent;

namespace VitaSharp.Core.Io;

/// <summary>
/// The path calls of IoFileMgr (open, dopen, getstat, chstat, remove, mkdir, rmdir, rename) that returned an error,
/// since the boot: function, guest path, error code, how many times and the guest frame of the first one. A file a
/// game cannot open on one host only (a data folder copied with another spelling, a missing bank, a path the host
/// rejects) shows up here, so an F8 capture made at any time (io_failures.txt) names it without a trace from the boot.
/// Only failures are recorded, so the cost of a successful call is one compare. Guest paths only: no host path (the
/// user's folders) is kept. Bounded: after <see cref="MaxEntries"/> distinct entries new ones are only counted.
/// </summary>
public sealed class IoFailureLog
{
    public const int MaxEntries = 1024;

    private sealed class Entry
    {
        public int Count;
        public long FirstFrame;
        public long Order;
    }

    private readonly ConcurrentDictionary<(string Function, string Path, int Error), Entry> _entries = new();
    private long _total;
    private long _dropped;
    private long _order;

    /// <summary>All failed calls, counted ones included.</summary>
    public long Total => Interlocked.Read(ref _total);

    /// <summary>How many of the latest path calls (successful or not) <see cref="RecentLines"/> keeps.</summary>
    public const int RecentCapacity = 64;

    private readonly struct RecentCall
    {
        public required string Function { get; init; }
        public required string Path { get; init; }
        public required int Result { get; init; }
        public required long Frame { get; init; }
        public required string Thread { get; init; }
        public required long Order { get; init; }
    }

    private readonly RecentCall[] _recent = new RecentCall[RecentCapacity];
    private readonly Lock _recentLock = new();
    private long _recentCount;

    /// <summary>
    /// Records the call among the latest <see cref="RecentCapacity"/> ones, and in the failure list when
    /// <paramref name="result"/> is an error (negative); returns it unchanged.
    /// </summary>
    public int Note(string function, string path, int result)
    {
        NoteRecent(function, path, result);
        if (result >= 0)
        {
            return result;
        }

        Interlocked.Increment(ref _total);
        (string, string, int) key = (function, path, result);
        if (_entries.TryGetValue(key, out Entry? known))
        {
            Interlocked.Increment(ref known.Count);
            return result;
        }

        if (_entries.Count >= MaxEntries)
        {
            Interlocked.Increment(ref _dropped);
            return result;
        }

        Entry fresh = new()
        {
            Count = 1,
            FirstFrame = Hle.Modules.Display.FramesPresented,
            Order = Interlocked.Increment(ref _order),
        };
        if (!_entries.TryAdd(key, fresh) && _entries.TryGetValue(key, out known))
        {
            Interlocked.Increment(ref known.Count);
        }

        return result;
    }

    /// <summary>
    /// Records the first read of an open file among the latest calls: the guest path, then where it read, how many
    /// bytes it asked for, the file's length and its first (at most four) bytes, as text when they are printable
    /// (a format's magic, "PSSE") or else in hex, then <paramref name="detail"/> when given (a PSSE file's ICV table).
    /// One line per open file, so the cost is one string per open.
    /// </summary>
    public void NoteFirstRead(string function, string path, long offset, uint asked, long length, ReadOnlySpan<byte> head, int result, string detail = "")
    {
        string suffix = detail.Length > 0 ? ", " + detail : "";
        NoteRecent(function + " (first read)", $"{path} at 0x{offset:X} asked 0x{asked:X} of 0x{length:X}, starts {Magic(head)}{suffix}", result);
    }

    private static string Magic(ReadOnlySpan<byte> head)
    {
        if (head.IsEmpty)
        {
            return "(nothing)";
        }

        foreach (byte value in head)
        {
            if (value is < 0x20 or > 0x7E)
            {
                return Convert.ToHexString(head);
            }
        }

        return "\"" + System.Text.Encoding.ASCII.GetString(head) + "\"";
    }

    // No allocation: the strings are the caller's (the guest path it already read, the thread's name).
    private void NoteRecent(string function, string path, int result)
    {
        RecentCall call = new()
        {
            Function = function,
            Path = path,
            Result = result,
            Frame = Hle.Modules.Display.FramesPresented,
            Thread = Kernel.GuestThread.Current?.Name ?? "(host)",
            Order = 0,
        };
        lock (_recentLock)
        {
            long order = _recentCount++;
            _recent[order % RecentCapacity] = call with { Order = order };
        }
    }

    /// <summary>
    /// The latest path calls, successful ones included, oldest first: when a guest gives up after a run of calls that
    /// all succeeded (a copy that never opens its source), the last call and what it returned name the point where
    /// guest code took over. Appended to io_failures.txt by the F8 capture.
    /// </summary>
    public IEnumerable<string> RecentLines()
    {
        RecentCall[] calls;
        long count;
        lock (_recentLock)
        {
            count = _recentCount;
            calls = (RecentCall[])_recent.Clone();
        }

        int kept = (int)Math.Min(count, RecentCapacity);
        yield return $"# latest IoFileMgr path calls, successful ones included (the last {kept} of {count}, oldest first; newest = the last one before the capture)";
        yield return "# order\tfunction\tresult\tframe\tthread\tguestPath";
        for (long order = count - kept; order < count; order++)
        {
            RecentCall call = calls[order % RecentCapacity];
            yield return $"{call.Order}\t{call.Function}\t0x{(uint)call.Result:X8}\t{call.Frame}\t{call.Thread}\t{call.Path}";
        }
    }

    /// <summary>How many distinct files <see cref="FileLines"/> keeps; files opened after that are only counted.</summary>
    public const int MaxFiles = 1024;

    /// <summary>
    /// The reads of one guest file since the boot, every open of it together: how many times it was opened, its
    /// length at the last open, the furthest byte a read reached, the bytes and reads in all and the short reads
    /// (fewer bytes than asked). Updated without a lock or an allocation (the open file keeps a reference).
    /// </summary>
    public sealed class FileReads
    {
        internal int Opened;
        internal long Length;
        internal long Furthest;
        internal long Bytes;
        internal int Reads;
        internal int Short;
        internal long Order;

        /// <summary>A read of <paramref name="asked"/> bytes at <paramref name="offset"/> that returned
        /// <paramref name="got"/> (an error when negative: counted as a read of nothing).</summary>
        public void Read(long offset, uint asked, int got)
        {
            Interlocked.Increment(ref Reads);
            int bytes = Math.Max(got, 0);
            if (bytes < asked)
            {
                Interlocked.Increment(ref Short);
            }

            if (bytes == 0)
            {
                return;
            }

            Interlocked.Add(ref Bytes, bytes);
            long end = offset + bytes;
            long known = Interlocked.Read(ref Furthest);
            while (end > known)
            {
                long seen = Interlocked.CompareExchange(ref Furthest, end, known);
                if (seen == known)
                {
                    break;
                }

                known = seen;
            }
        }
    }

    // Vita paths are not case-sensitive: one entry per file however the guest spells it
    private readonly ConcurrentDictionary<string, FileReads> _files = new(StringComparer.OrdinalIgnoreCase);
    private long _filesDropped;
    private long _fileOrder;

    /// <summary>
    /// A successful open of the guest file <paramref name="path"/> (<paramref name="length"/> bytes): its entry, which
    /// the open file updates on every read; null after <see cref="MaxFiles"/> distinct files (then only counted).
    /// </summary>
    public FileReads? NoteOpened(string path, long length)
    {
        if (!_files.TryGetValue(path, out FileReads? reads))
        {
            if (_files.Count >= MaxFiles)
            {
                Interlocked.Increment(ref _filesDropped);
                return null;
            }

            reads = _files.GetOrAdd(path, static _ => new FileReads());
            if (reads.Order == 0)
            {
                Interlocked.CompareExchange(ref reads.Order, Interlocked.Increment(ref _fileOrder), 0);
            }
        }

        Interlocked.Increment(ref reads.Opened);
        Interlocked.Exchange(ref reads.Length, length);
        return reads;
    }

    /// <summary>
    /// The io_failures.txt lines of the files opened since the boot, in the order they were first opened: one line
    /// per file, "opened N, read X of Y" (X = the furthest byte a read reached, Y = the file's length at the last
    /// open), then the reads, the bytes and the short reads. A game that gives up on data it opened (the Unity runtime
    /// on its unity0:/Application/Data files) shows whether each one was read to the end.
    /// </summary>
    public IEnumerable<string> FileLines()
    {
        if (_files.Count >= 0)
        {
            yield break;
        }

        KeyValuePair<string, FileReads>[] all = _files.ToArray();
        int partial = 0;
        foreach (KeyValuePair<string, FileReads> kv in all)
        {
            if (Interlocked.Read(ref kv.Value.Furthest) < Interlocked.Read(ref kv.Value.Length))
            {
                partial++;
            }
        }

        yield return $"# files opened since the boot: {all.Length} distinct, {partial} not read to the end, {Interlocked.Read(ref _filesDropped)} opens beyond the first {MaxFiles} files (only counted)";
        yield return "# guestPath: opened N, read X of Y (X = the furthest byte a read reached, Y = the length at the last open), reads, bytes in all, short reads (fewer bytes than asked)";
        foreach (KeyValuePair<string, FileReads> kv in all.OrderBy(k => k.Value.Order))
        {
            FileReads reads = kv.Value;
            long furthest = Interlocked.Read(ref reads.Furthest);
            long length = Interlocked.Read(ref reads.Length);
            string end = furthest < length ? ", not read to the end" : "";
            yield return $"{kv.Key}: opened {Volatile.Read(ref reads.Opened)}, read {furthest} of {length} ({Volatile.Read(ref reads.Reads)} reads, {Interlocked.Read(ref reads.Bytes)} bytes in all, {Volatile.Read(ref reads.Short)} short{end})";
        }
    }

    /// <summary>The io_failures.txt lines: a header, then one line per distinct failure in the order they first happened.</summary>
    public IEnumerable<string> Lines()
    {
        KeyValuePair<(string Function, string Path, int Error), Entry>[] all = _entries.ToArray();
        yield return $"# failed IoFileMgr path calls since the boot: {Total} calls, {all.Length} distinct, {Interlocked.Read(ref _dropped)} beyond the first {MaxEntries} distinct (only counted)";
        yield return "# function\terror\tcount\tfirstFrame\tguestPath";
        foreach (KeyValuePair<(string Function, string Path, int Error), Entry> kv in all.OrderBy(k => k.Value.Order))
        {
            yield return $"{kv.Key.Function}\t0x{(uint)kv.Key.Error:X8}\t{kv.Value.Count}\t{kv.Value.FirstFrame}\t{kv.Key.Path}";
        }
    }
}
