using VitaSharp.Core;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Host;
using VitaSharp.Core.Host.ArCards;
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

    private readonly RetroMotion? _motion;
    private readonly RetroRumble? _rumble;
    private readonly RetroMicrophone? _microphone;
    private readonly RetroKeyboard _keyboard;
    private readonly ArCardsSwitch _arCards;
    private readonly ArControls _arControls;
    private readonly HidMouse? _mouse;
    private readonly SystemDialogs _dialogs;

    /// <param name="host">The services of the game's emulator, before it starts.</param>
    /// <param name="dataRoot">The data folder (it has the AR cards' pictures).</param>
    /// <param name="dialogs">The system's dialogs: the player's devices are theirs while one is open.</param>
    public CoreDevices(HostServices host, string dataRoot, SystemDialogs dialogs)
    {
        Services = host;
        _dialogs = dialogs;
        host.MessageDialog = dialogs;
        host.ImeDialog = dialogs;
        host.Input = Pad;
        host.Motion = _motion = RetroMotion.TryCreate();
        host.Vibration = _rumble = RetroRumble.TryCreate();
        host.Camera = FlashCapCamera.CreateForVita(CoreOptions.Get(CoreOptions.CameraFront), CoreOptions.Get(CoreOptions.CameraBack));
        _arCards = ArCardsOption.Install(host, CoreOptions.IsOn(CoreOptions.ArCards), ArCardsOption.CardFolder(dataRoot));
        _arControls = new ArControls(_arCards, dialogs);
        MicrophoneSpec microphone = MicrophoneSpec.Parse(CoreOptions.Get(CoreOptions.Microphone));
        _microphone = microphone.Kind == MicrophoneSpecKind.Default ? RetroMicrophone.TryCreate() : null;
        host.Microphone = microphone.CreateSource(_ => _microphone);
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

        Log.Info($"libretro: devices: motion {Source(_motion)}, vibration {Source(_rumble)}, "
            + $"microphone {(_microphone != null ? "from the frontend" : host.Microphone != null ? "a test tone" : microphone.Kind == MicrophoneSpecKind.None ? "off (option)" : "silence (the frontend has none)")}, "
            + $"cameras {CameraSpec.Parse(CoreOptions.Get(CoreOptions.CameraFront)).Kind}/{CameraSpec.Parse(CoreOptions.Get(CoreOptions.CameraBack)).Kind}, "
            + $"AR cards {(_arCards.Enabled ? "on" : "off")}, location {location.Kind}, ad hoc {(host.Adhoc != null ? "on" : "off")}, "
            + $"paired keyboard and mouse {(_mouse != null ? "on" : "off")}");
    }

    /// <summary>The services of the game's emulator.</summary>
    public HostServices Services { get; }

    public RetroPad Pad { get; } = new();

    /// <summary>The frontend's devices go to the guest: once per retro_run, on the frontend's thread.</summary>
    public void Update(delegate* unmanaged[Cdecl]<uint, uint, uint, uint, short> input)
    {
        if (EmulationPause.IsPaused)
        {
            _keyboard.ReleaseKeys(); // the frontend was away (its menu), and it keeps what is released there to itself
        }

        if (input != null)
        {
            if (_mouse != null)
            {
                ReadMouse(_mouse, input);
            }

            Pad.Read(input, _keyboard, _arControls, _dialogs); // the pointer last (RetroTouch)
        }

        _motion?.Update();
        _rumble?.Update();
        _microphone?.Update();
        if (CoreOptions.Changed())
        {
            _arCards.SetEnabled(CoreOptions.IsOn(CoreOptions.ArCards));
        }
    }

    /// <summary>The game ended: what is on in the frontend goes off (its thread).</summary>
    public void TurnOff()
    {
        _motion?.TurnOff();
        _rumble?.Stop();
        _microphone?.Dispose();
        _keyboard.Remove();
    }

    private static string Source(object? device) => device != null ? "from the frontend" : "none (the frontend has none)";

    private static void ReadMouse(HidMouse mouse, delegate* unmanaged[Cdecl]<uint, uint, uint, uint, short> input)
    {
        ulong now = Hid.NowUs;
        int wheel = Get(RetroDeviceApi.MouseWheelUp) - Get(RetroDeviceApi.MouseWheelDown);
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
