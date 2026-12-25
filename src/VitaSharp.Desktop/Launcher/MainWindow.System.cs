using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using VitaSharp.Desktop.Launcher.Ui;
using S = VitaSharp.Desktop.Launcher.Ui.Strings;

namespace VitaSharp.Desktop.Launcher;

/// <summary>Sistema do Vita (the extras; it starts from the sidebar button or Ctrl+H): the firmware (install, state,
/// modules kept on HLE), the recreated home screen's options and the trophy import. Also hosts the settings page.</summary>
public sealed partial class MainWindow
{
    FirmwarePanel? _firmwarePanel;
    SettingsPage? _settingsPage;

    Control SystemPage()
    {
        var page = new StackPanel { Margin = new Thickness(36, 28, 36, 32) };
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 0, 0, 22) };
        header.Children.Add(_k.VStack(2, _k.Heading(S.VitaSystem, 30), _k.Wrap(S.VitaSystemSubtitle, 13.5)));
        // the emulated memory card and firmware partitions (ux0, ur0, os0, vs0...) in the file manager
        var openFs = _k.Secondary(S.OpenFileSystem, "folder", () => { Directory.CreateDirectory(Program.FsRoot); OpenPath(Program.FsRoot); }, 46, tip: S.OpenFileSystemTip(Program.FsRoot));
        openFs.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(Kit.At(openFs, col: 1));
        page.Children.Add(header);

        var left = new StackPanel { Spacing = 10 };
        left.Children.Add(_k.GroupTitle(S.Firmware));
        // the firmware panel keeps running an installation when the page changes: reuse it
        if (_firmwarePanel == null)
        {
            _firmwarePanel = new FirmwarePanel();
            _firmwarePanel.Finished += () => { Refresh(rebuild: false); RebuildSidebar(); };
            _firmwarePanel.ConfirmUninstall = message => Confirm(message, VitaSharp.Core.Localization.Loc.Get("FwUninstall"), danger: true);
        }
        Detach(_firmwarePanel);
        left.Children.Add(_k.Card(_firmwarePanel, 18, new Thickness(18, 14)));
        var fw = _fw;
        bool fonts = VitaSharp.Core.Firmware.FirmwareInfo.HasSystemFonts(Program.FsRoot);
        bool pd0 = Directory.Exists(Path.Combine(Program.FsRoot, "pd0", "data"));
        left.Children.Add(_k.Group(
            _k.Row("cpu", S.FirmwareVersionRow(fw?.Version), fw == null ? S.FirmwareMissingDetail : S.FirmwareDetail(fw.Build, fw.Source, fw.InstalledUtc),
                fw != null ? _k.Badge(S.InstalledBadge, static p => p.Ok) : _k.Badge(S.MissingBadge, static p => p.Warn)),
            _k.Row("vita", "shell.self", S.ShellDetail, ShellInstalled ? _k.Badge(S.OkBadge, static p => p.Ok) : _k.Badge(S.MissingBadge, static p => p.Warn)),
            _k.Row("volume", "pd0", S.Pd0Detail, pd0 ? _k.Badge(S.InstalledBadge, static p => p.Ok) : _k.Badge(S.MissingBadge, static p => p.Warn)),
            _k.Row("layers", S.SystemFonts, fonts ? S.FontsInstalled : VitaSharp.Core.Firmware.FontNotices.Missing(Program.FsRoot), fonts ? _k.Badge(S.InstalledBadge, static p => p.Ok) : _k.Badge(S.MissingBadge, static p => p.Warn))));
        left.Children.Add(_k.GroupTitle(S.MusicLibraryTitle));
        left.Children.Add(_k.Group(MusicLibraryRow(), VideoLibraryRow()));
        left.Children.Add(_k.GroupTitle(S.HleModulesTitle));
        left.Children.Add(_k.Group(
            _k.Row("box", S.HleModules, S.HleModulesDetail, _k.Field(_settings.HleModules, t => { _settings.HleModules = t.Trim(); SaveSettings(); }, 240, S.HleModulesWatermark))));

        var right = new StackPanel { Spacing = 10 };
        right.Children.Add(_k.GroupTitle(S.RecreatedHomeTitle));
        var shellAssets = new VitaSharp.Core.Shell.ShellAssets(Program.FsRoot);
        var themes = shellAssets.Themes(VitaSharp.Core.Shell.LiveAreaTemplate.VitaLanguage(System.Globalization.CultureInfo.CurrentUICulture));
        bool bgmAvailable = themes.Any(t => t.BgmPath != null) || shellAssets.SystemBgm != null;
        right.Children.Add(_k.Group(
            _k.Row("library", S.RecreatedHome, S.RecreatedHomeDetail, _k.Switch(_settings.RecreatedHome, v =>
            {
                _settings.RecreatedHome = v;
                if (!v && _settings.View == LauncherSettings.ViewHome)
                {
                    _settings.View = LauncherSettings.ViewGrid;
                }

                SaveSettings();
            })),
            themes.Count > 1 ? _k.Row("image", S.HomeTheme, null, _k.Dropdown(themes.Select(t => t.Title).ToArray(), Math.Max(0, themes.FindIndex(t => t.Id == _settings.Theme)), i =>
            {
                _settings.Theme = themes[i].Id == VitaSharp.Core.Shell.ShellTheme.DefaultId ? "" : themes[i].Id;
                SaveSettings();
                _shell?.ApplySettings();
            }, 220)) : null,
            _k.Row("volume", S.HomeBgm, bgmAvailable ? S.HomeBgmDetail : S.HomeBgmMissing, _k.Switch(_settings.HomeBgm, v => { _settings.HomeBgm = v; SaveSettings(); _shell?.ApplySettings(); }, bgmAvailable)),
            _k.Row("volume", S.SystemSounds, S.SystemSoundsDetail, _k.Switch(_settings.SystemSounds, v => { _settings.SystemSounds = v; SaveSettings(); }, shellAssets.HasFirmware))));
        right.Children.Add(_k.GroupTitle(S.TrophyImportTitle));
        right.Children.Add(_k.Card(new TrophyImportPanel(), 18, new Thickness(18, 14)));
        // side by side when there is room, one column below the other in a narrow window
        page.Children.Add(Kit.Columns(left, right, 900));
        // built again in place (F5, back from the Vita system): it stays where it was scrolled
        return PageScroll(new ScrollViewer { Content = page, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
    }

    /// <summary>Songs copied into ux0:music: the firmware adds them to its music database when the user asks here. Making
    /// the database again loses what the user did in the Music app: offered only for one that cannot be read.</summary>
    private Control MusicLibraryRow()
    {
        bool requested = VitaSharp.Core.Package.MusicLibrary.IsRequested(Program.FsRoot);
        bool broken = VitaSharp.Core.Package.MusicLibrary.IsBroken(Program.FsRoot);
        int unlisted = VitaSharp.Core.Package.MusicLibrary.UnlistedCount(Program.FsRoot);
        string detail = requested ? S.MusicLibraryRequested : broken ? S.MusicLibraryBroken : S.MusicLibraryDetail(unlisted);
        if (requested || (unlisted == 0 && !broken))
        {
            return _k.Row("volume", S.MusicLibrary(VitaSharp.Core.Io.FirmwareLayout.Music.Guest()), detail, _k.Badge(S.OkBadge, static p => p.Ok));
        }

        return _k.Row("volume", S.MusicLibrary(VitaSharp.Core.Io.FirmwareLayout.Music.Guest()), detail, broken
            ? _k.Secondary(S.MusicLibraryRebuild, "refresh", () => _ = RebuildMusicLibrary(), 40)
            : _k.Secondary(S.MusicLibraryAdd, "plus", () => AddMedia(VitaSharp.Core.Package.MusicImport.Option), 40));
    }

    /// <summary>Videos copied into ux0:video: the firmware adds a copy of each to the Videos app when the user asks here.</summary>
    private Control VideoLibraryRow()
    {
        string folder = VitaSharp.Core.Io.FirmwareLayout.Video.Guest();
        int unlisted = VitaSharp.Core.Package.VideoLibrary.UnlistedCount(Program.FsRoot);
        return _k.Row("play", S.VideoLibrary(folder), S.VideoLibraryDetail(unlisted), unlisted == 0
            ? _k.Badge(S.OkBadge, static p => p.Ok)
            : _k.Secondary(S.VideoLibraryAdd, "plus", () => AddMedia(VitaSharp.Core.Package.VideoImport.Option), 40));
    }

    /// <summary>The Vita system starts and its own service adds the files.</summary>
    private void AddMedia(string option)
    {
        if (_running != null)
        {
            SetStatus(S.AlreadyRunning(_runningTitle ?? ""));
            return;
        }

        LaunchSystem(ask: true, option);
    }

    private async Task RebuildMusicLibrary()
    {
        if (!await Confirm(S.MusicLibraryConfirm, S.MusicLibraryRebuild, danger: true))
        {
            return;
        }

        VitaSharp.Core.Package.MusicLibrary.Request(Program.FsRoot);
        // the same page built again (the row shows the request): it stays where it was scrolled
        ShowPage();
    }

    Control SettingsPageHost()
    {
        SettingsPage? before = _builtInPlace ? _settingsPage : null;
        if (before is { ShowsControls: true } && _contentHost.Child == before)
        {
            // the controller page stays as it is: its scrolls, what is not saved yet and its hold on the controllers
            // (given up when it leaves the window)
            return before;
        }

        _settingsPage = new SettingsPage(_settings, SaveSettings);
        if (before != null)
        {
            _settingsPage.KeepPlaceOf(before);
        }

        // the palette change re-colours the window; the sidebar's theme control is drawn again with the new choice
        _settingsPage.ThemeChanged += SetTheme;
        _settingsPage.OpenSystem += () => Navigate(PageSystem);
        _settingsPage.LanguageChanged += () => RebuildAll();
        _settingsPage.CheckUpdatesNow += () => _ = CheckForUpdates(manual: true);
        _settingsPage.ChangeDataFolder += () => _ = ChangeDataFolder();
        return _settingsPage;
    }
}
