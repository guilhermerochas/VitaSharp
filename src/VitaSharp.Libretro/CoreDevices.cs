using VitaSharp.Core;
using VitaSharp.Core.Hle;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Host;
using VitaSharp.Core.Host.ArCards;
using VitaSharp.Core.Input;
using VitaSharp.Core.Util;
using VitaSharp.HostDevices;

namespace VitaSharp.Libretro;

/// <summary>
/// The services of <see cref="HostServices"/> that the desktop app also gives a game, from the frontend where it has them
/// and from the PC where it has not (the camera: RetroArch has no camera driver on Windows). A camera, microphone or sensor
/// is opened only when the game asks for it, and closes when the game closes it. What each service uses is in the log,
/// without the devices' names.
/// </summary>
internal sealed unsafe class CoreDevices
{
    /// <summary>The ad hoc Wi-Fi of the option (tests give one that stays off the network).</summary>
    internal static Func<AdhocMedium?> StartAdhoc { get; set; } = static () => UdpAdhocMedium.Start(null);

    /// <summary>The computer's OpenAL (tests give one with a made-up microphone).</summary>
    internal static Func<Func<string, nint>?> LoadOpenAl { get; set; } = CoreLibraries.OpenAl;

    private readonly RetroMotion? _motion;
    private readonly RetroRumble? _rumble;
    private readonly RetroMicrophone? _microphone;
    private readonly RetroKeyboard _keyboard;
    private readonly ArCardsSwitch _arCards;
    private readonly ArControls _arControls;
    private readonly HidMouse? _mouse;
    private readonly SystemDialogs _dialogs;
    private readonly MouseStick _mouseStick = new();
    private readonly CoreTouchpad _touchpad = new();
    private MouseMode _mouseMode = ChosenMouseMode();

    /// <param name="host">The services of the game's emulator, before it starts.</param>
    /// <param name="dataRoot">The data folder (it has the AR cards' pictures).</param>
    /// <param name="dialogs">The system's dialogs: the player's devices are theirs while one is open.</param>
    /// <param name="console">What the console is.</param>
    public CoreDevices(HostServices host, string dataRoot, SystemDialogs dialogs, ConsoleModel console)
    {
        Pad = new RetroPad(console == ConsoleModel.PsTv, _touchpad);
        Services = host;
        _dialogs = dialogs;
        host.MessageDialog = dialogs;
        host.ImeDialog = dialogs;
        host.Input = Pad;
        _motion = RetroMotion.TryCreate();
        var tilt = new VirtualMotion();
        host.Motion = new CoreMotion(_motion, tilt);
        host.Vibration = _rumble = RetroRumble.TryCreate();
        host.Camera = FlashCapCamera.CreateForVita(CoreOptions.Get(CoreOptions.CameraFront), CoreOptions.Get(CoreOptions.CameraBack));
        _arCards = ArCardsOption.Install(host, CoreOptions.IsOn(CoreOptions.ArCards), ArCardsOption.CardFolder(dataRoot));
        _arControls = new ArControls(_arCards, tilt, dialogs);
        string microphoneChoice = CoreOptions.Get(CoreOptions.Microphone);
        bool mayUseComputers = microphoneChoice == CoreOptions.ComputerMicrophone;
        MicrophoneSpec microphone = mayUseComputers ? MicrophoneSpec.Default : MicrophoneSpec.Parse(microphoneChoice);
        _microphone = microphone.Kind == MicrophoneSpecKind.Default ? RetroMicrophone.TryCreate() : null;
        string microphoneSource = microphone.Kind switch
        {
            MicrophoneSpecKind.None => "off (option)",
            MicrophoneSpecKind.Tone => "a test tone",
            _ when _microphone != null => "from the frontend",
            _ => $"silence (the frontend has none), unless the option is \"{CoreOptions.ComputerMicrophone}\"",
        };
        host.Microphone = microphone.CreateSource(_ => _microphone);
        if (mayUseComputers && _microphone == null)
        {
            (host.Microphone, microphoneSource) = ComputersMicrophone();
        }

        LocationSpec location = LocationSpec.Parse(CoreOptions.Get(CoreOptions.Location));
        host.Location = location.CreateSource(static () => new LocationWhenAsked(SystemLocation.TryCreate));
        if (CoreOptions.IsOn(CoreOptions.KeyboardMouse))
        {
            host.HidKeyboard = new HidKeyboard();
            host.HidMouse = _mouse = new HidMouse();
        }

        host.TextInput = dialogs;
        _keyboard = new RetroKeyboard(host.HidKeyboard, dialogs, _arControls);
        if (CoreOptions.IsOn(CoreOptions.Adhoc))
        {
            host.Adhoc = StartAdhoc();
        }

        Log.Info($"libretro: devices: console {console}, motion {Source(_motion)}, vibration {Source(_rumble)}, "
            + $"microphone {microphoneSource}, "
            + $"cameras {CameraSpec.Parse(CoreOptions.Get(CoreOptions.CameraFront)).Kind}/{CameraSpec.Parse(CoreOptions.Get(CoreOptions.CameraBack)).Kind}, "
            + $"AR cards {(_arCards.Enabled ? "on" : "off")}, location {location.Kind}, ad hoc {(host.Adhoc != null ? "on" : "off")}, "
            + $"paired keyboard and mouse {(_mouse != null ? "on" : "off")}");
    }

    /// <summary>The services of the game's emulator.</summary>
    public HostServices Services { get; }

    public RetroPad Pad { get; }

    /// <summary>The player changed an option (the frontend's thread).</summary>
    public Action? OptionsChanged { get; set; }

    /// <summary>The mouse's pointer over the picture.</summary>
    public PointerCursor Cursor { get; } = new();

    /// <summary>The frontend's devices go to the guest: once per retro_run, on the frontend's thread.</summary>
    /// <param name="input">The frontend's input_state.</param>
    /// <param name="frontendWasAway">This call ended a time without calls (the frontend's menu): the threads were stopped
    /// until now (<see cref="FramePace.WasAway"/>).</param>
    public void Update(delegate* unmanaged[Cdecl]<uint, uint, uint, uint, short> input, bool frontendWasAway)
    {
        if (frontendWasAway || EmulationPause.IsPaused)
        {
            // the frontend was away (its menu), and it keeps what is released there to itself; a key that went down after
            // the threads stopped came once it was back (a host slower than the away delay between two calls, the CI)
            _keyboard.ReleaseKeys(keepNew: !EmulationPause.IsPaused);
        }

        if (input != null)
        {
            // for the paired mouse and the AR cards; with neither, the frontend is not asked
            int wheel = _mouse != null || _arCards.Active != null
                ? input(0, RetroDeviceApi.DeviceMouse, 0, RetroDeviceApi.MouseWheelUp) - input(0, RetroDeviceApi.DeviceMouse, 0, RetroDeviceApi.MouseWheelDown)
                : 0;
            if (_mouse != null)
            {
                ReadMouse(_mouse, wheel, input);
            }

            _arControls.ReadMouse(wheel, _mouseMode != MouseMode.Motion, input);
            Pad.Read(input, ReadMouseStick(input), _keyboard, _arControls, _dialogs); // the pointer last (RetroTouch)
            Cursor.Read(input, _mouseMode != MouseMode.Motion && !_dialogs.HasPad);
        }

        _motion?.Update();
        _arControls.ReadMotion(_motion);
        _rumble?.Update();
        _microphone?.Update();
        if (CoreOptions.Changed())
        {
            Cursor.IsOn = CoreOptions.Get(CoreOptions.Pointer) != "off";
            _touchpad.FollowOption();
            _arCards.SetEnabled(CoreOptions.IsOn(CoreOptions.ArCards));
            _mouseMode = ChosenMouseMode();
            _mouseStick.Reset();
            RetroCore.ChangeResolution(CoreOptions.ResolutionFactor());
            OptionsChanged?.Invoke();
        }

        _keyboard.NextFrame();
    }

    /// <summary>The game ended: what is on in the frontend goes off (its thread).</summary>
    public void TurnOff()
    {
        _motion?.TurnOff();
        _rumble?.Stop();
        _microphone?.Dispose();
        _touchpad.Stop();
        _keyboard.Remove();
    }

    /// <summary>The option: the desktop's modes, where <see cref="MouseMode.Motion"/> is the default one.</summary>
    private static MouseMode ChosenMouseMode() => CoreOptions.Get(CoreOptions.MouseStick) switch
    {
        "right" => MouseMode.RightStick,
        "left" => MouseMode.LeftStick,
        _ => MouseMode.Motion,
    };

    /// <summary>The stick the mouse moves; with the option off it is at rest and the frontend is not asked.</summary>
    private MappedInput ReadMouseStick(delegate* unmanaged[Cdecl]<uint, uint, uint, uint, short> input)
    {
        if (_mouseMode != MouseMode.Motion)
        {
            _mouseStick.Add(input(0, RetroDeviceApi.DeviceMouse, 0, RetroDeviceApi.MouseX), input(0, RetroDeviceApi.DeviceMouse, 0, RetroDeviceApi.MouseY));
            if (_dialogs.HasPad)
            {
                _mouseStick.Reset(); // the mouse presses the dialog's buttons
            }
        }

        MappedInput stick = _mouseStick.Mapped(_mouseMode);
        ArCardsInput.KeepRightStickFromGame(ref stick, _arCards.Active);
        return stick;
    }

    private static string Source(object? device) => device != null ? "from the frontend" : "none (the frontend has none)";

    /// <summary>The computer's own microphone, and what the log says of it.</summary>
    private static (IMicrophoneSource? Source, string Description) ComputersMicrophone()
    {
        if (LoadOpenAl() is not { } function)
        {
            return (null, "silence (the frontend has none, and this computer has no OpenAL)");
        }

        OpenAlMicrophone? source = OpenAlMicrophone.TryCreate(MicrophoneSpec.Default, function);
        return (source, source != null ? "from the computer (OpenAL)" : "silence (the frontend has none, and this computer's OpenAL cannot capture)");
    }

    private static void ReadMouse(HidMouse mouse, int wheel, delegate* unmanaged[Cdecl]<uint, uint, uint, uint, short> input)
    {
        ulong now = Hid.NowUs;
        mouse.Move(Get(RetroDeviceApi.MouseX), Get(RetroDeviceApi.MouseY), wheel, now);
        mouse.Button(0, Get(RetroDeviceApi.MouseLeft) != 0, now);
        mouse.Button(1, Get(RetroDeviceApi.MouseRight) != 0, now);
        mouse.Button(2, Get(RetroDeviceApi.MouseMiddle) != 0, now);

        int Get(uint id) => input(0, RetroDeviceApi.DeviceMouse, 0, id);
    }

    /// <summary>The system's location service, started when the guest first asks where it is.</summary>
    private sealed class LocationWhenAsked(Func<ILocationSource?> start) : ILocationSource
    {
        private readonly Lazy<ILocationSource?> _source = new(start);

        public LocationFix? Current => _source.Value?.Current;

        public void Dispose()
        {
            if (_source.IsValueCreated)
            {
                _source.Value?.Dispose();
            }
        }
    }
}
