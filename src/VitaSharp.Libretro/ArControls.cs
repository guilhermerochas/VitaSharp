using System.Numerics;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Host;
using VitaSharp.Core.Host.ArCards;
using VitaSharp.Core.Input;

namespace VitaSharp.Libretro;

/// <summary>
/// What moves the virtual Vita of the AR cards, as on the desktop and only while their option is on: the desktop's keys, and
/// with the pad its right stick after R3 (L2 walks, R2 goes closer and farther), until R3 gives it back to the game. L3 or Tab
/// opens and closes the panel. The Vita has none of these buttons, so the game loses none. The mouse's middle button and wheel,
/// and the frontend's gyroscope, move it too, and M holds the card under the pointer.
/// </summary>
internal sealed unsafe class ArControls(ArCardsSwitch cards, SystemDialogs dialogs)
{
    private static readonly CompiledProfile s_keyboard = new(DefaultMappings.Keyboard());

    private readonly Lock _lock = new();
    private readonly HashSet<string> _keys = [];
    private bool _tabHeld;
    private bool _l3Held;

    /// <summary>Where the pointer was while the middle button is held, in the picture's pixels.</summary>
    private Vector2? _drag;

    /// <summary>A key went down or up.</summary>
    /// <param name="usage">Its USB HID usage.</param>
    /// <param name="down">It went down, and not in a dialog.</param>
    public void Key(byte usage, bool down)
    {
        if (HidUsages.ToKeyName(usage) is not { } name)
        {
            return;
        }

        bool tab;
        lock (_lock)
        {
            if (!(down ? _keys.Add(name) : _keys.Remove(name)))
            {
                return; // the frontend repeats a held key
            }

            ArHeldControls held = ArCardsInput.Held(s_keyboard, _keys);
            cards.Active?.SetKeys(_keys, held with { Panel = false });
            tab = held.Panel && !_tabHeld;
            _tabHeld = held.Panel;
        }

        if (tab)
        {
            TogglePanel();
        }
    }

    /// <summary>The pad as the rest of the core gets it: once per retro_run.</summary>
    public ControllerState Filter(ControllerState pad, bool l2, bool r2, bool l3, bool r3)
    {
        bool pressed = l3 && !_l3Held;
        _l3Held = l3;
        if (cards.Active is not { } environment)
        {
            dialogs.CloseArPanel();
            return pad;
        }

        if (pressed)
        {
            TogglePanel();
        }

        pad.Buttons &= ~(VitaButtons.L3 | VitaButtons.R3); // a PS TV's game has them otherwise
        if (environment.SetPad((pad.Rx - 128) / 127f, (pad.Ry - 128) / 127f, l2 ? 1 : 0, r2 ? 1 : 0, r3))
        {
            pad.Rx = pad.Ry = 128;
            pad.Buttons &= ~(VitaButtons.L2 | VitaButtons.R2);
            pad.L2Pressure = pad.R2Pressure = 0;
        }

        return pad;
    }

    /// <summary>The pointer, the middle button and the wheel: once per retro_run, before the touches (<see cref="RetroTouch"/>).
    /// What is over a dialog is the dialog's.</summary>
    public void ReadMouse(int wheel, delegate* unmanaged[Cdecl]<uint, uint, uint, uint, short> input)
    {
        if (cards.Active is not { } environment)
        {
            _drag = null;
            return;
        }

        bool middle = input(0, RetroDeviceApi.DeviceMouse, 0, RetroDeviceApi.MouseMiddle) != 0;
        TouchPoint pointer = RetroTouch.Point(input, 0);
        if (input(0, RetroDeviceApi.DevicePointer, 0, RetroDeviceApi.PointerIsOffscreen) != 0 || dialogs.IsOver(pointer))
        {
            _drag = null;
            return;
        }

        environment.PointerMoved(pointer.X, pointer.Y);
        if (wheel != 0)
        {
            environment.Wheel(wheel);
        }

        var at = new Vector2(pointer.X * DialogCanvas.Width, pointer.Y * DialogCanvas.Height);
        if (middle && _drag is { } before && before != at)
        {
            environment.MouseDrag(at.X - before.X, at.Y - before.Y, walk: false);
        }

        _drag = middle ? at : null;
    }

    /// <summary>The frontend's gyroscope turns the Vita: once per retro_run, which is a frame of it.</summary>
    public void ReadMotion(RetroMotion? motion)
    {
        if (cards.Active is not { } environment || motion is not { HasSensors: true })
        {
            return;
        }

        Span<MotionSample> newest = stackalloc MotionSample[1];
        if (motion.ReadSamples(newest) == 1)
        {
            environment.AddGyro(newest[0].AngularVelocity, (float)VBlank.PeriodSeconds);
        }
    }

    private void TogglePanel()
    {
        if (cards.Active is { } environment)
        {
            dialogs.ToggleArPanel(environment);
        }
    }
}
