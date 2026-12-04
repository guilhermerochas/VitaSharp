using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using VitaSharp.Core.Localization;
using VitaSharp.Core.Package;
using VitaSharp.Desktop.Launcher;
using VitaSharp.Desktop.Launcher.Ui;

namespace VitaSharp.LibretroSetup;

/// <summary>The whole program on one small page: the folder of the games, and a button that unpacks games into it. One
/// installation at a time; packages can also be dropped on it.</summary>
internal sealed class SetupWindow : Window
{
    private readonly Kit _kit = new();
    private readonly GamesFolder _memory;
    private readonly TextBlock _message;
    private readonly Border _bar = new() { IsVisible = false };
    private readonly Button _cancel;
    private string? _folder;
    private string? _gameFolder;
    private CancellationTokenSource? _running;
    private double _shownProgress;

    public SetupWindow(GamesFolder memory)
    {
        _memory = memory;
        _folder = memory.Load();
        _message = _kit.Wrap("", 13.5, static palette => palette.TextSoft);
        _cancel = _kit.Secondary(Strings.Cancel, null, () => _running?.Cancel(), 36);
        _cancel.IsVisible = false;
        _cancel.HorizontalAlignment = HorizontalAlignment.Left;
        Title = Loc.Get("LibretroTitle");
        Width = 640;
        MinWidth = 460;
        Height = 480;
        MinHeight = 400;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = Kit.B(static palette => palette.Background);
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DropEvent, OnDrop);
        Closing += (_, _) => _running?.Cancel();
        LauncherApp.ApplyTheme("");
        Build();
    }

    internal string Message => _message.Text ?? "";

    /// <summary>Delete each package once its game is installed. Off each time the program opens.</summary>
    internal bool DeleteOriginal { get; set; }

    /// <summary>The installation started last (tests wait for it).</summary>
    internal Task Work { get; private set; } = Task.CompletedTask;

    /// <summary>What is done with each licence question when it opens (tests answer it).</summary>
    internal Action<Window, TextBox, Action>? LicenseQuestion { get; set; }

    internal void UseFolder(string folder)
    {
        _folder = folder;
        _memory.Save(folder);
        Build();
    }

    /// <summary>Asks for the licence of every .pkg, then installs everything; a package whose question is cancelled is left out.</summary>
    internal async Task AskAndInstall(IEnumerable<string> packages)
    {
        if (_running != null || (_folder ??= await ChooseFolder()) is not { } folder)
        {
            return;
        }

        var games = new List<(string Package, string? License)>();
        foreach (string package in packages.Distinct())
        {
            string? license = null;
            if (Inspect(package) is { } info && (license = await AskLicense(package, info)) == null)
            {
                continue;
            }

            games.Add((package, license));
        }

        if (games.Count > 0 && _running == null)
        {
            Work = Install(folder, games, DeleteOriginal);
            await Work;
        }
    }

    /// <summary>Null when there is no licence to ask for: also for a file that cannot be read, which the installation says.</summary>
    private static PkgInfo? Inspect(string package)
    {
        try
        {
            return GameInstaller.Inspect(package);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private Task<string?> AskLicense(string package, PkgInfo info)
    {
        return PkgLicenseDialog.Ask(this, _kit, package, info, LicenseQuestion, license =>
        {
            try
            {
                GameInstaller.ReadLicense(license, info);
                return null;
            }
            catch (Exception e)
            {
                return e.Message; // asked again
            }
        });
    }

    private void Build()
    {
        bool ready = _running == null;
        Control rows = _kit.Group([
            _kit.Row("folder", Loc.Get("LibretroGamesFolder"), _folder ?? Loc.Get("LibretroGamesFolderNone"),
                _kit.Secondary(Loc.Get("LibretroChoose"), null, () => _ = ChooseFolder(), 38, enabled: ready)),
            _kit.Row("gamepad", Loc.Get("LibretroGames"), Loc.Get("LibretroGamesDetail"),
                _kit.Primary(Loc.Get("LibretroInstallGame"), null, () => _ = ChooseGames(), 38, 0, ready)),
            _kit.Row("trash", Loc.Get("LibretroDeleteOriginal"), Loc.Get("LibretroDeleteOriginalDetail"),
                _kit.Switch(DeleteOriginal, on => DeleteOriginal = on, ready)),
        ]);
        Button open = _kit.Secondary(Loc.Get("LibretroOpenFolder"), null, OpenGameFolder, 38);
        open.HorizontalAlignment = HorizontalAlignment.Left;
        open.IsVisible = ready && _gameFolder != null;
        // the same controls go on in the new page
        ((Panel?)_message.Parent)?.Children.Clear();
        StackPanel page = _kit.VStack(16, _kit.VStack(4, _kit.Heading(Loc.Get("LibretroTitle"), 24), _kit.Wrap(Loc.Get("LibretroSubtitle"), 13.5)),
            rows, _bar, _message, open, _cancel);
        page.Margin = new Thickness(24);
        Content = new ScrollViewer { Content = page };
    }

    private void Say(string text, bool failed = false)
    {
        _message.Text = text;
        _message.Foreground = failed ? Kit.B(static palette => palette.Danger) : Kit.B(static palette => palette.TextSoft);
    }

    private async Task Install(string folder, List<(string Package, string? License)> games, bool deleteOriginal)
    {
        using var running = new CancellationTokenSource();
        _running = running;
        _cancel.IsVisible = true;
        _gameFolder = null;
        var said = new List<string>();
        bool failed = false;
        foreach ((string package, string? license) in games)
        {
            string name = Path.GetFileName(package);
            _shownProgress = -1;
            Say(Loc.Format("LibretroWorking", name));
            Build();
            GameInstaller? installer = null;
            try
            {
                said.Add(await Task.Run(() =>
                {
                    installer = new GameInstaller(folder);
                    return installer.Install(package, license, deleteOriginal, progress => Show(name, progress), running.Token);
                }));
                _gameFolder = installer?.GameFolder ?? _gameFolder;
            }
            catch (OperationCanceledException)
            {
                said.Add(Strings.InstallCancelled);
                break;
            }
            catch (Exception e)
            {
                // the next ones go on
                failed = true;
                said.Add($"{name}: {Loc.Format("LibretroFailed", e.Message)}");
                if (installer != null)
                {
                    said.Add(Loc.Format("LibretroLogAt", installer.LogFile));
                }
            }
        }

        _running = null;
        _cancel.IsVisible = false;
        _bar.IsVisible = false;
        Say(string.Join('\n', said), failed);
        Build();

        void Show(string name, SetupProgress progress)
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

    private void OpenGameFolder()
    {
        if (_gameFolder != null)
        {
            ShellOpen.Open(_gameFolder, "a game's folder");
        }
    }

    private async Task<string?> ChooseFolder()
    {
        IReadOnlyList<IStorageFolder> folders = await StorageProvider.OpenFolderPickerAsync(
            new FolderPickerOpenOptions { Title = Loc.Get("LibretroGamesFolderNone") });
        if (folders.Count == 0 || folders[0].TryGetLocalPath() is not { } folder)
        {
            return null;
        }

        UseFolder(folder);
        return folder;
    }

    private async Task ChooseGames()
    {
        IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Loc.Get("LibretroGames"),
            AllowMultiple = true,
            FileTypeFilter = [new FilePickerFileType(Loc.Get("LibretroGames")) { Patterns = ["*.pkg", "*.vpk", "*.zip"] }, FilePickerFileTypes.All],
        });
        await AskAndInstall(files.Select(static file => file.TryGetLocalPath()).OfType<string>());
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        await AskAndInstall((e.Data.GetFiles() ?? []).Select(static file => file.TryGetLocalPath()).OfType<string>()
            .Where(static path => Path.GetExtension(path).ToUpperInvariant() is ".PKG" or ".VPK" or ".ZIP").ToList());
    }
}
