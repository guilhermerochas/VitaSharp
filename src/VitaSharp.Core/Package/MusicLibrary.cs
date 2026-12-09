using SQLitePCL;
using System.Buffers.Binary;
using System.Globalization;
using VitaSharp.Core.Io;

namespace VitaSharp.Core.Package;

/// <summary>
/// The songs the user copied into ux0:music. The Music application lists the rows of its database
/// (ux0:mms/music/AVContent.db), which only the Content Manager's import and the system's database recovery write. The
/// recovery (FW 3.74, vs0:vsh/common/dbrecovery_plugin.suprx with meta_gen.suprx) reads every file of ux0:music and adds
/// its row. The shell asks for it, per database, with two files: "&lt;database&gt;-corrupt" and
/// ur0:shell/db/dbr.db-err, and the next start of the shell runs it.
/// <see cref="Request"/> leaves that same request. The recovery makes the database again from the files, so the
/// favourites, play counts and playlists in it are lost: it runs only when the user asks for it (the launcher). No row is
/// ever written by VitaSharp.
/// </summary>
public static class MusicLibrary
{
    /// <summary>The music database, under <see cref="FirmwareLayout.MusicDatabase"/>.</summary>
    public const string DatabaseName = "AVContent.db";

    /// <summary>What the shell adds to a database's name to mark it for the recovery.</summary>
    public const string RecoverySuffix = "-corrupt";

    /// <summary>The recovery's request, in <see cref="FirmwareLayout.ShellDatabase"/>.</summary>
    public const string RecoveryRequest = "dbr.db-err";

    /// <summary>The content of "&lt;database&gt;-corrupt": read the media files again.</summary>
    internal const uint RebuildFromFiles = 0xFEE10001;

    /// <summary>The bits the shell ORs into the request for a marked database (signature 0xCAFE in the upper half).</summary>
    internal const uint RequestMarkedDatabases = 0xCAFE0200;

    /// <summary>The folder of ux0:music the firmware keeps its own work files in.</summary>
    private const string WorkFolder = "temp";

    /// <summary>How many files of ux0:music the Music application does not list (0 when the folder cannot be read).</summary>
    public static int UnlistedCount(string fsRoot)
    {
        try
        {
            return Unlisted(fsRoot)?.Count ?? 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>The recovery was asked for and the shell has not run it yet.</summary>
    public static bool IsRequested(string fsRoot) => File.Exists(DatabasePath(fsRoot) + RecoverySuffix);

    /// <summary>The files of ux0:music the music database has no row for, or null before the system made the database.</summary>
    public static List<(string Guest, long Size)>? Unlisted(string fsRoot)
    {
        return RegisteredPaths(fsRoot) is { } registered ? Unlisted(fsRoot, FirmwareLayout.Music, registered, static _ => true) : null;
    }

    /// <summary>The files of a media folder (those <paramref name="taken"/> by the firmware) whose database has no row for
    /// them (<paramref name="registered"/>: the rows' paths).</summary>
    internal static List<(string Guest, long Size)> Unlisted(string fsRoot, FirmwareFolder folder, HashSet<string> registered, Func<FileInfo, bool> taken)
    {
        var unlisted = new List<(string Guest, long Size)>();
        var listed = new List<FileInfo>();
        string root = folder.Host(fsRoot);
        if (!Directory.Exists(root))
        {
            return unlisted;
        }

        foreach (FileInfo file in new DirectoryInfo(root).EnumerateFiles("*", SearchOption.AllDirectories).OrderBy(file => file.FullName, StringComparer.Ordinal))
        {
            string relative = Path.GetRelativePath(root, file.FullName).Replace('\\', '/');
            // the rows spell it "ux0:/music/<file>"
            string guest = $"{folder.Device}:/{folder.Folder}/{relative}";
            if (registered.Contains(guest))
            {
                listed.Add(file);
            }
            else if (taken(file) && !relative.StartsWith(WorkFolder + "/", StringComparison.OrdinalIgnoreCase))
            {
                unlisted.Add((guest, file.Length));
            }
        }

        // the import (MusicImport, VideoImport) registers the firmware's own copy of a file: the user's file is not missing then
        unlisted.RemoveAll(media => listed.Any(file => file.Length == media.Size && SameContent(file.FullName, HostPath(fsRoot, folder, media.Guest))));
        return unlisted;
    }

    /// <summary>The host file of a path <see cref="Unlisted(string)"/> gave ("ux0:/music/&lt;file&gt;").</summary>
    internal static string HostPath(string fsRoot, FirmwareFolder folder, string guest)
    {
        return folder.Host(fsRoot, guest[(folder.Device.Length + folder.Folder.Length + 3)..].Split('/'));
    }

    /// <summary>Two files of the same size start and end with the same bytes (enough for encoded sound and video).</summary>
    private static bool SameContent(string first, string second)
    {
        const int Window = 0x10000;
        using FileStream a = new(first, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using FileStream b = new(second, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        byte[] left = new byte[Window];
        byte[] right = new byte[Window];
        foreach (long offset in (ReadOnlySpan<long>)[0, Math.Max(0, a.Length - Window)])
        {
            a.Position = offset;
            b.Position = offset;
            int length = a.ReadAtLeast(left, Window, throwOnEndOfStream: false);
            if (b.ReadAtLeast(right, Window, throwOnEndOfStream: false) != length || !left.AsSpan(0, length).SequenceEqual(right.AsSpan(0, length)))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The F8 capture's line: what of ux0:music the Music application can list.</summary>
    public static string Describe(string fsRoot)
    {
        try
        {
            return Unlisted(fsRoot) switch
            {
                null => "music library: the system has not made its database yet",
                { Count: 0 } => $"music library: every file of {FirmwareLayout.Music.Guest()} is in the Music app's database",
                { } unlisted => $"music library: not in the Music app's database: {string.Join(", ", unlisted.Take(5).Select(file => Path.GetExtension(file.Guest) + " of " + file.Size.ToString(CultureInfo.InvariantCulture) + " bytes"))}"
                    + $" ({unlisted.Count} file(s))",
            };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"music library: not read ({e.GetType().Name})";
        }
    }

    internal static string RecoveryRequestPath(string fsRoot) => FirmwareLayout.ShellDatabase.Host(fsRoot, RecoveryRequest);

    /// <summary>The songs the database has (-1: it cannot be read).</summary>
    internal static int RowCount(string fsRoot) => RegisteredPaths(fsRoot)?.Count ?? -1;

    /// <summary>The database is there and cannot be read: only making it again helps.</summary>
    public static bool IsBroken(string fsRoot) => File.Exists(DatabasePath(fsRoot)) && RegisteredPaths(fsRoot) == null;

    internal static string DatabasePath(string fsRoot) => FirmwareLayout.MusicDatabase.Host(fsRoot, DatabaseName);

    /// <summary>Asks the shell to make the music database again from the files at its next start, as the shell itself
    /// does (the bits already in the request stay). The user's favourites, play counts and playlists are lost.</summary>
    public static void Request(string fsRoot)
    {
        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(word, RebuildFromFiles);
        File.WriteAllBytes(DatabasePath(fsRoot) + RecoverySuffix, word.ToArray());

        string requestPath = RecoveryRequestPath(fsRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(requestPath)!);
        byte[] current = File.Exists(requestPath) ? File.ReadAllBytes(requestPath) : [];
        uint bits = current.Length >= word.Length ? BinaryPrimitives.ReadUInt32LittleEndian(current) : 0;
        BinaryPrimitives.WriteUInt32LittleEndian(word, bits | RequestMarkedDatabases);
        File.WriteAllBytes(requestPath, word.ToArray());
    }

    private static HashSet<string>? RegisteredPaths(string fsRoot)
    {
        return RegisteredPaths(DatabasePath(fsRoot), "SELECT content_path FROM tbl_Music WHERE content_path IS NOT NULL");
    }

    /// <summary>The file paths a media database's rows have, or null when it is not there or cannot be read.</summary>
    internal static HashSet<string>? RegisteredPaths(string path, string query)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        Batteries_V2.Init();
        // read only and immutable: a running shell may hold the file open
        int result = raw.sqlite3_open_v2(new Uri(Path.GetFullPath(path)).AbsoluteUri + "?immutable=1", out sqlite3? database,
            raw.SQLITE_OPEN_READONLY | raw.SQLITE_OPEN_URI, null);
        using (database)
        {
            if (result != raw.SQLITE_OK
                || raw.sqlite3_prepare_v2(database, query, out sqlite3_stmt? statement) != raw.SQLITE_OK)
            {
                return null;
            }

            using (statement)
            {
                // the memory card's file system ignores case
                var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                int step;
                while ((step = raw.sqlite3_step(statement)) == raw.SQLITE_ROW)
                {
                    paths.Add(raw.sqlite3_column_text(statement, 0).utf8_to_string());
                }

                return step == raw.SQLITE_DONE ? paths : null;
            }
        }
    }
}
