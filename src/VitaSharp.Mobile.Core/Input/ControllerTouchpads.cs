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
/// and a real touch pad, and go to the controller (<see cref="AndroidGamepads.OnTouchpad"/>), whose profile maps them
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

    private sealed record Device(int Id, int VendorId, int ProductId, int Sources, bool IsExternal, bool MayHaveTouchpad);

    private readonly object _lock = new();
    private readonly Dictionary<int, Device> _devices = new();

    /// <summary>An input device was added or changed, of any kind; <paramref name="sources"/> is InputDevice.getSources,
    /// <paramref name="isExternal"/> InputDevice.isExternal (a phone's built-in sensor may call itself a mouse).</summary>
    public void Connect(int deviceId, string name, int vendorId, int productId, int sources, bool isExternal)
    {
        ControllerKind kind = ControllerClassifier.Classify(AndroidGamepads.Guid(vendorId, productId), name);
        bool mayHaveTouchpad = AndroidSources.IsController(sources) && (kind == ControllerKind.PlayStation || AndroidSources.Has(sources, AndroidSources.Touchpad));
        lock (_lock)
        {
            _devices[deviceId] = new Device(deviceId, vendorId, productId, sources, isExternal, mayHaveTouchpad);
        }
    }

    public void Disconnect(int deviceId)
    {
        int? controller = ControllerOf(deviceId);
        lock (_lock)
        {
            _devices.Remove(deviceId);
        }

        if (controller is { } id)
        {
            gamepads.OnTouchpad(id, [], false); // its fingers will not report their lift
        }
    }

    /// <summary>The controller whose touch pad <paramref name="deviceId"/> is: the device itself, or the connected
    /// controller with the same ids (the nearest one: a controller's devices are added together); null for anything
    /// else (the phone's screen, a mouse).</summary>
    public int? ControllerOf(int deviceId)
    {
        lock (_lock)
        {
            return _devices.TryGetValue(deviceId, out Device? device) ? ControllerOf(device) : null;
        }
    }

    private int? ControllerOf(Device device)
    {
        if (AndroidSources.IsController(device.Sources))
        {
            return device.MayHaveTouchpad ? device.Id : null;
        }

        Device? nearest = null;
        foreach (Device other in _devices.Values)
        {
            if (other.MayHaveTouchpad && other.VendorId == device.VendorId && other.ProductId == device.ProductId
                && (nearest == null || Math.Abs(other.Id - device.Id) < Math.Abs(nearest.Id - device.Id)))
            {
                nearest = other;
            }
        }

        return nearest?.Id;
    }

    /// <summary>Whether the game screen should capture the pointer: a controller's touch pad is connected and no real
    /// mouse or touch pad is (the capture would take it too).</summary>
    public bool WantsCapture
    {
        get
        {
            lock (_lock)
            {
                bool touchpad = false;
                foreach (Device device in _devices.Values)
                {
                    if (!AndroidSources.IsPointer(device.Sources))
                    {
                        continue;
                    }

                    if (ControllerOf(device) != null)
                    {
                        touchpad = true;
                    }
                    else if (device.IsExternal)
                    {
                        return false;
                    }
                }

                return touchpad;
            }
        }
    }

    /// <summary>Whether an event is a controller's touch pad (it is not a finger on the screen nor a real mouse).</summary>
    public bool Owns(int deviceId, int source) => AndroidSources.IsPointer(source) && ControllerOf(deviceId) != null;

    /// <summary>An event of the captured touch pad: the fingers on it, 0..1 over the pad, and whether it is pressed in.
    /// True when the device is a controller's touch pad (consume the event).</summary>
    public bool OnFingers(int deviceId, int source, ReadOnlySpan<(int Id, float X, float Y)> fingers, bool click)
    {
        if (!AndroidSources.IsPointer(source) || ControllerOf(deviceId) is not { } controller)
        {
            return false;
        }

        // a captured device that is still in its mouse mode has no finger positions, only its travel
        gamepads.OnTouchpad(controller, AndroidSources.Has(source, AndroidSources.Touchpad) ? fingers : [], click);
        return true;
    }

    /// <summary>An event of a touch pad that is not captured, at its cursor (fractions of the screen): while pressed, a
    /// finger at that point of the game's <paramref name="image"/>. True when the device is a controller's touch pad
    /// (consume the event: it is not a touch on the screen).</summary>
    public bool OnCursor(int deviceId, int source, float x, float y, bool pressed, (float X, float Y, float Width, float Height) image)
    {
        if (!AndroidSources.IsPointer(source) || ControllerOf(deviceId) is not { } controller)
        {
            return false;
        }

        (int Id, float X, float Y) finger = (0, Normalise(x, image.X, image.X + image.Width, 1), Normalise(y, image.Y, image.Y + image.Height, 1));
        gamepads.OnTouchpad(controller, pressed ? [finger] : [], false);
        return true;
    }

    /// <summary>Lifts every finger (the pause menu opened, the capture ended).</summary>
    public void Release()
    {
        foreach ((int id, string _, ControllerKind _) in gamepads.Devices)
        {
            gamepads.OnTouchpad(id, [], false);
        }
    }

    /// <summary>A coordinate in a motion range as 0..1; without a range, over <paramref name="defaultSize"/>.</summary>
    public static float Normalise(float value, float min, float max, float defaultSize)
    {
        return Math.Clamp(max > min ? (value - min) / (max - min) : value / defaultSize, 0f, 1f);
    }
}
