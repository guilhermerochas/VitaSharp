namespace VitaSharp.Core.Package;

/// <summary>Where an installed theme came from, kept as one word in a file of its folder (the shell opens only the files
/// theme.xml names) and shown in the F8 capture. A link's address is never kept.</summary>
public static class ThemeOrigin
{
    public const string Folder = "folder";
    public const string Package = "pkg";
    public const string LinkedPackage = "pkg from a link";
    public const string LinkedArchive = "zip from a link";

    private const string FileName = ".vitasharp-origin";

    private static readonly string[] s_all = [Folder, Package, LinkedPackage, LinkedArchive];

    public static void Write(string themeDirectory, string origin) => File.WriteAllText(Path.Combine(themeDirectory, FileName), origin);

    /// <summary>When VitaSharp installed the theme (the host's clock), null for a theme it did not install.</summary>
    public static DateTime? InstalledAt(string themeDirectory)
    {
        string path = Path.Combine(themeDirectory, FileName);
        return File.Exists(path) ? File.GetLastWriteTime(path) : null;
    }

    /// <summary>", from &lt;origin&gt;" for the capture's lines; empty for a theme VitaSharp did not install.</summary>
    public static string Describe(string themeDirectory)
    {
        try
        {
            string path = Path.Combine(themeDirectory, FileName);
            string? origin = File.Exists(path) ? Array.Find(s_all, File.ReadAllText(path).Trim().Equals) : null;
            return origin == null ? "" : $", from {origin}";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }
}
