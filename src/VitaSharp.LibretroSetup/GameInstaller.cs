using VitaSharp.Core.Localization;
using VitaSharp.Core.Package;
using VitaSharp.Core.RetroArch;

namespace VitaSharp.LibretroSetup;

/// <summary>How far an installation is (0 to 1) and what it says about it.</summary>
internal readonly record struct SetupProgress(double Fraction, string Detail);

/// <summary>
/// Unpacks games into the folder the person chose, as the memory card has them ("ux0/app/&lt;title ID&gt;/eboot.bin", with the
/// licences, updates and add-ons beside "app"): the core opens the eboot.bin there.
/// </summary>
internal sealed class GameInstaller
{
    internal const string LogFileName = "libretro-setup.log";
    private const string Executable = "eboot.bin";
    private const int LargestLicense = 1 << 16;

    private readonly string _ux0;
    private readonly SetupLog _log;

    public GameInstaller(string folder)
    {
        _ux0 = Path.Combine(Path.GetFullPath(folder), "ux0");
        _log = new SetupLog(Path.Combine(folder, LogFileName));
        _log.Start();
    }

    public string LogFile => _log.File;

    /// <summary>The folder of the last game installed, with its eboot.bin.</summary>
    public string? GameFolder { get; private set; }

    /// <summary>What a .pkg is; null for a .vpk or .zip, which needs no licence.</summary>
    public static PkgInfo? Inspect(string package)
    {
        if (Path.GetExtension(package).ToUpperInvariant() is ".VPK" or ".ZIP")
        {
            return null;
        }

        PkgInfo info = PkgInstaller.Inspect(package);
        return info.Kind is PkgKind.VitaApp or PkgKind.VitaPatch or PkgKind.VitaDlc ? info
            : throw new SetupException(Loc.Format("CoreOtherKind", info.Title, info.Description));
    }

    /// <summary>Reads the person's licence of a package: a work.bin or .rif file, or a zRIF as text or in a text file.</summary>
    public static byte[] ReadLicense(string license, PkgInfo package)
    {
        byte[] content = [];
        string text = license;
        if (File.Exists(license))
        {
            content = new FileInfo(license).Length <= LargestLicense ? File.ReadAllBytes(license) : [];
            text = System.Text.Encoding.Latin1.GetString(content);
        }

        text = string.Concat(text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (Zrif.LooksLikeZrif(text))
        {
            content = Zrif.Decode(text);
        }

        if (content.Length < 0x60)
        {
            throw new SetupException(Loc.Get("LibretroNoLicense"));
        }

        // PkgInstaller's own rule: a licence without a content ID may be any game's
        string owner = Zrif.ContentId(content);
        return owner.Length != package.ContentId.Length || owner == package.ContentId ? content
            : throw new SetupException(Loc.Format("LibretroOtherLicense", owner, package.Title));
    }

    /// <summary>Installs a .pkg with its licence, or a .vpk or .zip. Returns what to tell the person.</summary>
    /// <param name="package">The file.</param>
    /// <param name="license">The .pkg's, as <see cref="ReadLicense"/> takes it.</param>
    /// <param name="deleteOriginal">Deletes the package, and no other file, when the game is whole.</param>
    /// <param name="progress">Called from this thread.</param>
    /// <param name="cancellationToken">Stops it: what it wrote is removed, and the package stays.</param>
    public string Install(string package, string? license = null, bool deleteOriginal = false, Action<SetupProgress>? progress = null,
                          CancellationToken cancellationToken = default)
    {
        _log.Hide(license);
        _log.Write("game " + Path.GetFileName(package));
        try
        {
            PkgInfo? info = Inspect(package);
            Directory.CreateDirectory(_ux0);
            List<(string Title, string Folder)> installed = info == null
                ? VpkInstaller.Install(package, _ux0, new VpkInstallOptions { Log = _log.Write, Progress = Show }, cancellationToken)
                    .Select(static result => (result.Content.Title, result.InstallPath)).ToList()
                : [InstallPackage(package, info, license, Show, cancellationToken)];
            var lines = installed.Select(Describe).ToList();
            if (deleteOriginal && !cancellationToken.IsCancellationRequested && installed.Count > 0 && installed.All(static title => IsWhole(title.Folder)))
            {
                Delete(package, lines);
            }

            _log.Write("installed");
            return string.Join('\n', lines);
        }
        catch (Exception e)
        {
            // a SetupException says it all; what else fails needs the place
            _log.Write(e is SetupException ? e.Message : e.ToString());
            throw;
        }

        void Show(InstallProgress state)
        {
            progress?.Invoke(new SetupProgress(state.Fraction, state.Describe()));
        }
    }

    private static bool IsWhole(string folder)
    {
        return new FileInfo(Path.Combine(folder, Executable)) is { Exists: true, Length: > 0 };
    }

    private (string Title, string Folder) InstallPackage(string package, PkgInfo info, string? license, Action<InstallProgress> progress,
                                                         CancellationToken cancellationToken)
    {
        byte[] content = string.IsNullOrWhiteSpace(license) ? throw new SetupException(Loc.Format("LibretroLicenseNeeded", info.Title))
            : ReadLicense(license, info);
        InstalledTitle title = PkgInstaller.Install(package, content, _ux0, _log.Write, progress, cancellationToken);
        return (title.Title, title.Path);
    }

    /// <summary>A game has a file to open; an update or add-on is there when its game opens.</summary>
    private string Describe((string Title, string Folder) installed)
    {
        bool isGame = Path.GetFileName(Path.GetDirectoryName(installed.Folder)) == "app" && IsWhole(installed.Folder);
        if (!isGame)
        {
            return Loc.Format("LibretroInstalled", installed.Title);
        }

        GameFolder = installed.Folder;
        return Loc.Format("LibretroGameFile", installed.Title, installed.Folder, Executable);
    }

    private void Delete(string package, List<string> lines)
    {
        try
        {
            File.Delete(package);
            _log.Write("original deleted");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.Write("original not deleted: " + e.GetType().Name);
            lines.Add(Loc.Format("LibretroNotDeleted", e.Message));
        }
    }
}
