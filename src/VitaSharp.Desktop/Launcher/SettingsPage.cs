using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using VitaSharp.Core.Compat.Psp;
using VitaSharp.Core.Localization;
using VitaSharp.Desktop.Input;
using VitaSharp.Desktop.Launcher.Ui;
using S = VitaSharp.Desktop.Launcher.Ui.Strings;

namespace VitaSharp.Desktop.Launcher;

/// <summary>
/// Configuracoes: sections on the left (Geral, Graficos, Controles, Emulacao, Audio, Rede e PSN, Avancado),
/// grouped rows on the right. Every change is saved right away (no Save button); the controller page keeps its own
/// save (<see cref="SaveControls"/>, called when the page is left).
/// </summary>
public sealed class SettingsPage : UserControl
{
    public const string SectionGeneral = "general", SectionGraphics = "graphics", SectionControls = "controls",
        SectionEmulation = "emulation", SectionAudio = "audio", SectionNetwork = "network", SectionAdvanced = "advanced";

    readonly LauncherSettings _settings;
    readonly Action _save;
    readonly Kit _k = new();
    readonly SdlGamepads? _pads;
    readonly LauncherDeviceLists _devices = LauncherDeviceLists.Current;
    readonly Border _body = new();
    readonly Border _themeGroup = new();
    readonly StackPanel _nav = new() { Spacing = 2 };
    readonly Dictionary<string, Control> _anchors = new();
    readonly ScrollViewer _scroll = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    string _section = SectionGeneral;

    /// <summary>Counts the places asked for: a scroll to a section waits for the layout, and only the last one asked for
    /// is made.</summary>
    int _place;

    /// <summary>The theme was picked (the launcher re-colours itself and updates its own theme control).</summary>
    public event Action<string>? ThemeChanged;
    /// <summary>"Procurar agora" was pressed (the launcher checks the releases and shows the update dialog).</summary>
    public event Action? CheckUpdatesNow;
    /// <summary>The interface language was picked (the launcher rebuilds itself in it).</summary>
    public event Action? LanguageChanged;
    /// <summary>"Alterar" of "Pasta de dados" was pressed (the launcher asks where, copies or moves, restarts).</summary>
    public event Action? ChangeDataFolder;

    /// <summary>The controller page (created when first shown, so SDL only starts when needed).</summary>
    public ControllerSettingsPanel? Controls { get; private set; }

    /// <param name="save">Writes the settings (nothing for previews).</param>
    /// <param name="pads">Controller backend for the controller page (tests / previews); null = its own.</param>
    public SettingsPage(LauncherSettings settings, Action save, SdlGamepads? pads = null)
    {
        _settings = settings;
        _save = save;
        _pads = pads;
        // the lists of this opening come while the page is already up (the menus take them, DeviceMenu)
        _devices.Refresh();
        var page = new Grid { ColumnDefinitions = new ColumnDefinitions("220,*"), Margin = new Thickness(36, 28, 36, 0) };
        var left = new DockPanel();
        var title = _k.Heading(S.Settings, 26);
        title.Margin = new Thickness(0, 0, 0, 22);
        DockPanel.SetDock(title, Dock.Top);
        left.Children.Add(title);
        left.Children.Add(_nav);
        page.Children.Add(left);
        page.Children.Add(Kit.At(_body, col: 1));
        _body.Margin = new Thickness(36, 0, 0, 0);
        _scroll.Content = BuildList();
        Content = page;
        ShowSection(SectionGeneral);
    }

    /// <summary>Shows a section: scrolls the list to it, or opens the controller page.</summary>
    public void ShowSection(string section)
    {
        _section = section;
        BuildNav();
        if (section == SectionControls)
        {
            Controls ??= new ControllerSettingsPanel(Program.DataRoot, _pads) { Margin = new Thickness(0, 0, 0, 12) };
            _body.Child = Controls;
            return;
        }
        if (_body.Child != _scroll)
        {
            _body.Child = _scroll;
        }

        if (_anchors.TryGetValue(section, out var anchor))
        {
            int place = ++_place;
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (place != _place)
                {
                    return;
                }

                if (section == SectionGeneral)
                {
                    _scroll.Offset = default;
                }
                else
                {
                    anchor.BringIntoView(new Rect(0, 0, 1, _scroll.Viewport.Height));
                }
            }, Avalonia.Threading.DispatcherPriority.Loaded);
        }
    }

    /// <summary>The controller page is the section shown.</summary>
    public bool ShowsControls => _section == SectionControls;

    /// <summary>Shows what <paramref name="before"/> (the page this one replaces, built again after a change of language
    /// or a refresh) showed: the same section, with the list where it was scrolled.</summary>
    public void KeepPlaceOf(SettingsPage before)
    {
        _section = before._section;
        BuildNav();
        _place++;
        if (before._scroll.Offset != default)
        {
            Kit.RestoreOffsetWhenLaidOut(_scroll, before._scroll.Offset);
        }
    }

    /// <summary>Saves controller mappings edited on the controller page.</summary>
    public void SaveControls()
    {
        if (Controls?.HasChanges == true)
        {
            Controls.Save();
        }
    }

    void BuildNav()
    {
        _nav.Children.Clear();
        foreach (var (key, icon, text) in new[]
                 {
                     (SectionGeneral, "settings", S.SectionGeneral), (SectionGraphics, "monitor", S.SectionGraphics),
                     (SectionControls, "gamepad", S.Controls), (SectionEmulation, "cpu", S.SectionEmulation), (SectionAudio, "volume", S.SectionAudio),
                     (SectionNetwork, "user", S.SectionNetwork),
                     (SectionAdvanced, "terminal", S.SectionAdvanced),
                 })
        {
            bool sel = key == _section;
            var g = _k.HStack(12, _k.Icon(icon, 18, p => sel ? p.Accent : p.Muted), _k.Text(text, 14, sel ? FontWeight.SemiBold : FontWeight.Medium, p => sel ? p.Text : p.TextSoft));
            g.VerticalAlignment = VerticalAlignment.Center;
            _nav.Children.Add(Kit.Click(new Border
            {
                Height = 40,
                Padding = new Thickness(12, 0),
                CornerRadius = new CornerRadius(11),
                Child = g,
                Background = sel ? Kit.B(static p => p.Highlight) : Brushes.Transparent,
            }, () => ShowSection(key)));
        }
    }

    TextBlock Anchor(string section, string title)
    {
        var t = _k.GroupTitle(title);
        _anchors[section] = t;
        return t;
    }

    void Set(Action change)
    {
        change();
        _save();
    }

    /// <summary>"Pasta das cartas VR": where the player puts the pictures of the cards 1 to 6 (1.png ... 6.png).</summary>
    static string ArCardFolder => VitaSharp.Core.Host.ArCards.ArCardsOption.CardFolder(Program.DataRoot);

    /// <summary>"Camera frontal" / "Camera traseira": default, none (grey), each webcam, a picture file.</summary>
    Control CameraRow(bool back)
    {
        DeviceMenu? menu = null;
        menu = DeviceMenu.Of(_k, _devices.Webcams, Choices, 300);
        ComboBox box = menu.Box;

        DeviceChoices Choices()
        {
            string current = back ? _settings.CameraBack : _settings.CameraFront;
            (List<string> values, List<string> labels) = CameraChoices(_devices.Webcams.Known, current, back, _devices.Webcams.Answered);
            int pick = values.Count; // the last entry opens the file picker
            labels.Add(S.CameraPickPicture);
            return new DeviceChoices(labels, IndexOf(values, current), i =>
            {
                if (i < pick)
                {
                    Set(() =>
                    {
                        if (back)
                        {
                            _settings.CameraBack = values[i];
                        }
                        else
                        {
                            _settings.CameraFront = values[i];
                        }
                    });
                    return;
                }

                _ = PickPicture();
            });
        }

        async Task PickPicture()
        {
            var top = TopLevel.GetTopLevel(this);
            var files = top == null ? [] : await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = S.CameraPickTitle,
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType(S.CameraPictureFileType) { Patterns = ["*.png", "*.jpg", "*.jpeg"] }],
            });
            var path = files.Count > 0 ? files[0].TryGetLocalPath() : null;
            if (path == null || !VitaSharp.Core.Host.CameraSpec.IsImagePath(path))
            {
                menu!.Fill(); // back to the camera in use
                return;
            }
            Set(() =>
            {
                if (back)
                {
                    _settings.CameraBack = path;
                }
                else
                {
                    _settings.CameraFront = path;
                }
            });
            var offset = _scroll.Offset;
            _scroll.Content = BuildList();
            Avalonia.Threading.Dispatcher.UIThread.Post(() => _scroll.Offset = offset, Avalonia.Threading.DispatcherPriority.Loaded);
        }

        return back ? _k.Row("camera", S.CameraBack, S.CameraBackDetail, box) : _k.Row("camera", S.CameraFront, S.CameraFrontDetail, box);
    }

    /// <summary>The menu of a setting that names one of <paramref name="devices"/>.</summary>
    ComboBox DeviceDropdown(DeviceList<string> devices, Func<(List<string> Values, List<string> Labels)> choices, Func<string> current, Action<string> pick)
    {
        return DeviceMenu.Of(_k, devices, () =>
        {
            (List<string> values, List<string> labels) = choices();
            return new DeviceChoices(labels, IndexOf(values, current()), i => Set(() => pick(values[i])));
        }, 300).Box;
    }

    DeviceChoices GpuChoices()
    {
        (string Value, string Label)[] choices = LauncherSettings.GpuDeviceChoices(_devices.Gpus.Known, _settings.GpuDevice, _devices.Gpus.Answered);
        return new DeviceChoices(choices.Select(static c => c.Label).ToArray(),
            Math.Max(0, Array.FindIndex(choices, c => c.Value.Equals(_settings.GpuDevice.Trim(), StringComparison.OrdinalIgnoreCase))),
            i => Set(() => _settings.GpuDevice = choices[i].Value));
    }

    static int IndexOf(List<string> values, string current)
    {
        return Math.Max(0, values.FindIndex(v => v.Equals(current, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>Values and labels of a camera dropdown (without the "pick a picture" entry); the current value is kept
    /// even when its webcam is unplugged or it is a picture. <paramref name="answered"/> false: the list is still on its
    /// way, and a webcam that is not in it is not called disconnected.</summary>
    public static (List<string> Values, List<string> Labels) CameraChoices(IReadOnlyList<string> webcams, string current, bool back, bool answered = true)
    {
        var values = new List<string> { "", "none" };
        var labels = new List<string> { back ? S.CameraBackDefault : S.CameraDefault, S.CameraNone };
        foreach (var w in webcams)
        {
            values.Add(w);
            labels.Add(w);
        }
        if (!values.Contains(current, StringComparer.OrdinalIgnoreCase))
        {
            values.Add(current);
            labels.Add(VitaSharp.Core.Host.CameraSpec.IsImagePath(current) ? S.CameraPicture(Path.GetFileName(current)) : NameOf(current, answered));
        }
        return (values, labels);
    }

    /// <summary>The label of a device that is not in the list: disconnected, or its plain name while the list is on its way.</summary>
    static string NameOf(string name, bool answered) => answered ? S.CameraDisconnected(name) : name;

    /// <summary>Values and labels of the "Microfone" dropdown: the system default, off, the test tone, then each capture
    /// device; the current value is kept, marked disconnected, while its device is unplugged.</summary>
    public static (List<string> Values, List<string> Labels) MicrophoneChoices(IReadOnlyList<string> devices, string current, bool answered = true)
    {
        var values = new List<string> { "", "none", "tone" };
        var labels = new List<string> { S.MicrophoneDefault, S.MicrophoneNone, S.MicrophoneTone };
        foreach (string device in devices)
        {
            values.Add(device);
            labels.Add(device);
        }

        if (current.Length > 0 && !values.Contains(current, StringComparer.OrdinalIgnoreCase))
        {
            values.Add(current);
            labels.Add(NameOf(current, answered));
        }

        return (values, labels);
    }

    /// <summary>Values and labels of the "Saida de audio" dropdown: the system default, then each output (friendly
    /// names); the current value is kept, marked disconnected, while its output is unplugged.</summary>
    public static (List<string> Values, List<string> Labels) AudioOutputChoices(IReadOnlyList<string> outputs, string current, bool answered = true)
    {
        var values = new List<string> { "" };
        var labels = new List<string> { S.AudioOutputDefault };
        foreach (var o in outputs)
        {
            values.Add(o);
            labels.Add(VitaSharp.Core.Host.AudioOutputFollower.FriendlyName(o));
        }
        if (current.Length > 0 && !values.Contains(current, StringComparer.OrdinalIgnoreCase))
        {
            values.Add(current);
            labels.Add(NameOf(VitaSharp.Core.Host.AudioOutputFollower.FriendlyName(current), answered));
        }
        return (values, labels);
    }

    /// <summary>Draws the theme row again with the theme now chosen (picked from the sidebar while this page exists);
    /// only this row: the colours of everything else follow the switch by themselves.</summary>
    public void ShowTheme()
    {
        int theme = _settings.UiTheme switch
        {
            LauncherSettings.ThemeDark => 1,
            LauncherSettings.ThemeLight => 2,
            _ => 0
        };
        // the row's icon is the moon in the dark theme and the sun in the light one, swapped by the switch itself
        _themeGroup.Child = _k.Group(
            _k.Row(static p => p.Dark ? "moon" : "sun", S.Theme, S.ThemeDetail,
                _k.Segmented(theme, i =>
                {
                    string picked = i switch
                    {
                        1 => LauncherSettings.ThemeDark,
                        2 => LauncherSettings.ThemeLight,
                        _ => LauncherSettings.ThemeSystem
                    };
                    Set(() => _settings.UiTheme = picked);
                    ThemeChanged?.Invoke(picked);
                }, (S.ThemeSystem, null, null), (S.ThemeDark, "moon", null), (S.ThemeLight, "sun", null))));
    }

    /// <summary>The folder in use, what chose it (default, portable, picked, --data) and the warning of a pick that
    /// could not be used.</summary>
    static string DataFolderDetail()
    {
        VitaSharp.Core.Storage.DataFolderResolution current = DataPaths.Current;
        string kind = current.Kind switch
        {
            VitaSharp.Core.Storage.DataFolderKind.Portable => S.DataFolderPortable,
            VitaSharp.Core.Storage.DataFolderKind.Custom => S.DataFolderCustom,
            VitaSharp.Core.Storage.DataFolderKind.Override => "--data",
            _ => S.DataFolderDefault,
        };
        string detail = Program.DataRoot + " \u00B7 " + kind;
        return current.Warning.Length > 0 ? detail + "\n" + S.DataFolderWarning(current.Warning) : detail;
    }

    Control BuildList()
    {
        var s = new StackPanel { Spacing = 10, MaxWidth = 900, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 32) };

        // ---------------------------------------------------------- Geral
        s.Children.Add(Anchor(SectionGeneral, S.StartSection));
        s.Children.Add(_k.Group(
            _k.Row("vita", S.StartupView, S.StartupViewDetail,
                _k.Segmented(_settings.StartupView == LauncherSettings.StartSystem ? 1 : 0,
                    i => Set(() => _settings.StartupView = i == 1 ? LauncherSettings.StartSystem : LauncherSettings.StartLibrary),
                    (S.Library, null, null), (S.VitaSystem, null, null))),
            _k.Row("play", S.GameClick, S.GameClickDetail,
                _k.Segmented(_settings.GameClick == LauncherSettings.ClickLiveArea ? 1 : 0,
                    i => Set(() => _settings.GameClick = i == 1 ? LauncherSettings.ClickLiveArea : LauncherSettings.ClickPlay),
                    (S.PlayDirectly, null, null), (S.OpenLiveArea, null, null))),
            _k.Row("terminal", S.VitaShortcut, S.VitaShortcutDetail, _k.Kbd("Ctrl + H"))));
        s.Children.Add(_k.GroupTitle(S.Appearance));
        ShowTheme();
        s.Children.Add(_themeGroup);
        int lang = _settings.Language switch
        {
            Loc.English => 1,
            Loc.Portuguese => 2,
            _ => 0
        };
        s.Children.Add(_k.Group(
            _k.Row("globe", S.Language, S.LanguageDetail,
                _k.Segmented(lang, i =>
                {
                    Set(() => _settings.Language = i switch { 1 => Loc.English, 2 => Loc.Portuguese, _ => Loc.System });
                    Loc.SetLanguage(_settings.Language);
                    System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.DefaultThreadCurrentCulture = Loc.Culture;
                    LanguageChanged?.Invoke();
                }, (S.ThemeSystem, null, null), (S.LanguageEnglish, null, null), (S.LanguagePortuguese, null, null)))));
        s.Children.Add(_k.GroupTitle(S.Updates));
        s.Children.Add(_k.Group(
            _k.Row("download", S.CheckUpdates, S.CheckUpdatesDetail, _k.Switch(_settings.CheckUpdates, v => Set(() => _settings.CheckUpdates = v))),
            _k.Row("layers", S.UpdateChannel, S.UpdateChannelDetail,
                _k.Segmented(_settings.UpdateChannel == "releases" ? 1 : 0, i => Set(() => _settings.UpdateChannel = i == 1 ? "releases" : "builds"),
                    (S.ChannelBuilds, null, null), (S.ChannelReleases, null, null))),
            _k.Row("clock", S.VersionInUse, Diagnostics.BuildVersion() + (Updater.Feed() == null ? " \u00B7 " + S.NoUpdateFeed : ""),
                _k.Secondary(S.CheckNow, null, () => CheckUpdatesNow?.Invoke(), 36))));
        s.Children.Add(_k.GroupTitle(S.Trophies));
        s.Children.Add(_k.Group(
            _k.Row("trophy", S.TrophySound, S.TrophySoundDetail, _k.Switch(_settings.TrophySound, v => Set(() => _settings.TrophySound = v)))));

        // ---------------------------------------------------------- Audio
        s.Children.Add(Anchor(SectionAudio, S.SectionAudio));
        s.Children.Add(_k.Group(
            _k.Row("volume", S.AudioOutput, S.AudioOutputDetail, DeviceDropdown(_devices.Outputs,
                () => AudioOutputChoices(_devices.Outputs.Known, _settings.AudioDevice, _devices.Outputs.Answered),
                () => _settings.AudioDevice, value => _settings.AudioDevice = value)),
            _k.Row("mic", S.Microphone, S.MicrophoneDetail, DeviceDropdown(_devices.Microphones,
                () => MicrophoneChoices(_devices.Microphones.Known, _settings.Microphone, _devices.Microphones.Answered),
                () => _settings.Microphone, value => _settings.Microphone = value)),
            _k.Row("globe", S.Location, S.LocationDetail, _k.Field(_settings.Location,
                text => Set(() => _settings.Location = text.Trim()), 300, S.LocationWatermark))));

        // ---------------------------------------------------------- Graficos
        s.Children.Add(Anchor(SectionGraphics, S.SectionGraphics));
        string[] scales = ["1x (960\u00D7544)", "2x (1920\u00D71088)", "3x (2880\u00D71632)"];
        (int Factor, string Label)[] resScales = GameOptions.ResScales;
        s.Children.Add(_k.Group(
            _k.Row("cpu", S.GpuDevice, S.GpuDeviceGlobalDetail, DeviceMenu.Of(_k, _devices.Gpus, GpuChoices, 300).Box,
                tip: S.GpuDeviceTip),
            _k.Row("monitor", S.Fullscreen, S.FullscreenDetail, _k.Switch(_settings.Fullscreen, v => Set(() => _settings.Fullscreen = v))),
            _k.Row("image", S.WindowSize, S.WindowSizeDetail, _k.Dropdown(scales, Math.Clamp(_settings.Scale - 1, 0, 2), i => Set(() => _settings.Scale = i + 1), 180)),
            _k.Row("monitor", S.InternalResolution, S.InternalResolutionGlobalDetail, _k.Dropdown(resScales.Select(c => c.Label).ToArray(),
                Math.Max(0, Array.FindIndex(resScales, c => c.Factor == _settings.ResScale)), i => Set(() => _settings.ResScale = resScales[i].Factor), 180),
                tip: S.InternalResolutionTip),
            _k.Row("gauge", S.VSync, S.VSyncDetail, _k.Switch(_settings.VSync, v => Set(() => _settings.VSync = v))),
            _k.Row("zap", S.FastShaders, S.FastShadersDetail, _k.Switch(_settings.FastShaderCompile, v => Set(() => _settings.FastShaderCompile = v))),
            _k.Row("layers", S.AsyncShaders, S.AsyncShadersDetail, _k.Switch(_settings.BackgroundShaderCompile, v => Set(() => _settings.BackgroundShaderCompile = v))),
            _k.Row("layers", S.LoadShaderCache, S.LoadShaderCacheGlobalDetail, _k.Switch(_settings.LoadShaderCacheBeforePlaying, v => Set(() => _settings.LoadShaderCacheBeforePlaying = v)),
                tip: S.LoadShaderCacheTip),
            _k.Row("cpu", S.PrecompileCode, S.PrecompileCodeDetail, _k.Switch(_settings.PrecompileCode, v => Set(() => _settings.PrecompileCode = v)),
                tip: S.PrecompileCodeTip),
            _k.Row("alert", S.Validation, S.ValidationDetail, _k.Switch(_settings.Validation, v => Set(() => _settings.Validation = v)))));
        s.Children.Add(_k.Wrap(S.PerGameGraphicsNote, 12.5).Also(t => t.Margin = new Thickness(6, 2, 0, 0)));

        // ---------------------------------------------------------- Emulacao
        s.Children.Add(Anchor(SectionEmulation, S.SectionEmulation));
        var cpuChoices = new (string Value, string Label)[]
        {
            ("", S.CpuAuto),
            ("native", System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? S.CpuNativeArm : S.CpuNativeX64),
            ("il", S.CpuIl),
            ("interp", S.CpuInterp),
        }.Where(c => c.Value is "" or "interp" || VitaSharp.Core.Cpu.Jit.All.Any(b => b.Name == c.Value && b.IsSupported)).ToArray();
        s.Children.Add(_k.Group(
            _k.Row("cpu", S.Cpu, S.CpuDetail, _k.Dropdown(cpuChoices.Select(c => c.Label).ToArray(),
                Math.Max(0, Array.FindIndex(cpuChoices, c => c.Value.Equals(_settings.CpuBackend, StringComparison.OrdinalIgnoreCase))),
                i => Set(() => _settings.CpuBackend = cpuChoices[i].Value), 300)),
            _k.Row("gauge", S.CpuClock, S.CpuClockDetail, _k.Dropdown([S.Clock333, S.Clock444], _settings.CpuMhz == 444 ? 1 : 0,
                i => Set(() => _settings.CpuMhz = i == 1 ? 444 : 0), 300)),
            _k.Row("zap", S.FastLoading, S.FastLoadingGlobalDetail, _k.Switch(_settings.FastLoading, v => Set(() => _settings.FastLoading = v)),
                tip: S.FastLoadingTip),
            _k.Row("vita", S.ConsoleModel, S.ConsoleModelDetail, _k.Dropdown([S.ConsoleModelVita, S.ConsoleModelPsTv],
                _settings.Model == "pstv" ? 1 : 0, i => Set(() => _settings.Model = i == 1 ? "pstv" : ""), 300)),
            _k.Row("key", S.BluetoothKeyboardMouse, S.BluetoothKeyboardMouseDetail,
                _k.Switch(_settings.BluetoothKeyboardMouse, v => Set(() => _settings.BluetoothKeyboardMouse = v))),
            _k.Row("wifi", S.AdhocLan, S.AdhocLanDetail,
                _k.Switch(_settings.AdhocLan, v => Set(() => _settings.AdhocLan = v))),
            CameraRow(back: false),
            CameraRow(back: true),
            _k.Row("camera", S.ArCards, S.ArCardsGlobalDetail, _k.Switch(_settings.ArCards, v => Set(() =>
                {
                    _settings.ArCards = v;
                    if (v)
                    {
                        VitaSharp.Core.Host.ArCards.ArCardsOption.EnsureCardFolder(ArCardFolder);
                    }
                })),
                tip: S.ArCardsTip),
            _k.Row("camera", S.ArCardsBackground, S.ArCardsBackgroundDetail,
                _k.Dropdown([S.ArCardsBackgroundDark, S.ArCardsBackgroundRoom, S.ArCardsBackgroundWebcam],
                    _settings.ArCardsBackground switch
                    {
                        "room" => 1,
                        "webcam" => 2,
                        _ => 0,
                    },
                    i => Set(() => _settings.ArCardsBackground = i switch
                    {
                        1 => "room",
                        2 => "webcam",
                        _ => "",
                    }), 300)),
            _k.Row("image", S.ArCardsFolder, S.ArCardsFolderDetail(ArCardFolder),
                _k.Secondary(S.ArCardsOpenFolder, null, () =>
                {
                    VitaSharp.Core.Host.ArCards.ArCardsOption.EnsureCardFolder(ArCardFolder);
                    ShellOpen.Open(ArCardFolder, "the AR card folder");
                }, 36))));

        // ---------------------------------------------------------- Rede e PSN
        s.Children.Add(Anchor(SectionNetwork, S.SectionNetwork));
        var psnIdError = _k.Wrap(S.PsnIdInvalid, 12, static p => p.Danger).Also(t => { t.IsVisible = false; t.Margin = new Thickness(16, 0, 16, 8); });
        var psnId = _k.Field(_settings.PsnOnlineId, text =>
        {
            string id = text.Trim();
            if (id.Length == 0)
            {
                id = VitaSharp.Core.Hle.PsnAccount.DefaultOnlineId;
            }

            psnIdError.IsVisible = !VitaSharp.Core.Hle.PsnAccount.IsValidOnlineId(id);
            if (!psnIdError.IsVisible)
            {
                Set(() => _settings.PsnOnlineId = id);
            }
        }, 220, VitaSharp.Core.Hle.PsnAccount.DefaultOnlineId);
        psnId.MaxLength = 16;
        var rpcnServer = _k.Field(_settings.RpcnServer, t => Set(() => _settings.RpcnServer = t.Trim()), 260, S.RpcnServerWatermark);
        var rpcnUser = _k.Field(_settings.RpcnUser, t => Set(() => _settings.RpcnUser = t.Trim()), 220);
        rpcnUser.MaxLength = 16;
        var rpcnPass = _k.Field(_settings.RpcnPassword, t => Set(() => _settings.RpcnPassword = t), 220, password: '\u2022');
        var rpcnToken = _k.Field(_settings.RpcnToken, t => Set(() => _settings.RpcnToken = t.Trim()), 220, S.RpcnTokenWatermark);
        var psnLocal = _k.Switch(_settings.PsnLocalServices, v => Set(() => _settings.PsnLocalServices = v));
        void SyncPsn()
        {
            psnId.IsEnabled = psnLocal.IsEnabled = _settings.PsnSignedIn;
            rpcnServer.IsEnabled = rpcnUser.IsEnabled = rpcnPass.IsEnabled = rpcnToken.IsEnabled = _settings.RealInternet && _settings.PsnSignedIn;
        }
        var psnSignedIn = _k.Switch(_settings.PsnSignedIn, v => { Set(() => _settings.PsnSignedIn = v); SyncPsn(); });
        var realNet = _k.Switch(_settings.RealInternet, v => { Set(() => _settings.RealInternet = v); SyncPsn(); });
        SyncPsn();
        s.Children.Add(_k.Group(
            _k.Row("user", S.PsnSignedIn, S.PsnSignedInDetail, psnSignedIn),
            _k.VStack(0, _k.Row("user", S.PsnId, S.PsnIdDetail, psnId), psnIdError),
            _k.Row("hdd", S.PsnLocal, S.PsnLocalDetail, psnLocal),
            _k.Row("globe", S.RealInternet, S.RealInternetDetail, realNet),
            _k.Wrap(S.RealInternetPrivacy, 12.5, static p => p.Warn).Also(t => t.Margin = new Thickness(16, 6, 16, 10)),
            _k.Row("globe", S.RpcnServer, S.RpcnServerDetail, rpcnServer),
            _k.Row("user", S.RpcnUser, null, rpcnUser),
            _k.Row("key", S.RpcnPassword, S.RpcnPasswordDetail, rpcnPass),
            _k.Row("key", S.RpcnToken, S.RpcnTokenDetail, rpcnToken)));

        // ---------------------------------------------------------- Avancado
        s.Children.Add(Anchor(SectionAdvanced, S.SectionAdvanced));
        var pspKernelChoices = new[] { PspKernelSetting.Auto, PspKernelSetting.Firmware, PspKernelSetting.Reimplementation };
        var pspKernelStatus = _k.Wrap("", 12.5).Also(t => t.Margin = new Thickness(16, 0, 16, 8));
        var pspKernelError = _k.Wrap("", 12.5, static p => p.Danger).Also(t => t.Margin = new Thickness(16, 0, 16, 8));
        void SyncPspKernel()
        {
            PspKernelChoice choice = PspKernelChoice.Resolve(PspKernelChoice.ParseSetting(_settings.PspKernel) ?? PspKernelSetting.Auto, Program.FsRoot);
            string source = choice.Source == PspKernelSourceKind.Firmware ? S.PspKernelFirmware : S.PspKernelReimplementation;
            pspKernelStatus.Text = S.PspKernelInUse(source, choice.Reason);
            pspKernelError.Text = S.PspKernelMissing(choice.Reason);
            pspKernelStatus.IsVisible = !choice.IsError;
            pspKernelError.IsVisible = choice.IsError;
        }

        SyncPspKernel();
        var pspKernel = _k.Dropdown([S.PspKernelAuto, S.PspKernelFirmware, S.PspKernelReimplementation],
            Math.Max(0, Array.IndexOf(pspKernelChoices, PspKernelChoice.ParseSetting(_settings.PspKernel) ?? PspKernelSetting.Auto)),
            i =>
            {
                Set(() => _settings.PspKernel = PspKernelChoice.SettingName(pspKernelChoices[i]));
                SyncPspKernel();
            }, 300);
        s.Children.Add(_k.Group(
            _k.Row("camera", S.PreRoll, S.PreRollDetail, _k.Switch(_settings.CapturePreRoll, v => Set(() => _settings.CapturePreRoll = v))),
            _k.Row("layers", S.KernelPlugins, S.KernelPluginsDetail, _k.Switch(_settings.KernelPlugins, v => Set(() => _settings.KernelPlugins = v))),
            _k.VStack(0, _k.Row("cpu", S.PspKernel, S.PspKernelDetail, pspKernel), pspKernelStatus, pspKernelError),
            _k.Row("hdd", S.DataFolder, DataFolderDetail(), _k.HStack(8,
                _k.Secondary(S.Open, null, () => ShellOpen.Open(Program.DataRoot, "the data folder"), 36),
                _k.Secondary(S.DataFolderChangeButton, null, () => ChangeDataFolder?.Invoke(), 36)))));
        if (RetroArchLists.Found)
        {
            s.Children.Add(_k.Group(_k.Row("gamepad", S.RetroArchList, S.RetroArchListDetail, _k.Switch(_settings.RetroArchList, v =>
            {
                Set(() => _settings.RetroArchList = v);
                RetroArchLists.Request(v);
            }))));
        }

        s.Children.Add(_k.GroupTitle(S.Shortcuts));
        s.Children.Add(_k.Card(_k.Wrap(S.ShortcutsText, 13, static p => p.TextSoft), 18, new Thickness(18, 14)));
        return s;
    }
}
