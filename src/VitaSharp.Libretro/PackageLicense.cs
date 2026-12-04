using VitaSharp.Core.Package;

namespace VitaSharp.Libretro;

/// <summary>The person's licence for a .pkg, found next to it: work.bin, or a .rif, .bin or text file (a zRIF) with the name
/// of the package or its content ID. One of another game is not taken.</summary>
internal static class PackageLicense
{
    private const string WorkBin = "work.bin";
    private const int LargestFile = 1 << 16;

    /// <summary>The licence's bytes and what kind of file had it; null when there is none.</summary>
    public static (byte[] License, string Kind)? Find(string package, string contentId)
    {
        string[] names = [contentId, Path.GetFileNameWithoutExtension(package)];
        foreach (string file in Directory.EnumerateFiles(Path.GetDirectoryName(Path.GetFullPath(package))!).Order(StringComparer.Ordinal))
        {
            string extension = Path.GetExtension(file).ToLowerInvariant();
            bool named = extension is ".rif" or ".bin" or ".txt" or ".zrif"
                && names.Contains(Path.GetFileNameWithoutExtension(file), StringComparer.OrdinalIgnoreCase);
            if ((named || Path.GetFileName(file).Equals(WorkBin, StringComparison.OrdinalIgnoreCase))
                && Read(file, extension, contentId) is { } license)
            {
                return license;
            }
        }

        return null;
    }

    private static (byte[] License, string Kind)? Read(string file, string extension, string contentId)
    {
        if (new FileInfo(file).Length > LargestFile)
        {
            return null;
        }

        byte[] license;
        string kind = extension + " file";
        string text = File.ReadAllText(file);
        if (Zrif.LooksLikeZrif(text))
        {
            try
            {
                license = Zrif.Decode(text);
                kind = "zRIF text";
            }
            catch (InvalidDataException)
            {
                return null;
            }
        }
        else
        {
            license = File.ReadAllBytes(file);
        }

        // PkgInstaller's own rule: a licence without a content ID may be any game's
        string content = license.Length >= 0x60 ? Zrif.ContentId(license) : "too short";
        return content == contentId || (license.Length >= 0x60 && content.Length != contentId.Length) ? (license, kind) : null;
    }
}
