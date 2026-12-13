using VitaSharp.Core.Input;

namespace VitaSharp.Mobile.Core.Input;

/// <summary>The input sources of Android devices and events this app tells apart (android.view.InputDevice SOURCE_*
/// constants: a class in the low byte, the kind above it).</summary>
public static class AndroidSources
{
    public const int Touchscreen = 0x00001002, Mouse = 0x00002002, MouseRelative = 0x00020004, Touchpad = 0x00100008;
    public const int Gamepad = 0x00000401, Joystick = 0x01000010;

    public static bool Has(int sources, int source) => (sources & source) == source;

    public static bool IsController(int sources) => Has(sources, Gamepad) || Has(sources, Joystick);

    /// <summary>A pointing device that is not the phone's screen: a mouse (also captured) or a touch pad.</summary>
    public static bool IsPointer(int sources) => Has(sources, Mouse) || Has(sources, MouseRelative) || Has(sources, Touchpad);
}

/// <summary>
/// The touch pad of a connected controller (DualShock 4, DualSense). Android turns it into a mouse: its pointer events
/// carry SOURCE_MOUSE and come from the controller's own device, or from a second device with the same USB/Bluetooth
/// ids, and the view took them as fingers on the phone's screen. Here they are told apart from the screen, a real mouse
/// and a real touch pad, and go to the controller, whose profile maps them
/// as on the desktop: front touch, rear with L2, both with R2.
/// <para>
/// The game screen captures the pointer while such a controller is connected (View.requestPointerCapture): the touch pad
/// then reports its fingers (SOURCE_TOUCHPAD, absolute positions) and there is no cursor. A capture takes every pointing
/// device, so there is none while a real mouse is connected (<see cref="WantsCapture"/>): then, and where the phone
/// refuses the capture, pressing the touch pad touches the point under its cursor.
/// </para>
/// Thread-safe, like <see cref="AndroidGamepads"/>.
/// </summary>
public sealed class ControllerTouchpads(AndroidGamepads gamepads)
{
    /// <summary>The touch pad size of a DualShock 4, for a device that does not report its range.</summary>
    public const float DefaultWidth = 1920, DefaultHeight = 942;

    public void Connect(int deviceId, string name, int vendorId, int productId, int sources, bool isExternal)
    {
    }

    public void Disconnect(int deviceId)
    {
    }

    public bool WantsCapture => false;

    public bool Owns(int deviceId, int source) => false;

    public bool OnFingers(int deviceId, int source, ReadOnlySpan<(int Id, float X, float Y)> fingers, bool click) => false;

    public bool OnCursor(int deviceId, int source, float x, float y, bool pressed, (float X, float Y, float Width, float Height) image) => false;

    public void Release() => _ = gamepads;

    public static float Normalise(float value, float min, float max, float defaultSize) => 0;
}
