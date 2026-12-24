using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Enumeration;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Hle;

/// <summary>
/// The bytes the files of an emulated storage device take. The system software works out the used space as the capacity
/// minus the free space: with the host drive's numbers, that is whatever the computer has on its disk, and the Content
/// Manager then asks for tens of gigabytes on the PC to back up a few megabytes. Counting a big library takes a moment:
/// a question waits for it a little (at most 3 s), the first one and the first after a change alike, so a question right
/// after a write gets the new used space (a backup asks for it as soon as it copied). As the firmware's file system keeps
/// a device's used space, the count begins when the device is mounted (<see cref="Mounted"/>) and is made again only once
/// the device was changed (<see cref="Changed"/>: a write, a removal, a new folder, a rename), never because time passed.
/// </summary>
internal static class DeviceUsage
{
    private static readonly TimeSpan s_firstWait = TimeSpan.FromSeconds(3);
    private static readonly ConcurrentDictionary<string, Count> s_counts = new(StringComparer.Ordinal);

    /// <summary>The counts kept, for <see cref="Changed"/>: read with no lock and no enumerator (it runs at every open for
    /// writing and every close of a written file), replaced whole whenever a count is added or the session ends.</summary>
    private static volatile Count[] s_counted = [];

    /// <summary>Guards the replacement of <see cref="s_counted"/>.</summary>
    private static readonly Lock s_countedLock = new();

    /// <summary>The host's file names differ by case on Linux and macOS, as in <see cref="Io.Vfs"/>.</summary>
    private static readonly bool s_caseSensitiveHost = !OperatingSystem.IsWindows();

    /// <summary>How a count measures a folder (null: <see cref="Measure"/>). Tests set one that waits for them, to stand
    /// for a big library on a slow drive.</summary>
    internal static Func<string, (ulong Bytes, int Files)>? Measurer { get; set; }

    /// <summary>How the first answer waits for the first count (null: at most 3 s, then the host drive's numbers). Tests
    /// wait for it whole: what they check must not depend on how fast the host counts.</summary>
    internal static Action<Task>? FirstCountWait { get; set; }

    /// <summary>The bytes in use under <paramref name="hostFolder"/>, each file in whole clusters; null while the first
    /// count is not done.</summary>
    public static ulong? Of(string hostFolder) => Kept(hostFolder, out _).Latest(CountReason.FirstQuestion);

    /// <summary>The session ended: the next one counts its own devices (<see cref="Emulator.Dispose"/>).</summary>
    internal static void Forget()
    {
        lock (s_countedLock)
        {
            s_counts.Clear();
            s_counted = [];
        }
    }

    /// <summary>The key of a device's folder: the full path with no separator at its end, so "ux0/" and "ux0" are one
    /// device.</summary>
    private static string KeyOf(string hostFolder) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(hostFolder));

    /// <summary>The count kept for <paramref name="hostFolder"/>, made now when there was none.</summary>
    private static Count Kept(string hostFolder, out bool added)
    {
        string key = KeyOf(hostFolder);
        if (s_counts.TryGetValue(key, out Count? kept))
        {
            added = false;
            return kept;
        }

        lock (s_countedLock)
        {
            if (s_counts.TryGetValue(key, out kept))
            {
                added = false;
                return kept;
            }

            var count = new Count(key);
            s_counts[key] = count;
            s_counted = [.. s_counted, count];
            added = true;
            return count;
        }
    }

    /// <summary>The device served at <paramref name="hostFolder"/> was mounted for the system software: its first count
    /// begins now, and the first question takes it. Returns the count under way (null: one was already kept).</summary>
    internal static Task? Mounted(string hostFolder)
    {
        Count count = Kept(hostFolder, out bool added);
        return added ? count.Begin(CountReason.Mount) : null;
    }

    /// <summary>A file or folder at <paramref name="hostPath"/> was written, made, removed or renamed: the device that
    /// holds it is changed, and its next question counts its files again. Nothing to do while no device is counted (a
    /// game: only the system software's questions count). Takes no lock and allocates nothing.</summary>
    internal static void Changed(string hostPath)
    {
        Count[] counted = s_counted;
        for (int i = 0; i < counted.Length; i++)
        {
            if (IsUnder(hostPath, counted[i].Folder))
            {
                counted[i].MarkChanged();
            }
        }
    }

    /// <summary>context.txt's part: how each device's files were counted (how many times, and what made the last count:
    /// the mount, the first question, a change) and whether it changed since. Empty while nothing is counted.</summary>
    internal static string StateLine()
    {
        string[] states = [.. s_counts.OrderBy(entry => entry.Key, StringComparer.Ordinal).Select(entry => entry.Value.State())];
        return string.Join("; ", states);
    }

    /// <summary>Whether <paramref name="path"/> is <paramref name="folder"/> (a key, <see cref="KeyOf"/>) or inside it. The
    /// separators of the path count as one ('/' or '\\' alike, as the full path of the key would write them) and the case
    /// is compared as <see cref="Io.Vfs"/> does; compared in place, with nothing allocated.</summary>
    private static bool IsUnder(string path, string folder)
    {
        if (path.Length < folder.Length)
        {
            return false;
        }

        for (int i = 0; i < folder.Length; i++)
        {
            if (!SameChar(path[i], folder[i]))
            {
                return false;
            }
        }

        return path.Length == folder.Length || IsSeparator(path[folder.Length]) || IsSeparator(folder[^1]);
    }

    private static bool IsSeparator(char c) => c is '/' or '\\';

    private static bool SameChar(char a, char b)
    {
        if (a == b || (IsSeparator(a) && IsSeparator(b)))
        {
            return true;
        }

        return !s_caseSensitiveHost && char.ToUpperInvariant(a) == char.ToUpperInvariant(b);
    }

    /// <summary>What made a count.</summary>
    private enum CountReason
    {
        Mount,
        FirstQuestion,
        Change,
    }

    /// <summary>Whether the files under <paramref name="hostFolder"/> have a count kept (for the tests).</summary>
    internal static bool Keeps(string hostFolder) => s_counts.ContainsKey(KeyOf(hostFolder));

    /// <summary>Counts the files under <paramref name="folder"/> now. A folder that is a link is not entered.</summary>
    internal static (ulong Bytes, int Files) Measure(string folder)
    {
        ulong bytes = 0;
        int files = 0;
        if (!Directory.Exists(folder))
        {
            return (bytes, files);
        }

        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        var sizes = new FileSystemEnumerable<long>(folder, (ref FileSystemEntry entry) => entry.Length, options)
        {
            ShouldIncludePredicate = (ref FileSystemEntry entry) => !entry.IsDirectory,
        };
        foreach (long size in sizes)
        {
            bytes += ((ulong)size + DeviceCapacity.ClusterSize - 1) / DeviceCapacity.ClusterSize * DeviceCapacity.ClusterSize;
            files++;
        }

        return (bytes, files);
    }

    private sealed class Count(string folder)
    {
        /// <summary>The device's folder, its key.</summary>
        public string Folder => folder;

        /// <summary>The name in the log and the capture: the folder's own name (the whole path for a drive's root).</summary>
        private string Name => Path.GetFileName(folder) is { Length: > 0 } name ? name : folder;

        private readonly Lock _lock = new();
        private Task? _running;
        private ulong? _bytes;
        private bool _changed;
        private int _times;
        private CountReason _lastReason;

        /// <summary>Starts a count for <paramref name="reason"/> unless one runs; returns the one under way.</summary>
        public Task Begin(CountReason reason)
        {
            lock (_lock)
            {
                return BeginLocked(reason);
            }
        }

        private Task BeginLocked(CountReason reason)
        {
            if (_running == null)
            {
                _changed = false; // a change from now on is after this count began: the next question counts again
                _times++;
                _lastReason = reason;
                _running = Task.Run(Run);
            }

            return _running;
        }

        /// <summary>No lock (the hot path): a count that begins after this write sees the change on the disk.</summary>
        public void MarkChanged() => Volatile.Write(ref _changed, true);

        public string State()
        {
            lock (_lock)
            {
                string reason = _lastReason switch
                {
                    CountReason.Mount => "at the mount",
                    CountReason.FirstQuestion => "at the first question",
                    _ => "after a change",
                };
                return $"{Name}: counted {_times} time{(_times == 1 ? "" : "s")}, the last {reason}{(_running != null ? ", counting" : "")}, changed since: {(_changed ? "yes" : "no")}";
            }
        }

        /// <summary>The last count, once the one this question needs is done: the first, or the one a change began (a count
        /// that ran from before the change is waited for, then one more is made). Each wait has the same limit.</summary>
        public ulong? Latest(CountReason firstReason)
        {
            for (int round = 0; round < 2; round++)
            {
                Task? needed;
                lock (_lock)
                {
                    if (_running == null && (_bytes == null || _changed))
                    {
                        BeginLocked(_bytes == null && _times == 0 ? firstReason : CountReason.Change);
                    }

                    needed = _running;
                }

                if (needed == null)
                {
                    break;
                }

                if (FirstCountWait is { } wait)
                {
                    wait(needed);
                }
                else if (!needed.Wait(s_firstWait))
                {
                    break; // still counting: the last count until it is done
                }

                if (!Volatile.Read(ref _changed))
                {
                    break;
                }
            }

            lock (_lock)
            {
                return _bytes;
            }
        }

        private void Run()
        {
            long start = Stopwatch.GetTimestamp();
            ulong? bytes = null;
            try
            {
                (ulong counted, int files) = Measurer is { } measurer ? measurer(folder) : Measure(folder);
                bytes = counted;
                Log.Info($"storage: {Name}: has {counted >> 20} MB in {files} files (counted in {Stopwatch.GetElapsedTime(start).TotalMilliseconds:0} ms)");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"storage: {Name}: could not be counted ({e.GetType().Name})");
            }

            lock (_lock)
            {
                _bytes = bytes ?? _bytes;
                _running = null;
            }
        }
    }
}
