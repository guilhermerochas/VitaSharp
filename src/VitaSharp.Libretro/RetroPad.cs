using VitaSharp.Core.Host;
using VitaSharp.Core.Input;

namespace VitaSharp.Libretro;

/// <summary>
/// The frontend's pads and its pointer as the Vita's controls. Their state is read once per retro_run, on the frontend's thread;
/// the guest's threads read the copy. The face buttons go by position (RetroPad B is the lower one: Cross).
/// </summary>
/// <param name="isPsTv">The console is a PS TV: a controller in each of the four ports, with L2, R2, L3 and R3. A handheld has port 0's.</param>
/// <param name="touchpad">The controller's touch pad; without one only the frontend's input counts.</param>
internal sealed unsafe class RetroPad(bool isPsTv, CoreTouchpad? touchpad = null) : IInputBackend, IMultiControllerInput, ITouchHistory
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
        (RetroPadButton.L3, VitaButtons.L3),
        (RetroPadButton.R3, VitaButtons.R3),
        (RetroPadButton.L2, VitaButtons.L2),
        (RetroPadButton.R2, VitaButtons.R2),
    ];

    private readonly object _lock = new();
    private readonly RetroTouch _touch = new();

    /// <summary>Each port's controller; null where there is none.</summary>
    private readonly ControllerState?[] _pads = new ControllerState?[RetroPorts.Count];

    /// <summary>The same as just read, on the frontend's thread.</summary>
    private readonly ControllerState?[] _read = new ControllerState?[RetroPorts.Count];

    /// <summary>All of them together: the console's own controls.</summary>
    private ControllerState _state = ControllerState.Neutral;

    private DelayMeter _delay;

    /// <summary>The mean time from a button's change to the game reading it, since the last call (ms).</summary>
    public double TakeDelay()
    {
        lock (_lock)
        {
            return _delay.Take();
        }
    }

    /// <summary>Up to the last port with a controller.</summary>
    public int ControllerCount
    {
        get
        {
            lock (_lock)
            {
                return Math.Max(Array.FindLastIndex(_pads, static pad => pad != null) + 1, 1);
            }
        }
    }

    /// <summary>Takes the state from the frontend (retro_input_state_t); an open dialog has the pads first.</summary>
    /// <param name="input">The frontend's function.</param>
    /// <param name="mouse">The stick the mouse moves, which is the first player's.</param>
    /// <param name="keyboard">The frontend's keyboard.</param>
    /// <param name="arControls">The controls of the AR cards.</param>
    /// <param name="dialogs">The system's dialogs.</param>
    public void Read(delegate* unmanaged[Cdecl]<uint, uint, uint, uint, short> input, in MappedInput mouse, RetroKeyboard keyboard,
        ArControls arControls, SystemDialogs dialogs)
    {
        // as on the desktop: L2 and R2 say which panel the fingers on the touch pad are on, and are nothing else meanwhile
        bool isTouched = touchpad?.Read() == true;
        bool rear = isTouched && Held(RetroPadButton.L2), both = isTouched && Held(RetroPadButton.R2);
        MappedInput fingers = isTouched ? touchpad!.Map(rear, both) : default;
        ControllerState first = ReadPort(input, 0);
        if (rear)
        {
            first.Buttons &= ~VitaButtons.L2;
            first.L2Pressure = 0;
        }

        if (both)
        {
            first.Buttons &= ~VitaButtons.R2;
            first.R2Pressure = 0;
        }

        first = arControls.Filter(first, Held(RetroPadButton.L2) && !rear, Held(RetroPadButton.R2) && !both, Held(RetroPadButton.L3), Held(RetroPadButton.R3));
        first = InputMapper.Combine(new MappedInput { State = first }, mouse).State;
        for (int port = 1; isPsTv && port < RetroPorts.Count; port++)
        {
            ControllerState pad = ReadPort(input, (uint)port);
            _read[port] = RetroPorts.IsOn(port, pad.Buttons != VitaButtons.None) ? pad : null;
        }

        bool isDialogs = _touch.Read(input, dialogs, fingers);
        if (isTouched)
        {
            touchpad!.Note(fingers, isDialogs);
        }

        if (_touch.HasR2)
        {
            first.Buttons &= ~VitaButtons.R2;
            first.R2Pressure = 0;
        }

        _read[0] = first;
        var all = new MappedInput { State = first };
        foreach (ControllerState? other in _read.AsSpan(1))
        {
            if (other is { } pad)
            {
                all = InputMapper.Combine(all, new MappedInput { State = pad });
            }
        }

        bool dialogHasPads = dialogs.HasPad;
        ControllerState state = dialogs.Filter(all.State, keyboard.IsTyping);
        lock (_lock)
        {
            if (state.Buttons != _state.Buttons)
            {
                _delay.Start();
            }

            _state = state;
            for (int port = 0; port < _read.Length; port++)
            {
                ControllerState? pad = _read[port];
                if (pad is { } held)
                {
                    pad = dialogHasPads ? ControllerState.Neutral : held with { Buttons = held.Buttons & state.Buttons };
                }

                _pads[port] = pad;
            }
        }

        bool Held(RetroPadButton button) => input(0, RetroApi.DeviceJoypad, 0, (uint)button) != 0;
    }

    public ControllerState GetController(int port)
    {
        lock (_lock)
        {
            _delay.End();
            return _state;
        }
    }

    public bool IsConnected(int index)
    {
        lock (_lock)
        {
            return index == 0 || _pads[index] != null;
        }
    }

    public ControllerState GetPad(int index)
    {
        lock (_lock)
        {
            return _pads[index] ?? ControllerState.Neutral;
        }
    }

    public IReadOnlyList<TouchPoint> GetTouches(bool back)
    {
        var touches = new TouchPoint[TouchSampler.MaxContacts];
        return touches[..GetTouches(back, touches)];
    }

    public int GetTouches(bool back, Span<TouchPoint> dest) => _touch.Panel(back).Current(dest);

    public int TouchesAgo(bool back, long ageUs, long guestRead, Span<TouchPoint> dest) => _touch.Panel(back).At(ageUs, dest);

    private ControllerState ReadPort(delegate* unmanaged[Cdecl]<uint, uint, uint, uint, short> input, uint port)
    {
        var state = new ControllerState
        {
            Lx = Stick(input, port, RetroApi.AnalogLeft, RetroApi.AnalogX),
            Ly = Stick(input, port, RetroApi.AnalogLeft, RetroApi.AnalogY),
            Rx = Stick(input, port, RetroApi.AnalogRight, RetroApi.AnalogX),
            Ry = Stick(input, port, RetroApi.AnalogRight, RetroApi.AnalogY),
        };
        foreach ((RetroPadButton retro, VitaButtons vita) in s_buttons)
        {
            if (input(port, RetroApi.DeviceJoypad, 0, (uint)retro) != 0)
            {
                state.Buttons |= vita;
            }
        }

        if (!isPsTv)
        {
            state.Buttons &= ~(VitaButtons.L2 | VitaButtons.R2 | VitaButtons.L3 | VitaButtons.R3); // the handheld has none
            return state;
        }

        state.L2Pressure = Pressure(input, port, RetroPadButton.L2, state.Buttons.HasFlag(VitaButtons.L2));
        state.R2Pressure = Pressure(input, port, RetroPadButton.R2, state.Buttons.HasFlag(VitaButtons.R2));

        return state;
    }

    /// <summary>0..32767 to 0..255. A frontend answers 0 for a trigger that is only a button: pressed is all the way.</summary>
    private static byte Pressure(delegate* unmanaged[Cdecl]<uint, uint, uint, uint, short> input, uint port, RetroPadButton trigger, bool pressed)
    {
        short travel = input(port, RetroApi.DeviceAnalog, RetroApi.AnalogButton, (uint)trigger);
        return travel > 0 ? (byte)(travel >> 7) : pressed ? byte.MaxValue : (byte)0;
    }

    /// <summary>-32768..32767 (0 at rest) to the Vita's 0..255 (128 at rest).</summary>
    private static byte Stick(delegate* unmanaged[Cdecl]<uint, uint, uint, uint, short> input, uint port, uint stick, uint axis)
    {
        return (byte)((input(port, RetroApi.DeviceAnalog, stick, axis) + 32768) >> 8);
    }
}
