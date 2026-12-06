using VitaSharp.Core.Io;
using VitaSharp.Core.Loader.Self;
using VitaSharp.Core.Localization;

namespace VitaSharp.Core.Package;

/// <summary>
/// The license of an installed PS Vita application, found where the firmware looks for it: the application's
/// sce_sys/package/work.bin (a dump) or its licenses in ux0:license/app/&lt;title id&gt; (the PSM runtime of a
/// PSM title: the PSM title's). An application whose eboot.bin is an NPDRM SELF with encrypted segments needs one; the
/// console's application manager opens it before it creates the process, and a missing file (the I/O manager's
/// 0x80010002) is its launch error 0x80800004 (FW 3.74 SceAppMgr, read in the module, study only), which the shell shows
/// in its launch-error dialog. The emulator, the launchers and the installers all ask this one place.
/// </summary>
public static class TitleLicense
{
    /// <summary>SceAppMgr's launch error for an application without its license file.</summary>
    public const int NoLicenseError = unchecked((int)0x80800004);

    /// <summary>The emulator process's exit code when the launched application's license is missing (the launcher
    /// shows <see cref="Message"/>).</summary>
    public const int ExitCode = 3;

    /// <summary>How much of eboot.bin is read to tell whether it is encrypted (its SCE header and segment info).</summary>
    private const int HeadSize = 0x10000;

    /// <summary>
    /// The license file of the application in <paramref name="appDir"/> (title <paramref name="titleId"/>; null: the
    /// folder's name), or null when it has none. A license holds the key of the one content its content ID names, so
    /// with the application's <paramref name="contentId"/> (its param.sfo CONTENT_ID) the folder's license for that
    /// content is taken: the licence folder of a PSM title (ux0:license/app/&lt;PSM id&gt;) holds its own runtime's
    /// licence and can also hold the title's, which opens nothing of the runtime (Front Wars: the title's licence,
    /// sorted first, broke the runtime's eboot.bin). When no license names the content (or no content ID is given),
    /// the first one, as before.
    /// </summary>
    public static string? FindFile(string fsRoot, string appDir, string? titleId = null, string? contentId = null)
    {
        string workBin = Vfs.ResolveCaseInsensitive(appDir, "sce_sys/package/work.bin");
        if (File.Exists(workBin))
        {
            return workBin;
        }

        string id = FirmwareLayout.PsmTitleOfOwnRuntime(fsRoot, appDir) ?? titleId ?? Path.GetFileName(Path.TrimEndingDirectorySeparator(appDir));
        string? first = null;
        foreach (string rif in FirmwareLayout.ApplicationLicenseFiles(fsRoot, id, appDir))
        {
            if (!File.Exists(rif))
            {
                continue;
            }

            if (string.IsNullOrEmpty(contentId))
            {
                return rif;
            }

            first ??= rif;
            if (string.Equals(LicenseMigration.ContentId(rif), contentId, StringComparison.Ordinal))
            {
                return rif;
            }
        }

        return first;
    }

    /// <summary>
    /// The license file a SELF of the application in <paramref name="appDir"/> is decrypted with. A licence opens only
    /// the content its content ID names, and an NPDRM SELF says in its header which content it is
    /// (<see cref="SelfDecryptor.NpdrmContentId"/>, <paramref name="selfContentId"/>): the licence that names that
    /// content is taken, from the application's licence folder or else from the folder of that content's title
    /// (ux0:license/app/&lt;content ID chars 7-15&gt;, where the firmware keeps a content's licence). A PSM title's own
    /// runtime is another application: its eboot.bin names the runtime's content, never the title that launched it
    /// (Front Wars: the licence that named the application's param.sfo content did not open the runtime's eboot.bin).
    /// With no SELF content ID or no licence naming it, <see cref="FindFile"/> with the application's CONTENT_ID
    /// (<paramref name="appContentId"/>), as before.
    /// </summary>
    public static string? FindFileForSelf(string fsRoot, string appDir, string? titleId, string? selfContentId, string? appContentId)
    {
        string workBin = Vfs.ResolveCaseInsensitive(appDir, "sce_sys/package/work.bin");
        if (File.Exists(workBin) || string.IsNullOrEmpty(selfContentId))
        {
            return FindFile(fsRoot, appDir, titleId, appContentId);
        }

        foreach (string folder in SelfLicenceFolders(fsRoot, appDir, titleId, selfContentId))
        {
            foreach (string rif in LicenceFilesIn(folder))
            {
                if (NamesContent(rif, selfContentId))
                {
                    return rif;
                }
            }
        }

        return FindFile(fsRoot, appDir, titleId, appContentId);
    }

    /// <summary>The licences <see cref="FindFileForSelf"/> looks at, with the content ID each one names (never its
    /// key), for the log and the F8 capture: "a.rif XX0000-..., b.rif (no content ID)".</summary>
    public static string Candidates(string fsRoot, string appDir, string? titleId, string? selfContentId)
    {
        var parts = new List<string>();
        foreach (string folder in SelfLicenceFolders(fsRoot, appDir, titleId, selfContentId))
        {
            foreach (string rif in LicenceFilesIn(folder))
            {
                string named = LicenseMigration.ContentId(rif);
                parts.Add($"{Path.GetFileName(rif)} in {Path.GetFileName(folder)} {(named.Length == 0 ? "(no content ID)" : named)}");
            }
        }

        return parts.Count == 0 ? "none" : string.Join(", ", parts);
    }

    /// <summary>The application's licence folder, then the one of the SELF's content title when it is another.</summary>
    private static List<string> SelfLicenceFolders(string fsRoot, string appDir, string? titleId, string? selfContentId)
    {
        string id = FirmwareLayout.PsmTitleOfOwnRuntime(fsRoot, appDir) ?? titleId ?? Path.GetFileName(Path.TrimEndingDirectorySeparator(appDir));
        var folders = new List<string> { FirmwareLayout.ApplicationLicenses.OfApplication(fsRoot, appDir, id) };
        if (ContentTitle(selfContentId) is { } contentTitle && !string.Equals(contentTitle, id, StringComparison.Ordinal))
        {
            folders.Add(FirmwareLayout.ApplicationLicenses.OfApplication(fsRoot, appDir, contentTitle));
        }

        return folders;
    }

    private static IEnumerable<string> LicenceFilesIn(string folder) =>
        Directory.Exists(folder) ? Directory.GetFiles(folder, "*.rif").Order(StringComparer.Ordinal) : [];

    /// <summary>The title ID a content ID "XXYYYY-TITLEID00_00-LABEL" belongs to (chars 7-15), or null when it has not
    /// that form.</summary>
    internal static string? ContentTitle(string? contentId)
    {
        if (contentId == null || contentId.Length < 16 || contentId[6] != '-')
        {
            return null;
        }

        string title = contentId.Substring(7, 9);
        return title.AsSpan(0, 4).IndexOfAnyExceptInRange('A', 'Z') < 0 && title.AsSpan(4).IndexOfAnyExceptInRange('0', '9') < 0 ? title : null;
    }

    /// <summary>Whether the license file <paramref name="licenseFile"/> names the content <paramref name="contentId"/>
    /// (a PS Vita licence's content ID; a work.bin is the application's own).</summary>
    public static bool NamesContent(string licenseFile, string? contentId) =>
        !string.IsNullOrEmpty(contentId) && string.Equals(LicenseMigration.ContentId(licenseFile), contentId, StringComparison.Ordinal);

    /// <summary>Whether the executable <paramref name="self"/> of the application in <paramref name="appDir"/> is
    /// encrypted (it can only be loaded with the title's license).</summary>
    public static bool NeedsLicense(string appDir, string self = "eboot.bin")
    {
        // a folder that is still a PFS image is mounted with the licence's key (Pfs.PfsApp0View)
        if (Pfs.PfsApp0View.IsImage(appDir))
        {
            return true;
        }

        string path = Vfs.ResolveCaseInsensitive(appDir, self);
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            using FileStream stream = File.OpenRead(path);
            byte[] head = new byte[(int)Math.Min(HeadSize, stream.Length)];
            stream.ReadExactly(head);
            return SelfDecryptor.RequiresKlicensee(head);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Whether the application in <paramref name="appDir"/> is encrypted and has no license installed: the
    /// console would refuse to start it (<see cref="NoLicenseError"/>).</summary>
    public static bool IsMissing(string fsRoot, string appDir, string? titleId = null) =>
        NeedsLicense(appDir) && FindFile(fsRoot, appDir, titleId) == null;

    /// <summary>The localized text for an application without its license, with the error code.</summary>
    public static string Message(string titleId) => Loc.Format("LicenseMissing", titleId, $"0x{NoLicenseError:X8}");

    /// <summary>The localized install warning for the application just installed in <paramref name="appDir"/> when it
    /// has no license; null when it can run.</summary>
    public static string? InstallWarning(string fsRoot, string appDir, string titleId) =>
        IsMissing(fsRoot, appDir, titleId) ? Loc.Format("LicenseMissingInstalled", titleId, $"0x{NoLicenseError:X8}") : null;
}
