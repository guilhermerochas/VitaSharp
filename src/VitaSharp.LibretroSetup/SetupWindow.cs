using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using VitaSharp.Core.Localization;
using VitaSharp.Core.Package;
using VitaSharp.Core.RetroArch;
using VitaSharp.Desktop.Launcher;
using VitaSharp.Desktop.Launcher.Ui;

namespace VitaSharp.LibretroSetup;

/// <summary>The whole program on one small page: where the frontend is, the core, the firmware, the games. One installation at
/// a time; files can also be dropped on it.</summary>
internal sealed class SetupWindow : Window
{
    private readonly Kit _kit = new();
    private readonly RetroArchSearch _search;
    private readonly FrontendMemory _memory;
    private readonly TextBlock _message;
    private readonly Border _bar = new() { IsVisible = false };
    private readonly Button _cancel;
    private FrontendSetup? _setup;

    /// <summary>The frontend's folder, and the two the person gives when its settings cannot be read.</summary>
    private string? _frontend, _cores, _system;

    private string? _core;
    private CancellationTokenSource? _running;
    private double _shownProgress;

    /// <param name="frontend">Null: the one used last, or the first that is found.</param>
    public SetupWindow(string? frontend, string? core, RetroArchSearch search, FrontendMemory memory)
    {
        _search = search;
        _memory = memory;
        _core = core;
        _message = _kit.Wrap("", 13.5, static palette => palette.TextSoft);
        _cancel = _kit.Secondary(Strings.Cancel, null, () => _running?.Cancel(), 36);
        _cancel.IsVisible = false;
        _cancel.HorizontalAlignment = HorizontalAlignment.Left;
        Title = Loc.Get("LibretroTitle");
        Width = 640;
        MinWidth = 460;
        Height = 520;
        MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = Kit.B(static palette => palette.Background);
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DropEvent, OnDrop);
        Closing += (_, _) => _running?.Cancel();
        LauncherApp.ApplyTheme("");
        if (frontend == null && memory.Load() is { } kept)
        {
            (_frontend, _cores, _system) = kept;
        }
        else
        {
            _frontend = frontend ?? search.All().FirstOrDefault();
        }

        if (_frontend != null)
        {
            Open();
        }

        Build();
    }

    internal string Message => _message.Text ?? "";

    /// <summary>The installation started last (tests wait for it).</summary>
    internal Task Work { get; private set; } = Task.CompletedTask;

    internal void InstallCore()
    {
        if (_core is { } core)
        {
            Start(Loc.Get("LibretroCoreTitle"), (setup, _, _) =>
            {
                setup.InstallCore(core);
                return $"{Loc.Get("LibretroCoreTitle")}: {Loc.Get("LibretroCoreInstalled")}";
            });
        }
    }

    internal void InstallGame(string package, string? license)
    {
        Start(Path.GetFileName(package), (setup, progress, token) => setup.InstallGame(package, license, progress, token));
    }

    /// <summary>Opens the frontend the person chose, which the launcher then finds too when it knows it.</summary>
    internal void UseFrontend(string folder)
    {
        (_frontend, _cores, _system) = (folder, null, null);
        _memory.Forget();
        Open();
        if (_setup is { } setup)
        {
            _search.Remember(setup.Folders.Root);
        }

        Build();
    }

    /// <summary>The folders of a frontend whose settings cannot be read, one at a time.</summary>
    internal void UseFolders(string? cores, string? system)
    {
        _cores = cores ?? _cores;
        _system = system ?? _system;
        Open();
        if (_setup != null)
        {
            _memory.Save(_frontend!, _cores!, _system!);
        }

        Build();
    }

    /// <summary>Plays the games of an installed VitaSharp.</summary>
    internal void UseInstalledVitaSharp(string folder)
    {
        Start(Loc.Get("LibretroInstalledVitaSharp"), (setup, _, _) =>
        {
            FrontendSetup.UseInstalledVitaSharp(setup.Folders, folder);
            var linked = new FrontendSetup(setup.Folders);
            if (linked.HasCore)
            {
                linked.ListInstalledGames();
            }

            _setup = linked; // the window reads it again when this ends
            return linked.GamesFolder is { } games ? Loc.Format("LibretroGamesFolder", games)
                : $"{Loc.Get("LibretroInstalledVitaSharp")}: {linked.InstalledVitaSharp}";
        });
    }

    private void Build()
    {
        bool ready = _setup != null && _running == null;
        bool hasCore = _setup is { HasCore: true };
        string? firmware = _setup?.Firmware;
        bool known = _frontend == null || RetroArchFolders.IsAt(_frontend);
        Control[] folders = known ? [] :
        [
            _kit.Row("folder", Loc.Get("LibretroCores"), _cores ?? Loc.Get("LibretroCoresDetail"),
                _kit.Secondary(Loc.Get("LibretroChoose"), null, () => _ = Choose(folder => UseFolders(folder, null)), 38, enabled: _running == null)),
            _kit.Row("folder", Loc.Get("LibretroSystem"), _system ?? Loc.Get("LibretroSystemDetail"),
                _kit.Secondary(Loc.Get("LibretroChoose"), null, () => _ = Choose(folder => UseFolders(null, folder)), 38, enabled: _running == null)),
        ];
        Control rows = _kit.Group([
            _kit.Row("folder", "Frontend", _frontend ?? Loc.Get("LibretroNotFound"),
                _kit.Secondary(Loc.Get("LibretroChoose"), null, () => _ = Choose(UseFrontend), 38, enabled: _running == null)),
            .. folders,
            _kit.Row("cpu", Loc.Get("LibretroCoreTitle"), Loc.Get(hasCore ? "LibretroCoreInstalled" : "LibretroCoreNot"),
                hasCore ? _kit.Secondary(Loc.Get("LibretroInstallAgain"), null, () => _ = ChooseCore(), 38, enabled: ready)
                    : _kit.Primary(Loc.Get("LibretroInstall"), null, () => _ = ChooseCore(), 38, 0, ready)),
            _kit.Row("vita", "Firmware", firmware ?? Loc.Get("LibretroFirmwareNone"),
                _kit.Secondary(Loc.Get("LibretroInstall"), null, () => _ = ChooseFirmware(), 38, enabled: ready)),
            _kit.Row("hdd", Loc.Get("LibretroInstalledVitaSharp"), _setup?.InstalledVitaSharp ?? Loc.Get("LibretroInstalledVitaSharpNone"),
                _kit.Secondary(Loc.Get("LibretroChoose"), null, () => _ = Choose(UseInstalledVitaSharp), 38, enabled: ready)),
            _kit.Row("gamepad", Loc.Get("LibretroGames"), hasCore ? Loc.Get("LibretroGamesDetail") : Loc.Get("LibretroCoreFirst"),
                _kit.Primary(Loc.Get("LibretroInstallGame"), null, () => _ = ChooseGame(), 38, 0, ready && hasCore)),
        ]);
        // the same controls go on in the new page
        ((Panel?)_message.Parent)?.Children.Clear();
        StackPanel page = _kit.VStack(16, _kit.VStack(4, _kit.Heading(Loc.Get("LibretroTitle"), 24), _kit.Wrap(Loc.Get("LibretroSubtitle"), 13.5)),
            rows, _bar, _message, _cancel);
        page.Margin = new Thickness(24);
        Content = new ScrollViewer { Content = page };
    }

    private void Open()
    {
        _setup = null;
        Say("");
        try
        {
            if (RetroArchFolders.IsAt(_frontend!))
            {
                _setup = new FrontendSetup(RetroArchFolders.Read(_frontend!));
                _frontend = _setup.Folders.Root;
            }
            else if (_cores != null && _system != null)
            {
                _setup = new FrontendSetup(FrontendSetup.Named(_frontend!, _cores, _system));
            }
            else
            {
                Say(Loc.Format("LibretroNotKnown", _frontend!));
            }
        }
        catch (Exception e) when (e is SetupException or IOException or UnauthorizedAccessException)
        {
            Say(e.Message, failed: true);
        }
    }

    private void Say(string text, bool failed = false)
    {
        _message.Text = text;
        _message.Foreground = failed ? Kit.B(static palette => palette.Danger) : Kit.B(static palette => palette.TextSoft);
    }

    private void Start(string name, Func<FrontendSetup, Action<SetupProgress>, CancellationToken, string> work)
    {
        if (_setup is { } setup && _running == null)
        {
            Work = Install(setup, name, work);
        }
    }

    private async Task Install(FrontendSetup setup, string name, Func<FrontendSetup, Action<SetupProgress>, CancellationToken, string> work)
    {
        using var running = new CancellationTokenSource();
        _running = running;
        _shownProgress = -1;
        _cancel.IsVisible = true;
        Say(Loc.Format("LibretroWorking", name));
        Build();
        try
        {
            string done = await Task.Run(() => work(setup, Show, running.Token));
            Say(done);
        }
        catch (OperationCanceledException)
        {
            Say(Strings.InstallCancelled);
        }
        catch (Exception e)
        {
            Say($"{Loc.Format("LibretroFailed", e.Message)}\n{Loc.Format("LibretroLogAt", setup.LogFile)}", failed: true);
        }

        _running = null;
        _cancel.IsVisible = false;
        _bar.IsVisible = false;
        Build();

        void Show(SetupProgress progress)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_running != running || progress.Fraction - _shownProgress is < 0.005 and >= 0)
                {
                    return;
                }

                _shownProgress = progress.Fraction;
                _bar.IsVisible = true;
                _bar.Child = _kit.Bar(progress.Fraction, 6);
                Say($"{Loc.Format("LibretroWorking", name)}  {progress.Detail}");
            });
        }
    }

    private async Task Choose(Action<string> use)
    {
        if (await PickFolder() is { } folder)
        {
            use(folder);
        }
    }

    private async Task ChooseCore()
    {
        _core ??= await PickFolder();
        InstallCore();
        if (_core != null && !FrontendSetup.IsCoreFolder(_core))
        {
            _core = null; // the next try asks again
        }
    }

    private async Task ChooseFirmware()
    {
        if (await PickFile("PSVUPDAT.PUP", "*.PUP", "*.pup") is { } pup)
        {
            InstallFirmware(pup);
        }
    }

    private async Task ChooseGame()
    {
        if (await PickFile(Loc.Get("LibretroGames"), "*.pkg", "*.vpk", "*.zip") is { } package)
        {
            await AskAndInstall(package);
        }
    }

    private void InstallFirmware(string pup)
    {
        Start(Path.GetFileName(pup), (setup, progress, token) => setup.InstallFirmware(pup, progress, token));
    }

    private async Task AskAndInstall(string package)
    {
        string? license = null;
        try
        {
            if (FrontendSetup.NeedsLicense(package, out PkgInfo? info))
            {
                license = await PkgLicenseDialog.Ask(this, _kit, package, info);
                if (license == null)
                {
                    return;
                }
            }
        }
        catch (Exception e) when (e is InvalidDataException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            Say(Loc.Format("LibretroFailed", e.Message), failed: true);
            return;
        }

        InstallGame(package, license);
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        if (e.Data.GetFiles()?.FirstOrDefault()?.TryGetLocalPath() is not { } path || _setup == null)
        {
            return;
        }

        switch (Path.GetExtension(path).ToUpperInvariant())
        {
            case ".PUP":
                InstallFirmware(path);
                break;
            case ".PKG" or ".VPK" or ".ZIP" when _setup.HasCore:
                await AskAndInstall(path);
                break;
        }
    }

    private async Task<string?> PickFolder()
    {
        IReadOnlyList<IStorageFolder> folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = Loc.Get("LibretroChoose") });
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }

    private async Task<string?> PickFile(string name, params string[] patterns)
    {
        IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = name,
            FileTypeFilter = [new FilePickerFileType(name) { Patterns = patterns }, FilePickerFileTypes.All],
        });
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }
}
