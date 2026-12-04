using VitaSharp.Core.Localization;
using VitaSharp.Core.Storage;

namespace VitaSharp.Core.RetroArch;

/// <summary>
/// The folders of a RetroArch installation, as its retroarch.cfg gives them (configuration.c). A path may start with ":"
/// (the folder of the program) or "~" (the person's folder); a setting that is not there has the default of the operating
/// system, and "default" or nothing means no folder at all.
/// </summary>
public sealed record RetroArchFolders(string Root, string Cores, string? Info, string System, string? Playlists, string? Thumbnails,
                                      string? Database)
{
    private const string ConfigName = "retroarch.cfg";

    /// <summary>The core's own data folder.</summary>
    public string Data => Path.Combine(System, "VitaSharp");

    /// <summary>The file that names another data folder for the core: that of an installed VitaSharp.</summary>
    public string DataPointer => Path.Combine(Data, DataFolder.PointerFileName);

    /// <summary>Reads the installation at <paramref name="path"/>: its folder, its program or its retroarch.cfg.</summary>
    public static RetroArchFolders Read(string path)
    {
        path = Path.GetFullPath(path);
        if (File.Exists(path))
        {
            path = Path.GetDirectoryName(path)!;
        }

        string root = Path.TrimEndingDirectorySeparator(path);
        // macOS keeps it in the config folder of the installation's data
        if (Path.GetFileName(root) == "config" && File.Exists(Path.Combine(root, ConfigName)))
        {
            root = Path.GetDirectoryName(root)!;
        }

        string config = ConfigOf(root) ?? Path.Combine(root, ConfigName);
        if (!IsAt(root))
        {
            throw new SetupException(Loc.Format("LibretroNotKnown", path));
        }

        Dictionary<string, string> settings = File.Exists(config) ? ReadSettings(File.ReadAllText(config)) : [];
        string documents = DocumentsOf(root);
        string cores = Folder(settings, "libretro_directory", root, Path.Combine(root, "cores")) ?? Path.Combine(root, "cores");
        string system = Folder(settings, "system_directory", root, Path.Combine(documents, "system"))
            ?? throw new SetupException(Loc.Get("LibretroNoSystemFolder"));
        if (settings.GetValueOrDefault("systemfiles_in_content_dir") == "true")
        {
            throw new SetupException(Loc.Get("LibretroSystemFilesInContent"));
        }

        return new RetroArchFolders(root, cores,
            // without one RetroArch reads the .info files next to the cores
            Folder(settings, "libretro_info_path", root, OperatingSystem.IsLinux() ? cores : Path.Combine(root, "info")) ?? cores,
            system,
            Folder(settings, "playlist_directory", root, Path.Combine(documents, "playlists")),
            Folder(settings, "thumbnails_directory", root, Path.Combine(root, "thumbnails")),
            Folder(settings, "content_database_path", root, Path.Combine(root, "database", "rdb")));
    }

    /// <summary>Whether <see cref="Read"/> knows the folders of what is at <paramref name="path"/>.</summary>
    public static bool IsAt(string path)
    {
        string folder = File.Exists(path) ? Path.GetDirectoryName(Path.GetFullPath(path))! : path;
        return ConfigOf(folder) != null || IsProgramFolder(folder);
    }

    /// <summary>The settings of a retroarch.cfg: one <c>name = "value"</c> per line; the first of a repeated name counts.</summary>
    internal static Dictionary<string, string> ReadSettings(string text)
    {
        var settings = new Dictionary<string, string>();
        foreach (string line in text.Split('\n'))
        {
            int equals = line.IndexOf('=');
            string name = equals > 0 ? line[..equals].Trim() : "";
            if (name.Length == 0 || name[0] == '#')
            {
                continue;
            }

            string value = line[(equals + 1)..].Trim();
            if (value.StartsWith('"'))
            {
                int end = value.IndexOf('"', 1);
                value = end > 0 ? value[1..end] : value[1..];
            }
            else
            {
                value = value.Split(' ', '\t', '#')[0];
            }

            settings.TryAdd(name, value);
        }

        return settings;
    }

    /// <summary>A path as RetroArch writes it in its files, with ":" and "~" replaced.</summary>
    internal static string Expand(string path, string root)
    {
        string? start = path[0] switch
        {
            ':' => root,
            '~' => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            _ => null,
        };
        string expanded = start == null ? path : Path.Combine(start, path[1..].TrimStart('/', '\\'));
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(expanded, root));
    }

    private static string? Folder(Dictionary<string, string> settings, string name, string root, string whenAbsent)
    {
        if (!settings.TryGetValue(name, out string? value))
        {
            return whenAbsent;
        }

        return value is "" or "default" ? null : Expand(value, root);
    }

    internal static string? ConfigOf(string root)
    {
        return new[] { Path.Combine(root, ConfigName), Path.Combine(root, "config", ConfigName) }.FirstOrDefault(File.Exists);
    }

    /// <summary>A RetroArch that was never opened has no retroarch.cfg yet.</summary>
    private static bool IsProgramFolder(string folder)
    {
        return File.Exists(Path.Combine(folder, OperatingSystem.IsWindows() ? "retroarch.exe" : "retroarch"));
    }

    /// <summary>macOS: the folders people open themselves are in the documents (platform_darwin.m).</summary>
    private static string DocumentsOf(string root)
    {
        return OperatingSystem.IsMacOS() && root == MacData()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Documents", "RetroArch")
            : root;
    }

    private static string MacData()
    {
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "RetroArch");
    }

    /// <summary>The folders RetroArch's packages use, and this program's own.</summary>
    internal static IEnumerable<string> UsualPlaces()
    {
        // this program put inside the installation
        yield return Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        if (Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)) is { } above)
        {
            yield return above;
        }

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        yield return Path.Combine(home, "Applications", "RetroArch");
        if (OperatingSystem.IsWindows())
        {
            string drive = Path.GetPathRoot(Environment.SystemDirectory)!;
            yield return Path.Combine(drive, "RetroArch-Win64");
            yield return Path.Combine(drive, "RetroArch");
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam", "steamapps", "common", "RetroArch");
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "RetroArch");
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RetroArch");
            yield break;
        }

        if (OperatingSystem.IsMacOS())
        {
            yield return MacData();
            yield break;
        }

        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "retroarch");
        yield return Path.Combine(home, ".var", "app", "org.libretro.RetroArch", "config", "retroarch");
        yield return Path.Combine(home, "snap", "retroarch", "current", ".config", "retroarch");
        yield return Path.Combine(home, ".steam", "steam", "steamapps", "common", "RetroArch");
    }
}
