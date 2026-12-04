using VitaSharp.Core.Host;

namespace VitaSharp.Libretro;

/// <summary>
/// The frontend's pad of port 0 as the Vita's controls. Its state is read once per retro_run, on the frontend's thread;
/// the guest's threads read the copy. The face buttons go by position (RetroPad B is the lower one: Cross).
/// </summary>
internal sealed unsafe class RetroPad : IInputBackend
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
    private ControllerState _state = ControllerState.Neutral;

    /// <summary>Takes the pad's state from the frontend (retro_input_state_t).</summary>
    public void Read(delegate* unmanaged[Cdecl]<uint, uint, uint, uint, short> input)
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

        lock (_lock)
        {
            _state = state;
        }
    }

    public ControllerState GetController(int port)
    {
        lock (_lock)
        {
            return _state;
        }
    }

    /// <summary>No touch yet (the frontend's pointer device is a later slice).</summary>
    public IReadOnlyList<TouchPoint> GetTouches(bool back) => [];

    /// <summary>-32768..32767 (0 at rest) to the Vita's 0..255 (128 at rest).</summary>
    private static byte Stick(delegate* unmanaged[Cdecl]<uint, uint, uint, uint, short> input, uint stick, uint axis)
    {
        return (byte)((input(0, RetroApi.DeviceAnalog, stick, axis) + 32768) >> 8);
    }
}
