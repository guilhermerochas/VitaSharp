using Android.Views;
using VitaSharp.Android.Services;
using VitaSharp.Core.Util;
using VitaSharp.Mobile.Core.Input;
using AView = Android.Views.View;

namespace VitaSharp.Android.Game;

/// <summary>
/// The touch pad of a connected DualShock 4 / DualSense: the controls view captures the pointer while one is there, so
/// Android reports the pad's fingers instead of moving a mouse cursor over the game, and the events go to the controller
/// (<see cref="ControllerTouchpads"/> decides which device is which). The pause menu, the loading screen and a real
/// mouse keep the pointer as Android gives it.
/// </summary>
public sealed partial class GameActivity
{
    /// <summary>How long Android may take to answer a capture request before the log says it was refused.</summary>
    const long CaptureAnswerMs = 1000;

    ControllerTouchpads? _touchpadDevices;
    bool _captureRequested;

    /// <summary>Made on first use: AppServices makes the process's controllers in OnCreate.</summary>
    ControllerTouchpads Touchpads => _touchpadDevices ??= new ControllerTouchpads(AppServices.Gamepads);

    bool LoadingScreenShown => _loadingScreen is { IsDone: false };

    void TouchpadDeviceAdded(int deviceId, InputDevice? device)
    {
        if (device == null || device.IsVirtual)
            return;
        // isExternal is API 29: before it every mouse counts as a real one, which leaves the pointer uncaptured
        bool external = !OperatingSystem.IsAndroidVersionAtLeast(29) || device.IsExternal;
        Touchpads.Connect(deviceId, device.Name ?? "", device.VendorId, device.ProductId, (int)device.Sources, external);
        if (Touchpads.Owns(deviceId, (int)device.Sources))
            Log.Info($"Controller touch pad: {device.Name} ({device.VendorId:X4}:{device.ProductId:X4}), device {deviceId} of controller {Touchpads.ControllerOf(deviceId)}, sources 0x{(int)device.Sources:X8}");
        UpdatePointerCapture();
    }

    void TouchpadDeviceRemoved(int deviceId)
    {
        Touchpads.Disconnect(deviceId);
        UpdatePointerCapture();
    }

    /// <summary>Takes or gives back the pointer, as the connected devices, the pause menu and the window's focus ask.</summary>
    void UpdatePointerCapture()
    {
        if (_controls is not { } view)
            return;
        bool wanted = Touchpads.WantsCapture && !_menuOpen && !LoadingScreenShown && HasWindowFocus;
        if (wanted == _captureRequested)
            return;
        _captureRequested = wanted;
        Touchpads.Release();
        if (!wanted)
        {
            view.ReleasePointerCapture();
            view.Focusable = false;
            return;
        }

        // the captured events go to the focused view; nothing else in this activity takes the focus during the game
        view.Focusable = true;
        view.FocusableInTouchMode = true;
        view.DefaultFocusHighlightEnabled = false;
        view.RequestFocus();
        RequestCapture(view);
        view.PostDelayed(() =>
        {
            if (_captureRequested && !view.HasPointerCapture)
                Log.Warn("Controller touch pad: pointer capture refused; pressing the touch pad touches the point under its cursor");
        }, CaptureAnswerMs);
    }

    /// <summary>Asks for the pointer with the touch pad's fingers at their absolute positions: what the request gives up
    /// to Android 16; from Android 17 on it gives a mouse's travel unless the mode is asked for. The API level this app
    /// compiles against has no binding for that overload, so it is called by reflection.</summary>
    static void RequestCapture(AView view)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(37))
        {
            try
            {
                var type = Java.Lang.Class.FromType(typeof(AView));
                int absolute = type.GetField("POINTER_CAPTURE_MODE_ABSOLUTE")!.GetInt(null);
                type.GetMethod("requestPointerCapture", Java.Lang.Integer.Type!)!.Invoke(view, Java.Lang.Integer.ValueOf(absolute));
                return;
            }
            catch (Java.Lang.Exception e)
            {
                Log.Warn($"Controller touch pad: no absolute pointer capture: {e.Message}");
            }
        }

        view.RequestPointerCapture();
    }

    void OnTouchpadCapture(bool hasCapture)
    {
        Log.Info($"Controller touch pad: pointer capture {(hasCapture ? "accepted" : "ended")}");
        if (!hasCapture)
            Touchpads.Release();
    }

    /// <summary>A controller's touch pad with the pointer captured: its fingers, over the range the device reports.</summary>
    bool OnCapturedTouchpad(MotionEvent e)
    {
        int count = Math.Min(e.PointerCount, 10);
        MotionEventActions action = e.ActionMasked;
        int lifted = action is MotionEventActions.Up or MotionEventActions.PointerUp ? e.ActionIndex : -1;
        bool none = action is MotionEventActions.Cancel or MotionEventActions.HoverMove or MotionEventActions.HoverEnter or MotionEventActions.HoverExit;
        InputDevice.MotionRange? horizontal = e.Device?.GetMotionRange(Axis.X, InputSourceType.Touchpad);
        InputDevice.MotionRange? vertical = e.Device?.GetMotionRange(Axis.Y, InputSourceType.Touchpad);
        Span<(int Id, float X, float Y)> fingers = stackalloc (int, float, float)[count];
        int down = 0;
        for (int i = 0; i < count && !none; i++)
        {
            if (i == lifted)
                continue;
            fingers[down++] = (e.GetPointerId(i),
                ControllerTouchpads.Normalise(e.GetX(i), horizontal?.Min ?? 0, horizontal?.Max ?? 0, ControllerTouchpads.DefaultWidth),
                ControllerTouchpads.Normalise(e.GetY(i), vertical?.Min ?? 0, vertical?.Max ?? 0, ControllerTouchpads.DefaultHeight));
        }

        bool click = (e.ButtonState & MotionEventButtonState.Primary) != 0;
        return Touchpads.OnFingers(e.DeviceId, (int)e.Source, fingers[..down], click);
    }

    /// <summary>Every touch event of the window: the ones of a controller's touch pad that is not captured are not
    /// fingers on the screen. The pause menu and the loading screen's button can still be pressed with its cursor.</summary>
    public override bool DispatchTouchEvent(MotionEvent? e)
    {
        if (e != null && !MenuVisible && !LoadingScreenShown && _controls is { Width: > 0, Height: > 0 } view)
        {
            bool pressed = e.ActionMasked is not (MotionEventActions.Up or MotionEventActions.Cancel);
            if (Touchpads.OnCursor(e.DeviceId, (int)e.Source, e.GetX() / view.Width, e.GetY() / view.Height, pressed, _pad.Image))
                return true;
        }

        return base.DispatchTouchEvent(e);
    }
}
