using System.Collections.Concurrent;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using VitaSharp.Core;
using VitaSharp.Core.Host;
using VitaSharp.Core.Host.ArCards;
using VitaSharp.Core.Util;
using VitaSharp.HostDevices;
using VitaSharp.Libretro;

namespace VitaSharp.Tests;

/// <summary>
/// The services a game gets from the libretro core, as the desktop gives them, through the exported functions and the
/// callbacks of a fake frontend. Its camera and microphone are made up: the computer's are never opened.
/// </summary>
[Collection("guest")]
public sealed unsafe partial class LibretroDevicesTests : IDisposable
{
    /// <summary>What the desktop gives a game and the core does not yet, with the reason. Remove a service when the core
    /// gets it; add one only with its slice in docs/notes/libretro.md.</summary>
    private static readonly Dictionary<string, string> s_pending = new()
    {
        [nameof(HostServices.LightBar)] = "libretro has no interface for the colour of a controller's light",
    };

    // what the fake frontend has and was told (the callbacks are C functions: no instance)
    private static readonly Dictionary<string, nint> s_options = [];
    private static readonly Dictionary<(uint Device, uint Index, uint Id), short> s_input = [];
    private static readonly Dictionary<uint, float> s_sensors = [];
    private static readonly List<string> s_calls = [];
    private static readonly ConcurrentQueue<string> s_log = new(); // the emulator's threads log too
    // the same lines with the thread that logged them: the emulator's log is process-wide, so the lines other tests'
    // threads log while this one runs land here too, and only the ones of the test's own thread are the test's
    private static readonly ConcurrentQueue<(int Thread, string Line)> s_logByThread = new();
    private static nint s_systemDirectory;
    private static uint s_lastDevice;
    private static bool s_hasDevices;
    private static bool s_hasGyroscope;
    private static bool s_optionsChanged;
    private static bool s_setsVariables; // RETRO_ENVIRONMENT_SET_VARIABLE (RetroArch 1.15 on)
    private static readonly ConcurrentQueue<string> s_messages = new(); // on the frontend's screen
    private static delegate* unmanaged[Cdecl]<byte, uint, uint, ushort, void> s_key;
    private static string s_declared = "";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-libretro-devices-" + Guid.NewGuid().ToString("N"));
    // no Vulkan driver is found while it lives: these tests never use the GPU of the computer
    private readonly IDisposable _noVulkan = SoftwareVulkan.Without();
    private readonly Func<AdhocMedium?> _startAdhoc = CoreDevices.StartAdhoc;
    private readonly Func<Func<string, nint>?> _loadOpenAl = CoreDevices.LoadOpenAl;
    private readonly Func<Action<string>, ITouchpadSource?> _startTouchpad = CoreTouchpad.StartSource;

    public LibretroDevicesTests(GuestMemoryFixture fixture)
    {
        // the title's segment is fixed at the start of user memory: blocks other tests of the shared memory left there
        SyntheticTitle.FreeLeftoverBlocks(fixture.Memory, SyntheticTitle.GxmMemorySize);

        Directory.CreateDirectory(_root);
        s_systemDirectory = Marshal.StringToCoTaskMemUTF8(_root);
        s_options.Clear();
        s_input.Clear();
        s_sensors.Clear();
        s_calls.Clear();
        s_log.Clear();
        s_logByThread.Clear();
        s_hasDevices = true;
        s_hasGyroscope = true;
        s_optionsChanged = false;
        s_setsVariables = true;
        s_messages.Clear();
        s_key = null;
        HostPointer.IsShown = static () => true; // whatever is on this computer's screen
        HostPointer.IsHeld = static _ => false;
        CoreDevices.LoadOpenAl = static () => throw new InvalidOperationException("the computer's microphone is not for tests");
        CoreTouchpad.StartSource = static _ => null; // the computer's controllers are not for tests
        Set("retro_set_environment", (nint)(delegate* unmanaged[Cdecl]<uint, void*, byte>)&Environment);
        Set("retro_set_input_state", (nint)(delegate* unmanaged[Cdecl]<uint, uint, uint, uint, short>)&InputState);
        Set("retro_set_video_refresh", 0);
        Set("retro_set_input_poll", 0);
        Option(CoreOptions.CameraFront, "none");
        Option(CoreOptions.CameraBack, "none");
    }

    public void Dispose()
    {
        Call("retro_deinit");
        Set("retro_set_environment", 0);
        Set("retro_set_input_state", 0);
        CoreDevices.StartAdhoc = _startAdhoc;
        CoreDevices.LoadOpenAl = _loadOpenAl;
        CoreTouchpad.StartSource = _startTouchpad;
        HostPointer.IsShown = _isShown;
        HostPointer.IsHeld = _isHeld;
        HostPointer.Place = _place;
        _noVulkan.Dispose();
        Marshal.FreeCoTaskMem(s_systemDirectory);
        foreach (nint value in s_options.Values)
        {
            Marshal.FreeCoTaskMem(value);
        }

        s_options.Clear();
        TempFolder.DeleteQuietly(_root);
    }

    /// <summary>A service the desktop gives a game is one the core gives too, or a pending one with its reason.</summary>
    [Fact]
    public void TheCoreHasEveryServiceOfTheDesktop()
    {
        HashSet<string> desktop = ServicesSetBy("VitaSharp.Desktop"), core = ServicesSetBy("VitaSharp.Libretro");
        Assert.Contains(nameof(HostServices.Camera), desktop); // the search finds them
        Assert.Contains(nameof(HostServices.MessageDialog), desktop);
        Assert.Empty(desktop.Except(core).Except(s_pending.Keys));
        Assert.Empty(s_pending.Keys.Except(desktop));
    }

    [Fact]
    public void FingersTouchTheScreenAndTheRearPanel()
    {
        HostServices host = Load();
        Finger(0, -0x7FFF, 0x7FFF);
        Finger(1, 0, 0);
        Call("retro_run");
        IReadOnlyList<TouchPoint> touches = host.Input!.GetTouches(false);
        Assert.Equal([(0f, 1f), (0.5f, 0.5f)], touches.Select(touch => (touch.X, touch.Y)));
        Assert.NotEqual(touches[0].Id, touches[1].Id);
        Assert.Empty(host.Input.GetTouches(true));
        Assert.IsAssignableFrom<ITouchHistory>(host.Input); // a tap between two of the guest's reads is not lost

        // R2 held: the same fingers are on the rear panel
        s_input[(RetroApi.DeviceJoypad, 0, (uint)RetroPadButton.R2)] = 1;
        Call("retro_run");
        Assert.Empty(host.Input.GetTouches(false));
        Assert.Equal(2, host.Input.GetTouches(true).Count);

        s_input.Clear();
        Call("retro_run");
        Assert.Empty(host.Input.GetTouches(true));

        // the right mouse button, as in the desktop app
        s_input[(RetroDeviceApi.DevicePointer, 0, RetroDeviceApi.PointerX)] = 0x7FFF;
        s_input[(RetroDeviceApi.DeviceMouse, 0, RetroDeviceApi.MouseRight)] = 1;
        Call("retro_run");
        Assert.Equal([(1f, 0.5f)], host.Input.GetTouches(true).Select(touch => (touch.X, touch.Y)));
        Assert.Empty(host.Input.GetTouches(false));
    }

    /// <summary>RetroArch's raw input driver on Windows follows the cursor only while the pointer is the device asked for
    /// last; after the mouse it adds up movements, and the touches drift away from the cursor.</summary>
    [Theory]
    [InlineData("off")]
    [InlineData("on")]
    public void ThePointerIsAskedForLast(string pairedMouse)
    {
        Option(CoreOptions.KeyboardMouse, pairedMouse);
        Load();
        Call("retro_run");
        Assert.Equal(RetroDeviceApi.DevicePointer, s_lastDevice);
        s_input[(RetroDeviceApi.DeviceMouse, 0, RetroDeviceApi.MouseRight)] = 1;
        Call("retro_run");
        Assert.Equal(RetroDeviceApi.DevicePointer, s_lastDevice);
    }

    /// <summary>A frontend whose only pointer answers every index says that there is one.</summary>
    [Fact]
    public void OnePointerIsOneFinger()
    {
        HostServices host = Load();
        for (uint index = 0; index < 8; index++)
        {
            Finger(index, 0, 0);
        }

        s_input[(RetroDeviceApi.DevicePointer, 0, RetroDeviceApi.PointerCount)] = 1;
        Call("retro_run");
        Assert.Single(host.Input!.GetTouches(false));
    }

    /// <summary>libretro.h: g with +1 on z when lying flat, radians a second, the device's own axes. The Vita reads -1 on z
    /// when lying flat (<see cref="MotionSample"/>).</summary>
    [Fact]
    public void TheFrontendsSensorsAreTheVitasWhileTheGameReadsThem()
    {
        s_sensors[RetroDeviceApi.AccelerometerX + 2] = 1;
        s_sensors[RetroDeviceApi.GyroscopeX] = 0.25f;
        s_sensors[RetroDeviceApi.GyroscopeX + 1] = -0.5f;
        HostServices host = Load();
        Call("retro_run");
        Assert.DoesNotContain(s_calls, call => call.StartsWith("sensor", StringComparison.Ordinal)); // the game did not ask

        Assert.False(host.Motion!.HasSensors);
        Call("retro_run");
        Assert.True(host.Motion.HasSensors);
        var samples = new MotionSample[4];
        Assert.Equal(1, host.Motion.ReadSamples(samples));
        Assert.Equal(0, host.Motion.ReadSamples(samples));
        Assert.True(Vector3.Distance(new Vector3(0, 0, -1), samples[0].Acceleration) < 1e-5f, samples[0].ToString());
        Assert.Equal(new Vector3(0.25f, -0.5f, 0), samples[0].AngularVelocity);

        s_calls.Clear();
        Call("retro_unload_game");
        Assert.Equal(["sensor 1", "sensor 3"], s_calls);
    }

    [Fact]
    public void WithoutAGyroscopeTheVitaIsAtRest()
    {
        s_hasGyroscope = false;
        HostServices host = Load();
        Assert.False(host.Motion!.HasSensors);
        Call("retro_run");
        Assert.False(host.Motion.HasSensors);
        Assert.Equal(["sensor 0", "sensor 2", "sensor 1"], s_calls); // the accelerometer does not stay on
    }

    [Fact]
    public void TheControllersVibrate()
    {
        HostServices host = Load();
        host.Vibration!.SetVibration(2, small: 0x10, large: 0xFF);
        Call("retro_run");
        Call("retro_run");
        Assert.Equal(["rumble 1 0 65535", "rumble 1 1 4112"], s_calls);
        s_calls.Clear();
        Call("retro_unload_game");
        Assert.Equal(["rumble 1 0 0", "rumble 1 1 0"], s_calls);
    }

    /// <summary>The microphone is on from the port's opening to its closing, or the game's end.</summary>
    [Fact]
    public void TheFrontendsMicrophoneIsOnOnlyWhileTheGameListens()
    {
        HostServices host = Load();
        Call("retro_run");
        Assert.Empty(s_calls);

        IMicrophoneStream port = host.Microphone!.Open(16000)!;
        Call("retro_run");
        Assert.Equal(["mic open 16000", "mic state 1", "mic read 266"], s_calls); // 16000 / 59.94 = 266.9 a frame
        short[] heard = new short[400];
        Assert.Equal(266, port.Read(heard));
        Assert.Equal([0, 1, 2], heard.Take(3).Select(sample => (int)sample));
        for (int frame = 0; frame < 9; frame++)
        {
            Call("retro_run");
        }

        Assert.Equal(2669, s_calls.Where(call => call.StartsWith("mic read", StringComparison.Ordinal)).Sum(call => int.Parse(call["mic read ".Length..])));

        s_calls.Clear();
        port.Dispose();
        Call("retro_run");
        Assert.Equal(["mic close"], s_calls);

        host.Microphone.Open(48000);
        Call("retro_run");
        s_calls.Clear();
        Call("retro_unload_game");
        Assert.Equal(["mic close"], s_calls);
    }

    /// <summary>A frontend without devices is a Vita at rest with a silent microphone, and the log says so.</summary>
    [Fact]
    public void AFrontendWithoutDevicesSaysWhatIsMissing()
    {
        s_hasDevices = false;
        HostServices host = Load();
        Call("retro_run");
        Assert.Null(host.Microphone);
        Assert.Null(host.Vibration);
        Assert.False(host.Motion!.HasSensors);
        Assert.Contains(s_log, line => line.Contains("motion none (the frontend has none)", StringComparison.Ordinal)
            && line.Contains("silence (the frontend has none)", StringComparison.Ordinal));
    }

    /// <summary>The camera opens when the game asks, also in a frontend with no camera driver (RetroArch on Windows).</summary>
    [Fact]
    public void TheCamerasAreTheOnesOfTheOptions()
    {
        TheCamerasAreTheOnesOfTheOptionsCore(() => { });
    }

    /// <summary>The emulator's log is process-wide: while this test has its log callback installed, a camera test of
    /// another class that runs at the same time (CameraSetupTests: "Camera: picture ... could not be read") writes into
    /// it too. The same walk with such a writer on another thread between the load and the check: the lines of other
    /// threads are not this test's.</summary>
    [Fact]
    public void TheCamerasAreTheOnesOfTheOptionsWhateverOtherThreadsLog()
    {
        TheCamerasAreTheOnesOfTheOptionsCore(() =>
        {
            // a thread of its own: Task.Run(...).Wait() may run the task inline on the test's thread
            var writer = new Thread(() => Log.Warn("Camera: picture 'another-test.png' could not be read: made up (grey frames)"));
            writer.Start();
            writer.Join();
        });
    }

    private void TheCamerasAreTheOnesOfTheOptionsCore(Action otherWriter)
    {
        string picture = Path.Combine(_root, "front.png");
        VitaSharp.Desktop.Program.WriteBgraPng(picture, [0x30, 0x20, 0x10, 0xFF, 0, 0, 0, 0xFF], 2, 1);
        Option(CoreOptions.CameraFront, picture);
        HostServices host = Load();
        otherWriter();
        Assert.DoesNotContain(LoggedByThisThread(), line => line.Contains("Camera:", StringComparison.Ordinal));

        using ICameraStream front = host.Camera!.Open(CameraFacing.Front, 640, 480, 30)!;
        byte[] rgba = [];
        Assert.True(front.Frames.CopyLatest(ref rgba, out int width, out int height, out _));
        Assert.Equal((2, 1), (width, height));
        Assert.Equal([0x10, 0x20, 0x30, 0xFF], rgba[..4]);
    }

    /// <summary>"AR cards" in the frontend's menu: the rear camera and the motion change while the game runs.</summary>
    [Fact]
    public void ArCardsTurnOnWhileTheGameRuns()
    {
        HostServices host = Load();
        using ICameraStream rear = host.Camera!.Open(CameraFacing.Back, 64, 32, 30)!;
        byte[] rgba = [];
        Assert.False(rear.Frames.CopyLatest(ref rgba, out _, out _, out _));

        Option(CoreOptions.ArCards, "on");
        s_optionsChanged = true;
        Call("retro_run");
        Assert.True(Assert.IsType<ArCardsSwitch>(host.Camera).Enabled);
        Assert.True(host.Motion!.HasSensors);
        Assert.True(Directory.Exists(Path.Combine(_root, "VitaSharp", ArCardsOption.CardFolderName)));
    }

    /// <summary>The options that are off by default on the desktop too.</summary>
    [Fact]
    public void LocationAdhocKeyboardAndMouseAreOptions()
    {
        HostServices host = Load();
        Assert.Null(host.Location);
        Assert.Null(host.Adhoc);
        Assert.Null(host.HidKeyboard);
        Assert.Null(host.HidMouse);
        Call("retro_unload_game");

        CoreDevices.StartAdhoc = () => new UdpAdhocMedium(AdhocMedium.RandomMac(), "test", port: 0, multicast: false);
        Option(CoreOptions.Location, "10.5,20.25");
        Option(CoreOptions.Adhoc, "on");
        Option(CoreOptions.KeyboardMouse, "on");
        host = Load();
        Assert.Equal((10.5, 20.25), (host.Location!.Current!.Value.Latitude, host.Location.Current.Value.Longitude));
        Assert.DoesNotContain(LoggedByThisThread(), line => line.Contains("20.25", StringComparison.Ordinal));
        Assert.NotNull(host.Adhoc);

        s_key(1, 'a', 'a', 0);
        long position = 0;
        var keys = new HidKeyboardReport[2];
        Assert.Equal(1, host.HidKeyboard!.Read(ref position, keys, true));
        Assert.Equal(HidUsages.FromKeyName("A"), keys[0].Key(0));

        s_input[(RetroDeviceApi.DeviceMouse, 0, RetroDeviceApi.MouseX)] = -5;
        s_input[(RetroDeviceApi.DeviceMouse, 0, RetroDeviceApi.MouseLeft)] = 1;
        Call("retro_run");
        position = 0;
        var mouse = new HidMouseReport[4];
        Assert.Equal(2, host.HidMouse!.Read(ref position, mouse, true));
        Assert.Equal(((short)-5, (byte)1), (mouse[0].DeltaX, mouse[1].Buttons));
    }

    /// <summary>The frontend's menu keeps the release of a key to itself: when it closes, the game has no key stuck.</summary>
    [Fact]
    public void AKeyReleasedInTheMenuIsReleasedInTheGame()
    {
        Option(CoreOptions.KeyboardMouse, "on");
        HostServices host = Load();
        Call("retro_run");
        s_key(1, 'a', 'a', 0);
        Assert.True(SpinWait.SpinUntil(() => EmulationPause.IsPaused, TimeSpan.FromMinutes(3)));
        Call("retro_run");
        Assert.False(EmulationPause.IsPaused);

        long position = 0;
        var keys = new HidKeyboardReport[4];
        Assert.Equal(2, host.HidKeyboard!.Read(ref position, keys, true));
        Assert.Equal(HidUsages.FromKeyName("A"), keys[0].Key(0));
        Assert.Equal(0, keys[1].Key(0));
    }

    /// <summary>The keys of enum retro_key are the USB keys the desktop gives for the same ones.</summary>
    [Theory]
    [InlineData(122u, "Z")]
    [InlineData(48u, "Number0")]
    [InlineData(57u, "Number9")]
    [InlineData(13u, "Enter")]
    [InlineData(256u, "Keypad0")]
    [InlineData(265u, "Keypad9")]
    [InlineData(267u, "KeypadDivide")]
    [InlineData(271u, "KeypadEnter")]
    [InlineData(273u, "Up")]
    [InlineData(293u, "F12")]
    [InlineData(303u, "ShiftRight")]
    [InlineData(304u, "ShiftLeft")]
    [InlineData(307u, "AltRight")]
    public void KeysHaveTheirUsbUsage(uint retroKey, string key)
    {
        Assert.Equal(HidUsages.FromKeyName(key), RetroKeyboard.HidUsage(retroKey));
    }

    [Fact]
    public void TheOptionsAreInTheFrontendsMenu()
    {
        Call("retro_init");
        Assert.Contains("vitasharp_ar_cards=Enable VR cards; off|on", s_declared);
        Assert.Contains("core_options = \"true\"", File.ReadAllLines(Path.Combine(TestRepoRoot.Get(), "src", "VitaSharp.Libretro", "vitasharp_libretro.info")));
    }

    /// <summary>The properties of HostServices that a front-end's code sets.</summary>
    private static HashSet<string> ServicesSetBy(string project)
    {
        HashSet<string> services = [.. typeof(HostServices).GetProperties().Where(property => property.CanWrite).Select(property => property.Name)];
        var found = new HashSet<string>();
        string folder = Path.Combine(TestRepoRoot.Get(), "src", project);
        foreach (string file in Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(folder, file);
            if (relative.StartsWith("obj", StringComparison.Ordinal) || relative.StartsWith("bin", StringComparison.Ordinal))
            {
                continue;
            }

            foreach (Match match in ServiceSet().Matches(File.ReadAllText(file)))
            {
                found.Add(match.Groups[1].Value);
            }
        }

        found.IntersectWith(services);
        return found;
    }

    [GeneratedRegex(@"\b[Hh]ost\.(\w+)\s*=(?!=)")]
    private static partial Regex ServiceSet();

    private static void Finger(uint index, short x, short y)
    {
        s_input[(RetroDeviceApi.DevicePointer, index, RetroDeviceApi.PointerPressed)] = 1;
        s_input[(RetroDeviceApi.DevicePointer, index, RetroDeviceApi.PointerX)] = x;
        s_input[(RetroDeviceApi.DevicePointer, index, RetroDeviceApi.PointerY)] = y;
    }

    private static void Option(string key, string value)
    {
        if (s_options.Remove(key, out nint before))
        {
            Marshal.FreeCoTaskMem(before);
        }

        s_options[key] = Marshal.StringToCoTaskMemUTF8(value);
    }

    private HostServices Load(string? application = null)
    {
        string eboot = Path.Combine(application ?? SyntheticTitle.Install(Path.Combine(_root, "VitaSharp", "fs")), "eboot.bin");
        Call("retro_init");
        nint path = Marshal.StringToCoTaskMemUTF8(eboot);
        var info = new RetroGameInfo { Path = (byte*)path };
        bool loaded = ((delegate* unmanaged[Cdecl]<RetroGameInfo*, byte>)Function("retro_load_game"))(&info) != 0;
        Marshal.FreeCoTaskMem(path);
        Assert.True(loaded, string.Join('\n', s_log));
        return RetroCore.Services!;
    }

    private static void Set(string function, nint callback) => ((delegate* unmanaged[Cdecl]<nint, void>)Function(function))(callback);

    private static void Call(string function) => ((delegate* unmanaged[Cdecl]<void>)Function(function))();

    private static nint Function(string name)
    {
        return typeof(RetroExports).GetMethods(BindingFlags.Static | BindingFlags.Public)
            .Single(method => method.GetCustomAttribute<UnmanagedCallersOnlyAttribute>()?.EntryPoint == name).MethodHandle.GetFunctionPointer();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte Environment(uint command, void* data)
    {
        switch (command)
        {
            case RetroApi.EnvironmentGetSystemDirectory:
                *(nint*)data = s_systemDirectory;
                return 1;
            case RetroApi.EnvironmentSetPixelFormat:
                return 1;
            case RetroApi.EnvironmentGetLogInterface:
                *(nint*)data = (nint)(delegate* unmanaged[Cdecl]<int, byte*, void>)&Print;
                return 1;
            case RetroDeviceApi.EnvironmentSetVariables:
                s_declared = "";
                for (var variable = (RetroVariable*)data; variable->Key != null; variable++)
                {
                    s_declared += $"{Marshal.PtrToStringUTF8((nint)variable->Key)}={Marshal.PtrToStringUTF8((nint)variable->Value)}\n";
                }

                return 1;
            case RetroDeviceApi.EnvironmentGetVariable:
                var asked = (RetroVariable*)data;
                asked->Value = (byte*)s_options.GetValueOrDefault(Marshal.PtrToStringUTF8((nint)asked->Key)!);
                return asked->Value != null ? (byte)1 : (byte)0;
            case RetroDeviceApi.EnvironmentGetVariableUpdate:
                *(byte*)data = s_optionsChanged ? (byte)1 : (byte)0;
                s_optionsChanged = false;
                return 1;
            case RetroDeviceApi.EnvironmentSetVariable when s_setsVariables:
                var changed = (RetroVariable*)data;
                Option(Marshal.PtrToStringUTF8((nint)changed->Key)!, Marshal.PtrToStringUTF8((nint)changed->Value)!);
                s_optionsChanged = true;
                return 1;
            case RetroMessage.EnvironmentSetMessageExt:
                s_messages.Enqueue(Marshal.PtrToStringUTF8((nint)((RetroMessageExt*)data)->Text)!);
                return 1;
            case RetroDeviceApi.EnvironmentSetKeyboardCallback:
                s_key = *(delegate* unmanaged[Cdecl]<byte, uint, uint, ushort, void>*)data;
                return 1;
            case RetroDeviceApi.EnvironmentGetRumbleInterface when s_hasDevices:
                *(nint*)data = (nint)(delegate* unmanaged[Cdecl]<uint, int, ushort, byte>)&Rumble;
                return 1;
            case RetroDeviceApi.EnvironmentGetSensorInterface when s_hasDevices:
                *(RetroSensorInterface*)data = new RetroSensorInterface { SetState = &SensorState, GetInput = &SensorInput };
                return 1;
            case RetroDeviceApi.EnvironmentGetMicrophoneInterface when s_hasDevices:
                Assert.Equal(1u, ((RetroMicrophoneInterface*)data)->Version);
                *(RetroMicrophoneInterface*)data = new RetroMicrophoneInterface
                {
                    Version = 1,
                    Open = &MicrophoneOpen,
                    Close = &MicrophoneClose,
                    SetState = &MicrophoneState,
                    Read = &MicrophoneRead,
                };
                return 1;
            default:
                return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Print(int level, byte* format)
    {
        string line = Marshal.PtrToStringUTF8((nint)format) ?? "";
        s_log.Enqueue(line);
        s_logByThread.Enqueue((System.Environment.CurrentManagedThreadId, line));
    }

    /// <summary>The log lines of the thread that calls this (the running test), not the ones other tests' threads wrote
    /// into the same process-wide log.</summary>
    private static IEnumerable<string> LoggedByThisThread()
    {
        int thread = System.Environment.CurrentManagedThreadId;
        return s_logByThread.Where(entry => entry.Thread == thread).Select(entry => entry.Line);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static short InputState(uint port, uint device, uint index, uint id)
    {
        s_lastDevice = device;
        return s_input.GetValueOrDefault((device, index, id));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte Rumble(uint port, int effect, ushort strength)
    {
        s_calls.Add($"rumble {port} {effect} {strength}");
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte SensorState(uint port, int action, uint rate)
    {
        s_calls.Add($"sensor {action}");
        return action == RetroDeviceApi.GyroscopeEnable && !s_hasGyroscope ? (byte)0 : (byte)1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static float SensorInput(uint port, uint id) => s_sensors.GetValueOrDefault(id);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void* MicrophoneOpen(uint* rate)
    {
        s_calls.Add($"mic open {*rate}");
        return (void*)0x1234;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void MicrophoneClose(void* microphone) => s_calls.Add("mic close");

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte MicrophoneState(void* microphone, byte state)
    {
        s_calls.Add($"mic state {state}");
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int MicrophoneRead(void* microphone, short* samples, nuint count)
    {
        s_calls.Add($"mic read {count}");
        for (int i = 0; i < (int)count; i++)
        {
            samples[i] = (short)i;
        }

        return (int)count;
    }
}
