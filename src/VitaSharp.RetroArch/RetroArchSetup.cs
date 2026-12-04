using VitaSharp.Core.Firmware;
using VitaSharp.Core.Io;
using VitaSharp.Core.Localization;
using VitaSharp.Core.Package;
using VitaSharp.Core.Storage;

namespace VitaSharp.RetroArch;

/// <summary>How far an installation is (0 to 1) and what it says about it.</summary>
public readonly record struct SetupProgress(double Fraction, string Detail);

/// <summary>
/// Installs the core, the firmware and games into one RetroArch. The games and the firmware go through VitaSharp's own
/// installers, into the data folder the core reads; a game enters RetroArch's playlist only when its files are complete.
/// </summary>
public sealed class RetroArchSetup
{
    public const string CoreName = "vitasharp_libretro";
    private const string InfoFile = CoreName + ".info";
    private static readonly byte[] s_png = [0x89, 0x50, 0x4E, 0x47];

    private readonly SetupLog _log;
    private readonly string _fsRoot;
    private readonly Lazy<RetroArchDatabase> _database;

    public RetroArchSetup(RetroArchFolders folders)
    {
        Folders = folders;
        _database = new Lazy<RetroArchDatabase>(() => new RetroArchDatabase(folders.Database));
        string own = Path.Combine(folders.System, "VitaSharp");
        _log = new SetupLog(Path.Combine(own, SetupLog.FileName));
        // as the core chooses it (RetroCore.DataRoot)
        DataFolderResolution data = DataFolder.Resolve(new DataFolderInputs(null, null, Path.Combine(own, DataFolder.PointerFileName), own));
        _fsRoot = Path.Combine(data.Root, "fs");
        _log.Start();
        if (data.Warning.Length > 0)
        {
            _log.Write(data.Warning);
        }
    }

    public RetroArchFolders Folders { get; }

    public string LogFile => _log.File;

    public bool HasCore => File.Exists(CorePath);

    /// <summary>The installed firmware's version; null when there is none.</summary>
    public string? Firmware => FirmwareInfo.Read(_fsRoot)?.Display;

    /// <summary>The core's library and shaderc's, as this operating system names them.</summary>
    internal static (string Core, string Shaderc) Libraries =>
        OperatingSystem.IsWindows() ? (CoreName + ".dll", "shaderc_shared.dll")
        : OperatingSystem.IsMacOS() ? (CoreName + ".dylib", "libshaderc_shared.dylib")
        : (CoreName + ".so", "libshaderc_shared.so");

    private string CorePath => Path.Combine(Folders.Cores, Libraries.Core);

    /// <summary>The folder with the core to install: this program's, or the one named "core" in it; null when neither has it.</summary>
    public static string? FindCore()
    {
        return new[] { AppContext.BaseDirectory, Path.Combine(AppContext.BaseDirectory, "core") }
            .FirstOrDefault(static folder => IsCoreFolder(folder));
    }

    public static bool IsCoreFolder(string folder)
    {
        return new[] { Libraries.Core, Libraries.Shaderc, InfoFile }.All(name => File.Exists(Path.Combine(folder, name)));
    }

    /// <summary>Copies the core, shaderc and the .info file to where RetroArch reads them, and lists the games already there.</summary>
    public void InstallCore(string from)
    {
        Run("core", () =>
        {
            if (!IsCoreFolder(from))
            {
                throw new SetupException(Loc.Format("RaCoreMissing", Libraries.Core, Libraries.Shaderc, InfoFile));
            }

            // the core last: RetroArch never sees one without its files
            Copy(from, InfoFile, Folders.Info);
            Copy(from, Libraries.Shaderc, Folders.Cores);
            Copy(from, Libraries.Core, Folders.Cores);
            return true;
        });
        ListInstalledGames();
    }

    /// <summary>Installs a PSVUPDAT.PUP (the system software or its font package). Returns what to tell the person.</summary>
    public string InstallFirmware(string pup, Action<SetupProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        return Run("firmware", () =>
        {
            Directory.CreateDirectory(_fsRoot);
            FirmwareInfo info = FirmwareInstaller.Install(pup, _fsRoot, new FirmwareReport(progress), cancellationToken);
            string done = Loc.Format("RaFirmwareInstalled", info.Display);
            return info.FontPackage ? done : $"{done} {Loc.Get("FwFontsNeeded")}";
        });
    }

    /// <summary>Whether the package can only be installed with its licence.</summary>
    public static bool NeedsLicense(string package, out PkgInfo? info)
    {
        info = IsArchive(package) ? null : PkgInstaller.Inspect(package);
        return info is { NeedsLicense: true };
    }

    /// <summary>Installs a .pkg with the person's licence (a work.bin or .rif file, or a zRIF text), or a .vpk or .zip, and
    /// puts the game in RetroArch's playlist. Returns what to tell the person.</summary>
    public string InstallGame(string package, string? license = null, Action<SetupProgress>? progress = null,
                              CancellationToken cancellationToken = default)
    {
        _log.Hide(license);
        return Run("game " + Path.GetFileName(package), () =>
        {
            Directory.CreateDirectory(Ux0);
            return IsArchive(package) ? InstallArchive(package, license, progress, cancellationToken)
                : InstallPackage(package, license, progress, cancellationToken);
        });
    }

    private string Ux0 => Path.Combine(_fsRoot, "ux0");

    private static bool IsArchive(string path)
    {
        return Path.GetExtension(path).ToUpperInvariant() is ".VPK" or ".ZIP";
    }

    private string InstallArchive(string archive, string? license, Action<SetupProgress>? progress, CancellationToken cancellationToken)
    {
        IReadOnlyList<VpkInstallResult> results = VpkInstaller.Install(archive, Ux0, new VpkInstallOptions
        {
            Log = _log.Write,
            LicensePath = license,
            Progress = state => progress?.Invoke(new SetupProgress(state.Fraction, state.Describe())),
        }, cancellationToken);
        return string.Join("  ", results.Select(result => result.Content.Kind == VpkContentKind.App
            ? ListGame(result.InstallPath, result.TitleId)
            : Loc.Format("RaInstalled", result.Content.Title)));
    }

    private string InstallPackage(string package, string? license, Action<SetupProgress>? progress, CancellationToken cancellationToken)
    {
        void Show(InstallProgress state)
        {
            progress?.Invoke(new SetupProgress(state.Fraction, state.Describe()));
        }

        if (!NeedsLicense(package, out PkgInfo? info))
        {
            // PSP and PSone titles: the core opens only PS Vita programs, so they are not in the playlist
            InstalledTitle other = PkgInstaller.InstallWithoutLicense(package, Ux0, null, _log.Write, Show, cancellationToken);
            return Loc.Format("RaInstalledNotListed", other.Title);
        }

        if (string.IsNullOrWhiteSpace(license))
        {
            throw new SetupException(Loc.Format("RaLicenseNeeded", info!.Title));
        }

        InstalledTitle title;
        try
        {
            title = PkgInstaller.Install(package, license, Ux0, _log.Write, Show, cancellationToken);
        }
        catch
        {
            // the installer removes what it wrote; a game that was there before must not stay in the list without its files
            string lost = Path.Combine(FirmwareLayout.Applications.Host(_fsRoot, info!.TitleId), "eboot.bin");
            if (!File.Exists(lost))
            {
                var playlist = new RetroArchPlaylist(Folders);
                if (playlist.Remove(Path.GetFullPath(lost)))
                {
                    playlist.Save();
                }
            }

            throw;
        }

        return title.Type == PkgContentType.App && File.Exists(Path.Combine(title.Path, "eboot.bin"))
            ? ListGame(title.Path, title.TitleId)
            : Loc.Format("RaInstalled", title.Title);
    }

    /// <summary>Puts the games already in the data folder in the playlist (those of an installed VitaSharp, with data-root.txt).</summary>
    public void ListInstalledGames()
    {
        Run("list", () =>
        {
            // "gd": the applications people start; the console's own have other categories
            List<LibraryTitle> games = InstalledContent.Scan(_fsRoot)
                .Where(static title => title is { Kind: ContentKind.VitaApplication, Category: "gd" }).ToList();
            if (games.Count > 0)
            {
                var playlist = new RetroArchPlaylist(Folders);
                foreach (LibraryTitle game in games)
                {
                    List(playlist, game);
                }

                playlist.Save();
            }

            return $"{games.Count} games";
        });
    }

    private string ListGame(string folder, string titleId)
    {
        LibraryTitle game = InstalledContent.Read(_fsRoot, FirmwareLayout.Applications, folder)
            ?? throw new InvalidDataException($"{titleId}: no eboot.bin");
        var playlist = new RetroArchPlaylist(Folders);
        string name = List(playlist, game);
        playlist.Save();
        string done = Loc.Format("RaGameInstalled", name, RetroArchPlaylist.SystemName);
        return TitleLicense.InstallWarning(_fsRoot, folder, titleId) is { } warning ? $"{done} {warning}" : done;
    }

    /// <summary>Puts the game in the playlist with its icon as the box art and its start screen as the picture of the game.
    /// RetroArch's own collection has box art of nine PS Vita games (12/2026), so the pictures are the game's.</summary>
    private string List(RetroArchPlaylist playlist, LibraryTitle game)
    {
        string name = playlist.Add(Path.GetFullPath(Path.Combine(game.Dir, "eboot.bin")), game.TitleId,
            _database.Value.NameOf(game.TitleId, game.ContentId) ?? PlainName(game.Title), CorePath, CoreDisplayName());
        if (Folders.Thumbnails != null)
        {
            string thumbnails = Path.Combine(Folders.Thumbnails, RetroArchPlaylist.SystemName);
            CopyPicture(game.IconPath, Path.Combine(thumbnails, "Named_Boxarts"), name);
            CopyPicture(Path.Combine(game.Dir, "sce_sys", "pic0.png"), Path.Combine(thumbnails, "Named_Snaps"), name);
        }

        return name;
    }

    /// <summary>A picture that is already there stays: the person may have chosen it.</summary>
    private static void CopyPicture(string? picture, string folder, string name)
    {
        string thumbnail = Path.Combine(folder, ThumbnailName(name));
        if (picture != null && File.Exists(picture) && !File.Exists(thumbnail)
            && File.ReadAllBytes(picture).AsSpan().StartsWith(s_png))
        {
            Directory.CreateDirectory(folder);
            File.Copy(picture, thumbnail);
        }
    }

    /// <summary>A title without the trademark signs, which RetroArch's font may not have.</summary>
    internal static string PlainName(string title)
    {
        string spaced = title.Replace('\u2122', ' ').Replace('\u00AE', ' ');
        return string.Join(' ', spaced.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Replace(" :", ":").Replace(" ,", ",");
    }

    /// <summary>The thumbnail's file for a game's name (gfx_thumbnail_fill_content_img).</summary>
    internal static string ThumbnailName(string name)
    {
        return string.Concat(name.Select(static letter => "&*/:`\"<>?\\|".Contains(letter) ? '_' : letter)) + ".png";
    }

    private string CoreDisplayName()
    {
        string info = Path.Combine(Folders.Info, InfoFile);
        return File.Exists(info) ? RetroArchFolders.ReadSettings(File.ReadAllText(info)).GetValueOrDefault("display_name", "VitaSharp") : "VitaSharp";
    }

    /// <summary>Replaces the file in one step, so an interrupted copy leaves the old one.</summary>
    private static void Copy(string from, string name, string to)
    {
        Directory.CreateDirectory(to);
        string written = Path.Combine(to, name + ".new");
        File.Copy(Path.Combine(from, name), written, overwrite: true);
        try
        {
            File.Move(written, Path.Combine(to, name), overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            File.Delete(written);
            throw new SetupException(Loc.Format("RaCoreInUse", e.Message));
        }
    }

    private T Run<T>(string what, Func<T> work)
    {
        _log.Write(what);
        try
        {
            T result = work();
            _log.Write($"{what}: {(result as string) ?? "installed"}");
            return result;
        }
        catch (Exception e)
        {
            _log.Write($"{what}: {e}");
            throw;
        }
    }

    /// <summary>The firmware installer's progress, on its own thread (<see cref="Progress{T}"/> would post it later).</summary>
    private sealed class FirmwareReport(Action<SetupProgress>? progress) : IProgress<FirmwareProgress>
    {
        public void Report(FirmwareProgress value)
        {
            progress?.Invoke(new SetupProgress(value.Fraction, $"{value.Stage} {value.Fraction:P0}"));
        }
    }
}
