using System.Globalization;

namespace VitaSharp.Core.Firmware;

/// <summary>
/// The home screen's theme as the firmware keeps it. FW 3.74 shell.self: /CONFIG/THEME/current_theme holds the folder
/// of the applied theme ("ux0:theme/&lt;content id&gt;" for an installed one, a folder of vs0:data/internal/theme or
/// pd0:theme for the built-in ones, empty for the default); the shell mounts an installed theme with
/// sceAppMgrThemeDataMount (content ID = the folder's name) and checks its licence in ux0:license/theme.
/// </summary>
public static class SystemTheme
{
    /// <summary>The registry key of the applied theme's folder.</summary>
    public const string CurrentThemeKey = "/CONFIG/THEME/current_theme";

    /// <summary>The applied theme's folder (a guest path), "" for the default, null without a registry.</summary>
    public static string? Current(Registry? registry)
    {
        if (registry?.Get(CurrentThemeKey) is not { } value)
        {
            return registry == null ? null : "";
        }

        int end = Array.IndexOf(value, (byte)0);
        return System.Text.Encoding.UTF8.GetString(value, 0, end < 0 ? value.Length : end);
    }

    /// <summary>The F8 capture's line: the applied theme and its folder (guest paths only), and for an installed
    /// theme whether its theme.xml and licence are where the shell opens them.</summary>
    public static string CaptureLine(Registry? registry, string fsRoot)
    {
        string? current = Current(registry);
        if (current == null)
        {
            return "theme: unknown (no system registry)";
        }

        if (current.Length == 0)
        {
            return "theme: the default (" + CurrentThemeKey + " empty)";
        }

        if (current.StartsWith(Io.FirmwareLayout.CustomThemes.Guest() + "/", StringComparison.Ordinal))
        {
            string name = current[(Io.FirmwareLayout.CustomThemes.Guest().Length + 1)..].TrimEnd('/');
            bool hasXml = File.Exists(Io.FirmwareLayout.CustomThemes.Host(fsRoot, name, "theme.xml"));
            return $"theme: custom {name}, folder {current}, theme.xml {(hasXml ? "present" : "MISSING")}"
                + Package.ThemeOrigin.Describe(Io.FirmwareLayout.CustomThemes.Host(fsRoot, name))
                + Package.ThemeImage.Describe(Io.FirmwareLayout.CustomThemes.Host(fsRoot, name));
        }

        string installedPrefix = Io.FirmwareLayout.Themes.Guest() + "/";
        if (!current.StartsWith(installedPrefix, StringComparison.Ordinal))
        {
            return $"theme: built-in, folder {current}";
        }

        string contentId = current[installedPrefix.Length..].TrimEnd('/');
        bool xml = File.Exists(Io.FirmwareLayout.Themes.Host(fsRoot, contentId, "theme.xml"));
        bool licence = Io.FirmwareLayout.ThemeLicenseFiles(fsRoot, contentId).Any();
        return $"theme: installed {contentId}, folder {current}, theme.xml {(xml ? "present" : "MISSING")}, "
            + $"licence {Io.FirmwareLayout.ThemeLicenses.Guest(contentId)} {(licence ? "present" : "MISSING")}"
            + Package.ThemeOrigin.Describe(Io.FirmwareLayout.Themes.Host(fsRoot, contentId))
            + Package.ThemeImage.Describe(Io.FirmwareLayout.Themes.Host(fsRoot, contentId));
    }

    /// <summary>The F8 capture's list of the installed themes: id, official or custom, folder (a guest path), whether
    /// theme.xml is there and whether the shell's database has it (the Settings list comes from that table).</summary>
    public static IEnumerable<string> InstalledLines(string fsRoot)
    {
        HashSet<string>? registered = Package.CustomTheme.RegisteredIds(fsRoot);
        var lines = new List<string>();
        foreach ((Io.FirmwareFolder folder, string kind) in new[] { (Io.FirmwareLayout.Themes, "official"), (Io.FirmwareLayout.CustomThemes, "custom") })
        {
            string host = folder.Host(fsRoot);
            if (!Directory.Exists(host))
            {
                continue;
            }

            foreach (string directory in Directory.GetDirectories(host).Order(StringComparer.Ordinal))
            {
                string id = Path.GetFileName(directory);
                string xml = File.Exists(Path.Combine(directory, "theme.xml")) ? "present" : "MISSING";
                string inDatabase = registered == null ? "no database yet" : registered.Contains(folder.Guest(id)) ? "yes" : "NO";
                lines.Add($"installed theme: {id}, {kind}, folder {folder.Guest(id)}, theme.xml {xml}, in the shell's list: {inDatabase}{Package.ThemeOrigin.Describe(directory)}");
            }
        }

        return lines.Count > 0 ? lines : ["installed themes: none"];
    }

    /// <summary>The F8 capture's lines about the Settings list: what the shell's start did to it, each theme's
    /// installation against that start, and the rows tbl_theme has now (read by the host, whichever SQLite the shell
    /// uses).</summary>
    public static IEnumerable<string> ListLines(string fsRoot, Package.ShellDatabaseSession? session)
    {
        const string Date = "yyyy-MM-dd HH:mm:ss";
        var lines = new List<string>
        {
            session == null ? "theme list: the Vita System did not run in this session"
                : $"theme list: Vita System started {session.StartedAt.ToString(Date, CultureInfo.InvariantCulture)}, {session.StartResult}",
        };
        foreach (Io.FirmwareFolder folder in new[] { Io.FirmwareLayout.Themes, Io.FirmwareLayout.CustomThemes })
        {
            string host = folder.Host(fsRoot);
            string[] directories = Directory.Exists(host) ? Directory.GetDirectories(host) : [];
            foreach (string directory in directories.Order(StringComparer.Ordinal))
            {
                string id = folder.Guest(Path.GetFileName(directory));
                if (Package.ThemeOrigin.InstalledAt(directory) is not { } installed)
                {
                    lines.Add($"theme installed: {id}, date unknown (not installed by VitaSharp)");
                    continue;
                }

                string order = session == null ? "" : installed > session.StartedAt ? ", AFTER the Vita System started" : ", before the Vita System started";
                lines.Add($"theme installed: {id}, {installed.ToString(Date, CultureInfo.InvariantCulture)}{order}");
            }
        }

        List<string>? rows = Package.CustomTheme.RegisteredRows(fsRoot);
        if (rows is not { Count: > 0 })
        {
            lines.Add(rows == null ? "theme row: none (no app.db with a list of themes)" : "theme row: none (the list is empty)");
            return lines;
        }

        lines.AddRange(rows.Select(row => "theme row: " + row));
        return lines;
    }
}
