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

namespace VitaSharp.RetroArch;

/// <summary>The whole program on one small page: where RetroArch is, the core, the firmware, the games. One installation at
/// a time; files can also be dropped on it.</summary>
internal sealed class SetupWindow : Window
{
    private readonly Kit _kit = new();
    private readonly RetroArchSearch _search;
    private readonly TextBlock _message;
    private readonly Border _bar = new() { IsVisible = false };
    private readonly Button _cancel;
    private RetroArchSetup? _setup;
    private string? _core;
    private CancellationTokenSource? _running;
    private double _shownProgress;

    public SetupWindow(string? retroArch, string? core, RetroArchSearch search)
    {
        _search = search;
        _core = core;
        _message = _kit.Wrap("", 13.5, static palette => palette.TextSoft);
        _cancel = _kit.Secondary(Strings.Cancel, null, () => _running?.Cancel(), 36);
        _cancel.IsVisible = false;
        _cancel.HorizontalAlignment = HorizontalAlignment.Left;
        Title = Loc.Get("RaTitle");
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
        if (retroArch != null)
        {
            Open(retroArch);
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
            Start(Loc.Get("RaCoreTitle"), (setup, _, _) =>
            {
                setup.InstallCore(core);
                return $"{Loc.Get("RaCoreTitle")}: {Loc.Get("RaCoreInstalled")}";
            });
        }
    }

    internal void InstallGame(string package, string? license)
    {
        Start(Path.GetFileName(package), (setup, progress, token) => setup.InstallGame(package, license, progress, token));
    }

    /// <summary>Opens the RetroArch the person chose, which the launcher then finds too.</summary>
    internal void UseRetroArch(string folder)
    {
        Open(folder);
        if (_setup is { } setup)
        {
            _search.Remember(setup.Folders.Root);
        }

        Build();
    }

    /// <summary>Plays the games of an installed VitaSharp.</summary>
    internal void UseInstalledVitaSharp(string folder)
    {
        Start(Loc.Get("RaInstalledVitaSharp"), (setup, _, _) =>
        {
            RetroArchSetup.UseInstalledVitaSharp(setup.Folders, folder);
            var linked = new RetroArchSetup(setup.Folders);
            if (linked.HasCore)
            {
                linked.ListInstalledGames();
            }

            _setup = linked; // the window reads it again when this ends
            return $"{Loc.Get("RaInstalledVitaSharp")}: {linked.InstalledVitaSharp}";
        });
    }

    private void Build()
    {
        bool ready = _setup != null && _running == null;
        bool hasCore = _setup is { HasCore: true };
        string? firmware = _setup?.Firmware;
        Control rows = _kit.Group(
            _kit.Row("folder", "RetroArch", _setup?.Folders.Root ?? Loc.Get("RaNotFound"),
                _kit.Secondary(Loc.Get("RaChoose"), null, () => _ = ChooseRetroArch(), 38, enabled: _running == null)),
            _kit.Row("cpu", Loc.Get("RaCoreTitle"), Loc.Get(hasCore ? "RaCoreInstalled" : "RaCoreNot"),
                hasCore ? _kit.Secondary(Loc.Get("RaInstallAgain"), null, () => _ = ChooseCore(), 38, enabled: ready)
                    : _kit.Primary(Loc.Get("RaInstall"), null, () => _ = ChooseCore(), 38, 0, ready)),
            _kit.Row("vita", "Firmware", firmware ?? Loc.Get("RaFirmwareNone"),
                _kit.Secondary(Loc.Get("RaInstall"), null, () => _ = ChooseFirmware(), 38, enabled: ready)),
            _kit.Row("hdd", Loc.Get("RaInstalledVitaSharp"), _setup?.InstalledVitaSharp ?? Loc.Get("RaInstalledVitaSharpNone"),
                _kit.Secondary(Loc.Get("RaChoose"), null, () => _ = ChooseInstalledVitaSharp(), 38, enabled: ready)),
            _kit.Row("gamepad", Loc.Get("RaGames"), hasCore ? Loc.Get("RaGamesDetail") : Loc.Get("RaCoreFirst"),
                _kit.Primary(Loc.Get("RaInstallGame"), null, () => _ = ChooseGame(), 38, 0, ready && hasCore)));
        // the same controls go on in the new page
        ((Panel?)_message.Parent)?.Children.Clear();
        StackPanel page = _kit.VStack(16, _kit.VStack(4, _kit.Heading(Loc.Get("RaTitle"), 24), _kit.Wrap(Loc.Get("RaSubtitle"), 13.5)),
            rows, _bar, _message, _cancel);
        page.Margin = new Thickness(24);
        Content = new ScrollViewer { Content = page };
    }

    private void Open(string path)
    {
        try
        {
            _setup = new RetroArchSetup(RetroArchFolders.Read(path));
            Say("");
        }
        catch (Exception e) when (e is SetupException or IOException or UnauthorizedAccessException)
        {
            _setup = null;
            Say(e.Message, failed: true);
        }
    }

    private void Say(string text, bool failed = false)
    {
        _message.Text = text;
        _message.Foreground = failed ? Kit.B(static palette => palette.Danger) : Kit.B(static palette => palette.TextSoft);
    }

    private void Start(string name, Func<RetroArchSetup, Action<SetupProgress>, CancellationToken, string> work)
    {
        if (_setup is { } setup && _running == null)
        {
            Work = Install(setup, name, work);
        }
    }

    private async Task Install(RetroArchSetup setup, string name, Func<RetroArchSetup, Action<SetupProgress>, CancellationToken, string> work)
    {
        using var running = new CancellationTokenSource();
        _running = running;
        _shownProgress = -1;
        _cancel.IsVisible = true;
        Say(Loc.Format("RaWorking", name));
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
            Say($"{Loc.Format("RaFailed", e.Message)}\n{Loc.Format("RaLogAt", setup.LogFile)}", failed: true);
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
                Say($"{Loc.Format("RaWorking", name)}  {progress.Detail}");
            });
        }
    }

    private async Task ChooseRetroArch()
    {
        if (await PickFolder() is { } folder)
        {
            UseRetroArch(folder);
        }
    }

    private async Task ChooseInstalledVitaSharp()
    {
        if (await PickFolder() is { } folder)
        {
            UseInstalledVitaSharp(folder);
        }
    }

    private async Task ChooseCore()
    {
        _core ??= await PickFolder();
        InstallCore();
        if (_core != null && !RetroArchSetup.IsCoreFolder(_core))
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
        if (await PickFile(Loc.Get("RaGames"), "*.pkg", "*.vpk", "*.zip") is { } package)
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
            if (RetroArchSetup.NeedsLicense(package, out PkgInfo? info))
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
            Say(Loc.Format("RaFailed", e.Message), failed: true);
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
        IReadOnlyList<IStorageFolder> folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = Loc.Get("RaChoose") });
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
