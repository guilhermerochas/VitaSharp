using System.Buffers.Binary;
using System.Globalization;
using System.Text.RegularExpressions;
using VitaSharp.Core.Util;

namespace VitaSharp.Mobile.Core.Storage;

/// <summary>
/// Takes the caches an older version left in the data folder to the internal folder (<see cref="DataLayout.CachesInternal"/>).
/// The user chose the data folder, and its "shadercache" may be another program's too: only a file with a name of ours in
/// its place and the header of its format is ours. It is copied, the copy is checked, and only then that file is removed.
/// Everything else stays (loose shaders, empty files, folders, links): a cache builds itself again, the user's files do not.
/// A file that the new place already has in another version stays too. Runs in the background of the screens' process;
/// sessions never use the old place, whether this ran or not.
/// </summary>
public static partial class CacheMigration
{
    /// <summary>What a copy leaves free: saves may be on the same storage.</summary>
    public const long ReserveBytes = 256L << 20;

    private const string NoteFileName = "caches-move.txt";

    private static readonly string[] s_folders = ["shadercache", "codecache"];

    private static readonly EnumerationOptions s_noLinks = new() { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };

    [GeneratedRegex(@"\Ashadercache/titles/[^/]+/(shaders\.pack|pipelines\.list|programs\.pack)\z")]
    private static partial Regex Pack();

    [GeneratedRegex(@"\Ashadercache/titles/[^/]+/vk_[0-9a-f]{4,8}_[0-9a-f]{4,8}(_[0-9a-f]{8})?\.cache\z")]
    private static partial Regex DriverCache();

    [GeneratedRegex(@"\Ashadercache/titles/[^/]+/astc/[0-9a-f]{16}\.astc\z")]
    private static partial Regex Texture();

    [GeneratedRegex(@"\Acodecache/[0-9a-f]{16}\.vsjc\z")]
    private static partial Regex CodeList();

    /// <summary>Moves what is ours and returns one line for the log and the F8 capture, without any path (empty: nothing
    /// was there). The line is kept for the game's process (<see cref="ReadNote"/>).</summary>
    /// <param name="layout">The app's folders.</param>
    /// <param name="freeBytes">The free bytes of a folder's storage (tests); null: asked of the system.</param>
    public static string Run(DataLayout layout, Func<string, long>? freeBytes = null)
    {
        if (!layout.CachesInternal)
        {
            return "";
        }

        freeBytes ??= static folder => (long)Math.Min(HostDisk.Of(folder).Free, long.MaxValue);
        int moved = 0;
        long movedBytes = 0;
        long oldBytes = 0;
        string stopped = "";
        try
        {
            RemovePartials(layout);
            List<FileInfo> files = OldFiles(layout);
            oldBytes = files.Sum(static file => file.Length);
            foreach (FileInfo file in files)
            {
                string place = Path.GetRelativePath(layout.Root, file.FullName);
                if (HeaderOf(place.Replace(Path.DirectorySeparatorChar, '/')) is { } header && HasHeader(file.FullName, header)
                    && Move(file, Path.Combine(layout.CacheRoot, place), header, layout, freeBytes))
                {
                    moved++;
                    movedBytes += file.Length;
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            stopped = e is NoRoomException ? e.Message : $"{e.GetType().Name} 0x{e.HResult:X8}"; // a system's message has the path
        }

        string line = Describe(moved, movedBytes, oldBytes - movedBytes, stopped);
        try
        {
            RemovePartials(layout);
            Directory.CreateDirectory(layout.CacheRoot);
            File.WriteAllText(Path.Combine(layout.CacheRoot, NoteFileName), line);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // the next start removes the partial copy; the log has the line
        }

        return line;
    }

    /// <summary>The line of the last <see cref="Run"/>, in whichever process it was.</summary>
    public static string ReadNote(DataLayout layout)
    {
        try
        {
            string path = Path.Combine(layout.CacheRoot, NoteFileName);
            return File.Exists(path) ? File.ReadAllText(path) : "";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    private static string Describe(int moved, long movedBytes, long leftBytes, string stopped)
    {
        var parts = new List<string>();
        if (moved > 0)
        {
            parts.Add($"{moved} old cache files ({Megabytes(movedBytes)} MB) moved to the internal folder");
        }

        if (leftBytes > 0)
        {
            parts.Add($"{Megabytes(leftBytes)} MB stay in the data folder's shadercache and codecache");
        }

        if (stopped.Length > 0)
        {
            parts.Add($"stopped: {stopped} (tried again at the next start)");
        }

        return string.Join("; ", parts);
    }

    private static string Megabytes(long bytes) => (bytes / 1048576.0).ToString("F1", CultureInfo.InvariantCulture);

    /// <summary>Every file in the old places, whoever wrote it. Links are not followed, the two folders included.</summary>
    private static List<FileInfo> OldFiles(DataLayout layout)
    {
        return s_folders.Select(name => new DirectoryInfo(Path.Combine(layout.Root, name)))
            .Where(static folder => folder.Exists && !folder.Attributes.HasFlag(FileAttributes.ReparsePoint))
            .SelectMany(static folder => folder.EnumerateFiles("*", s_noLinks)).ToList();
    }

    /// <summary>The first four bytes a file in <paramref name="place"/> has when it is ours; null: not a name of ours.</summary>
    private static uint? HeaderOf(string place)
    {
        return Pack().IsMatch(place) ? 0x50535356 // "VSSP", BlobPack
            : DriverCache().IsMatch(place) ? 0x43505356 // "VSPC", VulkanRenderer.Cache
            : Texture().IsMatch(place) ? 0x54415356 // "VSAT", TranscodeDiskCache
            : CodeList().IsMatch(place) ? 0x434A5356 // "VSJC", CodeCacheFile
            : null;
    }

    private static bool HasHeader(string path, uint header)
    {
        Span<byte> start = stackalloc byte[sizeof(uint)];
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 0);
        return stream.ReadAtLeast(start, start.Length, throwOnEndOfStream: false) == start.Length
            && BinaryPrimitives.ReadUInt32LittleEndian(start) == header;
    }

    /// <summary>Moves one file; false: the new place has another version of it, and the old one stays. A copy that is
    /// already there whole (the app was closed before it removed the old file) is only checked.</summary>
    private static bool Move(FileInfo file, string target, uint header, DataLayout layout, Func<string, long> freeBytes)
    {
        bool copied = File.Exists(target);
        string copy = copied ? target : Path.Combine(Partial(layout, s_folders[0]), file.Name);
        if (!copied)
        {
            long free = freeBytes(layout.InternalRoot);
            if (free - ReserveBytes < file.Length)
            {
                throw new NoRoomException($"{Megabytes(file.Length)} MB to copy, {Megabytes(free)} MB free, {Megabytes(ReserveBytes)} MB kept free");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(file.FullName, copy, overwrite: true);
        }

        if (new FileInfo(copy).Length != new FileInfo(file.FullName).Length || !HasHeader(copy, header))
        {
            return false;
        }

        if (!copied)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Move(copy, target);
        }

        File.Delete(file.FullName);
        return true;
    }

    /// <summary>The folder of a copy being made, always in the internal folder (older versions made one per cache).</summary>
    private static string Partial(DataLayout layout, string name) => Path.Combine(layout.CacheRoot, name + ".moving");

    private static void RemovePartials(DataLayout layout)
    {
        foreach (string partial in s_folders.Select(name => Partial(layout, name)).Where(Directory.Exists))
        {
            Directory.Delete(partial, recursive: true);
        }
    }

    private sealed class NoRoomException(string message) : IOException(message);
}
