using System.Collections.Concurrent;
using VitaSharp.Core.Firmware;
using VitaSharp.Core.Io;
using VitaSharp.Core.Localization;
using VitaSharp.Core.Package;
using VitaSharp.Core.RetroArch;
using VitaSharp.Core.Util;

namespace VitaSharp.Libretro;

/// <summary>
/// What has to be installed before the file the player chose can run: the firmware in the frontend's system folder, and the
/// game when the file is a package. It runs on a thread of its own; retro_run shows how far it is.
/// </summary>
internal sealed class GameOpening : IDisposable
{
    /// <summary>The names Sony gives the system software and its font package.</summary>
    private const string SystemUpdate = "PSVUPDAT.PUP", FontPackage = "PSP2UPDAT.PUP";

    /// <summary>Frames a failure stays on the screen before the game is closed: a frontend that was opened with the game
    /// ends with it.</summary>
    internal const int FailureFrames = (int)(RetroMessage.WarningMilliseconds * 60 / 1000);

    private static bool s_warnedOfFirmware;

    private readonly string _ownFolder;
    private readonly InstalledPackages _packages;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentQueue<string> _warnings = new();
    private Thread? _thread;
    private volatile Status? _status;
    private volatile bool _done;
    private Status? _shown;
    private int _framesShown;
    private int _framesFailed;

    /// <param name="file">The file the frontend loads.</param>
    /// <param name="systemDirectory">The frontend's system folder.</param>
    /// <param name="ownFolder">The core's folder in it.</param>
    /// <param name="fsRoot">The folder with the Vita's partitions.</param>
    public GameOpening(string file, string systemDirectory, string ownFolder, string fsRoot)
    {
        GameFile = Path.GetFullPath(file);
        SystemDirectory = systemDirectory;
        FsRoot = fsRoot;
        _ownFolder = ownFolder;
        _packages = new InstalledPackages(ownFolder);
    }

    public string GameFile { get; }

    public string SystemDirectory { get; }

    public string FsRoot { get; }

    /// <summary>The executable to start, once it is ready.</summary>
    public string? Executable { get; private set; }

    /// <summary>It failed, and the player had the time to read why.</summary>
    public bool Failed => _framesFailed > FailureFrames;

    /// <summary>The installation's thread ended (tests).</summary>
    internal bool Done => _done;

    private string Ux0 => Path.Combine(FsRoot, "ux0");

    private bool IsPkg => Path.GetExtension(GameFile).Equals(".pkg", StringComparison.OrdinalIgnoreCase);

    /// <summary>A game card image (.vci or .psv), told by its header: installed like a package.</summary>
    private bool IsCardImage => GameCardImage.IsCardImage(GameFile);

    private bool IsPackage => IsPkg || IsCardImage || Path.GetExtension(GameFile).ToLowerInvariant() is ".vpk" or ".zip";

    private bool HasFirmware => FirmwareInfo.Read(FsRoot)?.Partitions.Contains("vs0") == true;

    /// <summary>Starts the installation. Returns whether there is nothing to install.</summary>
    public bool Start()
    {
        if (!FirmwareToInstall().Any() && (!IsPackage || IsInstalled()))
        {
            Executable ??= GameFile;
            return true;
        }

        Executable = null;
        _thread = new Thread(Install) { IsBackground = true, Name = "Installation" };
        _thread.Start();
        return false;
    }

    /// <summary>Frontend's thread, every frame: shows how far it is. Returns whether the game can start.</summary>
    public bool Update()
    {
        bool done = _done; // read before the warnings, which come before it
        while (_warnings.TryDequeue(out string? warning))
        {
            RetroMessage.Warn(warning);
        }

        if (done)
        {
            // the installation ended before a frame showed how far it was (a small package, a busy computer): the player
            // is still told what was installed, once
            if (_shown == null && _status is { } last && Executable != null)
            {
                _shown = last;
                RetroMessage.Progress(last.Text, last.Percent);
            }

            _framesFailed += Executable == null ? 1 : 0;
            return Executable != null;
        }

        if (_status is { } status && (status != _shown || ++_framesShown >= 60))
        {
            _shown = status;
            _framesShown = 0;
            RetroMessage.Progress(status.Text, status.Percent);
        }

        return false;
    }

    /// <summary>Says once that there is no firmware.</summary>
    public void WarnOfMissingFirmware()
    {
        if (!s_warnedOfFirmware && !HasFirmware)
        {
            s_warnedOfFirmware = true;
            Log.Warn($"libretro: no firmware is installed, and the system folder has no {SystemUpdate}");
            RetroMessage.Warn(Loc.Format("CoreNoFirmware", SystemUpdate));
        }
    }

    /// <summary>Stops the installation; opening the same file again starts it anew.</summary>
    public void Dispose()
    {
        _stop.Cancel();
        _thread?.Join();
        _stop.Dispose();
    }

    /// <summary>As in a new process (tests).</summary>
    internal static void ForgetWarnings()
    {
        s_warnedOfFirmware = false;
    }

    private void Install()
    {
        try
        {
            foreach (string file in FirmwareToInstall().ToList())
            {
                InstallFirmware(file);
            }

            Executable = IsPackage ? InstallPackage() : GameFile;
        }
        catch (OperationCanceledException)
        {
            Log.Info("libretro: the installation was stopped");
        }
        catch (SetupException failure)
        {
            Log.Error($"libretro: not opened: {failure.Message}");
            _warnings.Enqueue(failure.Message);
        }
        catch (Exception failure)
        {
            SayFailure(Path.GetFileName(GameFile), failure);
        }

        _done = true;
    }

    private void SayFailure(string file, Exception failure)
    {
        Log.Error($"libretro: {Path.GetExtension(file)} not installed: {failure.GetType().Name}: {SetupLog.WithoutUser(failure.Message)}");
        _warnings.Enqueue(Loc.Format("CoreInstallFailed", file, failure.Message));
    }

    private IEnumerable<string> FirmwareToInstall()
    {
        if (!HasFirmware && FirmwareFile(SystemUpdate) is { } update)
        {
            yield return update;
        }

        if (!FirmwareInfo.HasSystemFonts(FsRoot) && FirmwareFile(FontPackage) is { } fonts && !_packages.IsCurrent(FontPackage, fonts))
        {
            yield return fonts;
        }
    }

    private string? FirmwareFile(string name)
    {
        return new[] { SystemDirectory, _ownFolder }.Select(folder => Vfs.ResolveCaseInsensitive(folder, name)).FirstOrDefault(File.Exists);
    }

    /// <summary>A failure is said and the game still opens: many need no firmware.</summary>
    private void InstallFirmware(string file)
    {
        string name = Path.GetFileName(file).ToUpperInvariant();
        try
        {
            FirmwareInfo info = FirmwareInstaller.Install(file, FsRoot, new FirmwareReport(this), _stop.Token);
            _packages.Finish(name, file);
            Log.Info($"libretro: {name} installed: firmware {info.Version}");
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            SayFailure(name, failure);
        }
    }

    private Content Inspect()
    {
        if (IsCardImage)
        {
            (string titleId, string title) = VciInstaller.Identify(GameFile);
            return new Content(titleId, title, true, FirmwareLayout.Applications.OnDevice(Ux0, titleId), null);
        }

        if (!IsPkg)
        {
            IReadOnlyList<VpkContentInfo> contents = VpkInstaller.Inspect(GameFile, Ux0);
            VpkContentInfo content = contents.FirstOrDefault(static content => content.Kind == VpkContentKind.App) ?? contents[0];
            return new Content(content.TitleId, content.Title, content.Kind == VpkContentKind.App, content.DestinationPath, null);
        }

        PkgInfo package = PkgInstaller.Inspect(GameFile);
        string folder = package.Kind switch
        {
            PkgKind.VitaApp => FirmwareLayout.Applications.OnDevice(Ux0, package.TitleId),
            PkgKind.VitaPatch => FirmwareLayout.Patches.OnDevice(Ux0, package.TitleId),
            PkgKind.VitaDlc => FirmwareLayout.AddCont.OnDevice(Ux0, package.TitleId, package.ContentId[20..]),
            _ => throw new SetupException(Loc.Format("CoreOtherKind", package.Title, package.Description)),
        };
        return new Content(package.TitleId, package.Title, package.Kind == PkgKind.VitaApp, folder, package.ContentId);
    }

    /// <summary>The program of the game; an update or add-on has the one of its game.</summary>
    private string ExecutableOf(Content content)
    {
        return Path.Combine(Path.GetFullPath(FirmwareLayout.Applications.OnDevice(Ux0, content.TitleId)), "eboot.bin");
    }

    /// <summary>The file was installed before, so its game opens at once.</summary>
    private bool IsInstalled()
    {
        try
        {
            Content content = Inspect();
            Executable = IsInstalled(content) && File.Exists(ExecutableOf(content)) ? ExecutableOf(content) : null;
            return Executable != null;
        }
        catch (Exception failure)
        {
            // the installation meets it again, and says it to the player
            Log.Debug($"libretro: {failure.GetType().Name} before the installation");
            return false;
        }
    }

    private bool IsInstalled(Content content)
    {
        string key = InstalledPackages.Key(FsRoot, content.Folder);
        if (!(content.IsGame ? File.Exists(ExecutableOf(content)) : Directory.Exists(content.Folder)))
        {
            return false;
        }

        // a game another program installed (the desktop's data folder) is not installed over
        if (content.IsGame && !_packages.Knows(key))
        {
            _packages.Finish(key, GameFile);
        }

        return _packages.IsCurrent(key, GameFile);
    }

    /// <summary>Installs the package, unless it is, and returns the executable of its game.</summary>
    private string InstallPackage()
    {
        Content content = Inspect();
        if (!IsInstalled(content))
        {
            byte[]? license = LicenseOf(content);
            Log.Info($"libretro: installing {content.TitleId} from a {Path.GetExtension(GameFile)}");
            Directory.CreateDirectory(Ux0);
            DeleteLeftovers();
            string key = InstalledPackages.Key(FsRoot, content.Folder);
            _packages.Start(key, GameFile);
            Write(content, license);
            _packages.Finish(key, GameFile);
            Log.Info($"libretro: {content.TitleId} installed");
        }

        string executable = ExecutableOf(content);
        if (!File.Exists(executable))
        {
            throw new SetupException(Loc.Format("CoreGameMissing", content.Title, content.TitleId));
        }

        if (TitleLicense.InstallWarning(FsRoot, Path.GetDirectoryName(executable)!, content.TitleId) is { } warning)
        {
            Log.Warn($"libretro: {content.TitleId} has no licence");
            _warnings.Enqueue(warning);
        }

        return executable;
    }

    /// <summary>The licence a .pkg needs; null for the other packages, which have their own.</summary>
    private byte[]? LicenseOf(Content content)
    {
        if (content.PackageId == null)
        {
            return null;
        }

        if (PackageLicense.Find(GameFile, content.PackageId) is not { } found)
        {
            throw new SetupException(Loc.Format("CoreLicenseMissing", content.Title, content.PackageId));
        }

        Log.Info($"libretro: the licence of {content.TitleId} is a {found.Kind} next to the package");
        return found.License;
    }

    private void Write(Content content, byte[]? license)
    {
        if (IsCardImage)
        {
            VciInstaller.Install(GameFile, Ux0, static message => Log.Info($"libretro: {message}"), Show, _stop.Token);
        }
        else if (license == null)
        {
            VpkInstaller.Install(GameFile, Ux0, new VpkInstallOptions { Progress = Show }, _stop.Token);
        }
        else
        {
            PkgInstaller.Install(GameFile, license, Ux0, null, Show, _stop.Token);
        }

        void Show(InstallProgress progress)
        {
            Report(content.Title, progress.Fraction);
        }
    }

    /// <summary>What an installation left when the frontend was ended during it. Only in the core's own data folder: in
    /// another one it may be of a VitaSharp that is installing.</summary>
    private void DeleteLeftovers()
    {
        if (Path.GetDirectoryName(Path.GetFullPath(FsRoot)) != Path.GetFullPath(_ownFolder))
        {
            return;
        }

        foreach (string folder in new[] { VpkInstaller.TemporaryFolder, VciInstaller.TemporaryFolder })
        {
            string leftovers = Path.Combine(Ux0, folder);
            if (!Directory.Exists(leftovers))
            {
                continue;
            }

            try
            {
                Directory.Delete(leftovers, true);
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"libretro: files of an interrupted installation stay: {failure.GetType().Name}");
            }
        }
    }

    private void Report(string what, double fraction)
    {
        int percent = (int)(Math.Clamp(fraction, 0, 1) * 100);
        _status = new Status(Loc.Format("CoreInstalling", what, percent), percent);
    }

    /// <summary>What a package has: the folder it is installed in, and the game it belongs to. Only a .pkg has an ID.</summary>
    private sealed record Content(string TitleId, string Title, bool IsGame, string Folder, string? PackageId);

    private sealed record Status(string Text, int Percent);

    private sealed class FirmwareReport(GameOpening opening) : IProgress<FirmwareProgress>
    {
        public void Report(FirmwareProgress value)
        {
            opening.Report("firmware", value.Fraction);
        }
    }
}
