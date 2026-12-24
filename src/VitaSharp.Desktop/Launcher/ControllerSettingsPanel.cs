using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using VitaSharp.Core.Host;
using VitaSharp.Core.Input;
using VitaSharp.Core.Localization;
using VitaSharp.Desktop.Input;
using VitaSharp.Desktop.Launcher.Ui;

namespace VitaSharp.Desktop.Launcher;

/// <summary>
/// Settings > Controls: picks a device (keyboard or a detected controller), shows the live Vita layout and lets the
/// player rebind any control by clicking it and pressing a button / moving an axis / pressing a key. Profiles are
/// kept in memory until <see cref="Save"/> writes input.json.
/// </summary>
public sealed class ControllerSettingsPanel : UserControl
{
    sealed record DeviceItem(string Id, string Label, PadInfo? Pad, ControllerKind Kind, bool IsGamepad)
    {
        public bool IsKeyboard => Id == ControllerProfile.KeyboardId;
        public override string ToString() => Label;
    }

    /// <summary>Combo: record several controller buttons held together (a hotkey combination, <see cref="InputCombo"/>).</summary>
    enum ListenMode
    {
        Replace, Add, Combo
    }

    readonly InputProfileStore _store;
    readonly Dictionary<string, ControllerProfile> _working = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> _dirty = new(StringComparer.OrdinalIgnoreCase), _reset = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> _keys = new();
    readonly SdlGamepads? _pads;
    /// <summary>The launcher's shared backend this panel took (no backend handed in); given back once, when it leaves.</summary>
    SdlGamepads? _sharedPads;
    volatile bool _devicesChanged = true;
    readonly HashSet<int> _knownPads = new();
    bool _firstSync = true;

    /// <summary>The list's binding columns: the keyboard's and the controller's.</summary>
    internal enum MappingColumn
    {
        Keyboard, Controller
    }

    /// <summary>The list's rows in order (the arrows follow the list, not the enum).</summary>
    readonly List<VitaControl> _rowOrder = new();
    readonly Dictionary<VitaControl, Control> _rowViews = new();
    readonly Dictionary<VitaControl, Border> _rowIcons = new();
    readonly HashSet<VitaControl> _liveRows = new();
    VitaControl _selectedRow = VitaControl.Cross;
    MappingColumn _column = MappingColumn.Keyboard;
    MappingColumn _listenColumn;
    /// <summary>PS TV model chosen above the picture: its DualShock extras are mapped, the touch areas and the top edge
    /// (which it does not have) are dimmed.</summary>
    bool _psTv;
    readonly Button _modelVita, _modelTv, _sideFront, _sideBack;
    readonly TextBlock _padNote;
    /// <summary>The page's parts, laid out in one or two columns by the width (<see cref="LayoutBody"/>).</summary>
    readonly Border _pictureCard, _optionsCard, _listCard;
    readonly StackPanel _bodyStack;
    readonly ScrollViewer _bodyScroll;
    readonly Grid _body;
    bool? _wide;
    /// <summary>The controller column's pad (when it is not the selected device) and the D-pad / face buttons seen
    /// last, for moving through the list with a controller.</summary>
    readonly PadSnapshot _columnSnap = new();
    readonly bool[] _navPrevious = new bool[PadSnapshot.ButtonCount];
    /// <summary>When the controller's D-pad last moved through the list (Environment.TickCount64).</summary>
    long _lastPadMove = long.MinValue / 2;
    const long PadListMs = 10_000;

    readonly ComboBox _device;
    readonly TextBlock _deviceInfo, _status, _hint;
    /// <summary>Save button and its "saved" / "unsaved changes" note (<see cref="RefreshSaveState"/>).</summary>
    readonly Button _save;
    readonly TextBlock _saveState;
    readonly VitaLayoutView _layout;
    readonly StackPanel _bindingRows;
    readonly CheckBox _swap, _triggers, _touchpad, _invertL, _invertR, _motion;
    readonly ComboBox _motionOrientation;
    readonly TextBlock _motionLive;
    readonly Slider _dzL, _dzR, _sensL, _sensR;
    readonly TextBlock _dzLText, _dzRText, _sensLText, _sensRText;
    readonly Border _gamepadOptions;
    // keyboard: virtual motion (tilt keys + mouse look)
    readonly ComboBox _motionSource;
    readonly Slider _tiltAngle, _tiltSpeed, _mouseSens;
    readonly TextBlock _tiltAngleText, _tiltSpeedText, _mouseSensText, _tiltLive;
    readonly CheckBox _mouseLook, _mouseInvert;
    readonly Border _keyboardMotionOptions;
    // keyboard: the mouse as a stick (MouseSettings)
    readonly ComboBox _mouseMode;
    readonly Slider _mStickSens, _mStickDz, _mStickCurve, _mStickReturn;
    readonly TextBlock _mStickSensText, _mStickDzText, _mStickCurveText, _mStickReturnText, _mouseModeNote;
    readonly CheckBox _mStickInvert;
    readonly VirtualMotion _tiltPreview = new();
    readonly MotionSample[] _tiltScratch = new MotionSample[64];
    TextBlock? _motionRowsHeader;
    readonly System.Diagnostics.Stopwatch _tiltClock = System.Diagnostics.Stopwatch.StartNew();
    readonly FramePacedTimer _timer;
    int _ticks;
    bool _updatingUi;

    DeviceItem? _current;
    ControllerProfile _profile;
    CompiledProfile _compiled;
    /// <summary>The keyboard profile of this screen compiled (<see cref="KeyboardCompiled"/>); null = rebuild.</summary>
    CompiledProfile? _keyboardCompiled;
    readonly PadSnapshot _snap = new(), _baseline = new();
    VitaControl? _listen;
    ListenMode _listenMode;
    DateTime _listenUntil, _listenSince;
    /// <summary>The controller recording in progress (a hotkey waits for its whole combination), null otherwise.</summary>
    BindingRecorder? _recorder;
    TextBlock? _hotkeyRowsHeader;

    /// <summary>Raised whenever a profile changes (the dialog's Save button saves them).</summary>
    public event Action? Changed;

    /// <param name="pads">Controller backend to use (tests / previews); null = the launcher's shared one
    /// (<see cref="SharedSdlGamepads"/>: SDL's joystick subsystem is process wide, one SDL input thread per process).</param>
    public ControllerSettingsPanel(string dataRoot, SdlGamepads? pads = null)
    {
        _store = InputProfileStore.Load(HostInput.ConfigPath(dataRoot));
        if (pads == null)
        {
            pads = SharedSdlGamepads.Acquire(dataRoot);
            _sharedPads = pads;
        }
        _pads = pads.Available ? pads : null;
        _pads?.DevicesChanged += OnDevicesChanged;
        _profile = _store.KeyboardProfile();
        _compiled = new CompiledProfile(_profile);

        _device = new ComboBox
        {
            MinWidth = 340,
            VerticalAlignment = VerticalAlignment.Center,
            // a controller's name and family may be wider than a narrow page: they end in an ellipsis
            ItemTemplate = new FuncDataTemplate<DeviceItem>(static (item, _) => new TextBlock { Text = item?.Label, TextTrimming = TextTrimming.CharacterEllipsis }),
        };
        _device.SelectionChanged += (_, _) =>
        {
            if (!_updatingUi && _device.SelectedItem is DeviceItem d)
            {
                Select(d);
            }
        };
        var reset = new Button { Content = Loc.Get("CsResetDefault"), VerticalAlignment = VerticalAlignment.Center };
        reset.Click += (_, _) => ResetProfile();
        // saving is also done when the screen is left (SettingsPage.SaveControls); this makes it visible
        _save = new Button { Content = Loc.Get("CsSave"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        ToolTip.SetTip(_save, Loc.Get("CsSaveTip"));
        _save.Click += (_, _) => SaveNow();
        _saveState = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontSize = 12, Margin = new Thickness(0, 0, 10, 0) };
        _deviceInfo = new TextBlock { Foreground = LauncherTheme.Muted, TextWrapping = TextWrapping.Wrap, FontSize = 12 };

        // the device and its buttons go on in the next line when the window is narrow
        var deviceRow = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 10, LineSpacing = 8 };
        var deviceLabel = new TextBlock { Text = Loc.Get("CsDevice"), VerticalAlignment = VerticalAlignment.Center };
        _save.Margin = default;
        _saveState.Margin = default;
        deviceRow.Children.Add(deviceLabel);
        deviceRow.Children.Add(_device);
        deviceRow.Children.Add(_saveState);
        deviceRow.Children.Add(_save);
        deviceRow.Children.Add(reset);
        RefreshSaveState();

        _layout = new VitaLayoutView { MinHeight = 240 };
        _layout.ControlClicked += OnLayoutClicked;
        Control model;
        (model, _modelVita, _modelTv) = Segment(Loc.Get("CsModelVita"), Loc.Get("CsModelTv"), SetModel);
        Control face;
        (face, _sideFront, _sideBack) = Segment(Loc.Get("CsSideFront"), Loc.Get("CsSideBack"), back => SetSide(back ? VitaLayoutSide.Back : VitaLayoutSide.Front));
        StyleSegment(_modelVita, _modelTv, secondChosen: false);
        StyleSegment(_sideFront, _sideBack, secondChosen: false);
        _status = new TextBlock { TextWrapping = TextWrapping.Wrap, MinHeight = 20 };
        _hint = new TextBlock
        {
            Foreground = LauncherTheme.Muted,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Text = Loc.Get("CsHint"),
        };

        // the list: one row per Vita control, its keyboard and controller bindings side by side
        _bindingRows = new StackPanel { Spacing = 0 };
        _padNote = new TextBlock { Foreground = LauncherTheme.Muted, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        _swap = new CheckBox { Content = Loc.Get("CsSwap") };
        _swap.IsCheckedChanged += (_, _) => Edit(p => p.SwapConfirm = _swap.IsChecked == true);
        _triggers = new CheckBox { Content = Loc.Get("CsTriggers") };
        _triggers.IsCheckedChanged += (_, _) => Edit(p => DefaultMappings.SetTriggersAsShoulders(p, _triggers.IsChecked == true));
        _touchpad = new CheckBox { Content = Loc.Get("CsTouchpad") };
        _touchpad.IsCheckedChanged += (_, _) => Edit(p => p.TouchpadEnabled = _touchpad.IsChecked == true);
        _motion = new CheckBox { Content = Loc.Get("CsMotion") };
        ToolTip.SetTip(_motion, Loc.Get("CsMotionTip"));
        _motion.IsCheckedChanged += (_, _) => Edit(p => p.MotionEnabled = _motion.IsChecked == true);
        _motionOrientation = new ComboBox
        {
            ItemsSource = new[] { Loc.Get("CsOrientNatural"), Loc.Get("CsOrientUpright") },
            HorizontalAlignment = HorizontalAlignment.Stretch,
            FontSize = 12,
        };
        ToolTip.SetTip(_motionOrientation, Loc.Get("CsOrientTip"));
        _motionOrientation.SelectionChanged += (_, _) =>
            Edit(p => p.MotionOrientation = _motionOrientation.SelectedIndex == 1 ? MotionOrientation.FlatIsUpright : MotionOrientation.Natural);
        _motionLive = new TextBlock { Foreground = LauncherTheme.Muted, FontSize = 12, TextWrapping = TextWrapping.Wrap };
        var gp = new StackPanel { Spacing = 6 };
        gp.Children.Add(_triggers);
        gp.Children.Add(_touchpad);
        gp.Children.Add(_motion);
        gp.Children.Add(_motionOrientation);
        gp.Children.Add(_motionLive);
        _gamepadOptions = new Border { Child = gp };

        _motionSource = new ComboBox
        {
            ItemsSource = new[] { Loc.Get("CsSourceAuto"), Loc.Get("CsSourcePad"), Loc.Get("CsSourceKeyboard"), Loc.Get("CsOff") },
            // at least as wide as the sliders, wider when the chosen label needs it
            MinWidth = 170,
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 12,
        };
        ToolTip.SetTip(_motionSource, Loc.Get("CsSourceTip"));
        _motionSource.SelectionChanged += (_, _) => Edit(p => p.MotionSource = (MotionSourceMode)Math.Max(0, _motionSource.SelectedIndex));
        (_tiltAngle, _tiltAngleText) = SliderRow(5, 85, v => Edit(p => p.Tilt.MaxAngle = (float)Math.Round(v)), v => $"{v:0}\u00B0");
        (_tiltSpeed, _tiltSpeedText) = SliderRow(0.25, 4, v => Edit(p => p.Tilt.Speed = (float)v), v => $"{v:0.00}x");
        (_mouseSens, _mouseSensText) = SliderRow(0.1, 4, v => Edit(p => p.Tilt.MouseSensitivity = (float)v), v => $"{v:0.00}x");
        _mouseLook = new CheckBox { Content = Loc.Get("CsMouseLook") };
        ToolTip.SetTip(_mouseLook, Loc.Get("CsMouseLookTip"));
        _mouseLook.IsCheckedChanged += (_, _) => Edit(p => p.Tilt.MouseLook = _mouseLook.IsChecked == true);
        _mouseInvert = new CheckBox { Content = Loc.Get("CsMouseInvert") };
        _mouseInvert.IsCheckedChanged += (_, _) => Edit(p => p.Tilt.MouseInvertY = _mouseInvert.IsChecked == true);
        _tiltLive = new TextBlock { Foreground = LauncherTheme.Muted, FontSize = 12, TextWrapping = TextWrapping.Wrap };
        var km = new StackPanel { Spacing = 6 };
        km.Children.Add(Header(Loc.Get("CsHeaderMotion")));
        km.Children.Add(Row(Loc.Get("CsMotionRow"), _motionSource, new TextBlock()));
        km.Children.Add(Row(Loc.Get("CsMaxAngle"), _tiltAngle, _tiltAngleText));
        km.Children.Add(Row(Loc.Get("CsSpeed"), _tiltSpeed, _tiltSpeedText));
        km.Children.Add(_mouseLook);
        km.Children.Add(Row("Mouse", _mouseSens, _mouseSensText));
        km.Children.Add(_mouseInvert);
        km.Children.Add(_tiltLive);

        _mouseMode = new ComboBox
        {
            ItemsSource = new[] { Loc.Get("CsModeGyro"), Loc.Get("CsModeRight"), Loc.Get("CsModeLeft"), Loc.Get("CsOff") },
            // at least as wide as the sliders, wider when the chosen label needs it
            MinWidth = 170,
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 12,
        };
        ToolTip.SetTip(_mouseMode, Loc.Get("CsModeTip"));
        _mouseMode.SelectionChanged += (_, _) => Edit(p => p.Mouse.Mode = (MouseMode)Math.Max(0, _mouseMode.SelectedIndex));
        (_mStickSens, _mStickSensText) = SliderRow(0.1, 5, v => Edit(p => p.Mouse.Sensitivity = (float)v), v => $"{v:0.00}x");
        (_mStickDz, _mStickDzText) = SliderRow(0, 0.5, v => Edit(p => p.Mouse.Deadzone = (float)v), v => $"{v:P0}");
        ToolTip.SetTip(_mStickDz, Loc.Get("CsDeadzoneTip"));
        (_mStickCurve, _mStickCurveText) = SliderRow(0.3, 3, v => Edit(p => p.Mouse.Curve = (float)v), v => $"{v:0.00}");
        ToolTip.SetTip(_mStickCurve, Loc.Get("CsCurveTip"));
        (_mStickReturn, _mStickReturnText) = SliderRow(10, 500, v => Edit(p => p.Mouse.ReturnMs = (float)Math.Round(v)), v => $"{v:0} ms");
        ToolTip.SetTip(_mStickReturn, Loc.Get("CsReturnTip"));
        _mStickInvert = new CheckBox { Content = Loc.Get("CsStickInvert") };
        _mStickInvert.IsCheckedChanged += (_, _) => Edit(p => p.Mouse.InvertY = _mStickInvert.IsChecked == true);
        _mouseModeNote = new TextBlock { Foreground = LauncherTheme.Muted, FontSize = 12, TextWrapping = TextWrapping.Wrap };
        km.Children.Add(Header(Loc.Get("CsHeaderMouseStick")));
        km.Children.Add(Row(Loc.Get("CsMode"), _mouseMode, new TextBlock()));
        km.Children.Add(Row(Loc.Get("CsSensitivity"), _mStickSens, _mStickSensText));
        km.Children.Add(Row(Loc.Get("CsDeadzone"), _mStickDz, _mStickDzText));
        km.Children.Add(Row(Loc.Get("CsCurve"), _mStickCurve, _mStickCurveText));
        km.Children.Add(Row(Loc.Get("CsReturn"), _mStickReturn, _mStickReturnText));
        km.Children.Add(_mStickInvert);
        km.Children.Add(_mouseModeNote);
        _keyboardMotionOptions = new Border { Child = km };

        (_dzL, _dzLText) = SliderRow(0, 0.5, v => Edit(p => p.LeftStick.Deadzone = (float)v), v => $"{v:P0}");
        (_sensL, _sensLText) = SliderRow(0.5, 2, v => Edit(p => p.LeftStick.Sensitivity = (float)v), v => $"{v:0.00}x");
        (_dzR, _dzRText) = SliderRow(0, 0.5, v => Edit(p => p.RightStick.Deadzone = (float)v), v => $"{v:P0}");
        (_sensR, _sensRText) = SliderRow(0.5, 2, v => Edit(p => p.RightStick.Sensitivity = (float)v), v => $"{v:0.00}x");
        _invertL = new CheckBox { Content = Loc.Get("CsInvertY") };
        _invertL.IsCheckedChanged += (_, _) => Edit(p => p.LeftStick.InvertY = _invertL.IsChecked == true);
        _invertR = new CheckBox { Content = Loc.Get("CsInvertY") };
        _invertR.IsCheckedChanged += (_, _) => Edit(p => p.RightStick.InvertY = _invertR.IsChecked == true);

        var options = new StackPanel { Spacing = 8 };
        options.Children.Add(Header(Loc.Get("CsHeaderOptions")));
        options.Children.Add(_swap);
        options.Children.Add(_gamepadOptions);
        options.Children.Add(_keyboardMotionOptions);
        options.Children.Add(Header(Loc.Get("CsModeLeft")));
        options.Children.Add(Row(Loc.Get("CsDeadzone"), _dzL, _dzLText));
        options.Children.Add(Row(Loc.Get("CsSensitivity"), _sensL, _sensLText));
        options.Children.Add(_invertL);
        options.Children.Add(Header(Loc.Get("CsModeRight")));
        options.Children.Add(Row(Loc.Get("CsDeadzone"), _dzR, _dzRText));
        options.Children.Add(Row(Loc.Get("CsSensitivity"), _sensR, _sensRText));
        options.Children.Add(_invertR);

        // left: the console (model and face above it), the status, the hint and the device's options
        var pictureBar = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 10, LineSpacing = 6, Margin = new Thickness(0, 0, 0, 6) };
        pictureBar.Children.Add(model);
        pictureBar.Children.Add(face);
        var picture = new DockPanel();
        DockPanel.SetDock(pictureBar, Dock.Top);
        picture.Children.Add(pictureBar);
        picture.Children.Add(_layout);
        _pictureCard = new Border { Background = LauncherTheme.Panel, CornerRadius = new CornerRadius(10), Padding = new Thickness(10), Child = picture };
        _optionsCard = new Border { Background = LauncherTheme.Panel, CornerRadius = new CornerRadius(10), Padding = new Thickness(12), Child = options };
        _bodyStack = new StackPanel { Spacing = 8 };
        _bodyScroll = new ScrollViewer { Content = _bodyStack, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };

        // right: the list with its column titles and, below it, Clear and the controller of the controller column
        var columns = RowGrid();
        columns.Margin = new Thickness(13, 8, 8, 6);
        AddCell(columns, 1, ColumnTitle(Loc.Get("CsColumnVita")));
        AddCell(columns, 2, ColumnTitle(Loc.Get("CsColumnKeyboard")));
        AddCell(columns, 3, ColumnTitle(Loc.Get("CsColumnController")));
        var clearSelected = new Button { Content = Loc.Get("CsClearSelected"), VerticalAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(clearSelected, Loc.Get("CsClearSelectedTip"));
        clearSelected.Click += (_, _) => ClearSelected();
        var foot = new DockPanel { Margin = new Thickness(12, 8) };
        DockPanel.SetDock(clearSelected, Dock.Left);
        foot.Children.Add(clearSelected);
        _padNote.Margin = new Thickness(10, 0, 0, 0);
        foot.Children.Add(_padNote);
        var list = new DockPanel();
        DockPanel.SetDock(columns, Dock.Top);
        DockPanel.SetDock(foot, Dock.Bottom);
        list.Children.Add(columns);
        list.Children.Add(foot);
        list.Children.Add(new ScrollViewer { Content = _bindingRows, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        _listCard = new Border { Background = LauncherTheme.Panel, CornerRadius = new CornerRadius(10), Child = list };

        // wide: the console and the options on the left, the list on the right; narrow: one column, the list under
        // the console with its own height
        var body = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        _body = body;
        LayoutBody(wide: false);
        body.SizeChanged += (_, e) => LayoutBody(e.NewSize.Width >= WideLayoutWidth);

        var root = new DockPanel();
        var top = new StackPanel { Spacing = 6 };
        top.Children.Add(deviceRow);
        top.Children.Add(_deviceInfo);
        DockPanel.SetDock(top, Dock.Top);
        root.Children.Add(top);
        root.Children.Add(body);
        Content = root;
        Focusable = true;

        // paced by the frames it draws: a plain 16 ms DispatcherTimer kept the headless dispatcher busy forever when a
        // frame of this page took longer than 16 ms to render (ui-render hung on a loaded macOS CI runner)
        _timer = new FramePacedTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Input, Tick);
        _timer.Start();
        _layout.SelectedControl = _selectedRow;
        SyncDevices();
        if (_pads == null)
        {
            _status.Text = Loc.Get("CsNoSdl");
        }
    }

    static TextBlock Header(string text) => new() { Text = text, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 8, 0, 0) };

    (Slider, TextBlock) SliderRow(double min, double max, Action<double> set, Func<double, string> fmt)
    {
        var s = new Slider { Minimum = min, Maximum = max, Width = 170, VerticalAlignment = VerticalAlignment.Center };
        var t = new TextBlock { Width = 48, VerticalAlignment = VerticalAlignment.Center, Foreground = LauncherTheme.Muted, TextAlignment = TextAlignment.Right };
        s.PropertyChanged += (_, e) =>
        {
            if (e.Property != RangeBase.ValueProperty)
            {
                return;
            }

            t.Text = fmt(s.Value);
            if (!_updatingUi)
            {
                set(Math.Round(s.Value, 2));
            }
        };
        return (s, t);
    }

    static Control Row(string label, Control slider, Control value)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        p.Children.Add(new TextBlock { Text = label, Width = 92, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
        p.Children.Add(slider);
        p.Children.Add(value);
        return p;
    }

    /// <summary>Two buttons side by side, one of them chosen (PS Vita / PS TV, front / back).</summary>
    static (Control Panel, Button First, Button Second) Segment(string first, string second, Action<bool> chose)
    {
        var a = new Button { Content = first, Padding = new Thickness(12, 4), CornerRadius = new CornerRadius(8, 0, 0, 8) };
        var b = new Button { Content = second, Padding = new Thickness(12, 4), CornerRadius = new CornerRadius(0, 8, 8, 0) };
        a.Click += (_, _) => chose(false);
        b.Click += (_, _) => chose(true);
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(a);
        panel.Children.Add(b);
        return (panel, a, b);
    }

    static void StyleSegment(Button first, Button second, bool secondChosen)
    {
        first.Background = secondChosen ? Brushes.Transparent : LauncherTheme.Accent;
        first.Foreground = secondChosen ? LauncherTheme.Text : LauncherTheme.OnAccent;
        second.Background = secondChosen ? LauncherTheme.Accent : Brushes.Transparent;
        second.Foreground = secondChosen ? LauncherTheme.OnAccent : LauncherTheme.Text;
    }

    /// <summary>The list's grid: icon, Vita control, keyboard, controller.</summary>
    static Grid RowGrid() => new() { ColumnDefinitions = new ColumnDefinitions("28,1.2*,*,*") };

    static void AddCell(Grid grid, int column, Control cell)
    {
        Grid.SetColumn(cell, column);
        grid.Children.Add(cell);
    }

    /// <summary>The width from which the list goes beside the console instead of under it.</summary>
    const double WideLayoutWidth = 860;

    /// <summary>Puts the console, the list and the options in one or two columns.</summary>
    void LayoutBody(bool wide)
    {
        if (_wide == wide)
        {
            return;
        }

        _wide = wide;
        _bodyStack.Children.Clear();
        _body.Children.Clear();
        _bodyStack.Children.Add(_pictureCard);
        _bodyStack.Children.Add(_status);
        _bodyStack.Children.Add(_hint);
        if (wide)
        {
            _body.ColumnDefinitions = new ColumnDefinitions("*,1.15*");
            _listCard.Height = double.NaN;
            _listCard.Margin = new Thickness(12, 0, 0, 0);
            _bodyStack.Children.Add(_optionsCard);
            Grid.SetColumn(_listCard, 1);
            _body.Children.Add(_bodyScroll);
            _body.Children.Add(_listCard);
        }
        else
        {
            _body.ColumnDefinitions = new ColumnDefinitions("*");
            _listCard.Height = 440;
            _listCard.Margin = default;
            _bodyStack.Children.Add(_listCard);
            _bodyStack.Children.Add(_optionsCard);
            _body.Children.Add(_bodyScroll);
        }
    }

    static TextBlock ColumnTitle(string text) => new()
    {
        Text = text,
        FontSize = 11,
        FontWeight = FontWeight.SemiBold,
        Foreground = LauncherTheme.Muted,
        Margin = new Thickness(4, 0),
    };

    // ------------------------------------------------------------------ lifecycle

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (TopLevel.GetTopLevel(this) is { } top)
        {
            top.AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
            top.AddHandler(KeyUpEvent, OnKeyUp, RoutingStrategies.Tunnel);
            top.AddHandler(PointerPressedEvent, OnPointerPressedListen, RoutingStrategies.Tunnel);
            if (top is Window w)
            {
                w.Deactivated += OnDeactivated;
            }
        }
        _timer.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _timer.Stop();
        if (TopLevel.GetTopLevel(this) is { } top)
        {
            top.RemoveHandler(KeyDownEvent, OnKeyDown);
            top.RemoveHandler(KeyUpEvent, OnKeyUp);
            top.RemoveHandler(PointerPressedEvent, OnPointerPressedListen);
            if (top is Window w)
            {
                w.Deactivated -= OnDeactivated;
            }
        }
        if (_sharedPads != null)
        {
            // the shared backend outlives this page while the home screen holds it: stop listening to it
            _sharedPads.DevicesChanged -= OnDevicesChanged;
            SharedSdlGamepads.Release(_sharedPads);
            _sharedPads = null;
        }

        base.OnDetachedFromVisualTree(e);
    }

    void OnDevicesChanged() => _devicesChanged = true;

    void OnDeactivated(object? sender, EventArgs e) => _keys.Clear();

    // ------------------------------------------------------------------ devices

    void SyncDevices()
    {
        _devicesChanged = false;
        var items = new List<DeviceItem> { new(ControllerProfile.KeyboardId, Loc.Get("CtlKeyboard"), null, ControllerKind.Keyboard, false) };
        var pads = _pads?.Devices ?? [];
        PadInfo? fresh = null;
        foreach (var p in pads)
        {
            items.Add(new DeviceItem(p.Guid, $"{p.Name} \u2014 {ControlNames.Kind(p.Kind)}", p, p.Kind, p.IsGamepad));
            if (_knownPads.Add(p.InstanceId) && !_firstSync)
            {
                fresh = p;
            }
        }
        _knownPads.IntersectWith(pads.Select(p => p.InstanceId));
        // saved profiles of controllers that are not connected stay editable
        foreach (var saved in _store.Config.Controllers)
        {
            if (!items.Any(i => i.Id.Equals(saved.Id, StringComparison.OrdinalIgnoreCase)))
            {
                items.Add(new DeviceItem(saved.Id, Loc.Format("CsDisconnected", saved.Name.Length > 0 ? saved.Name : saved.Id), null, saved.Kind, saved.Bindings.Values.SelectMany(v => v).Any(b => b.StartsWith("pad:"))));
            }
        }

        // a controller that was just plugged in is selected (that is the automatic recognition the player sees);
        // on opening, the first connected controller is preferred over the keyboard
        string? want = fresh?.Guid ?? (_firstSync && pads.Count > 0 ? pads[0].Guid : _current?.Id);
        if (_current != null && fresh == null && !items.Any(i => i.Id == _current.Id))
        {
            want = ControllerProfile.KeyboardId;
        }

        _firstSync = false;
        _updatingUi = true;
        _device.ItemsSource = items;
        var sel = items.FirstOrDefault(i => i.Id == want) ?? items[0];
        _device.SelectedItem = sel;
        _updatingUi = false;
        if (sel.Id != _current?.Id || sel.Pad?.InstanceId != _current?.Pad?.InstanceId)
        {
            Select(sel);
        }

        if (fresh != null)
        {
            _status.Text = Loc.Format("CsConnected", fresh.Name, MappingSource(fresh));
        }
    }

    string MappingSource(PadInfo p)
    {
        string db = Loc.Get(p.IsGamepad ? "CsInSdlDb" : "CsNotInSdlDb");
        return $"{db}; {ProfileState(p.Guid, _store.FindSaved(p.Guid, p.Name) != null)}.";
    }

    string ProfileState(string id, bool saved)
        => _dirty.Contains(id) ? Loc.Get("CsProfileEdited")
            : _reset.Contains(id) ? Loc.Get("CsProfileDefaultUnsaved")
            : Loc.Get(saved ? "CsProfileSaved" : "CsProfileDefault");

    void RefreshDeviceInfo()
    {
        if (_current is not { } d)
        {
            return;
        }

        _deviceInfo.Text = d.IsKeyboard
            ? Loc.Format("CsKeyboardInfo", ProfileState(d.Id, _store.Config.Keyboard != null))
            : d.Pad is { } info
                ? $"{ControlNames.Kind(info.Kind)} \u00B7 {ControlNames.Model(info.Model)} \u00B7 {(Loc.Get(info.IsGamepad ? "CsSdlMapping" : "CsRawJoystick"))}{(info.HasTouchpad ? " \u00B7 touchpad" : "")} \u00B7 GUID {info.Guid}\n{MappingSource(info)}"
                : Loc.Format("CsSavedProfile", d.Id);
    }

    void Select(DeviceItem d)
    {
        CancelListen();
        _current = d;
        ControllerProfile p = ProfileOf(d);
        _profile = p;
        _compiled = new CompiledProfile(p);
        _status.Text = "";
        RefreshDeviceInfo();
        RefreshOptions();
        RefreshBindings();
    }

    /// <summary>A device's profile as edited on this screen (loaded on first use, kept until saved).</summary>
    ControllerProfile ProfileOf(DeviceItem d)
    {
        if (!_working.TryGetValue(d.Id, out ControllerProfile? p))
        {
            p = d.IsKeyboard ? _store.KeyboardProfile()
                : d.Pad is { } pad ? _store.ProfileFor(pad.Guid, pad.Name, pad.Kind, pad.IsGamepad)
                : _store.FindSaved(d.Id, "")?.Clone() ?? DefaultMappings.For(d.Id, d.Label, d.Kind, d.IsGamepad);
            // a profile found by name is stored under this controller's GUID from now on
            if (d.Pad is { } pp)
            {
                p.Id = pp.Guid;
                p.Name = pp.Name;
                p.Kind = pp.Kind;
            }
            _working[d.Id] = p;
        }

        return p;
    }

    /// <summary>The keyboard's profile as edited on this screen (the list's keyboard column).</summary>
    ControllerProfile KeyboardWorking()
    {
        if (!_working.TryGetValue(ControllerProfile.KeyboardId, out ControllerProfile? keyboard))
        {
            keyboard = _store.KeyboardProfile();
            _working[ControllerProfile.KeyboardId] = keyboard;
        }

        return keyboard;
    }

    /// <summary>The device of the list's controller column: the selected controller, else the first one connected
    /// (null: no controller).</summary>
    DeviceItem? ControllerColumnDevice()
    {
        if (_current is { IsKeyboard: false })
        {
            return _current;
        }

        if (_device.ItemsSource is IEnumerable<DeviceItem> items)
        {
            foreach (DeviceItem item in items)
            {
                if (!item.IsKeyboard && item.Pad != null)
                {
                    return item;
                }
            }
        }

        return null;
    }

    /// <summary>The profile a list column edits, null for the controller column without a controller.</summary>
    ControllerProfile? ColumnProfile(MappingColumn column)
        => column == MappingColumn.Keyboard ? KeyboardWorking() : ControllerColumnDevice() is { } d ? ProfileOf(d) : null;

    ControllerKind ColumnKind(MappingColumn column)
        => column == MappingColumn.Keyboard ? ControllerKind.Keyboard : ControllerColumnDevice()?.Kind ?? ControllerKind.Generic;

    // ------------------------------------------------------------------ editing

    /// <summary>The keyboard profile as edited on this screen (the stored one until it is changed), compiled.</summary>
    CompiledProfile KeyboardCompiled()
    {
        _keyboardCompiled ??= new CompiledProfile(KeyboardWorking());
        return _keyboardCompiled;
    }

    void Edit(Action<ControllerProfile> change)
    {
        if (_updatingUi)
        {
            return;
        }

        EditProfile(_profile, change, refreshOptions: false);
    }

    /// <summary>Changes one profile of this screen (the selected device's or a list column's) and refreshes.</summary>
    void EditProfile(ControllerProfile target, Action<ControllerProfile> change, bool refreshOptions)
    {
        change(target);
        if (ReferenceEquals(target, _profile))
        {
            _compiled = new CompiledProfile(_profile);
        }

        _keyboardCompiled = null;
        _dirty.Add(target.Id);
        _reset.Remove(target.Id);
        if (refreshOptions)
        {
            RefreshOptions();
        }

        RefreshBindings();
        RefreshDeviceInfo();
        RefreshSaveState();
        Changed?.Invoke();
    }

    void ResetProfile()
    {
        if (_current == null)
        {
            return;
        }

        CancelListen();
        var d = _current;
        var p = d.IsKeyboard ? DefaultMappings.Keyboard()
            : DefaultMappings.For(_profile.Id, _profile.Name, d.Pad?.Kind ?? d.Kind, d.Pad?.IsGamepad ?? d.IsGamepad);
        _working[d.Id] = _profile = p;
        _compiled = new CompiledProfile(p);
        _keyboardCompiled = null;
        _reset.Add(p.Id);
        _dirty.Remove(p.Id);
        RefreshOptions();
        RefreshBindings();
        RefreshDeviceInfo();
        RefreshSaveState();
        _status.Text = Loc.Get("CsResetDone");
        Changed?.Invoke();
    }

    void RefreshOptions()
    {
        _updatingUi = true;
        _swap.IsChecked = _profile.SwapConfirm;
        bool isPad = _current is { IsKeyboard: false };
        _gamepadOptions.IsVisible = isPad;
        _keyboardMotionOptions.IsVisible = !isPad;
        _motionSource.SelectedIndex = (int)_profile.MotionSource;
        _tiltAngle.Value = _profile.Tilt.MaxAngle;
        _tiltSpeed.Value = _profile.Tilt.Speed;
        _mouseSens.Value = _profile.Tilt.MouseSensitivity;
        _tiltAngleText.Text = $"{_tiltAngle.Value:0}\u00B0";
        _tiltSpeedText.Text = $"{_tiltSpeed.Value:0.00}x";
        _mouseSensText.Text = $"{_mouseSens.Value:0.00}x";
        _mouseLook.IsChecked = _profile.Tilt.MouseLook;
        _mouseInvert.IsChecked = _profile.Tilt.MouseInvertY;
        var mouse = _profile.Mouse;
        _mouseMode.SelectedIndex = (int)mouse.Mode;
        _mStickSens.Value = mouse.Sensitivity;
        _mStickDz.Value = mouse.Deadzone;
        _mStickCurve.Value = mouse.Curve;
        _mStickReturn.Value = mouse.ReturnMs;
        _mStickSensText.Text = $"{mouse.Sensitivity:0.00}x";
        _mStickDzText.Text = $"{mouse.Deadzone:P0}";
        _mStickCurveText.Text = $"{mouse.Curve:0.00}";
        _mStickReturnText.Text = $"{mouse.ReturnMs:0} ms";
        _mStickInvert.IsChecked = mouse.InvertY;
        _mouseModeNote.Text = Loc.Format("CsMouseNote", mouse.ToggleKey, mouse.ReleaseKey)
            + (mouse.Games.Count > 0 ? Loc.Format("CsMouseGames", string.Join(", ", mouse.Games.Select(g => $"{g.Key} ({MouseSettings.Label(Enum.TryParse<MouseMode>(g.Value, out var m) ? m : MouseMode.Motion)})"))) : "");
        _triggers.IsChecked = DefaultMappings.TriggersAsShoulders(_profile);
        _triggers.IsEnabled = _current?.IsGamepad == true;
        _touchpad.IsChecked = _profile.TouchpadEnabled;
        _touchpad.IsEnabled = _current?.Pad?.HasTouchpad != false; // unknown when disconnected
        _motion.IsChecked = _profile.MotionEnabled;
        _motion.IsEnabled = _motionOrientation.IsEnabled = _current?.Pad?.HasMotion != false;
        _motionOrientation.SelectedIndex = _profile.MotionOrientation == MotionOrientation.FlatIsUpright ? 1 : 0;
        _motionLive.Text = _current?.Pad is { HasMotion: false } ? Loc.Get("CsNoGyro") : "";
        _dzL.Value = _profile.LeftStick.Deadzone;
        _dzR.Value = _profile.RightStick.Deadzone;
        _sensL.Value = _profile.LeftStick.Sensitivity;
        _sensR.Value = _profile.RightStick.Sensitivity;
        _invertL.IsChecked = _profile.LeftStick.InvertY;
        _invertR.IsChecked = _profile.RightStick.InvertY;
        _dzLText.Text = $"{_dzL.Value:P0}";
        _dzRText.Text = $"{_dzR.Value:P0}";
        _sensLText.Text = $"{_sensL.Value:0.00}x";
        _sensRText.Text = $"{_sensR.Value:0.00}x";
        _updatingUi = false;
    }

    string ListeningText => _listenMode switch
    {
        ListenMode.Add => Loc.Get("CsListenAdd"),
        _ when _recorder is { RecordsCombination: true, Parts.Count: > 0 } recorder => string.Join(" + ", recorder.Parts.Select(b => ControlNames.Describe(b, ColumnKind(MappingColumn.Controller)))) + "\u2026",
        ListenMode.Combo => Loc.Get("CsListenCombo"),
        _ => Loc.Get("CsListen"),
    };

    // ------------------------------------------------------------------ the list

    /// <summary>The list's sections and their rows: the handheld's buttons, its top edge, the sticks, the touch areas,
    /// the virtual motion, the AR cards' keys, the PS TV's DualShock extras and the emulator's shortcuts. A control
    /// missing here (a new one) goes to the end, so every control always has a row.</summary>
    static readonly (string Title, VitaControl[] Controls)[] s_sections = BuildSections();

    static (string Title, VitaControl[] Controls)[] BuildSections()
    {
        var sections = new List<(string Title, VitaControl[] Controls)>
        {
            ("CsSectionButtons", [VitaControl.Up, VitaControl.Down, VitaControl.Left, VitaControl.Right, VitaControl.Triangle,
                VitaControl.Circle, VitaControl.Cross, VitaControl.Square, VitaControl.L, VitaControl.R, VitaControl.Select,
                VitaControl.Start, VitaControl.PS]),
            ("CsSectionTopEdge", [VitaControl.Power, VitaControl.VolumeUp, VitaControl.VolumeDown]),
            ("CsSectionLeftStick", [VitaControl.LStickUp, VitaControl.LStickDown, VitaControl.LStickLeft, VitaControl.LStickRight]),
            ("CsSectionRightStick", [VitaControl.RStickUp, VitaControl.RStickDown, VitaControl.RStickLeft, VitaControl.RStickRight]),
            ("CsSectionTouch", [VitaControl.TouchFront, VitaControl.TouchBack]),
            ("CsHeaderTilt", [VitaControl.TiltForward, VitaControl.TiltBack, VitaControl.TiltLeft, VitaControl.TiltRight,
                VitaControl.TwistLeft, VitaControl.TwistRight, VitaControl.MotionRecenter]),
            ("CsHeaderArCards", [VitaControl.ArZoomIn, VitaControl.ArZoomOut, VitaControl.ArGrabCard, VitaControl.ArPadMove, VitaControl.ArPanel]),
            ("CsSectionPsTv", [VitaControl.L2, VitaControl.R2, VitaControl.L3, VitaControl.R3]),
            ("CsHeaderHotkeys", [VitaControl.PauseEmulation]),
        };
        var listed = new HashSet<VitaControl>();
        foreach (var section in sections)
        {
            listed.UnionWith(section.Controls);
        }

        var rest = new List<VitaControl>();
        foreach (VitaControl control in VitaControls.All)
        {
            if (!listed.Contains(control))
            {
                rest.Add(control);
            }
        }

        if (rest.Count > 0)
        {
            var last = sections[^1];
            sections[^1] = (last.Title, [.. last.Controls, .. rest]);
        }

        return sections.ToArray();
    }

    /// <summary>A control the chosen model does not have: the PS TV's extras on the handheld, the touch areas and the
    /// top edge on the PS TV. Its row is dimmed and does not record.</summary>
    bool IsAbsent(VitaControl c) => _psTv
        ? c is VitaControl.TouchFront or VitaControl.TouchBack or VitaControl.Power or VitaControl.VolumeUp or VitaControl.VolumeDown
        : c is VitaControl.L2 or VitaControl.R2 or VitaControl.L3 or VitaControl.R3;

    static string Icon(VitaControl c) => c switch
    {
        VitaControl.Up => "\u2191",
        VitaControl.Down => "\u2193",
        VitaControl.Left => "\u2190",
        VitaControl.Right => "\u2192",
        VitaControl.Triangle => "\u25B3",
        VitaControl.Circle => "\u25CB",
        VitaControl.Cross => "\u2715",
        VitaControl.Square => "\u25A1",
        VitaControl.Select => "SE",
        VitaControl.Start => "ST",
        VitaControl.Power => "\u23FB",
        VitaControl.VolumeUp => "+",
        VitaControl.VolumeDown => "\u2212",
        >= VitaControl.LStickUp and <= VitaControl.RStickRight => "\u25C9",
        VitaControl.TouchFront => "\u25A2",
        VitaControl.TouchBack => "\u25A3",
        >= VitaControl.TiltForward and <= VitaControl.MotionRecenter => "\u21BB",
        >= VitaControl.ArZoomIn and <= VitaControl.ArPanel => "AR",
        VitaControl.PauseEmulation => "\u275A\u275A",
        _ => c.ToString(),
    };

    void RefreshBindings()
    {
        _bindingRows.Children.Clear();
        _rowOrder.Clear();
        _rowViews.Clear();
        _rowIcons.Clear();
        _liveRows.Clear();
        _motionRowsHeader = null;
        _hotkeyRowsHeader = null;
        ControllerProfile keyboard = KeyboardWorking();
        DeviceItem? controller = ControllerColumnDevice();
        ControllerProfile? pad = controller != null ? ProfileOf(controller) : null;
        foreach (var (title, controls) in s_sections)
        {
            var header = Header(Loc.Get(title));
            header.FontSize = 12;
            header.Foreground = LauncherTheme.Muted;
            header.Margin = new Thickness(14, 10, 8, 2);
            if (controls[0] == VitaControl.TiltForward)
            {
                _motionRowsHeader = header;
            }

            if (controls[0] == VitaControl.PauseEmulation)
            {
                _hotkeyRowsHeader = header;
            }

            _bindingRows.Children.Add(header);
            foreach (VitaControl control in controls)
            {
                _rowOrder.Add(control);
                Control row = BuildRow(control, keyboard, pad, controller);
                _rowViews[control] = row;
                _bindingRows.Children.Add(row);
            }
        }

        _padNote.Text = controller == null ? Loc.Get("CsNoControllerColumn") : Loc.Format("CsControllerColumnIs", controller.Label);
    }

    Control BuildRow(VitaControl c, ControllerProfile keyboard, ControllerProfile? pad, DeviceItem? controller)
    {
        bool selected = c == _selectedRow;
        bool absent = IsAbsent(c);
        var grid = RowGrid();
        grid.MinHeight = 32;
        var icon = new Border
        {
            Width = 24,
            Height = 24,
            CornerRadius = new CornerRadius(6),
            Background = Kit.B(static p => p.Background),
            BorderBrush = Kit.B(static p => p.BorderStrong),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = new TextBlock
            {
                Text = Icon(c),
                FontSize = 11,
                FontWeight = FontWeight.Bold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        _rowIcons[c] = icon;
        AddCell(grid, 0, icon);
        var name = new TextBlock { Text = ControlNames.Label(c), FontSize = 13, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 0) };
        if (absent)
        {
            name.Inlines = new Avalonia.Controls.Documents.InlineCollection
            {
                new Avalonia.Controls.Documents.Run(ControlNames.Label(c)),
                new Avalonia.Controls.Documents.Run("  " + Loc.Get(_psTv ? "CsTagNotOnPsTv" : "CsTagPsTvOnly")) { FontSize = 11, Foreground = LauncherTheme.Muted },
            };
        }

        AddCell(grid, 1, name);
        AddCell(grid, 2, BindingCell(c, MappingColumn.Keyboard, keyboard, ControllerKind.Keyboard));
        AddCell(grid, 3, pad != null && controller != null
            ? BindingCell(c, MappingColumn.Controller, pad, controller.Kind)
            : new TextBlock { Text = "\u2014", Foreground = LauncherTheme.Muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0) });
        var row = new Border
        {
            Child = grid,
            Padding = new Thickness(10, 2, 8, 2),
            BorderThickness = new Thickness(3, 0, 0, 0),
            BorderBrush = selected ? LauncherTheme.Accent : Brushes.Transparent,
            Background = selected ? Kit.B(static p => p.Highlight) : Brushes.Transparent,
            Opacity = absent ? 0.42 : 1,
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        ToolTip.SetTip(row, c == VitaControl.PauseEmulation ? Loc.Get("CsPauseTip") : Loc.Get("CsRemapTip"));
        row.PointerPressed += (_, e) =>
        {
            ChooseFromList(c, _column);
            e.Handled = true;
        };
        return row;
    }

    /// <summary>A control's bindings in one column: a chip per binding (with an x to remove it and a warning when another
    /// control uses the same input), "+" on the selected row to add one, a circled plus for a controller hotkey's combination.</summary>
    Control BindingCell(VitaControl c, MappingColumn column, ControllerProfile profile, ControllerKind kind)
    {
        bool current = c == _selectedRow && _column == column;
        bool listening = _listen == c && _listenColumn == column;
        var wrap = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 4, LineSpacing = 3, VerticalAlignment = VerticalAlignment.Center };
        if (listening)
        {
            wrap.Children.Add(new TextBlock { Text = ListeningText, Foreground = Kit.B(static p => p.Warn), FontSize = 12, FontWeight = FontWeight.SemiBold });
        }
        else if (profile.Bindings.TryGetValue(c.ToString(), out List<string>? bindings) && bindings.Count > 0)
        {
            foreach (string raw in bindings.ToArray())
            {
                wrap.Children.Add(Chip(c, profile, kind, raw));
            }
        }
        else
        {
            wrap.Children.Add(new TextBlock { Text = "\u2014", Foreground = LauncherTheme.Muted, FontSize = 12 });
        }

        if (c == _selectedRow && !listening && !IsAbsent(c))
        {
            var add = new Button { Content = "+", Padding = new Thickness(6, 0), FontSize = 12, MinHeight = 0 };
            ToolTip.SetTip(add, Loc.Get("CsAddTip"));
            add.Click += (_, _) =>
            {
                _column = column;
                BeginListen(c, ListenMode.Add, column);
            };
            wrap.Children.Add(add);
            if (column == MappingColumn.Controller && VitaControls.IsHotkey(c))
            {
                // a controller binds a hotkey to buttons held together, so no button the game uses is given up
                var combo = new Button { Content = "\u2295", Padding = new Thickness(6, 0), FontSize = 12, MinHeight = 0 };
                ToolTip.SetTip(combo, Loc.Get("CsComboTip"));
                combo.Click += (_, _) =>
                {
                    _column = column;
                    BeginListen(c, ListenMode.Combo, column);
                };
                wrap.Children.Add(combo);
            }
        }

        var cell = new Border
        {
            Child = wrap,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(4, 2),
            Margin = new Thickness(2, 1),
            BorderThickness = new Thickness(1),
            BorderBrush = current ? LauncherTheme.Accent : Brushes.Transparent,
            Background = current ? Kit.B(static p => p.Accent, 0.08) : Brushes.Transparent,
        };
        cell.PointerPressed += (_, e) =>
        {
            ChooseFromList(c, column);
            e.Handled = true;
        };
        return cell;
    }

    Control Chip(VitaControl c, ControllerProfile profile, ControllerKind kind, string raw)
    {
        string text = InputBinding.TryParse(raw, out InputBinding binding) ? ControlNames.Describe(binding, kind)
            : InputCombo.TryParse(raw, out InputCombo combo) ? ControlNames.Describe(combo, kind)
            : raw;
        List<string> others = OtherControlsUsing(profile, c, raw);
        bool warn = others.Count > 0;
        var remove = new Button { Content = "\u00D7", Padding = new Thickness(3, 0), FontSize = 11, MinHeight = 0, Background = Brushes.Transparent, BorderThickness = default };
        ToolTip.SetTip(remove, Loc.Get("CsRemoveOneTip"));
        remove.Click += (_, _) =>
        {
            CancelListen();
            EditProfile(profile, p => RemoveBinding(p, c, raw), refreshOptions: false);
        };
        // the text gives way in a narrow column (it ends in an ellipsis); the button keeps its whole width
        var content = new DockPanel();
        DockPanel.SetDock(remove, Dock.Right);
        content.Children.Add(remove);
        content.Children.Add(new TextBlock { Text = (warn ? "\u26A0 " : "") + text, FontSize = 11.5, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 84, Margin = new Thickness(0, 0, 2, 0), TextTrimming = TextTrimming.CharacterEllipsis });
        var chip = new Border
        {
            Child = content,
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(6, 1, 2, 1),
            BorderThickness = new Thickness(1),
            Background = warn ? Kit.B(static p => p.Warn, 0.1) : Kit.B(static p => p.SurfaceHigh),
            BorderBrush = warn ? Kit.B(static p => p.Warn) : Kit.B(static p => p.HighlightBorder),
        };
        if (warn)
        {
            ToolTip.SetTip(chip, Loc.Format("CsAlsoUsedBy", string.Join(", ", others)));
        }

        return chip;
    }

    /// <summary>The other controls of the same profile bound to the same input (a key repeated on two controls).</summary>
    static List<string> OtherControlsUsing(ControllerProfile profile, VitaControl c, string raw)
    {
        var others = new List<string>();
        foreach (VitaControl other in VitaControls.All)
        {
            if (other != c && profile.Bindings.TryGetValue(other.ToString(), out List<string>? list) && list.Contains(raw))
            {
                others.Add(ControlNames.Label(other));
            }
        }

        return others;
    }

    static void RemoveBinding(ControllerProfile profile, VitaControl c, string raw)
    {
        string key = c.ToString();
        if (profile.Bindings.TryGetValue(key, out List<string>? list) && list.Remove(raw) && list.Count == 0)
        {
            profile.Bindings.Remove(key);
        }
    }

    /// <summary>A row (or one of its cells) picked with the mouse: select it and wait for its new input.</summary>
    void ChooseFromList(VitaControl c, MappingColumn column)
    {
        _column = column;
        CancelListen();
        // the row is under the mouse: it is in view already and the list stays where it is
        SelectRow(c, bringIntoView: false);
        ListenSelected(ListenMode.Replace);
    }

    /// <summary>Selects a row: the picture outlines the control and turns to the face that has it; the keyboard and the
    /// controller (<paramref name="bringIntoView"/>) also scroll the list to it when it is out of view.</summary>
    void SelectRow(VitaControl c, bool bringIntoView = true)
    {
        _selectedRow = c;
        _layout.SelectedControl = c;
        if (VitaLayoutView.FaceOf(c, _psTv) is { } face && face != _layout.Side)
        {
            SetSide(face);
        }

        RefreshBindings();
        ShowSelection();
        if (!bringIntoView)
        {
            return;
        }

        // the rows were just built again: brought into view now, the new row (not laid out yet) would read as the top
        // of the list and send the list to the top
        Kit.BringIntoViewWhenLaidOut(this, () => _selectedRow == c && _rowViews.TryGetValue(c, out Control? row) ? row : null);
    }

    void MoveRow(int delta)
    {
        int index = _rowOrder.IndexOf(_selectedRow);
        int next = Math.Clamp(index + delta, 0, _rowOrder.Count - 1);
        SelectRow(_rowOrder[next]);
    }

    void SwitchColumn()
    {
        _column = _column == MappingColumn.Keyboard ? MappingColumn.Controller : MappingColumn.Keyboard;
        RefreshBindings();
        ShowSelection();
    }

    /// <summary>Waits for the selected row's new input in the chosen column (not on a control the model lacks, nor on
    /// the controller column without a controller).</summary>
    void ListenSelected(ListenMode mode)
    {
        if (IsAbsent(_selectedRow))
        {
            _status.Text = _psTv
                ? Loc.Format("CsNotOnPsTv", ControlNames.Label(_selectedRow))
                : Loc.Format("CsOnlyOnPsTv", ControlNames.Label(_selectedRow));
            return;
        }

        BeginListen(_selectedRow, mode, _column);
    }

    void ClearSelected()
    {
        if (ColumnProfile(_column) is not { } profile)
        {
            return;
        }

        CancelListen();
        VitaControl c = _selectedRow;
        EditProfile(profile, p => p.Set(c, null), refreshOptions: false);
        ShowSelection();
    }

    /// <summary>The status line for the selected row: its keyboard and controller bindings.</summary>
    void ShowSelection()
    {
        string keyboard = DescribeIn(MappingColumn.Keyboard, _selectedRow);
        string controller = DescribeIn(MappingColumn.Controller, _selectedRow);
        _status.Text = Loc.Format("CsSelectionStatus", ControlNames.Label(_selectedRow), keyboard, controller);
    }

    string DescribeIn(MappingColumn column, VitaControl c)
    {
        if (ColumnProfile(column) is not { } profile)
        {
            return "\u2014";
        }

        ControllerKind kind = ColumnKind(column);
        var list = profile.Get(c).Select(b => ControlNames.Describe(b, kind))
            .Concat(profile.GetCombos(c).Select(k => ControlNames.Describe(k, kind))).ToList();
        return list.Count == 0 ? "\u2014" : string.Join(", ", list);
    }

    void SetModel(bool psTv)
    {
        _psTv = psTv;
        _layout.PsTvModel = psTv;
        StyleSegment(_modelVita, _modelTv, psTv);
        CancelListen();
        RefreshBindings();
    }

    void SetSide(VitaLayoutSide side)
    {
        _layout.Side = side;
        StyleSegment(_sideFront, _sideBack, side == VitaLayoutSide.Back);
    }

    /// <summary>
    /// The list from the keyboard: Up / Down move through the rows, Left / Right switch between the keyboard and the controller
    /// column, Enter waits for the new input, Delete clears the binding. False when the key is not one of them.
    /// </summary>
    bool NavigateWithKey(Key key)
    {
        switch (key)
        {
            case Key.Up:
                MoveRow(-1);
                return true;
            case Key.Down:
                MoveRow(1);
                return true;
            case Key.Left or Key.Right:
                SwitchColumn();
                return true;
            case Key.Enter:
                ListenSelected(ListenMode.Replace);
                return true;
            case Key.Delete:
                ClearSelected();
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// The list from a controller (its button just pressed): the D-pad moves through the rows and switches the column,
    /// South waits for the new input, East cancels a keyboard recording (a controller recording records East). South
    /// and East only act while the D-pad is in use (moved in the last <see cref="PadListMs"/>): pressing the buttons to
    /// watch them light up on the picture must not start a recording.
    /// </summary>
    internal void PadNavigate(PadButton button)
    {
        bool dpad = button is PadButton.DpadUp or PadButton.DpadDown or PadButton.DpadLeft or PadButton.DpadRight;
        long now = Environment.TickCount64;
        if (dpad)
        {
            _lastPadMove = now;
        }
        else if (now - _lastPadMove > PadListMs)
        {
            return;
        }

        if (_listen != null)
        {
            if (button == PadButton.East && _listenColumn == MappingColumn.Keyboard)
            {
                CancelListen();
                _status.Text = Loc.Get("CsCancelled");
            }

            return;
        }

        switch (button)
        {
            case PadButton.DpadUp:
                MoveRow(-1);
                break;
            case PadButton.DpadDown:
                MoveRow(1);
                break;
            case PadButton.DpadLeft or PadButton.DpadRight:
                SwitchColumn();
                break;
            case PadButton.South:
                ListenSelected(ListenMode.Replace);
                break;
        }
    }

    // ------------------------------------------------------------------ listening for a binding

    void OnLayoutClicked(VitaControl c, bool right, Point normalised)
    {
        if (right && c is VitaControl.TouchFront or VitaControl.TouchBack)
        {
            Edit(p =>
            {
                if (c == VitaControl.TouchFront)
                {
                    p.TouchFrontX = (float)Math.Round(normalised.X, 3);
                    p.TouchFrontY = (float)Math.Round(normalised.Y, 3);
                }
                else
                {
                    p.TouchBackX = (float)Math.Round(normalised.X, 3);
                    p.TouchBackY = (float)Math.Round(normalised.Y, 3);
                }
            });
            _status.Text = Loc.Format("CsTouchPoint", ControlNames.Label(c), normalised.X, normalised.Y);
            return;
        }

        // the picture picks the same row as the list: each quarter of a stick is one of its directions
        ChooseFromList(c, _column);
    }

    /// <summary>Starts waiting for the input to bind to <paramref name="c"/> (a combination records on the
    /// controller column, the rest on the selected device's column).</summary>
    public void BeginListen(VitaControl c, ListenModeArg mode = ListenModeArg.Replace) =>
        BeginListen(c, mode switch
        {
            ListenModeArg.Add => ListenMode.Add,
            ListenModeArg.Combo => ListenMode.Combo,
            _ => ListenMode.Replace
        }, mode == ListenModeArg.Combo || _current is { IsKeyboard: false } ? MappingColumn.Controller : MappingColumn.Keyboard);

    public enum ListenModeArg
    {
        Replace, Add, Combo
    }

    void BeginListen(VitaControl c, ListenMode mode, MappingColumn column)
    {
        DeviceItem? controller = ControllerColumnDevice();
        if (column == MappingColumn.Controller && controller == null)
        {
            _status.Text = Loc.Get("CsNoControllerColumn");
            return;
        }

        _listen = c;
        _listenMode = mode;
        _listenColumn = column;
        _column = column;
        _selectedRow = c;
        _listenUntil = DateTime.UtcNow.AddSeconds(8);
        _listenSince = DateTime.UtcNow;
        _layout.ListeningControl = c;
        _layout.SelectedControl = c;
        if (column == MappingColumn.Controller && controller?.Pad is { } pad && _pads != null)
        {
            _pads.TryGetState(pad.InstanceId, _baseline);
        }
        else
        {
            _baseline.Clear();
        }

        RecordMode recordMode = mode switch
        {
            ListenMode.Add => RecordMode.Add,
            ListenMode.Combo => RecordMode.Combo,
            _ => RecordMode.Replace,
        };
        _recorder = column == MappingColumn.Controller ? new BindingRecorder(c, recordMode, controller: true, _baseline) : null;
        bool holdCombo = _recorder is { RecordsCombination: true };
        _status.Text = Loc.Format("CsListenStatus", ControlNames.Label(c), Loc.Get(column == MappingColumn.Keyboard ? "CsPressKey" : holdCombo ? "CsHoldCombo" : "CsPressButton"));
        RefreshBindings();
        Focus();
    }

    void CancelListen()
    {
        if (_listen == null)
        {
            return;
        }

        _listen = null;
        _recorder = null;
        _layout.ListeningControl = null;
        RefreshBindings();
    }

    void Bound(InputBinding b)
    {
        var c = _listen!.Value;
        var mode = _listenMode;
        MappingColumn column = _listenColumn;
        _listen = null;
        _recorder = null;
        _layout.ListeningControl = null;
        if (ColumnProfile(column) is not { } target)
        {
            RefreshBindings();
            return;
        }

        EditProfile(target, p =>
        {
            if (mode == ListenMode.Add)
            {
                p.Add(c, b);
            }
            else
            {
                p.Set(c, b);
            }
        }, refreshOptions: false);
        var shared = VitaControls.All.Where(o => o != c && target.Has(o, b)).Select(ControlNames.Label).ToList();
        _status.Text = $"{ControlNames.Label(c)} = {ControlNames.Describe(b, ColumnKind(column))}"
                       + (shared.Count > 0 ? Loc.Format("CsAlsoPresses", string.Join(", ", shared)) : "");
    }

    /// <summary>A controller recording finished: a single input goes through <see cref="Bound"/>; a combination
    /// (every button released) replaces or joins the control's bindings as the recording's mode says.</summary>
    void Recorded(RecordedInput recorded)
    {
        if (recorded.Combo is not { } combo)
        {
            _listenMode = recorded.Replace ? ListenMode.Replace : ListenMode.Add;
            Bound(recorded.Single!.Value);
            return;
        }
        var c = _listen!.Value;
        _listen = null;
        _recorder = null;
        _layout.ListeningControl = null;
        if (ColumnProfile(MappingColumn.Controller) is { } target)
        {
            EditProfile(target, p => BindingRecorder.Apply(p, c, recorded), refreshOptions: false);
        }

        _status.Text = Loc.Format("CsHeldTogether", ControlNames.Label(c), ControlNames.Describe(combo, ColumnKind(MappingColumn.Controller)));
    }

    void OnKeyDown(object? sender, KeyEventArgs e)
    {
        var name = KeyNames.FromAvalonia(e.PhysicalKey, e.Key);
        if (_listen != null)
        {
            if (e.Key == Key.Escape)
            {
                CancelListen();
                _status.Text = Loc.Get("CsCancelled");
                e.Handled = true;
                return;
            }
            if (_listenColumn == MappingColumn.Keyboard && name != null)
            {
                Bound(InputBinding.OfKey(name));
                e.Handled = true;
                return;
            }
        }
        else if (e.Source is not TextBox && e.Source is not Slider && e.Source is not ComboBox && NavigateWithKey(e.Key))
        {
            e.Handled = true;
        }

        if (name != null)
        {
            // the keyboard drives the Vita together with the controller (as in the game): its keys always count
            _keys.Add(name);
            // keep the arrow keys / space from moving the focus while the keyboard is being tested
            bool keyboardInput = _current?.IsKeyboard == true || KeyboardCompiled().Profile.Bindings.Values.Any(list => list.Contains("key:" + name));
            if (keyboardInput && e.Source is not TextBox && e.Source is not Slider && e.Source is not ComboBox)
            {
                e.Handled = true;
            }
        }
    }

    /// <summary>
    /// While a keyboard binding is being recorded, a mouse button binds too ("key:MouseRight"): the right, middle and
    /// side buttons anywhere, the left one only on the Vita picture (a left click elsewhere is the user working the
    /// screen: Cancel, another row).
    /// </summary>
    void OnPointerPressedListen(object? sender, PointerPressedEventArgs e)
    {
        if (_listen == null || _listenColumn != MappingColumn.Keyboard || (DateTime.UtcNow - _listenSince).TotalMilliseconds < 250)
        {
            return;
        }

        var kind = e.GetCurrentPoint(null).Properties.PointerUpdateKind;
        string? name = kind switch
        {
            PointerUpdateKind.LeftButtonPressed when _layout.IsPointerOver => "MouseLeft",
            PointerUpdateKind.RightButtonPressed => "MouseRight",
            PointerUpdateKind.MiddleButtonPressed => "MouseMiddle",
            PointerUpdateKind.XButton1Pressed => "Mouse4",
            PointerUpdateKind.XButton2Pressed => "Mouse5",
            _ => null,
        };
        if (name == null)
        {
            return;
        }

        Bound(InputBinding.OfKey(name));
        e.Handled = true;
    }

    void OnKeyUp(object? sender, KeyEventArgs e)
    {
        if (KeyNames.FromAvalonia(e.PhysicalKey, e.Key) is { } name)
        {
            _keys.Remove(name);
        }
    }

    /// <summary>Test hook: selects the device with this id ("keyboard" or a GUID).</summary>
    public bool SelectDevice(string id)
    {
        if (_devicesChanged)
        {
            SyncDevices();
        }

        if (_device.ItemsSource is not IEnumerable<DeviceItem> items || items.FirstOrDefault(i => i.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) is not { } d)
        {
            return false;
        }

        _device.SelectedItem = d;
        return true;
    }

    /// <summary>Test hook: changes the current profile as the option controls would.</summary>
    public void EditProfile(Action<ControllerProfile> change)
    {
        Edit(change);
        RefreshOptions();
    }

    /// <summary>Tests: the Vita picture.</summary>
    internal VitaLayoutView Layout => _layout;

    /// <summary>Tests: the control chosen in the list / on the picture.</summary>
    internal VitaControl? SelectedControl => _selectedRow;

    /// <summary>Tests: the list column chosen.</summary>
    internal MappingColumn SelectedColumn => _column;

    /// <summary>Tests: the control waiting for its new input, null when none.</summary>
    internal VitaControl? ListeningControl => _listen;

    /// <summary>Tests: the controls listed, in the list's order.</summary>
    internal IReadOnlyList<VitaControl> ListedControls => _rowOrder;

    /// <summary>Tests: the keyboard bindings of a control as edited on this screen.</summary>
    internal IReadOnlyList<InputBinding> KeyboardBindings(VitaControl c) => KeyboardWorking().Get(c).ToList();

    /// <summary>Tests: chooses the PS TV (true) or the handheld model above the picture.</summary>
    internal void ChooseModel(bool psTv) => SetModel(psTv);

    /// <summary>Tests: shows the front or the back of the console.</summary>
    internal void ChooseFace(VitaLayoutSide side) => SetSide(side);

    /// <summary>Runs one update immediately (tests render right after changing the state).</summary>
    public void Pump() => Tick();

    /// <summary>Test hook: scrolls the option list to the motion settings (<paramref name="rows"/> = to the tilt
    /// binding rows).</summary>
    public void ShowMotion(bool rows)
    {
        if (rows)
        {
            _bindingRows.Children[^1].BringIntoView();
            _motionRowsHeader?.BringIntoView();
        }
        else
        {
            _keyboardMotionOptions.BringIntoView();
        }
    }

    /// <summary>Test hook: scrolls the option list to the emulator hotkey rows (the end of the list).</summary>
    public void ShowHotkeys()
    {
        _bindingRows.Children[^1].BringIntoView();
        _hotkeyRowsHeader?.BringIntoView();
    }

    // ------------------------------------------------------------------ live update

    void Tick()
    {
        if (_devicesChanged)
        {
            SyncDevices();
        }

        if (++_ticks % 15 == 0)
        {
            _layout.Blink();
        }

        PadSnapshot? pad = null;
        if (_current?.Pad is { } info && _pads != null && _pads.TryGetState(info.InstanceId, _snap))
        {
            pad = _snap;
        }

        var keys = _current?.IsKeyboard == true ? _keys : null;

        // the controller of the list's controller column records the bindings and moves through the list
        PadSnapshot? columnPad = null;
        if (ControllerColumnDevice()?.Pad is { } columnInfo && _pads != null)
        {
            columnPad = pad != null && columnInfo.InstanceId == _current?.Pad?.InstanceId ? pad
                : _pads.TryGetState(columnInfo.InstanceId, _columnSnap) ? _columnSnap : null;
        }

        if (_listen != null)
        {
            if (DateTime.UtcNow > _listenUntil)
            {
                CancelListen();
                _status.Text = Loc.Get("CsNoInput");
            }
            else if (columnPad != null && _recorder is { } recorder)
            {
                // a pad binding of the other view (raw vs gamepad) would never fire: InputCapture follows the device.
                // A hotkey waits for its whole combination (every button released): L3, then R3 is "L3 + R3" only.
                int partsBefore = recorder.Parts.Count;
                if (recorder.Update(columnPad, Environment.TickCount64) is { } recorded)
                {
                    Recorded(recorded);
                }
                else if (recorder.Parts.Count != partsBefore)
                {
                    _listenUntil = DateTime.UtcNow.AddSeconds(8);
                    RefreshBindings();
                }
            }
        }

        if (columnPad != null)
        {
            NavigateWithPad(columnPad);
        }

        // the live picture is what the game would get: the keyboard's keys and the selected controller summed
        var m = _current?.IsKeyboard == true
            ? InputMapper.Map(_compiled, pad, keys)
            : InputMapper.MapTogether(KeyboardCompiled(), _keys, _compiled, pad);
        float V(VitaControl c) => InputMapper.Value(_compiled, c, pad, keys);
        var rawL = (V(VitaControl.LStickRight) - V(VitaControl.LStickLeft), V(VitaControl.LStickDown) - V(VitaControl.LStickUp));
        var rawR = (V(VitaControl.RStickRight) - V(VitaControl.RStickLeft), V(VitaControl.RStickDown) - V(VitaControl.RStickUp));
        if (_profile.LeftStick.InvertY)
        {
            rawL.Item2 = -rawL.Item2;
        }

        if (_profile.RightStick.InvertY)
        {
            rawR.Item2 = -rawR.Item2;
        }

        _layout.TapPointFront = _compiled[VitaControl.TouchFront].Length > 0 ? new Point(_profile.TouchFrontX, _profile.TouchFrontY) : null;
        _layout.TapPointBack = _compiled[VitaControl.TouchBack].Length > 0 ? new Point(_profile.TouchBackX, _profile.TouchBackY) : null;
        _layout.SetState(m, rawL, rawR, _profile.LeftStick.Deadzone, _profile.RightStick.Deadzone);

        if (_current?.IsKeyboard == true)
        {
            // the virtual motion as the game would get it from these keys
            _tiltPreview.Settings = _profile.Tilt;
            _tiltPreview.SetControls(_compiled, null, keys);
            long now = (long)(_tiltClock.Elapsed.TotalMilliseconds * 1000);
            while (_tiltPreview.Generate(now, _tiltScratch) == _tiltScratch.Length)
            {
            }
            if (_ticks % 6 == 0)
            {
                var (tp, tr, ty) = _tiltPreview.Angles;
                var g = VirtualMotion.Gravity(_tiltPreview.Pose);
                _tiltLive.Text = _profile.MotionSource is MotionSourceMode.Off or MotionSourceMode.Controller
                    ? Loc.Get("CsKbNoMotion")
                    : Loc.Format("CsTiltLive", tp, tr, ty, g.X, g.Y, g.Z);
            }
        }

        if (_ticks % 6 == 0 && pad is { HasMotion: true })
        {
            // live motion in the Vita's axes, as the game will see it
            var s = MotionAxes.FromGamepad(0, pad.Accel, pad.Gyro, _profile.MotionOrientation);
            var a = s.Acceleration;
            float pitch = MathF.Atan2(-a.Y, -a.Z) * 180 / MathF.PI, roll = MathF.Atan2(a.X, MathF.Sqrt(a.Y * a.Y + a.Z * a.Z)) * 180 / MathF.PI;
            _motionLive.Text = _profile.MotionEnabled
                ? Loc.Format("CsGyroLive", pitch, roll, s.AngularVelocity.Length() * 180 / MathF.PI, a.X, a.Y, a.Z)
                : Loc.Get("CsGyroOff");
        }

        if (_listen == null && _ticks % 6 == 0 && (m.State.Buttons != 0 || m.FrontCount + m.BackCount > 0))
        {
            _status.Text = Loc.Format("CsPressed", Pressed(m.State.Buttons)) + (m.FrontCount > 0 ? Loc.Format("CsFrontTouch", m.FrontCount) : "") + (m.BackCount > 0 ? Loc.Format("CsBackTouch", m.BackCount) : "");
        }

        if (_ticks % 3 == 0)
        {
            ShowLiveRows(m, V);
        }

        TickedForTests?.Invoke();
    }

    static readonly PadButton[] s_navigationButtons = [PadButton.DpadUp, PadButton.DpadDown, PadButton.DpadLeft, PadButton.DpadRight, PadButton.South, PadButton.East];

    /// <summary>The list's buttons of the controller just pressed (the state is followed while recording too, so a
    /// button held across the end of a recording does not act again).</summary>
    void NavigateWithPad(PadSnapshot pad)
    {
        foreach (PadButton button in s_navigationButtons)
        {
            bool down = pad.Buttons[(int)button];
            bool pressed = down && !_navPrevious[(int)button];
            _navPrevious[(int)button] = down;
            if (pressed)
            {
                PadNavigate(button);
            }
        }
    }

    /// <summary>Lights the icon of the rows pressed right now (the same input as the picture).</summary>
    void ShowLiveRows(in MappedInput m, Func<VitaControl, float> value)
    {
        foreach (var (control, icon) in _rowIcons)
        {
            VitaButtons bit = VitaControls.Button(control);
            bool live = bit != 0 ? (m.State.Buttons & bit) != 0
                : control == VitaControl.TouchFront ? m.FrontCount > 0
                : control == VitaControl.TouchBack ? m.BackCount > 0
                : control is >= VitaControl.LStickUp and <= VitaControl.RStickRight && value(control) >= 0.5f;
            if (live == _liveRows.Contains(control))
            {
                continue;
            }

            if (live)
            {
                _liveRows.Add(control);
                icon.Background = LiveBrush;
            }
            else
            {
                _liveRows.Remove(control);
                icon.Background = Kit.B(static p => p.Background);
            }
        }
    }

    static readonly IBrush LiveBrush = new SolidColorBrush(Color.Parse("#3D7BFF"));

    /// <summary>Tests: runs at the end of every live-preview tick.</summary>
    internal Action? TickedForTests { get; set; }

    static string Pressed(VitaButtons b)
    {
        var names = new List<string>();
        foreach (var c in VitaControls.All)
        {
            var bit = VitaControls.Button(c);
            if (bit != 0 && (b & bit) != 0)
            {
                names.Add(ControlNames.Label(c));
            }
        }
        return names.Count == 0 ? "\u2014" : string.Join(", ", names);
    }

    // ------------------------------------------------------------------ saving

    /// <summary>Writes the edited profiles to input.json (devices reset to default lose their saved profile).</summary>
    public void Save()
    {
        CancelListen();
        if (_dirty.Count == 0 && _reset.Count == 0)
        {
            return;
        }

        foreach (var id in _reset)
        {
            _store.Remove(id);
        }

        foreach (var p in _working.Values)
        {
            if (_dirty.Contains(p.Id))
            {
                _store.Put(p);
            }
        }

        _store.Save();
        _dirty.Clear();
        _reset.Clear();
        RefreshDeviceInfo();
        RefreshSaveState();
    }

    /// <summary>The Save button: writes input.json now and says so.</summary>
    public void SaveNow()
    {
        Save();
        _status.Text = Loc.Get("CsSaveDone");
    }

    public bool HasChanges => _dirty.Count > 0 || _reset.Count > 0;

    /// <summary>The note next to the Save button ("saved" / "unsaved changes").</summary>
    public string SaveStateText => _saveState.Text ?? "";

    /// <summary>The Save button can be clicked (there is something to save).</summary>
    public bool CanSave => _save.IsEnabled;

    void RefreshSaveState()
    {
        bool changes = HasChanges;
        _save.IsEnabled = changes;
        _saveState.Text = Loc.Get(changes ? "CsSaveUnsaved" : "CsSaveSaved");
        _saveState.Foreground = changes ? new SolidColorBrush(Color.Parse("#FFB547")) : LauncherTheme.Muted;
    }
}
