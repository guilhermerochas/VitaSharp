using VitaSharp.Core.Host;
using VitaSharp.Core.Input;

namespace VitaSharp.Mobile.Core.Input;

/// <summary>Android key codes and motion axes of game controllers (android.view.KeyEvent / MotionEvent constants).</summary>
public static class AndroidKeys
{
    public const int Back = 4, DpadUp = 19, DpadDown = 20, DpadLeft = 21, DpadRight = 22, DpadCenter = 23;
    public const int ButtonA = 96, ButtonB = 97, ButtonC = 98, ButtonX = 99, ButtonY = 100, ButtonZ = 101;
    public const int ButtonL1 = 102, ButtonR1 = 103, ButtonL2 = 104, ButtonR2 = 105, ButtonThumbL = 106, ButtonThumbR = 107;
    public const int ButtonStart = 108, ButtonSelect = 109, ButtonMode = 110, MediaRecord = 130;

    public const int AxisX = 0, AxisY = 1, AxisZ = 11, AxisRx = 12, AxisRy = 13, AxisRz = 14, AxisHatX = 15, AxisHatY = 16;
    public const int AxisLTrigger = 17, AxisRTrigger = 18, AxisGas = 22, AxisBrake = 23;

    /// <summary>The standard-layout button of a key code (positional, like SDL: A = South = Cross), or null.</summary>
    public static PadButton? Button(int keyCode) => keyCode switch
    {
        ButtonA => PadButton.South,
        ButtonB => PadButton.East,
        ButtonX => PadButton.West,
        ButtonY => PadButton.North,
        ButtonL1 => PadButton.LeftShoulder,
        ButtonR1 => PadButton.RightShoulder,
        ButtonThumbL => PadButton.LeftStick,
        ButtonThumbR => PadButton.RightStick,
        ButtonStart => PadButton.Start,
        ButtonSelect or Back => PadButton.Back,
        ButtonMode => PadButton.Guide,
        DpadUp => PadButton.DpadUp,
        DpadDown => PadButton.DpadDown,
        DpadLeft => PadButton.DpadLeft,
        DpadRight => PadButton.DpadRight,
        MediaRecord => PadButton.Misc1,
        _ => null,
    };

    /// <summary>Digital L2/R2 (pads without analog triggers): the trigger axes at 0 or 1.</summary>
    public static PadAxis? TriggerKey(int keyCode) => keyCode switch
    {
        ButtonL2 => PadAxis.LeftTrigger,
        ButtonR2 => PadAxis.RightTrigger,
        _ => null,
    };
}

/// <summary>Which axes a controller reports (InputDevice.GetMotionRange), for the right stick and triggers.</summary>
/// <param name="RightStickOnZ">The right stick is AXIS_Z/AXIS_RZ (the Android standard: DualShock 4, DualSense, most
/// Bluetooth pads); false = AXIS_RX/AXIS_RY (some Xbox/USB pads).</param>
/// <param name="TriggersOnBrakeGas">The motion ranges list AXIS_BRAKE/AXIS_GAS and no AXIS_LTRIGGER (only a
/// description: the triggers are read from both pairs of axes either way).</param>
public readonly record struct AndroidPadLayout(bool RightStickOnZ = true, bool TriggersOnBrakeGas = false)
{
    public static AndroidPadLayout FromAxes(IReadOnlyCollection<int> axes) => new(
        RightStickOnZ: axes.Contains(AndroidKeys.AxisZ) && axes.Contains(AndroidKeys.AxisRz) || !(axes.Contains(AndroidKeys.AxisRx) && axes.Contains(AndroidKeys.AxisRy)),
        TriggersOnBrakeGas: !axes.Contains(AndroidKeys.AxisLTrigger) && axes.Contains(AndroidKeys.AxisBrake));
}

/// <summary>
/// Physical controllers on Android (Bluetooth or USB, InputDevice with SOURCE_GAMEPAD/SOURCE_JOYSTICK): key and motion
/// events become a <see cref="PadSnapshot"/> in the standard gamepad layout, mapped through the same controller
/// profiles as the desktop (<see cref="InputProfileStore"/>, defaults from <see cref="DefaultMappings.Gamepad"/>: A/Cross
/// positional, triggers also L/R, Mode = PS). Thread-safe: events come from the UI thread, the guest polls from its own.
/// </summary>
public sealed class AndroidGamepads
{
    private sealed class Device(int id, string guid, string name, ControllerKind kind, AndroidPadLayout layout, CompiledProfile profile)
    {
        public readonly int Id = id;
        public readonly string Guid = guid;
        public readonly string Name = name;
        public readonly ControllerKind Kind = kind;
        public readonly AndroidPadLayout Layout = layout;
        public CompiledProfile Profile = profile;
        public readonly PadSnapshot Pad = new() { IsGamepad = true };
        public float HatX, HatY;
        public readonly bool[] KeyDpad = new bool[4];
        // L2/R2 as keys (digital) and as axes (analog); the trigger is the larger of the two
        public readonly float[] KeyTrigger = new float[2], AxisTrigger = new float[2];
        // the pointer id of each touch pad finger (meaningful while the finger is down)
        public readonly int[] FingerIds = new int[PadSnapshot.MaxFingers];
    }

    private readonly object _lock = new();
    private readonly Dictionary<int, Device> _devices = new();
    private readonly InputProfileStore? _profiles;
    private int _revision;
    private bool _pauseHeld;

    public AndroidGamepads(InputProfileStore? profiles = null)
    {
        _profiles = profiles;
        _revision = profiles?.Revision ?? 0;
    }

    private ControllerProfile ProfileFor(string guid, string name, ControllerKind kind)
        => _profiles?.ProfileFor(guid, name, kind, isGamepad: true) ?? DefaultMappings.Gamepad(guid, name, kind);

    /// <summary>Raised (on the caller's thread) when a controller connects or disconnects.</summary>
    public event Action? DevicesChanged;

    /// <summary>Connected controllers (id, name, family), in connection order.</summary>
    public IReadOnlyList<(int Id, string Name, ControllerKind Kind)> Devices
    {
        get
        {
            lock (_lock)
            {
                return _devices.Values.Select(d => (d.Id, d.Name, d.Kind)).ToList();
            }
        }
    }

    public bool AnyConnected
    {
        get
        {
            lock (_lock)
            {
                return _devices.Count > 0;
            }
        }
    }

    /// <summary>The device is a connected controller (its key events are controller keys, not keyboard keys).</summary>
    public bool IsConnected(int deviceId)
    {
        lock (_lock)
        {
            return _devices.ContainsKey(deviceId);
        }
    }

    /// <summary>An SDL 2 style GUID from the USB/Bluetooth vendor and product ids, so <see cref="ControllerClassifier"/>
    /// and saved profiles work like on the desktop.</summary>
    public static string Guid(int vendorId, int productId)
    {
        static string Le16(int v) => $"{v & 0xFF:x2}{(v >> 8) & 0xFF:x2}";
        return $"03000000{Le16(vendorId)}0000{Le16(productId)}000000000000";
    }

    /// <summary>Adds (or refreshes) a controller; <paramref name="axes"/> are the axes InputDevice.MotionRanges lists.</summary>
    public void Connect(int deviceId, string name, int vendorId, int productId, IReadOnlyCollection<int> axes)
    {
        string guid = Guid(vendorId, productId);
        ControllerKind kind = ControllerClassifier.Classify(guid, name);
        ControllerProfile profile = ProfileFor(guid, name, kind);
        lock (_lock)
        {
            _devices[deviceId] = new Device(deviceId, guid, name, kind, AndroidPadLayout.FromAxes(axes), new CompiledProfile(profile));
        }

        DevicesChanged?.Invoke();
    }

    public void Disconnect(int deviceId)
    {
        bool removed;
        lock (_lock)
        {
            removed = _devices.Remove(deviceId);
        }

        if (removed)
        {
            DevicesChanged?.Invoke();
        }
    }

    /// <summary>The Controles screen (or another process) saved input.json: every connected controller takes its new
    /// profile at once, without reconnecting or restarting the game. Called under _lock.</summary>
    private void ReloadIfChanged()
    {
        if (_profiles == null || !_profiles.CheckChanged(ref _revision))
        {
            return;
        }

        foreach (Device d in _devices.Values)
        {
            d.Profile = new CompiledProfile(ProfileFor(d.Guid, d.Name, d.Kind));
        }
    }

    /// <summary>A copy of the raw state of one controller (before its profile), null when it is not connected: what
    /// <see cref="PadCapture"/> compares to find the button the user pressed.</summary>
    public PadSnapshot? Snapshot(int deviceId)
    {
        lock (_lock)
        {
            return _devices.TryGetValue(deviceId, out Device? d) ? d.Pad.Clone() : null;
        }
    }

    /// <summary>A key event of a controller. Returns true when the key is a controller key (consume the event).</summary>
    public bool OnKey(int deviceId, int keyCode, bool down)
    {
        lock (_lock)
        {
            if (!_devices.TryGetValue(deviceId, out Device? d))
            {
                return false;
            }

            if (AndroidKeys.TriggerKey(keyCode) is { } t)
            {
                d.KeyTrigger[t - PadAxis.LeftTrigger] = down ? 1f : 0f;
                UpdateTriggers(d);
                return true;
            }
            if (AndroidKeys.Button(keyCode) is not { } b)
            {
                return false;
            }

            if (b is >= PadButton.DpadUp and <= PadButton.DpadRight)
            {
                d.KeyDpad[b - PadButton.DpadUp] = down;
            }
            else
            {
                d.Pad.Buttons[(int)b] = down;
            }

            UpdateDpad(d);
            return true;
        }
    }

    /// <summary>A joystick motion event: <paramref name="axisValue"/> returns MotionEvent.GetAxisValue(axis).</summary>
    public bool OnMotion(int deviceId, Func<int, float> axisValue)
    {
        lock (_lock)
        {
            if (!_devices.TryGetValue(deviceId, out Device? d))
            {
                return false;
            }

            float[] a = d.Pad.Axes;
            a[(int)PadAxis.LeftX] = axisValue(AndroidKeys.AxisX);
            a[(int)PadAxis.LeftY] = axisValue(AndroidKeys.AxisY);
            a[(int)PadAxis.RightX] = axisValue(d.Layout.RightStickOnZ ? AndroidKeys.AxisZ : AndroidKeys.AxisRx);
            a[(int)PadAxis.RightY] = axisValue(d.Layout.RightStickOnZ ? AndroidKeys.AxisRz : AndroidKeys.AxisRy);
            // Android's controller guide: a trigger is AXIS_LTRIGGER/RTRIGGER on some pads and AXIS_BRAKE/GAS on others,
            // and some report it on both, or list LTRIGGER in their motion ranges but move only BRAKE (the L2 that did
            // nothing on the phone): read both and keep the one pressed further
            d.AxisTrigger[0] = Math.Max(axisValue(AndroidKeys.AxisLTrigger), axisValue(AndroidKeys.AxisBrake));
            d.AxisTrigger[1] = Math.Max(axisValue(AndroidKeys.AxisRTrigger), axisValue(AndroidKeys.AxisGas));
            UpdateTriggers(d);
            d.HatX = axisValue(AndroidKeys.AxisHatX);
            d.HatY = axisValue(AndroidKeys.AxisHatY);
            UpdateDpad(d);
            return true;
        }
    }

    /// <summary>The fingers on a controller's touch pad now (0..1, origin top-left) and whether it is pressed in, from
    /// <see cref="ControllerTouchpads"/>. A finger keeps its contact while its id is in the list.</summary>
    public bool OnTouchpad(int deviceId, ReadOnlySpan<(int Id, float X, float Y)> fingers, bool click)
    {
        lock (_lock)
        {
            if (!_devices.TryGetValue(deviceId, out Device? device))
            {
                return false;
            }

            PadSnapshot pad = device.Pad;
            pad.HasTouchpad = true;
            pad.Buttons[(int)PadButton.Touchpad] = click;
            for (int contact = 0; contact < PadSnapshot.MaxFingers; contact++)
            {
                pad.FingerDown[contact] = pad.FingerDown[contact] && IndexOf(fingers, device.FingerIds[contact]) >= 0;
            }

            foreach ((int id, float x, float y) in fingers)
            {
                int contact = ContactOf(device, id);
                if (contact < 0)
                {
                    continue; // more fingers than the touch pad has contacts
                }

                device.FingerIds[contact] = id;
                pad.FingerDown[contact] = true;
                pad.FingerX[contact] = x;
                pad.FingerY[contact] = y;
            }

            return true;
        }
    }

    private static int IndexOf(ReadOnlySpan<(int Id, float X, float Y)> fingers, int id)
    {
        for (int i = 0; i < fingers.Length; i++)
        {
            if (fingers[i].Id == id)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>The contact finger <paramref name="id"/> holds, else a free one, else -1.</summary>
    private static int ContactOf(Device device, int id)
    {
        int free = -1;
        for (int contact = PadSnapshot.MaxFingers - 1; contact >= 0; contact--)
        {
            if (!device.Pad.FingerDown[contact])
            {
                free = contact;
            }
            else if (device.FingerIds[contact] == id)
            {
                return contact;
            }
        }

        return free;
    }

    // pads with analog triggers often report L2/R2 as keys too: keep whichever is pressed further
    private static void UpdateTriggers(Device d)
    {
        d.Pad.Axes[(int)PadAxis.LeftTrigger] = Math.Clamp(Math.Max(d.KeyTrigger[0], d.AxisTrigger[0]), 0f, 1f);
        d.Pad.Axes[(int)PadAxis.RightTrigger] = Math.Clamp(Math.Max(d.KeyTrigger[1], d.AxisTrigger[1]), 0f, 1f);
    }

    private static void UpdateDpad(Device d)
    {
        bool[] b = d.Pad.Buttons;
        b[(int)PadButton.DpadUp] = d.KeyDpad[0] || d.HatY < -0.5f;
        b[(int)PadButton.DpadDown] = d.KeyDpad[1] || d.HatY > 0.5f;
        b[(int)PadButton.DpadLeft] = d.KeyDpad[2] || d.HatX < -0.5f;
        b[(int)PadButton.DpadRight] = d.KeyDpad[3] || d.HatX > 0.5f;
    }

    /// <summary>The emulator's pause hotkey (<see cref="VitaControl.PauseEmulation"/>) went down on a controller: one of
    /// its single bindings, or every button of one of its combinations (<see cref="InputMapper.HotkeyHeld"/>, the
    /// desktop's rule: a combination fires only with all its buttons held). True once per press; called after each
    /// controller event, the game screen opens the pause menu on it.</summary>
    public bool PauseHotkeyPressed()
    {
        lock (_lock)
        {
            ReloadIfChanged();
            bool held = false;
            foreach (Device d in _devices.Values)
            {
                if (InputMapper.HotkeyHeld(d.Profile, VitaControl.PauseEmulation, d.Pad, null))
                {
                    held = true;
                    break;
                }
            }

            bool pressed = held && !_pauseHeld;
            _pauseHeld = held;
            return pressed;
        }
    }

    /// <summary>Every connected controller mapped and combined (they all drive the one Vita).</summary>
    public MappedInput Map()
    {
        lock (_lock)
        {
            ReloadIfChanged();
            MappedInput r = MappedInput.Neutral;
            bool first = true;
            foreach (Device d in _devices.Values)
            {
                MappedInput m = InputMapper.Map(d.Profile, d.Pad, null);
                r = first ? m : InputMapper.Combine(r, m);
                first = false;
            }
            return r;
        }
    }
}

/// <summary>
/// The core's <see cref="IInputBackend"/> on Android: the on-screen pad, every physical controller and a hardware
/// keyboard combined (buttons OR-ed, sticks taking the value furthest from the centre, touches of all).
/// </summary>
public sealed class AndroidInput(OnScreenPad pad, AndroidGamepads gamepads, AndroidKeyboard? keyboard = null) : IInputBackend, ITouchHistory
{
    public OnScreenPad Pad { get; } = pad;
    public AndroidGamepads Gamepads { get; } = gamepads;
    public AndroidKeyboard? Keyboard { get; } = keyboard;

    /// <summary>Everything combined, with the on-screen pad's touches of <paramref name="ageUs"/> microseconds ago
    /// (0: now) and the other devices' touches of now; null when the pad's history does not reach back that far.</summary>
    private MappedInput? Current(long ageUs)
    {
        var touch = new MappedInput { State = Pad.GetController(0) };
        Span<TouchPoint> touches = stackalloc TouchPoint[TouchSampler.MaxContacts];
        for (int side = 0; side < 2; side++)
        {
            bool back = side == 1;
            int n = ageUs == 0 ? Pad.CopyTouches(back, touches) : Pad.TouchesAgo(back, ageUs, touches);
            if (n < 0)
            {
                return null;
            }

            for (int i = 0; i < n; i++)
            {
                touch.AddTouch(back, touches[i]);
            }
        }

        MappedInput r = Gamepads.AnyConnected ? InputMapper.Combine(touch, Gamepads.Map()) : touch;
        // keyboard contacts (TouchFront/TouchBack keys) get ids of their own
        if (Keyboard is { AnyHeld: true } k)
        {
            r = InputMapper.Combine(r, k.Map(), 200);
        }

        if (Script is { } s)
        {
            r.State = s.Apply(r.State);
            s.AddTouches(ref r);
        }
        return r;
    }

    /// <summary>Scripted buttons, sticks and taps for unattended runs (VITASHARP_ANDROID_INPUT), or null.</summary>
    public ScriptedPad? Script { get; set; }

    private MappedInput Current() => Current(0) ?? MappedInput.Neutral;

    public ControllerState GetController(int port) => port == 0 ? Current().State : ControllerState.Neutral;

    public IReadOnlyList<TouchPoint> GetTouches(bool back)
    {
        MappedInput mappedInput = Current();
        var list = new TouchPoint[back ? mappedInput.BackCount : mappedInput.FrontCount];
        mappedInput.CopyTouches(back, list);
        return list;
    }

    public int GetTouches(bool back, Span<TouchPoint> dest) => Current().CopyTouches(back, dest);

    /// <inheritdoc/>
    public int TouchesAgo(bool back, long ageUs, long guestRead, Span<TouchPoint> dest) =>
        Current(Math.Max(ageUs, 1)) is { } past ? past.CopyTouches(back, dest) : -1;
}
