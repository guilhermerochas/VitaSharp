using VitaSharp.Core.Host;
using VitaSharp.Core.Input;

namespace VitaSharp.Libretro;

/// <summary>
/// The frontend's pad of port 0 and its pointer as the Vita's controls. Its state is read once per retro_run, on the frontend's thread;
/// the guest's threads read the copy. The face buttons go by position (RetroPad B is the lower one: Cross).
/// </summary>
internal sealed unsafe class RetroPad : IInputBackend, ITouchHistory
{
    private static readonly (RetroPadButton Retro, VitaButtons Vita)[] s_buttons =
    [
        (RetroPadButton.B, VitaButtons.Cross),
        (RetroPadButton.A, VitaButtons.Circle),
        (RetroPadButton.Y, VitaButtons.Square),
        (RetroPadButton.X, VitaButtons.Triangle),
        (RetroPadButton.Up, VitaButtons.Up),
        (RetroPadButton.Down, VitaButtons.Down),
        (RetroPadButton.Left, VitaButtons.Left),
        (RetroPadButton.Right, VitaButtons.Right),
        (RetroPadButton.L, VitaButtons.LTrigger),
        (RetroPadButton.R, VitaButtons.RTrigger),
        (RetroPadButton.Select, VitaButtons.Select),
        (RetroPadButton.Start, VitaButtons.Start),
    ];

    private readonly object _lock = new();
    private readonly RetroTouch _touch = new();
    private ControllerState _state = ControllerState.Neutral;

    /// <summary>Takes the state from the frontend (retro_input_state_t); an open dialog has the pad first.</summary>
    public void Read(delegate* unmanaged[Cdecl]<uint, uint, uint, uint, short> input, RetroKeyboard keyboard, ArControls arControls, SystemDialogs dialogs)
    {
        var state = new ControllerState
        {
            Lx = Stick(input, RetroApi.AnalogLeft, RetroApi.AnalogX),
            Ly = Stick(input, RetroApi.AnalogLeft, RetroApi.AnalogY),
            Rx = Stick(input, RetroApi.AnalogRight, RetroApi.AnalogX),
            Ry = Stick(input, RetroApi.AnalogRight, RetroApi.AnalogY),
        };
        foreach ((RetroPadButton retro, VitaButtons vita) in s_buttons)
        {
            if (input(0, RetroApi.DeviceJoypad, 0, (uint)retro) != 0)
            {
                state.Buttons |= vita;
            }
        }

        state = arControls.Filter(state, Held(RetroPadButton.L2), Held(RetroPadButton.R2), Held(RetroPadButton.L3), Held(RetroPadButton.R3));
        state = dialogs.Filter(state, keyboard.IsTyping);
        lock (_lock)
        {
            _state = state;
        }

        _touch.Read(input, dialogs);

        bool Held(RetroPadButton button) => input(0, RetroApi.DeviceJoypad, 0, (uint)button) != 0;
    }

    public ControllerState GetController(int port)
    {
        lock (_lock)
        {
            return _state;
        }
    }

    public IReadOnlyList<TouchPoint> GetTouches(bool back)
    {
        var touches = new TouchPoint[TouchSampler.MaxContacts];
        return touches[..GetTouches(back, touches)];
    }

    public int GetTouches(bool back, Span<TouchPoint> dest) => _touch.Panel(back).Current(dest);

    public int TouchesAgo(bool back, long ageUs, long guestRead, Span<TouchPoint> dest) => _touch.Panel(back).At(ageUs, dest);

    /// <summary>-32768..32767 (0 at rest) to the Vita's 0..255 (128 at rest).</summary>
    private static byte Stick(delegate* unmanaged[Cdecl]<uint, uint, uint, uint, short> input, uint stick, uint axis)
    {
        return (byte)((input(0, RetroApi.DeviceAnalog, stick, axis) + 32768) >> 8);
    }
}
