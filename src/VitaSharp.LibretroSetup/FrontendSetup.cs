using VitaSharp.Core.Firmware;
using VitaSharp.Core.Io;
using VitaSharp.Core.Localization;
using VitaSharp.Core.Package;
using VitaSharp.Core.RetroArch;
using VitaSharp.Core.Storage;

namespace VitaSharp.LibretroSetup;

/// <summary>How far an installation is (0 to 1) and what it says about it.</summary>
public readonly record struct SetupProgress(double Fraction, string Detail);

/// <summary>
/// Installs the core, the firmware and games into one libretro frontend. The games and the firmware go through VitaSharp's own
/// installers, into the data folder the core reads; a game enters the frontend's list, if it has one, only when its files are complete.
/// </summary>
public sealed class FrontendSetup
{
    /// <summary>The folder next to the core with FFmpeg, which plays the games' movies.</summary>
    private const string MovieFolder = "ffmpeg";

    internal const string LogFileName = "libretro-setup.log";

    private readonly SetupLog _log;
    private readonly string _fsRoot;
    private readonly RetroArchGames _games;

    public FrontendSetup(RetroArchFolders folders)
    {
        Folders = folders;
        _log = new SetupLog(Path.Combine(folders.Data, LogFileName));
        DataFolderResolution data = RetroArchGames.DataOf(folders);
        InstalledVitaSharp = data.Kind == DataFolderKind.Custom ? data.Root : null;
        _fsRoot = Path.Combine(data.Root, "fs");
        _games = new RetroArchGames(folders, _fsRoot);
        _log.Start();
        if (data.Warning.Length > 0)
        {
            _log.Write(data.Warning);
        }
    }

    public RetroArchFolders Folders { get; }

    /// <summary>A frontend of which only the cores and system folders are known: no .info file, list or pictures.</summary>
    public static RetroArchFolders Named(string root, string cores, string system)
    {
        return new RetroArchFolders(root, Path.GetFullPath(cores), null, Path.GetFullPath(system), null, null, null);
    }

    public string LogFile => _log.File;

    public bool HasCore => _games.HasCore;

    /// <summary>The data folder of an installed VitaSharp whose games the frontend plays; null when it has its own.</summary>
    public string? InstalledVitaSharp { get; }

    /// <summary>The installed firmware's version; null when there is none.</summary>
    public string? Firmware => FirmwareInfo.Read(_fsRoot)?.Display;

    /// <summary>The folder with the core to install: this program's, or the one named "core" in it; null when neither has it.</summary>
    public static string? FindCore()
    {
        return new[] { AppContext.BaseDirectory, Path.Combine(AppContext.BaseDirectory, "core") }
            .FirstOrDefault(static folder => IsCoreFolder(folder));
    }

    /// <summary>shaderc and SQLite can be inside the core: they are not asked for.</summary>
    public static bool IsCoreFolder(string folder)
    {
        return File.Exists(Path.Combine(folder, RetroArchGames.Libraries.Core)) && File.Exists(Path.Combine(folder, RetroArchGames.CoreInfoFile));
    }

    /// <summary>Where the games are, for a frontend without a list to put them in; null when it has one.</summary>
    public string? GamesFolder => Folders.Playlists == null ? Path.GetFullPath(FirmwareLayout.Applications.Host(_fsRoot)) : null;

    /// <summary>Copies the core, its libraries and the .info file to where the frontend reads them, and lists the games already there.</summary>
    public void InstallCore(string from)
    {
        Run("core", () =>
        {
            if (!IsCoreFolder(from))
            {
                throw new SetupException(Loc.Format("LibretroCoreMissing", RetroArchGames.Libraries.Core, RetroArchGames.CoreInfoFile));
            }

            // the core last: the frontend never sees one without its files
            if (Folders.Info != null)
            {
                Copy(from, RetroArchGames.CoreInfoFile, Folders.Info);
            }

            foreach (string library in new[] { RetroArchGames.Libraries.Shaderc, RetroArchGames.Libraries.Sqlite })
            {
                // a core with them inside comes without them; the ones of an older core stay in the frontend, unused
                if (File.Exists(Path.Combine(from, library)))
                {
                    Copy(from, library, Folders.Cores);
                }
            }

            string movies = Path.Combine(from, MovieFolder);
            if (Directory.Exists(movies)) // macOS has none: the system's FFmpeg is used
            {
                foreach (string file in Directory.GetFiles(movies))
                {
                    Copy(movies, Path.GetFileName(file), Path.Combine(Folders.Cores, MovieFolder));
                }
            }

            Copy(from, RetroArchGames.Libraries.Core, Folders.Cores);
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
            string done = Loc.Format("LibretroFirmwareInstalled", info.Display);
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
    /// puts the game in the frontend's list. Returns what to tell the person.</summary>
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
            : Loc.Format("LibretroInstalled", result.Content.Title)));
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
            return Loc.Format("LibretroInstalledNotListed", other.Title);
        }

        if (string.IsNullOrWhiteSpace(license))
        {
            throw new SetupException(Loc.Format("LibretroLicenseNeeded", info!.Title));
        }

        InstalledTitle title;
        try
        {
            title = PkgInstaller.Install(package, license, Ux0, _log.Write, Show, cancellationToken);
        }
        catch
        {
            // the installer removes what it wrote; a game that was there before must not stay in the list without its files
            if (Folders.Playlists != null)
            {
                _games.RemoveMissing();
            }

            throw;
        }

        return title.Type == PkgContentType.App && File.Exists(Path.Combine(title.Path, "eboot.bin"))
            ? ListGame(title.Path, title.TitleId)
            : Loc.Format("LibretroInstalled", title.Title);
    }

    /// <summary>Makes the frontend use the games, firmware and saves of an installed VitaSharp: <paramref name="folder"/> is
    /// its data folder or, for a portable one, the program's. Counts for what is opened from now on.</summary>
    public static void UseInstalledVitaSharp(RetroArchFolders folders, string folder)
    {
        string data = new[] { folder, Path.Combine(folder, DataFolder.PortableFolderName) }
            .FirstOrDefault(static candidate => Directory.Exists(Path.Combine(candidate, "fs")))
            ?? throw new SetupException(Loc.Format("LibretroNotVitaSharp", folder));
        DataFolder.WritePointer(folders.DataPointer, data);
    }

    /// <summary>Puts the games already in the data folder in the frontend's list, if it has one (those of an installed VitaSharp, with data-root.txt).</summary>
    public void ListInstalledGames()
    {
        if (Folders.Playlists != null)
        {
            Run("list", () => $"{_games.Update().Games} games");
        }
    }

    private string ListGame(string folder, string titleId)
    {
        LibraryTitle game = InstalledContent.Read(_fsRoot, FirmwareLayout.Applications, folder)
            ?? throw new InvalidDataException($"{titleId}: no eboot.bin");
        string done = Folders.Playlists != null ? Loc.Format("LibretroGameInstalled", _games.Add(game), RetroArchGames.ListName)
            : Loc.Format("LibretroGameFile", game.Title, game.Dir, "eboot.bin");
        return TitleLicense.InstallWarning(_fsRoot, folder, titleId) is { } warning ? $"{done} {warning}" : done;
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
            throw new SetupException(Loc.Format("LibretroCoreInUse", e.Message));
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
            // a SetupException says it all; what else fails needs the place
            _log.Write($"{what}: {(e is SetupException ? e.Message : e)}");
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
