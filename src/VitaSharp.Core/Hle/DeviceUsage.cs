using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Enumeration;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Hle;

/// <summary>
/// The bytes the files of an emulated storage device take. The system software works out the used space as the capacity
/// minus the free space: with the host drive's numbers, that is whatever the computer has on its disk, and the Content
/// Manager then asks for tens of gigabytes on the PC to back up a few megabytes. Counting a big library takes a moment:
/// the first answer waits for it a little, and the later ones use the last count while a new one runs.
/// </summary>
internal static class DeviceUsage
{
    private static readonly TimeSpan s_firstWait = TimeSpan.FromSeconds(3), s_fresh = TimeSpan.FromSeconds(30);
    private static readonly ConcurrentDictionary<string, Count> s_counts = new(StringComparer.Ordinal);

    /// <summary>How a count measures a folder (null: <see cref="Measure"/>). Tests set one that waits for them, to stand
    /// for a big library on a slow drive.</summary>
    internal static Func<string, (ulong Bytes, int Files)>? Measurer { get; set; }

    /// <summary>How the first answer waits for the first count (null: at most 3 s, then the host drive's numbers). Tests
    /// wait for it whole: what they check must not depend on how fast the host counts.</summary>
    internal static Action<Task>? FirstCountWait { get; set; }

    /// <summary>The bytes in use under <paramref name="hostFolder"/>, each file in whole clusters; null while the first
    /// count is not done.</summary>
    public static ulong? Of(string hostFolder) => s_counts.GetOrAdd(Path.GetFullPath(hostFolder), folder => new Count(folder)).Latest();

    /// <summary>The session ended: the next one counts its own devices (<see cref="Emulator.Dispose"/>).</summary>
    internal static void Forget() => s_counts.Clear();

    /// <summary>The device served at <paramref name="hostFolder"/> was mounted (to be filled in).</summary>
    internal static Task? Mounted(string hostFolder) => null;

    /// <summary>A file or folder at <paramref name="hostPath"/> was written (to be filled in).</summary>
    internal static void Changed(string hostPath)
    {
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
        private long _counted;

        public ulong? Latest()
        {
            Task? first = null;
            lock (_lock)
            {
                if (_running == null && (_bytes == null || Stopwatch.GetElapsedTime(_counted) > s_fresh))
                {
                    _running = Task.Run(Run);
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
                _counted = Stopwatch.GetTimestamp();
                _running = null;
            }
        }
    }
}
