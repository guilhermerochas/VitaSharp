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
        if (RegisteredPaths(fsRoot) is not { } registered)
        {
            return null;
        }

        var unlisted = new List<(string Guest, long Size)>();
        string root = FirmwareLayout.Music.Host(fsRoot);
        if (!Directory.Exists(root))
        {
            return unlisted;
        }

        foreach (FileInfo file in new DirectoryInfo(root).EnumerateFiles("*", SearchOption.AllDirectories).OrderBy(file => file.FullName, StringComparer.Ordinal))
        {
            string relative = Path.GetRelativePath(root, file.FullName).Replace('\\', '/');
            // the rows spell it "ux0:/music/<file>"
            string guest = $"{FirmwareLayout.Music.Device}:/{FirmwareLayout.Music.Folder}/{relative}";
            if (!relative.StartsWith(WorkFolder + "/", StringComparison.OrdinalIgnoreCase) && !registered.Contains(guest))
            {
                unlisted.Add((guest, file.Length));
            }
        }

        return unlisted;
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

    private static string DatabasePath(string fsRoot) => FirmwareLayout.MusicDatabase.Host(fsRoot, DatabaseName);

    /// <summary>Asks the shell to make the music database again from the files at its next start, as the shell itself
    /// does (the bits already in the request stay). The user's favourites, play counts and playlists are lost.</summary>
    public static void Request(string fsRoot)
    {
        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(word, RebuildFromFiles);
        File.WriteAllBytes(DatabasePath(fsRoot) + RecoverySuffix, word.ToArray());

        string requestPath = FirmwareLayout.ShellDatabase.Host(fsRoot, RecoveryRequest);
        Directory.CreateDirectory(Path.GetDirectoryName(requestPath)!);
        byte[] current = File.Exists(requestPath) ? File.ReadAllBytes(requestPath) : [];
        uint bits = current.Length >= word.Length ? BinaryPrimitives.ReadUInt32LittleEndian(current) : 0;
        BinaryPrimitives.WriteUInt32LittleEndian(word, bits | RequestMarkedDatabases);
        File.WriteAllBytes(requestPath, word.ToArray());
    }

    private static HashSet<string>? RegisteredPaths(string fsRoot)
    {
        string path = DatabasePath(fsRoot);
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
                || raw.sqlite3_prepare_v2(database, "SELECT content_path FROM tbl_Music WHERE content_path IS NOT NULL", out sqlite3_stmt? statement) != raw.SQLITE_OK)
            {
                return null;
            }

            using (statement)
            {
                // the memory card's file system ignores case
                var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                while (raw.sqlite3_step(statement) == raw.SQLITE_ROW)
                {
                    paths.Add(raw.sqlite3_column_text(statement, 0).utf8_to_string());
                }

                return paths;
            }
        }
    }
}
