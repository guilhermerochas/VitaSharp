using VitaSharp.Core.Host;
using VitaSharp.Core.Input;
using VitaSharp.Mobile.Core.Input;

namespace VitaSharp.Tests;

/// <summary>
/// The touch pad of a DualShock 4 / DualSense on the phone (<see cref="ControllerTouchpads"/>): Android reports it as a
/// mouse, and its pointer was taken as a finger on the phone's screen, mixed with the real ones. It is input of the
/// controller: the front or rear touch of the controller's profile, apart from the screen's touches. Each test feeds
/// events the way the game screen does: what the touch pads do not take goes to the on-screen pad.
/// </summary>
public sealed class ControllerTouchpadsTests
{
    private const int Screen = 2, Pad = 7, PadPointer = 8, RealMouse = 9;
    private const int SonyVendor = 0x054C, DualShock4 = 0x09CC;

    private static readonly int[] s_axes = [AndroidKeys.AxisX, AndroidKeys.AxisY, AndroidKeys.AxisZ, AndroidKeys.AxisRz, AndroidKeys.AxisLTrigger, AndroidKeys.AxisRTrigger];

    private readonly OnScreenPad _screen = new();
    private readonly AndroidGamepads _gamepads = new();
    private readonly ControllerTouchpads _touchpads;
    private readonly AndroidInput _input;

    public ControllerTouchpadsTests()
    {
        _touchpads = new ControllerTouchpads(_gamepads);
        _input = new AndroidInput(_screen, _gamepads);
        _screen.Visible = false; // every finger on the image is the game's touch
        _touchpads.Connect(Screen, "touchscreen", 0, 0, AndroidSources.Touchscreen, isExternal: false);
    }

    /// <summary>The controller as Android lists it: one device for everything, or its touch pad as a second device.</summary>
    private void ConnectDualShock(bool oneDevice)
    {
        int controller = AndroidSources.Gamepad | AndroidSources.Joystick;
        _gamepads.Connect(Pad, "Wireless Controller", SonyVendor, DualShock4, s_axes);
        _touchpads.Connect(Pad, "Wireless Controller", SonyVendor, DualShock4, oneDevice ? controller | AndroidSources.Mouse : controller, isExternal: true);
        if (!oneDevice)
        {
            _touchpads.Connect(PadPointer, "Wireless Controller Touchpad", SonyVendor, DualShock4, AndroidSources.Mouse, isExternal: true);
        }
    }

    /// <summary>A pointer event at a point of the game's image: GameActivity.DispatchTouchEvent, then the view.</summary>
    private void Pointer(int deviceId, int source, float x, float y, bool pressed)
    {
        (float X, float Y, float Width, float Height) image = _screen.Image;
        float viewX = image.X + (x * image.Width), viewY = image.Y + (y * image.Height);
        if (!_touchpads.OnCursor(deviceId, source, viewX, viewY, pressed, image))
        {
            _screen.Update(pressed ? [(0, viewX, viewY)] : []);
        }
    }

    /// <summary>Fingers on the phone's screen, at points of the image.</summary>
    private void Fingers(params (int Id, float X, float Y)[] fingers)
    {
        (float X, float Y, float Width, float Height) image = _screen.Image;
        Assert.False(_touchpads.Owns(Screen, AndroidSources.Touchscreen));
        _screen.Update(fingers.Select(f => (f.Id, image.X + (f.X * image.Width), image.Y + (f.Y * image.Height))).ToArray());
    }

    private static void AssertAt(float x, float y, TouchPoint touch)
    {
        Assert.Equal(x, touch.X, 3);
        Assert.Equal(y, touch.Y, 3);
    }

    /// <summary>The bug: a finger holds the screen and the controller's touch pad is pressed. The pointer became the
    /// screen's finger 0, moved it and lifted it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheTouchPadIsNotAFingerOnTheScreen(bool oneDevice)
    {
        ConnectDualShock(oneDevice);
        int pointer = oneDevice ? Pad : PadPointer;
        Fingers((0, 0.25f, 0.25f));
        Pointer(pointer, AndroidSources.Mouse, 0.75f, 0.5f, pressed: true);

        TouchPoint held = Assert.Single(_screen.GetTouches(false));
        AssertAt(0.25f, 0.25f, held);
        IReadOnlyList<TouchPoint> both = _input.GetTouches(false);
        Assert.Equal(2, both.Count); // the game sees two contacts
        Assert.NotEqual(both[0].Id, both[1].Id);
        AssertAt(0.25f, 0.25f, both[0]);
        AssertAt(0.75f, 0.5f, both[1]);

        Pointer(pointer, AndroidSources.Mouse, 0.75f, 0.5f, pressed: false);
        AssertAt(0.25f, 0.25f, Assert.Single(_input.GetTouches(false))); // the screen's finger is still down
        Pointer(pointer, AndroidSources.Mouse, 0.1f, 0.1f, pressed: false); // the cursor alone touches nothing
        Assert.Single(_input.GetTouches(false));
    }

    /// <summary>Captured, the touch pad gives its two fingers, each keeping its contact while the other lifts, and its
    /// press is the controller's touch pad button.</summary>
    [Fact]
    public void TheCapturedTouchPadIsTheFrontTouchWithTwoFingers()
    {
        ConnectDualShock(oneDevice: true);
        Assert.True(_touchpads.WantsCapture);
        Assert.True(_touchpads.OnFingers(Pad, AndroidSources.Touchpad, [(3, 0.2f, 0.4f), (5, 0.8f, 0.6f)], click: true));
        IReadOnlyList<TouchPoint> touches = _input.GetTouches(false);
        Assert.Equal(2, touches.Count);
        AssertAt(0.2f, 0.4f, touches[0]);
        AssertAt(0.8f, 0.6f, touches[1]);
        Assert.Empty(_input.GetTouches(true));
        Assert.True(_gamepads.Snapshot(Pad)!.Buttons[(int)PadButton.Touchpad]);

        Assert.True(_touchpads.OnFingers(Pad, AndroidSources.Touchpad, [(5, 0.7f, 0.6f)], click: false));
        TouchPoint second = Assert.Single(_input.GetTouches(false));
        Assert.Equal(touches[1].Id, second.Id);
        AssertAt(0.7f, 0.6f, second);
        Assert.False(_gamepads.Snapshot(Pad)!.Buttons[(int)PadButton.Touchpad]);

        Assert.True(_touchpads.OnFingers(Pad, AndroidSources.Touchpad, [], click: false));
        Assert.Empty(_input.GetTouches(false));
    }

    /// <summary>The desktop's mapping: with L2 held the fingers are on the rear pad, with R2 on both, and the trigger in
    /// use is not also L / R; with no finger the triggers are L / R as ever. The profile's switch turns it off.</summary>
    [Fact]
    public void L2SendsTheTouchPadToTheRearAndR2ToBoth()
    {
        ConnectDualShock(oneDevice: true);
        _gamepads.OnMotion(Pad, axis => axis == AndroidKeys.AxisLTrigger ? 1f : 0f);
        Assert.Equal(VitaButtons.LTrigger, _input.GetController(0).Buttons & VitaButtons.LTrigger);
        _touchpads.OnFingers(Pad, AndroidSources.Touchpad, [(0, 0.5f, 0.5f)], click: false);
        Assert.Empty(_input.GetTouches(false));
        AssertAt(0.5f, 0.5f, Assert.Single(_input.GetTouches(true)));
        Assert.Equal((VitaButtons)0, _input.GetController(0).Buttons & VitaButtons.LTrigger);

        _gamepads.OnMotion(Pad, axis => axis == AndroidKeys.AxisRTrigger ? 1f : 0f);
        Assert.Single(_input.GetTouches(false));
        Assert.Single(_input.GetTouches(true));
        Assert.Equal((VitaButtons)0, _input.GetController(0).Buttons & VitaButtons.RTrigger);

        _touchpads.OnFingers(Pad, AndroidSources.Touchpad, [], click: false);
        Assert.Equal(VitaButtons.RTrigger, _input.GetController(0).Buttons & VitaButtons.RTrigger);
        Assert.Empty(_input.GetTouches(true));
    }

    /// <summary>A real mouse stays what it is: its click is a touch on the screen, and while it is connected the pointer
    /// is not captured (the capture would take the mouse too).</summary>
    [Fact]
    public void ARealMouseStaysOnTheScreenAndKeepsItsPointer()
    {
        _touchpads.Connect(RealMouse, "USB Mouse", 0x046D, 0xC077, AndroidSources.Mouse, isExternal: true);
        Assert.False(_touchpads.WantsCapture);
        Assert.False(_touchpads.Owns(RealMouse, AndroidSources.Mouse)); // SceHid's paired mouse still gets its events
        Pointer(RealMouse, AndroidSources.Mouse, 0.5f, 0.5f, pressed: true);
        Assert.Single(_screen.GetTouches(false));
        Pointer(RealMouse, AndroidSources.Mouse, 0.5f, 0.5f, pressed: false);

        ConnectDualShock(oneDevice: true);
        Assert.False(_touchpads.WantsCapture);
        Assert.False(_touchpads.Owns(RealMouse, AndroidSources.Mouse));
        Assert.True(_touchpads.Owns(Pad, AndroidSources.Mouse));
        _touchpads.Disconnect(RealMouse);
        Assert.True(_touchpads.WantsCapture);
        // a sensor built into the phone that calls itself a mouse does not count as one
        _touchpads.Connect(RealMouse, "fingerprint", 0, 0, AndroidSources.Mouse, isExternal: false);
        Assert.True(_touchpads.WantsCapture);
    }

    /// <summary>The screen's touch with one and more fingers, with the controller connected and its touch pad idle.</summary>
    [Fact]
    public void TheScreensFingersAreUntouched()
    {
        ConnectDualShock(oneDevice: false);
        Assert.False(_touchpads.OnCursor(Screen, AndroidSources.Touchscreen, 0.5f, 0.5f, pressed: true, _screen.Image));
        Assert.False(_touchpads.OnFingers(Screen, AndroidSources.Touchscreen, [(0, 0.5f, 0.5f)], click: false));
        Fingers((0, 0.5f, 0.5f));
        Assert.Single(_input.GetTouches(false));
        Fingers((0, 0.5f, 0.5f), (1, 0.25f, 0.75f), (2, 0.75f, 0.25f));
        IReadOnlyList<TouchPoint> three = _input.GetTouches(false);
        Assert.Equal(3, three.Select(t => t.Id).Distinct().Count());
        AssertAt(0.25f, 0.75f, three[1]);
        Fingers((1, 0.25f, 0.75f));
        Assert.Equal(three[1].Id, Assert.Single(_input.GetTouches(false)).Id);
    }

    /// <summary>Controllers without a touch pad, a keyboard, and a real mouse of the same maker are not touched: no
    /// capture, and their events go where they went.</summary>
    [Fact]
    public void OtherDevicesAreNotTouchPads()
    {
        int controller = AndroidSources.Gamepad | AndroidSources.Joystick;
        _touchpads.Connect(Pad, "Xbox Wireless Controller", 0x045E, 0x0B13, controller | AndroidSources.Mouse, isExternal: true);
        _touchpads.Connect(10, "Bluetooth Keyboard", 0x046D, 0xB342, 0x101, isExternal: true);
        Assert.False(_touchpads.WantsCapture);
        Assert.False(_touchpads.Owns(Pad, AndroidSources.Mouse));
        ConnectDualShock(oneDevice: false);
        _touchpads.Connect(RealMouse, "Mouse of the same maker", SonyVendor, 0x1234, AndroidSources.Mouse, isExternal: true);
        Assert.False(_touchpads.Owns(RealMouse, AndroidSources.Mouse));
        Assert.True(_touchpads.Owns(PadPointer, AndroidSources.Mouse));
        Assert.False(_touchpads.Owns(Pad, AndroidSources.Joystick)); // its sticks go on to OnMotion
    }

    /// <summary>A finger on the touch pad does not stay down when the pad disconnects or the menu opens.</summary>
    [Fact]
    public void DisconnectingOrReleasingLiftsTheFingers()
    {
        ConnectDualShock(oneDevice: false);
        _touchpads.OnFingers(PadPointer, AndroidSources.Touchpad, [(0, 0.5f, 0.5f)], click: true);
        Assert.Single(_input.GetTouches(false));
        _touchpads.Release();
        Assert.Empty(_input.GetTouches(false));
        _touchpads.OnFingers(PadPointer, AndroidSources.Touchpad, [(0, 0.5f, 0.5f)], click: false);
        Assert.Single(_input.GetTouches(false));
        _touchpads.Disconnect(PadPointer);
        Assert.Empty(_input.GetTouches(false));
        Assert.False(_touchpads.WantsCapture);
    }

    [Theory]
    [InlineData(960, 0, 1920, 0.5f)]
    [InlineData(150, 100, 200, 0.5f)]
    [InlineData(-5, 0, 1920, 0f)]
    [InlineData(2000, 0, 1920, 1f)]
    [InlineData(480, 0, 0, 0.25f)] // no range reported: over a DualShock 4's size
    public void PositionsAreFractionsOfTheReportedRange(float value, float min, float max, float expected)
    {
        Assert.Equal(expected, ControllerTouchpads.Normalise(value, min, max, ControllerTouchpads.DefaultWidth), 3);
    }
}
