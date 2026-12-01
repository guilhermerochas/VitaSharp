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

        string installedPrefix = Io.FirmwareLayout.Themes.Guest() + "/";
        if (!current.StartsWith(installedPrefix, StringComparison.Ordinal))
        {
            return $"theme: built-in, folder {current}";
        }

        string contentId = current[installedPrefix.Length..].TrimEnd('/');
        bool xml = File.Exists(Io.FirmwareLayout.Themes.Host(fsRoot, contentId, "theme.xml"));
        bool licence = File.Exists(Io.FirmwareLayout.ThemeLicenses.Host(fsRoot, contentId + ".rif"));
        return $"theme: installed {contentId}, folder {current}, theme.xml {(xml ? "present" : "MISSING")}, "
            + $"licence {Io.FirmwareLayout.ThemeLicenses.Guest(contentId + ".rif")} {(licence ? "present" : "MISSING")}";
    }
}
