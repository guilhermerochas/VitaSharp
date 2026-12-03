using VitaSharp.Core.Io;

namespace VitaSharp.Core.Package;

/// <summary>
/// Earlier versions installed an official theme in ux0:theme/&lt;content id&gt; with its licence in
/// ux0:license/theme/&lt;content id&gt;.rif. The firmware names both folders with the theme's id
/// (<see cref="FirmwareLayout.ThemeId"/>) and mounts no other: <see cref="Run"/> moves the old ones once. A theme whose
/// new folder exists stays as it is, and so do linked folders (another data folder's).
/// </summary>
public static class OfficialThemeMigration
{
    private const int ContentIdLength = 36;

    public static int Run(string fsRoot, Action<string>? log = null)
    {
        string themes = FirmwareLayout.Themes.Host(fsRoot);
        if (!Directory.Exists(themes) || new DirectoryInfo(themes).LinkTarget != null)
        {
            return 0;
        }

        int moved = 0;
        foreach (string directory in Directory.GetDirectories(themes))
        {
            string contentId = Path.GetFileName(directory);
            if (contentId.Length != ContentIdLength || new DirectoryInfo(directory).LinkTarget != null)
            {
                continue;
            }

            string id = FirmwareLayout.ThemeId(contentId);
            string destination = FirmwareLayout.Themes.Host(fsRoot, id);
            if (!FirmwareLayout.IsThemeId(id) || Directory.Exists(destination))
            {
                continue;
            }

            try
            {
                string oldLicence = FirmwareLayout.ThemeLicenses.Host(fsRoot, contentId + ".rif");
                string licence = FirmwareLayout.ThemeLicenses.Host(fsRoot, id, PkgInstaller.AccountRifName);
                if (File.Exists(oldLicence) && !File.Exists(licence))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(licence)!);
                    File.Move(oldLicence, licence);
                }

                Directory.Move(directory, destination);
                moved++;
                log?.Invoke($"theme: {FirmwareLayout.Themes.Guest(contentId)} moved to {FirmwareLayout.Themes.Guest(id)}");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                log?.Invoke($"theme: {FirmwareLayout.Themes.Guest(contentId)} not moved ({e.GetType().Name})");
            }
        }

        return moved;
    }
}
