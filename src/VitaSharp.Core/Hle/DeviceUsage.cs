using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Enumeration;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Hle;

/// <summary>
/// The bytes the files of an emulated storage device take. The system software works out the used space as the capacity
/// minus the free space: with the host drive's numbers, that is whatever the computer has on its disk, and the Content
/// Manager then asks for tens of gigabytes on the PC to back up a few megabytes. Counting a big library takes a moment:
/// the first answer waits for it a little, and the later ones use the last count while a new one runs. As the firmware's
/// file system keeps a device's used space, the count begins when the device is mounted (<see cref="Mounted"/>) and is
/// made again only once the device was changed (<see cref="Changed"/>: a write, a removal, a new folder, a rename), never
/// because time passed.
/// </summary>
internal static class DeviceUsage
{
    private static readonly TimeSpan s_firstWait = TimeSpan.FromSeconds(3);
    private static readonly ConcurrentDictionary<string, Count> s_counts = new(StringComparer.Ordinal);

    /// <summary>How a count measures a folder (null: <see cref="Measure"/>). Tests set one that waits for them, to stand
    /// for a big library on a slow drive.</summary>
    internal static Func<string, (ulong Bytes, int Files)>? Measurer { get; set; }

    /// <summary>How the first answer waits for the first count (null: at most 3 s, then the host drive's numbers). Tests
    /// wait for it whole: what they check must not depend on how fast the host counts.</summary>
    internal static Action<Task>? FirstCountWait { get; set; }

    /// <summary>The bytes in use under <paramref name="hostFolder"/>, each file in whole clusters; null while the first
    /// count is not done.</summary>
    public static ulong? Of(string hostFolder) => s_counts.GetOrAdd(Path.GetFullPath(hostFolder), folder => new Count(folder)).Latest(CountReason.FirstQuestion);

    /// <summary>The session ended: the next one counts its own devices (<see cref="Emulator.Dispose"/>).</summary>
    internal static void Forget() => s_counts.Clear();

    /// <summary>The device served at <paramref name="hostFolder"/> was mounted for the system software: its first count
    /// begins now, and the first question takes it. Returns the count under way (null: one was already kept).</summary>
    internal static Task? Mounted(string hostFolder)
    {
        bool added = false;
        Count count = s_counts.GetOrAdd(Path.GetFullPath(hostFolder), folder =>
        {
            added = true;
            return new Count(folder);
        });
        return added ? count.Begin(CountReason.Mount) : null;
    }

    /// <summary>A file or folder at <paramref name="hostPath"/> was written, made, removed or renamed: the device that
    /// holds it is changed, and its next question counts its files again. Nothing to do while no device is counted (a
    /// game: only the system software's questions count).</summary>
    internal static void Changed(string hostPath)
    {
        if (s_counts.IsEmpty)
        {
            return;
        }

        foreach (KeyValuePair<string, Count> entry in s_counts)
        {
            if (IsUnder(hostPath, entry.Key))
            {
                entry.Value.MarkChanged();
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

    /// <summary>Whether <paramref name="path"/> is <paramref name="folder"/> or inside it.</summary>
    private static bool IsUnder(string path, string folder)
    {
        if (!path.StartsWith(folder, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            return false;
        }

        return path.Length == folder.Length || path[folder.Length] is '/' or '\\' || Path.EndsInDirectorySeparator(folder);
    }

    /// <summary>What made a count.</summary>
    private enum CountReason
    {
        Mount,
        FirstQuestion,
        Change,
    }

    /// <summary>Whether the files under <paramref name="hostFolder"/> have a count kept (for the tests).</summary>
    internal static bool Keeps(string hostFolder) => s_counts.ContainsKey(Path.GetFullPath(hostFolder));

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

        public void MarkChanged()
        {
            lock (_lock)
            {
                _changed = true;
            }
        }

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
                return $"{Path.GetFileName(folder)}: counted {_times} time{(_times == 1 ? "" : "s")}, the last {reason}{(_running != null ? ", counting" : "")}, changed since: {(_changed ? "yes" : "no")}";
            }
        }

        public ulong? Latest(CountReason firstReason)
        {
            Task? first = null;
            lock (_lock)
            {
                if (_running == null && (_bytes == null || _changed))
                {
                    BeginLocked(_bytes == null && _times == 0 ? firstReason : CountReason.Change);
                }

                if (_bytes == null)
                {
                    first = _running;
                }
            }

            if (first != null)
            {
                if (FirstCountWait is { } wait)
                {
                    wait(first);
                }
                else
                {
                    first.Wait(s_firstWait);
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
                Log.Info($"storage: {Path.GetFileName(folder)}: has {counted >> 20} MB in {files} files (counted in {Stopwatch.GetElapsedTime(start).TotalMilliseconds:0} ms)");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"storage: {Path.GetFileName(folder)}: could not be counted ({e.GetType().Name})");
            }

            lock (_lock)
            {
                _bytes = bytes ?? _bytes;
                _running = null;
            }
        }
    }
}
