using VitaSharp.Core.Host;
using VitaSharp.Core.Input;
using VitaSharp.Core.Util;

namespace VitaSharp.Desktop.Input;

/// <summary>
/// Keyboard + controllers of the game window mapped onto the Vita through the profiles of input.json (defaults when
/// a device has none). Every connected controller drives the Vita at once; keys come from the window's key events.
/// Thread-safe: the emulator polls from its own threads. Also the motion source (SceMotion): the gyroscope and
/// accelerometer of the first controller that has them, else the tilt keys and mouse look (<see cref="VirtualMotion"/>),
/// as the keyboard profile's <see cref="ControllerProfile.MotionSource"/> chooses.
/// </summary>
public sealed class HostInput : IMotionSource, IMultiControllerInput, IControllerVibration, IControllerLightBar, IDisposable
{
    readonly object _lock = new();
    readonly InputProfileStore _store;
    CompiledProfile _keyboard;
    int _revision;
    readonly HashSet<string> _keys = new();
    /// <summary>The keys the game reads while the cards mode keeps its own keys to itself (ArCardsInput.GameKeys).</summary>
    readonly HashSet<string> _gameKeys = new();
    readonly SdlGamepads? _pads;
    readonly bool _ownsPads;
    readonly Dictionary<int, CompiledProfile> _padProfiles = new();
    readonly PadSnapshot _scratch = new();
    PadSnapshot? _fallback;
    CompiledProfile? _fallbackProfile;
    int _motionPad = -1;
    ulong _motionAfter;
    readonly PadMotionSample[] _motionBuf = new PadMotionSample[SdlGamepads.MotionCapacity];
    readonly VirtualMotion _virtual;
    bool _virtualLogged;
    readonly MouseStick _mouse;
    string? _titleId;
    MouseMode _mouseMode;

    public static string ConfigPath(string dataRoot) => Path.Combine(dataRoot, InputProfileStore.FileName);

    /// <param name="pads">Controller backend to share (pad-test); null = start one when <paramref name="controllers"/> is set.</param>
    public HostInput(string dataRoot, bool controllers = true, SdlGamepads? pads = null)
    {
        _store = InputProfileStore.Load(ConfigPath(dataRoot));
        _keyboard = new CompiledProfile(_store.KeyboardProfile());
        VitaSharp.Core.Host.ArCards.ArCardsInput.ReportKeyConflicts(_keyboard.Profile);
        _virtual = new VirtualMotion(_keyboard.Profile.Tilt);
        _mouse = new MouseStick(_keyboard.Profile.Mouse);
        _mouseMode = _keyboard.Profile.Mouse.ModeFor(null);
        _revision = _store.Revision;
        if (_store.Config.Keyboard != null || _store.Config.Controllers.Count > 0)
        {
            Log.Info($"Input: profiles from {ConfigPath(dataRoot)} (keyboard {(_store.Config.Keyboard != null ? "custom" : "default")}, {_store.Config.Controllers.Count} controller profile(s))");
        }

        if (pads != null)
        {
            _pads = pads.Available ? pads : null;
        }
        else if (controllers)
        {
            _pads = new SdlGamepads(dataRoot);
            _ownsPads = true;
            if (!_pads.Available)
            {
                _pads.Dispose();
                _pads = null;
            }
        }
    }

    /// <summary>True when SDL reads the controllers; otherwise the window feeds them through <see cref="SetFallbackPad"/>.</summary>
    public bool ControllersAvailable => _pads != null;

    /// <summary>
    /// The F8 capture's "input:" line (context.txt): the keyboard's mapping and each connected controller's, control by
    /// control as input.json stores them, and whether it is the saved one or the default (no path, no GUID).
    /// </summary>
    public string CaptureLine()
    {
        var line = new System.Text.StringBuilder();
        lock (_lock)
        {
            line.Append("keyboard (").Append(_store.Config.Keyboard != null ? "saved" : "default").Append("): ");
            AppendBindings(line, _keyboard.Profile);
            if (_pads != null)
            {
                foreach (PadInfo info in _pads.Devices)
                {
                    bool saved = _store.FindSaved(info.Guid, info.Name) != null;
                    line.Append(" | controller '").Append(info.Name).Append("' (").Append(saved ? "saved" : "default").Append("): ");
                    AppendBindings(line, ProfileFor(info).Profile);
                }
            }
        }

        return line.ToString();
    }

    static void AppendBindings(System.Text.StringBuilder line, ControllerProfile profile)
    {
        bool first = true;
        foreach (VitaControl control in VitaControls.All)
        {
            if (!profile.Bindings.TryGetValue(control.ToString(), out List<string>? bindings) || bindings.Count == 0)
            {
                continue;
            }

            if (!first)
            {
                line.Append(' ');
            }

            first = false;
            line.Append(control).Append('=').Append(string.Join(',', bindings));
        }

        if (first)
        {
            line.Append("(none)");
        }
    }

    public void KeyChanged(string key, bool down)
    {
        bool panelKey = false;
        lock (_lock)
        {
            if (down)
            {
                _keys.Add(key);
            }
            else
            {
                _keys.Remove(key);
            }
            // "Ativar cartas VR": the tilt / twist / zoom / hold-card / re-centre keys (and the 5 of the number row) move
            // the virtual Vita; nothing of this runs with the option off
            // with "Cliques e toques so para o jogo" on, M + pointer does not hold a card (a mouse gesture); the keys
            // still move the Vita
            if (ArCards is { } arCards)
            {
                VitaSharp.Core.Host.ArCards.ArHeldControls arHeld = VitaSharp.Core.Host.ArCards.ArCardsInput.Held(_keyboard, _keys);
                arCards.SetKeys(_keys, arHeld with { Panel = false, Grab = arHeld.Grab && ArMouse != null });
            }
            if (ArSwitch != null)
            {
                bool held = InputMapper.Value(_keyboard, VitaControl.ArPanel, null, _keys) >= 0.5f;
                panelKey = held && !_arPanelHeld;
                _arPanelHeld = held;
            }
            // tilt keys take effect (and a quick re-centre tap is seen) even between two SceMotion polls
            if (SourceMode is not (MotionSourceMode.Off or MotionSourceMode.Controller))
            {
                UpdateVirtualControls();
            }
        }

        if (panelKey)
        {
            ArPanelKey?.Invoke();
        }
    }

    /// <summary>Controller state from another backend (GLFW gamepads) when SDL is not available; null = none.</summary>
    public void SetFallbackPad(PadSnapshot? state, string guid, string name)
    {
        lock (_lock)
        {
            if (state == null)
            {
                _fallback = null;
                return;
            }
            _fallback ??= new PadSnapshot();
            state.CopyTo(_fallback);
            if (_fallbackProfile == null || _fallbackProfile.Profile.Id != guid)
            {
                var kind = ControllerClassifier.Classify(guid, name);
                _fallbackProfile = new CompiledProfile(_store.ProfileFor(guid, name, kind, true));
            }
        }
    }

    /// <summary>input.json changed (the launcher's Controles screen, F4, another process): the keyboard and every
    /// controller take the new mapping at once, without restarting the game. Called under _lock.</summary>
    void ReloadIfChanged()
    {
        if (!_store.CheckChanged(ref _revision))
        {
            return;
        }

        _keyboard = new CompiledProfile(_store.KeyboardProfile());
        VitaSharp.Core.Host.ArCards.ArCardsInput.ReportKeyConflicts(_keyboard.Profile);
        _virtual.Settings = _keyboard.Profile.Tilt;
        _mouse.Settings = _keyboard.Profile.Mouse;
        _mouseMode = _keyboard.Profile.Mouse.ModeFor(_titleId);
        _padProfiles.Clear();
        _fallbackProfile = null;
        Log.Info("Input: input.json changed, mapping reloaded");
    }

    CompiledProfile ProfileFor(PadInfo info)
    {
        if (!_padProfiles.TryGetValue(info.InstanceId, out var p) || p.Profile.Id != info.Guid)
        {
            var profile = _store.ProfileFor(info.Guid, info.Name, info.Kind, info.IsGamepad);
            _padProfiles[info.InstanceId] = p = new CompiledProfile(profile);
            Log.Info($"Input: {info.Name}: {(_store.FindSaved(info.Guid, info.Name) != null ? "saved profile" : "default mapping")}");
        }
        return p;
    }

    /// <summary>The keyboard's sticks travel like a real stick's (KeyStickSlew).</summary>
    readonly KeyStickSlew _keySlew = new();

    /// <summary>Current Vita input from the keyboard and every controller.</summary>
    public MappedInput Poll()
    {
        lock (_lock)
        {
            ReloadIfChanged();
            var m = InputMapper.Map(_keyboard, null, VitaSharp.Core.Host.ArCards.ArCardsInput.GameKeys(_keyboard, _keys, ArCards, _gameKeys));
            _keySlew.Apply(ref m, System.Diagnostics.Stopwatch.GetTimestamp(), System.Diagnostics.Stopwatch.Frequency);
            // "Ativar cartas VR": the controller moves the virtual Vita first; while R3 gives it the right stick, that
            // stick and L2/R2 do not reach the game (nothing of this with the option off)
            if (ArCards != null)
            {
                FeedArCards(ArCards);
            }

            if (_pads != null)
            {
                int k = 0;
                foreach (var info in _pads.Devices)
                {
                    if (!_pads.TryGetState(info.InstanceId, _scratch))
                    {
                        continue;
                    }

                    VitaSharp.Core.Host.ArCards.ArCardsInput.HideVitaControlsFromGame(_scratch, ArCards);
                    m = InputMapper.Combine(m, InputMapper.Map(ProfileFor(info), _scratch, null), 100 * ++k);
                }
            }
            else if (_fallback != null && _fallbackProfile != null)
            {
                // a copy: the window's fallback state stays whole for the next read
                _fallback.CopyTo(_scratch);
                VitaSharp.Core.Host.ArCards.ArCardsInput.HideVitaControlsFromGame(_scratch, ArCards);
                m = InputMapper.Combine(m, InputMapper.Map(_fallbackProfile, _scratch, null));
            }

            if (MouseIsStick)
            {
                m = InputMapper.Combine(m, _mouse.Mapped(_mouseMode));
            }

            VitaSharp.Core.Host.ArCards.ArCardsInput.KeepRightStickFromGame(ref m, ArCards);

            return m;
        }
    }

    // "Ativar cartas VR": the controller's gyroscope samples already given to the virtual Vita
    ulong _arMotionAfter;
    ulong _arLastGyroUs;

    /// <summary>"Ativar cartas VR": the first controller's right stick, triggers and R3, and its gyroscope (with "Usar
    /// giroscopio do controle" on), move the virtual Vita. Called under _lock.</summary>
    void FeedArCards(VitaSharp.Core.Host.ArCards.ArEnvironment environment)
    {
        if (_pads != null)
        {
            foreach (var info in _pads.Devices)
            {
                if (info.IsGamepad && _pads.TryGetState(info.InstanceId, _scratch))
                {
                    VitaSharp.Core.Host.ArCards.ArCardsInput.FeedPad(environment, ProfileFor(info), _scratch);
                    break;
                }
            }

            var pad = MotionPad();
            if (pad != null)
            {
                var orientation = ProfileFor(pad).Profile.MotionOrientation;
                int n = _pads.ReadMotion(pad.InstanceId, ref _arMotionAfter, _motionBuf);
                for (int i = 0; i < n; i++)
                {
                    var sample = MotionAxes.FromGamepad(_motionBuf[i].TimestampUs, _motionBuf[i].Accel, _motionBuf[i].Gyro, orientation);
                    if (_arLastGyroUs != 0 && sample.TimestampUs > _arLastGyroUs)
                    {
                        environment.AddGyro(sample.AngularVelocity, (sample.TimestampUs - _arLastGyroUs) / 1e6f);
                    }

                    _arLastGyroUs = sample.TimestampUs;
                }
            }
        }
        else if (_fallback != null && _fallbackProfile != null)
        {
            VitaSharp.Core.Host.ArCards.ArCardsInput.FeedPad(environment, _fallbackProfile, _fallback);
        }
    }

    /// <summary>"Ativar cartas VR": the mouse wheel brings the virtual Vita closer (up) or farther (down).</summary>
    public void Wheel(float notches) => ArMouse?.Wheel(notches);

    /// <summary>"Ativar cartas VR": the pointer over the game's screen (0..1), for holding a card with M.</summary>
    public void PointerMoved(float x, float y) => ArMouse?.PointerMoved(x, y);

    static readonly HashSet<string> s_noKeys = [];

    /// <summary>The players of a PS TV: the keyboard with the first controller, then one per other controller (at most 4).</summary>
    public int ControllerCount
    {
        get
        {
            int pads = _pads?.Devices.Count ?? (_fallback != null ? 1 : 0);
            return Math.Clamp(pads, 1, 4);
        }
    }

    /// <summary>Player <paramref name="index"/>'s input on a PS TV: the keyboard (and the mouse stick) go with the first
    /// controller; every other controller is a player of its own.</summary>
    public ControllerState GetPad(int index)
    {
        lock (_lock)
        {
            ReloadIfChanged();
            // no key held: a neutral pad (sticks centred) the player's own controller is added to
            MappedInput m = InputMapper.Map(_keyboard, null, index == 0 ? VitaSharp.Core.Host.ArCards.ArCardsInput.GameKeys(_keyboard, _keys, ArCards, _gameKeys) : s_noKeys);
            if (index == 0)
            {
                _keySlew.Apply(ref m, System.Diagnostics.Stopwatch.GetTimestamp(), System.Diagnostics.Stopwatch.Frequency);
                if (MouseIsStick)
                {
                    m = InputMapper.Combine(m, _mouse.Mapped(_mouseMode));
                }
            }

            if (_pads != null)
            {
                IReadOnlyList<PadInfo> devices = _pads.Devices;
                if (index < devices.Count && _pads.TryGetState(devices[index].InstanceId, _scratch))
                {
                    VitaSharp.Core.Host.ArCards.ArCardsInput.HideVitaControlsFromGame(_scratch, ArCards);
                    m = index == 0
                        ? InputMapper.Combine(m, InputMapper.Map(ProfileFor(devices[index]), _scratch, null), 100)
                        : InputMapper.Map(ProfileFor(devices[index]), _scratch, null);
                }
            }
            else if (index == 0 && _fallback != null && _fallbackProfile != null)
            {
                _fallback.CopyTo(_scratch);
                VitaSharp.Core.Host.ArCards.ArCardsInput.HideVitaControlsFromGame(_scratch, ArCards);
                m = InputMapper.Combine(m, InputMapper.Map(_fallbackProfile, _scratch, null));
            }

            return m.State;
        }
    }

    /// <summary>sceCtrlSetActuator on a PS TV: the motors of port <paramref name="port"/>'s controller (the port-th
    /// connected one). Until the guest sets them again they keep going (SDL's longest rumble, renewed by each call).</summary>
    public void SetVibration(int port, byte small, byte large)
    {
        if (_pads == null)
        {
            return;
        }

        IReadOnlyList<PadInfo> devices = _pads.Devices;
        if (port >= 1 && port <= devices.Count)
        {
            _pads.Rumble(devices[port - 1].InstanceId, (ushort)(large * 257), (ushort)(small * 257));
        }
    }

    /// <summary>The port-th connected controller, when it has a light (a DualShock 4's light bar, a DualSense's).</summary>
    public int ControllerWithLight(int port)
    {
        IReadOnlyList<PadInfo> devices = _pads?.Devices ?? [];
        return port >= 1 && port <= devices.Count && devices[port - 1].HasLight ? devices[port - 1].InstanceId : -1;
    }

    public void SetLightBar(int controller, byte red, byte green, byte blue) => _pads?.SetLight(controller, red, green, blue);

    public void RestoreLightBar(int controller) => _pads?.RestoreLight(controller);

    // ------------------------------------------------------------------ emulator hotkeys

    /// <summary>The keyboard key (Silk.NET name) is bound to hotkey <paramref name="c"/> in the keyboard profile.</summary>
    public bool IsHotkeyKey(VitaControl c, string key)
    {
        foreach (ref readonly var b in _keyboard[c])
        {
            if (b.Kind == BindingKind.Key && b.Key == key)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Some control or hotkey of the keyboard profile is bound to this key name: mouse buttons ("MouseLeft",
    /// "MouseRight", "MouseMiddle", "Mouse4", "Mouse5") then act as keys instead of touching / looking.</summary>
    public bool IsKeyBound(string key)
    {
        lock (_lock)
        {
            ReloadIfChanged();
            foreach (var c in VitaControls.All)
            {
                foreach (ref readonly var b in _keyboard[c])
                {
                    if (b.Kind == BindingKind.Key && b.Key == key)
                    {
                        return true;
                    }
                }
            }

            return false;
        }
    }

    /// <summary>Some controller holds hotkey <paramref name="c"/> (a single binding or a whole combination of its
    /// profile). Polled by the window, since the guest does not poll the controllers while the emulation is paused.</summary>
    public bool PadHotkeyHeld(VitaControl c)
    {
        lock (_lock)
        {
            ReloadIfChanged();
            if (_pads != null)
            {
                foreach (var info in _pads.Devices)
                {
                    var cp = ProfileFor(info);
                    if ((cp[c].Length > 0 || cp.Combos(c).Length > 0) && _pads.TryGetState(info.InstanceId, _scratch) && InputMapper.HotkeyHeld(cp, c, _scratch, null))
                    {
                        return true;
                    }
                }
                return false;
            }
            return _fallback != null && _fallbackProfile != null && InputMapper.HotkeyHeld(_fallbackProfile, c, _fallback, null);
        }
    }

    /// <summary>The keyboard profile's first binding of hotkey <paramref name="c"/> (null: none), for on-screen hints.</summary>
    public InputBinding? KeyboardHotkey(VitaControl c) => _keyboard[c].Length > 0 ? _keyboard[c][0] : null;

    // ------------------------------------------------------------------ motion (IMotionSource)

    /// <summary>The in-game switch of "Ativar cartas VR" (null: no panel, e.g. scripted runs).</summary>
    public VitaSharp.Core.Host.ArCards.ArCardsSwitch? ArSwitch { get; set; }

    /// <summary>The "Ambiente AR virtual" while "Ativar cartas VR" is on (null = off): it gets the keys, the mouse and
    /// the controller; off, nothing of the input goes to it.</summary>
    public VitaSharp.Core.Host.ArCards.ArEnvironment? ArCards => ArSwitch?.Active;

    /// <summary>The environment the mouse drives (middle button drag, wheel, M + pointer): null with the option off or
    /// with "Cliques e toques so para o jogo" on, when every click only touches the game.</summary>
    public VitaSharp.Core.Host.ArCards.ArEnvironment? ArMouse => ArSwitch?.MouseTarget;

    /// <summary>The panel key (<see cref="VitaControl.ArPanel"/>, Tab) was pressed (with a switch installed, on or off).</summary>
    public event Action? ArPanelKey;

    bool _arPanelHeld;

    MotionSourceMode SourceMode => _keyboard.Profile.MotionSource;

    // ------------------------------------------------------------------ mouse as a stick

    /// <summary>The running game: its saved mouse mode applies (<see cref="MouseSettings.Games"/>).</summary>
    public string? TitleId
    {
        get => _titleId;
        set
        {
            lock (_lock)
            {
                _titleId = value;
                _mouseMode = _keyboard.Profile.Mouse.ModeFor(value);
                _mouse.Reset();
            }
        }
    }

    public MouseMode MouseMode => _mouseMode;

    /// <summary>The mouse drives a stick: the window captures the cursor and feeds <see cref="MouseMoved"/>.</summary>
    public bool MouseIsStick => _mouseMode is MouseMode.RightStick or MouseMode.LeftStick;

    public MouseSettings MouseSettings => _keyboard.Profile.Mouse;

    /// <summary>The captured cursor moved by (dx, dy) pixels.</summary>
    public void MouseMoved(float dx, float dy)
    {
        if (MouseIsStick)
        {
            _mouse.Add(dx, dy);
        }
    }

    /// <summary>The cursor was released: the stick goes back to the centre at once.</summary>
    public void MouseReleased() => _mouse.Reset();

    /// <summary>The mode hotkey: the next mode (giroscopio, analogico direito, analogico esquerdo, desligado), saved for
    /// the running game in input.json. Returns the new mode.</summary>
    public MouseMode CycleMouseMode()
    {
        lock (_lock)
        {
            _mouseMode = MouseSettings.Next(_mouseMode);
            _mouse.Reset();
            if (_titleId is { Length: > 0 } id)
            {
                _keyboard.Profile.Mouse.Games[id] = _mouseMode.ToString();
                try
                {
                    // the stored keyboard profile (the defaults when there is none yet) with this game's mode
                    var stored = _store.KeyboardProfile();
                    stored.Mouse.Games[id] = _mouseMode.ToString();
                    _store.Put(stored);
                    _store.Save();
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Log.Warn($"Input: could not save the mouse mode: {e.Message}");
                }
            }
            Log.Info($"Input: mouse mode {_mouseMode}{(_titleId != null ? $" for {_titleId}" : "")}");
            return _mouseMode;
        }
    }

    /// <summary>The mouse moved by (dx, dy) pixels in the game window while the middle button was held.</summary>
    public void MouseLook(float dx, float dy)
    {
        // "Ativar cartas VR": the middle button drag turns and tilts the virtual Vita (with Shift it walks)
        if (ArCards is { } arCards)
        {
            // "Cliques e toques so para o jogo": the middle button moves nothing either
            if (ArMouse != null)
            {
                arCards.MouseDrag(dx, dy, walk: false);
            }

            return;
        }

        if (_mouseMode != MouseMode.Motion)
        {
            return;
        }

        if (!_keyboard.Profile.Tilt.MouseLook || SourceMode is MotionSourceMode.Off or MotionSourceMode.Controller)
        {
            return;
        }

        _virtual.AddMouse(dx, dy);
    }

    /// <summary>Feeds the tilt controls of the keyboard and of every controller to the virtual motion. Called under _lock.</summary>
    void UpdateVirtualControls()
    {
        float fwd = 0, back = 0, left = 0, right = 0, tl = 0, tr = 0;
        bool recenter = false;
        void Add(CompiledProfile cp, PadSnapshot? pad, IReadOnlySet<string>? keys)
        {
            float V(VitaControl c) => InputMapper.Value(cp, c, pad, keys);
            fwd = Math.Max(fwd, V(VitaControl.TiltForward));
            back = Math.Max(back, V(VitaControl.TiltBack));
            left = Math.Max(left, V(VitaControl.TiltLeft));
            right = Math.Max(right, V(VitaControl.TiltRight));
            tl = Math.Max(tl, V(VitaControl.TwistLeft));
            tr = Math.Max(tr, V(VitaControl.TwistRight));
            recenter |= V(VitaControl.MotionRecenter) >= 0.5f;
        }
        Add(_keyboard, null, _keys);
        // controllers may bind the tilt controls too (a pad without a gyroscope)
        if (_pads != null)
        {
            foreach (var info in _pads.Devices)
            {
                var cp = ProfileFor(info);
                if (cp.HasMotionBindings && _pads.TryGetState(info.InstanceId, _scratch))
                {
                    Add(cp, _scratch, null);
                }
            }
        }
        else if (_fallback != null && _fallbackProfile is { HasMotionBindings: true })
        {
            Add(_fallbackProfile, _fallback, null);
        }

        _virtual.SetControls(fwd, back, left, right, tl, tr, recenter);
    }

    /// <summary>The controller whose sensors drive the Vita: the first connected one with a gyroscope and an
    /// accelerometer whose profile keeps "Usar giroscopio do controle" on. Called under _lock.</summary>
    PadInfo? MotionPad()
    {
        if (_pads == null || SourceMode is MotionSourceMode.Off or MotionSourceMode.KeyboardMouse)
        {
            return null;
        }

        foreach (var info in _pads.Devices)
        {
            if (info.HasMotion && ProfileFor(info).Profile.MotionEnabled)
            {
                return info;
            }
        }

        return null;
    }

    /// <summary>Whether the virtual motion drives the Vita: picked explicitly, or automatically when no controller
    /// with sensors does, from the first use of a tilt control or of mouse look (until then the Vita keeps the
    /// historic at-rest state). Called under _lock.</summary>
    bool VirtualActive(PadInfo? pad)
    {
        if (pad != null || SourceMode is MotionSourceMode.Off or MotionSourceMode.Controller)
        {
            return false;
        }

        UpdateVirtualControls();
        return _virtual.Used;
    }

    public bool HasSensors
    {
        get
        {
            lock (_lock)
            {
                var pad = MotionPad();
                return pad != null || VirtualActive(pad);
            }
        }
    }

    public int ReadSamples(Span<MotionSample> dest)
    {
        lock (_lock)
        {
            var pad = MotionPad();
            if (pad == null)
            {
                _motionPad = -1;
                if (!VirtualActive(null))
                {
                    return 0;
                }

                if (!_virtualLogged)
                {
                    _virtualLogged = true;
                    Log.Info($"Input: tilt keys / mouse look drive the Vita's motion sensors ({SourceMode}, max {_keyboard.Profile.Tilt.MaxAngle:0} deg)");
                }
                return _virtual.Generate(NowUs(), dest);
            }
            var orientation = ProfileFor(pad).Profile.MotionOrientation;
            if (pad.InstanceId != _motionPad)
            {
                _motionPad = pad.InstanceId;
                _motionAfter = 0;
                _virtualLogged = false;
                Log.Info($"Input: motion sensors of {pad.Name} drive the Vita ({orientation})");
            }
            int n = _pads!.ReadMotion(pad.InstanceId, ref _motionAfter, _motionBuf.AsSpan(0, Math.Min(dest.Length, _motionBuf.Length)));
            for (int i = 0; i < n; i++)
            {
                var m = _motionBuf[i];
                dest[i] = MotionAxes.FromGamepad(m.TimestampUs, m.Accel, m.Gyro, orientation);
            }
            return n;
        }
    }

    static long NowUs() => (long)(System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency * 1e6);

    public void Dispose()
    {
        if (_ownsPads)
        {
            _pads?.Dispose();
        }
    }
}
