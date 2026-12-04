using VitaSharp.Core.Util;

namespace VitaSharp.Core.RetroArch;

/// <summary>The package files of some folders, for the list.</summary>
/// <param name="Files">The .vpk, .zip and .pkg files.</param>
/// <param name="License">The licence for a .pkg and its content ID, or null.</param>
public sealed record PackageFolder(IReadOnlyList<string> Files, Func<string, string, byte[]?> License)
{
    /// <summary>New files read in one update: a folder may have thousands of another console's.</summary>
    internal const int NewFiles = 200;

    private static readonly string[] s_extensions = [".vpk", ".zip", ".pkg"];

    /// <summary>The packages directly in <paramref name="folders"/>; one that cannot be read has none.</summary>
    public static PackageFolder In(IEnumerable<string> folders, Func<string, string, byte[]?> license)
    {
        var options = new EnumerationOptions { IgnoreInaccessible = true };
        return new PackageFolder(folders.Where(Directory.Exists).SelectMany(folder => Directory.EnumerateFiles(Path.GetFullPath(folder), "*", options)
            .Where(static file => s_extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
            .Order(StringComparer.Ordinal)).ToList(), license);
    }

    /// <summary>The game in the file. Null when it has none, or is no package.</summary>
    internal PackagedGame? Read(string file)
    {
        try
        {
            return PackagedGame.Read(file, License);
        }
        catch (Exception failure) when (failure is not (IOException or UnauthorizedAccessException) || failure is EndOfStreamException)
        {
            Log.Debug($"game list: a {Path.GetExtension(file)} is not listed: {failure.GetType().Name}");
            return null;
        }
    }
}
