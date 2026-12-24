using SQLitePCL;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using VitaSharp.Core.Io;
using VitaSharp.Core.Localization;
using VitaSharp.Core.Package.Pfs;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Package;

/// <summary>
/// A theme made by the community: a plain folder with theme.xml, images and sounds, no PFS and no licence. On a Vita it
/// lives in ux0:customtheme/&lt;name&gt; and has a row in the shell's tbl_theme (ur0:shell/db/app.db) whose id is that
/// folder. FW 3.74 shell.self mounts (and wants the licence of) the themes of ux0:theme only; any other folder it reads
/// directly. Official themes are never installed here: they come from their .pkg with the account's licence
/// (<see cref="PkgInstaller"/>) or from their folder (a dump, <see cref="OfficialThemeId"/>), which goes where the .pkg
/// puts it; they share the description (theme.xml) and the row in tbl_theme.
/// </summary>
public sealed record CustomTheme(string Title, string Provider, int ContentVersion, string? PackageImage, string? HomePreview, string? StartPreview)
{
    /// <summary>The file that describes a theme.</summary>
    public const string Description = "theme.xml";

    /// <summary>The type the firmware's livespace_db gives every row of tbl_theme.</summary>
    private const int DatabaseType = 100;

    /// <summary>How the name of every element that holds a file ends, in any case (m_imageFilePath, m_bgmFilePath, the start
    /// screen's m_filePath...): fixed by the firmware's theme format.</summary>
    private const string FileElementSuffix = "FilePath";

    internal static bool NamesAFile(XElement element) => element.Name.LocalName.EndsWith(FileElementSuffix, StringComparison.OrdinalIgnoreCase);

    /// <summary>The copy in progress, next to the installed themes; never listed.</summary>
    private const string Staging = ".installing";

    public static bool IsThemeFolder(string directory) => File.Exists(Path.Combine(directory, Description));

    /// <summary>The category of an official theme's param.sfo ("additional content").</summary>
    private const string OfficialCategory = "ac";

    private const int ContentIdLength = 36;

    /// <summary>
    /// The id the folder of an official theme is installed under (ux0:theme/&lt;id&gt;, the form SceAppMgr mounts):
    /// from the content ID of its param.sfo (category "ac"), or of its licence (sce_sys/package/work.bin) when the
    /// param.sfo cannot be read. Null for a community theme, and for a folder whose param.sfo is not a theme's.
    /// </summary>
    public static string? OfficialThemeId(string directory)
    {
        if (!IsThemeFolder(directory))
        {
            return null;
        }

        string? contentId = null;
        string sfoPath = Path.Combine(directory, "sce_sys", "param.sfo");
        if (File.Exists(sfoPath))
        {
            try
            {
                var sfo = new Sfo(File.ReadAllBytes(sfoPath));
                if (!sfo.Category.Trim().Equals(OfficialCategory, StringComparison.Ordinal))
                {
                    return null;
                }

                contentId = sfo.ContentId.Trim();
            }
            catch (Exception e) when (e is InvalidDataException or ArgumentException or IndexOutOfRangeException or IOException)
            {
                contentId = null;
            }
        }

        if (contentId is not { Length: ContentIdLength } && ReadLicence(Path.Combine(directory, "sce_sys", "package", "work.bin")) is { } licence)
        {
            contentId = Zrif.ContentId(licence);
        }

        if (contentId is not { Length: ContentIdLength })
        {
            return null;
        }

        string id = FirmwareLayout.ThemeId(contentId);
        return FirmwareLayout.IsThemeId(id) ? id : null;
    }

    /// <summary>A licence file (work.bin / .rif) big enough to hold the title key, or null.</summary>
    private static byte[]? ReadLicence(string path) => File.Exists(path) && new FileInfo(path).Length >= 0x60 ? File.ReadAllBytes(path) : null;

    /// <summary>Reads and checks the theme in <paramref name="directory"/>; <see cref="InvalidDataException"/> with a
    /// message for the user when it cannot be installed.</summary>
    public static CustomTheme Read(string directory)
    {
        if (!IsThemeFolder(directory))
        {
            throw new InvalidDataException(Loc.Get("ThemeXmlMissing"));
        }

        bool official = OfficialThemeId(directory) != null;
        if (!official && (Directory.Exists(Path.Combine(directory, "sce_pfs")) || Directory.Exists(Path.Combine(directory, "sce_sys", "package"))))
        {
            throw new InvalidDataException(Loc.Get("ThemeIsOfficial"));
        }

        foreach (FileSystemInfo entry in new DirectoryInfo(directory).EnumerateFileSystemInfos("*", AllEntries(recurse: false)))
        {
            RejectLinks(entry);
        }

        // the theme.xml of an official theme still in its PFS image is read once it is decrypted (InstallOfficial)
        if (official && PfsDecryptor.HasPfs(directory))
        {
            return new CustomTheme(Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory))), "", 100, null, null, null);
        }

        return Describe(directory);
    }

    /// <summary>What theme.xml says of the theme in <paramref name="directory"/>, custom or official.</summary>
    private static CustomTheme Describe(string directory)
    {
        XElement root;
        try
        {
            using var reader = XmlReader.Create(Path.Combine(directory, Description),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            root = XDocument.Load(reader).Root!;
        }
        catch (XmlException e)
        {
            throw new InvalidDataException(Loc.Format("ThemeXmlInvalid", e.Message), e);
        }

        if (root.Name.LocalName != "theme")
        {
            throw new InvalidDataException(Loc.Format("ThemeXmlInvalid", Loc.Get("ThemeXmlNotATheme")));
        }

        foreach (XElement element in root.Descendants())
        {
            if (NamesAFile(element) && !StaysInside(element.Value.Trim()))
            {
                throw new InvalidDataException(Loc.Format("ThemePathOutside", element.Value.Trim()));
            }
        }

        XElement? information = root.Element("InfomationProperty");
        return new CustomTheme(
            Text(information?.Element("m_title")?.Element("m_default")) ?? Path.GetFileName(Path.TrimEndingDirectorySeparator(directory)),
            Text(information?.Element("m_provider")?.Element("m_default")) ?? "",
            Version(Text(information?.Element("m_contentVer"))),
            Text(information?.Element("m_packageImageFilePath")),
            Text(information?.Element("m_homePreviewFilePath")),
            Text(information?.Element("m_startPreviewFilePath")));
    }

    /// <summary>Where the theme in <paramref name="source"/> is installed: its folder's name, in characters every host
    /// and the firmware accept.</summary>
    public static string Destination(string source, string fsRoot)
    {
        if (OfficialThemeId(source) is { } id)
        {
            return FirmwareLayout.Themes.Host(fsRoot, id);
        }

        string folder = Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(source)));
        return FirmwareLayout.CustomThemes.Host(fsRoot, SafeName(folder));
    }

    /// <summary><paramref name="folder"/> in characters every host and the firmware accept.</summary>
    public static string SafeName(string folder)
    {
        var name = new StringBuilder();
        foreach (char c in folder.Length > 64 ? folder[..64] : folder)
        {
            name.Append(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_');
        }

        return name.Length > 0 ? name.ToString() : "theme";
    }

    /// <summary>Copies the theme in <paramref name="source"/> to ux0:customtheme, over an older copy of it, and
    /// lists it (<see cref="Register"/>).</summary>
    public static CustomTheme Install(string source, string fsRoot, CancellationToken cancellationToken = default, string origin = ThemeOrigin.Folder)
    {
        CustomTheme theme = Read(source);
        if (OfficialThemeId(source) is { } id)
        {
            CustomTheme installed = InstallOfficial(source, fsRoot, id, cancellationToken, origin);
            string licence = FirmwareLayout.ThemeLicenseFiles(fsRoot, id).Any() ? "licence in" : "NO licence yet in";
            Log.Info($"theme: installed official \"{installed.Title}\" in {FirmwareLayout.Themes.Guest(id)}, {licence} "
                + $"{FirmwareLayout.ThemeLicenses.Guest(id)}, from {origin}");
            Register(fsRoot, Destination(source, fsRoot), null);
            return installed;
        }

        string destination = Destination(source, fsRoot);
        string guest = FirmwareLayout.CustomThemes.Guest(Path.GetFileName(destination));
        if (Path.GetFullPath(source).TrimEnd('\\', '/').Equals(Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase))
        {
            Log.Info($"theme: installed custom \"{theme.Title}\" in {guest} (already there), from {origin}");
            Register(fsRoot, destination, null);
            return theme;
        }

        // everything is copied first: a failure leaves the older copy as it was
        string staging = Path.Combine(FirmwareLayout.CustomThemes.Host(fsRoot), Staging);
        try
        {
            DeleteFolder(staging);
            Copy(new DirectoryInfo(source), staging, cancellationToken);
            ThemeOrigin.Write(staging, origin);
            DeleteFolder(destination);
            Directory.Move(staging, destination);
        }
        finally
        {
            DeleteFolder(staging);
        }

        Log.Info($"theme: installed custom \"{theme.Title}\" in {guest}, from {origin}");
        Register(fsRoot, destination, null);
        return theme;
    }

    /// <summary>
    /// The end of an installation: the theme's row goes to tbl_theme at once, as FW 3.74 shell.self writes it when it
    /// installs one. Only while no Vita System runs on this data folder, in this process or another
    /// (<see cref="ShellDatabaseClaim"/>), and once the shell made its database; otherwise the list gets it when that
    /// system ends or when the shell next starts. The theme is installed either way.
    /// </summary>
    internal static void Register(string fsRoot, string directory, Action<string>? log)
    {
        log ??= Log.Info;
        if (!File.Exists(DatabasePath(fsRoot)))
        {
            log("theme: installed, not listed yet (no app.db: the Vita System did not run)");
            return;
        }

        using var claim = ShellDatabaseClaim.TryTake(fsRoot);
        if (claim == null)
        {
            log("theme: installed, not listed yet (the Vita System is running)");
            return;
        }

        try
        {
            Sync(fsRoot, log, GuestId(fsRoot, directory));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            log($"theme: installed, not listed yet ({e.GetType().Name})");
        }
    }

    /// <summary>Whether the Settings list has the theme installed in <paramref name="directory"/>; if not, it shows up
    /// after the Vita System is started again.</summary>
    public static bool IsListed(string fsRoot, string directory) =>
        GuestId(fsRoot, directory) is { } id && RegisteredIds(fsRoot)?.Contains(id) == true;

    /// <summary>The id of tbl_theme for an installed theme's folder, null for another folder.</summary>
    private static string? GuestId(string fsRoot, string directory)
    {
        string full = Path.GetFullPath(Path.TrimEndingDirectorySeparator(directory));
        string name = Path.GetFileName(full);
        foreach (FirmwareFolder themes in new[] { FirmwareLayout.Themes, FirmwareLayout.CustomThemes })
        {
            if (Path.GetFullPath(themes.Host(fsRoot, name)).Equals(full, StringComparison.OrdinalIgnoreCase))
            {
                return themes.Guest(name);
            }
        }

        return null;
    }

    /// <summary>
    /// Copies the folder of an official theme where its .pkg puts it (<see cref="PkgInstaller"/>): the files in
    /// ux0:theme/&lt;id&gt;, decrypted with the licence when they are a PFS image, and its work.bin as the licence in
    /// ux0:license/theme/&lt;id&gt;/ under the name SceNpDrm opens. An encrypted folder with no licence (in it or
    /// installed) cannot be decrypted and is refused.
    /// </summary>
    private static CustomTheme InstallOfficial(string source, string fsRoot, string id, CancellationToken cancellationToken, string origin)
    {
        string destination = FirmwareLayout.Themes.Host(fsRoot, id);
        if (Path.GetFullPath(source).TrimEnd('\\', '/').Equals(Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase))
        {
            return Describe(source);
        }

        // everything is copied and decrypted first: a failure leaves the older copy as it was
        string staging = Path.Combine(FirmwareLayout.Themes.Host(fsRoot), Staging);
        try
        {
            DeleteFolder(staging);
            Copy(new DirectoryInfo(source), staging, cancellationToken);
            byte[]? workBin = ReadLicence(Path.Combine(staging, "sce_sys", "package", "work.bin"));
            byte[]? licence = workBin ?? FirmwareLayout.ThemeLicenseFiles(fsRoot, id).Select(ReadLicence).FirstOrDefault(l => l != null);
            if (PfsDecryptor.HasPfs(staging))
            {
                if (licence == null)
                {
                    throw new InvalidDataException(Loc.Get("ThemeIsOfficial"));
                }

                new PfsDecryptor(staging, licence.AsSpan(0x50, 16).ToArray()).DecryptInPlace();
            }

            CustomTheme theme = Describe(staging);
            ThemeOrigin.Write(staging, origin);
            if (workBin != null)
            {
                string licencePath = FirmwareLayout.ThemeLicenses.Host(fsRoot, id, PkgInstaller.AccountRifName);
                Directory.CreateDirectory(Path.GetDirectoryName(licencePath)!);
                File.WriteAllBytes(licencePath, workBin);
            }

            DeleteFolder(destination);
            Directory.Move(staging, destination);
            return theme;
        }
        finally
        {
            DeleteFolder(staging);
        }
    }

    /// <summary>
    /// Brings tbl_theme in line with ux0:customtheme, as the Vita's theme homebrews do, and with the official themes of
    /// ux0:theme, whose row FW 3.74 shell.self writes when it installs one: a row for each theme that has none, and no row
    /// for a folder that is gone. The caller holds the <see cref="ShellDatabaseClaim"/> (two writers at once would damage
    /// the file). Before the shell's first run there is no database: the next start registers.
    /// <paramref name="renewed"/>: the id of a theme just installed, whose row is written again if it has one.
    /// </summary>
    public static int Sync(string fsRoot, Action<string>? log = null, string? renewed = null)
    {
        OfficialThemeMigration.Run(fsRoot, log);
        if (RegisteredIds(fsRoot) is not { } registered)
        {
            log?.Invoke("theme: no app.db with a list of themes yet, nothing listed");
            return 0;
        }

        var missing = new List<(string Id, CustomTheme Theme, long Size)>();
        var gone = new List<string>();
        foreach (FirmwareFolder themes in new[] { FirmwareLayout.Themes, FirmwareLayout.CustomThemes })
        {
            string root = themes.Host(fsRoot);
            foreach (string directory in Directory.Exists(root) ? Directory.GetDirectories(root) : [])
            {
                string name = Path.GetFileName(directory);
                string id = themes.Guest(name);
                if ((registered.Contains(id) && id != renewed) || name == Staging)
                {
                    continue;
                }

                if (themes == FirmwareLayout.Themes && !FirmwareLayout.ThemeLicenseFiles(fsRoot, name).Any())
                {
                    log?.Invoke($"theme: {id} skipped (no licence in {FirmwareLayout.ThemeLicenses.Guest(name)})");
                    continue;
                }

                try
                {
                    CustomTheme theme = themes == FirmwareLayout.Themes ? Describe(directory) : Read(directory);
                    missing.Add((id, theme, new DirectoryInfo(directory).EnumerateFiles("*", AllEntries(recurse: true)).Sum(file => file.Length)));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    log?.Invoke($"theme: {id} skipped ({e.GetType().Name})");
                }
            }

            string prefix = themes.Guest() + "/";
            gone.AddRange(registered.Where(id => id.StartsWith(prefix, StringComparison.Ordinal) && !Directory.Exists(themes.Host(fsRoot, id[prefix.Length..].TrimEnd('/')))));
        }

        if (missing.Count + gone.Count == 0)
        {
            return 0;
        }

        int result = raw.sqlite3_open_v2(DatabasePath(fsRoot), out sqlite3? database, raw.SQLITE_OPEN_READWRITE, null);
        using (database)
        {
            if (result != raw.SQLITE_OK)
            {
                log?.Invoke($"custom theme: the shell's database cannot be written (sqlite {result})");
                return 0;
            }

            int changed = 0;
            foreach (string id in gone)
            {
                changed += Execute(database, "DELETE FROM tbl_theme WHERE id=?", [id], log);
            }

            foreach ((string id, CustomTheme theme, long size) in missing)
            {
                changed += Insert(database, id, theme, size, log);
                log?.Invoke($"theme: {id} registered");
            }

            return changed;
        }
    }

    /// <summary>The ids of tbl_theme, null without the shell's database (or its table).</summary>
    public static HashSet<string>? RegisteredIds(string fsRoot)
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
            if (result != raw.SQLITE_OK || raw.sqlite3_prepare_v2(database, "SELECT id FROM tbl_theme", out sqlite3_stmt? statement) != raw.SQLITE_OK)
            {
                return null;
            }

            using (statement)
            {
                var ids = new HashSet<string>(StringComparer.Ordinal);
                while (raw.sqlite3_step(statement) == raw.SQLITE_ROW)
                {
                    ids.Add(raw.sqlite3_column_text(statement, 0).utf8_to_string());
                }

                return ids;
            }
        }
    }

    /// <summary>The rows of tbl_theme as the F8 capture shows them, null without the shell's database (or its table).</summary>
    public static List<string>? RegisteredRows(string fsRoot)
    {
        const string Query = "SELECT id,titleDefault,type,contentVer,size,packageImageFilePath,homePreviewFilePath,startPreviewFilePath FROM tbl_theme ORDER BY id";
        string path = DatabasePath(fsRoot);
        if (!File.Exists(path))
        {
            return null;
        }

        Batteries_V2.Init();
        int result = raw.sqlite3_open_v2(new Uri(Path.GetFullPath(path)).AbsoluteUri + "?immutable=1", out sqlite3? database,
            raw.SQLITE_OPEN_READONLY | raw.SQLITE_OPEN_URI, null);
        using (database)
        {
            if (result != raw.SQLITE_OK || raw.sqlite3_prepare_v2(database, Query, out sqlite3_stmt? statement) != raw.SQLITE_OK)
            {
                return null;
            }

            using (statement)
            {
                var rows = new List<string>();
                while (raw.sqlite3_step(statement) == raw.SQLITE_ROW)
                {
                    string title = Encoding.Unicode.GetString(raw.sqlite3_column_blob(statement, 1)).TrimEnd('\0');
                    rows.Add($"{Column(statement, 0)}, title \"{title}\", type {Column(statement, 2)}, version {Column(statement, 3)}, size {Column(statement, 4)}, "
                        + $"package image {Column(statement, 5)}, home preview {Column(statement, 6)}, start preview {Column(statement, 7)}");
                }

                return rows;
            }
        }
    }

    private static string Column(sqlite3_stmt statement, int index) =>
        raw.sqlite3_column_type(statement, index) == raw.SQLITE_NULL ? "none" : raw.sqlite3_column_text(statement, index).utf8_to_string();

    private static string DatabasePath(string fsRoot) => FirmwareLayout.ShellDatabase.Host(fsRoot, FirmwareLayout.ShellAppDatabase);

    /// <summary>The row the firmware's livespace_db writes: titles and providers are UTF-16 blobs, one per language.</summary>
    private static int Insert(sqlite3 database, string id, CustomTheme theme, long size, Action<string>? log)
    {
        const int Languages = 20;
        var columns = new List<string> { "id", "packageImageFilePath", "homePreviewFilePath", "startPreviewFilePath", "contentVer", "size", "type", "titleDefault", "providerDefault" };
        byte[] title = Encoding.Unicode.GetBytes(theme.Title);
        byte[] provider = Encoding.Unicode.GetBytes(theme.Provider);
        var values = new List<object?> { id, theme.PackageImage, theme.HomePreview, theme.StartPreview, (long)theme.ContentVersion, size, (long)DatabaseType, title, provider };
        for (int language = 0; language < Languages; language++)
        {
            columns.Add($"title{language}");
            values.Add(title);
            columns.Add($"provider{language}");
            values.Add(provider);
        }

        string marks = string.Join(',', columns.Select(_ => "?"));
        return Execute(database, $"REPLACE INTO tbl_theme({string.Join(',', columns)}) VALUES({marks})", values, log);
    }

    private static int Execute(sqlite3 database, string sql, IReadOnlyList<object?> values, Action<string>? log)
    {
        int result = raw.sqlite3_prepare_v2(database, sql, out sqlite3_stmt? statement);
        using (statement)
        {
            if (result == raw.SQLITE_OK)
            {
                for (int i = 0; i < values.Count; i++)
                {
                    _ = values[i] switch
                    {
                        string text => raw.sqlite3_bind_text(statement, i + 1, text),
                        long number => raw.sqlite3_bind_int64(statement, i + 1, number),
                        byte[] blob => raw.sqlite3_bind_blob(statement, i + 1, blob),
                        _ => raw.sqlite3_bind_null(statement, i + 1),
                    };
                }

                result = raw.sqlite3_step(statement);
            }

            if (result == raw.SQLITE_DONE)
            {
                return 1;
            }

            log?.Invoke($"custom theme: the shell's database refused the change (sqlite {result})");
            return 0;
        }
    }

    /// <summary>Every file and folder: the hidden ones too, links as themselves.</summary>
    private static EnumerationOptions AllEntries(bool recurse) => new() { AttributesToSkip = 0, RecurseSubdirectories = recurse, IgnoreInaccessible = false };

    private static void RejectLinks(FileSystemInfo entry)
    {
        if (entry.LinkTarget != null)
        {
            throw new InvalidDataException(Loc.Format("ThemeHasLink", entry.Name));
        }

        if (entry is DirectoryInfo directory)
        {
            foreach (FileSystemInfo inner in directory.EnumerateFileSystemInfos("*", AllEntries(recurse: false)))
            {
                RejectLinks(inner);
            }
        }
    }

    /// <summary>A path of theme.xml stays in the theme's folder: relative, no device, no "..".</summary>
    internal static bool StaysInside(string path) =>
        !path.StartsWith('/') && !path.StartsWith('\\') && !path.Contains(':') && !path.Split('/', '\\').Contains("..");

    private static string? Text(XElement? element) => element?.Value.Trim() is { Length: > 0 } text ? text : null;

    /// <summary>"01.20" is 120, as the shell stores it.</summary>
    private static int Version(string? text)
    {
        string[] parts = (text ?? "").Split('.');
        return parts.Length == 2 && int.TryParse(parts[0], out int major) && int.TryParse(parts[1], out int minor) ? (major * 100) + minor : 100;
    }

    private static void Copy(DirectoryInfo source, string destination, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(destination);
        foreach (FileInfo file in source.EnumerateFiles())
        {
            cancellationToken.ThrowIfCancellationRequested();
            file.CopyTo(Path.Combine(destination, file.Name), true);
        }

        foreach (DirectoryInfo directory in source.EnumerateDirectories())
        {
            Copy(directory, Path.Combine(destination, directory.Name), cancellationToken);
        }
    }

    private static void DeleteFolder(string directory)
    {
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, true);
        }
    }
}
