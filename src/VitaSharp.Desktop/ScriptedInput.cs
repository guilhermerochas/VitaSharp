using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using VitaSharp.Core.Host;
using VitaSharp.Core.Input;

namespace VitaSharp.Desktop;

/// <summary>
/// Input script for automated runs, comma separated steps:
///   button@T[:len]          press a button (cross, circle, square, triangle, start, select, up, down, left, right,
///                           ltrigger, rtrigger)
///   tap@T:x:y[:len]         touch the front panel at normalised x, y (btap: the rear touch panel)
///   swipe@T:x0:y0:x1:y1[:len]  drag a finger on the front panel from x0, y0 to x1, y1 (default 0.5 s / 30 frames)
///   lstick@T:x:y[:len]      hold the left stick at x, y in -1..1 (rstick for the right stick)
///   tilt@T:pitch:roll[:len] motion sensors: the Vita (lying flat, screen up, by default) tilted pitch degrees about
///                           x (positive raises the top edge) then roll degrees about y (positive lowers the right
///                           edge); it turns there at up to 180 degrees/s and back to flat afterwards. Any tilt step
///                           makes the script the SceMotion source.
///   heading@T:degrees[:len] the magnetometer: the Vita's top edge points that many degrees clockwise from magnetic
///                           north (with the tilt of the tilt steps); the samples carry the Earth's field
///                           (MotionAxes.EarthField), SceMotion's NED matrix and stable field. Any heading step makes
///                           the script the SceMotion source.
///   key@T:Name[:len]        hold a keyboard key (Silk.NET key name: "Keypad8", "T", "Space"...) through the default
///                           keyboard profile: Vita buttons and sticks, and the virtual motion's tilt keys
///                           (<see cref="VirtualMotion"/>, which then becomes the SceMotion source when no tilt step
///                           exists)
///   mlook@T:dx:dy[:len]     mouse look: the mouse moves dx, dy pixels over len with the middle button held
///   mouse@T:dx:dy[:len][:l] the captured mouse moves dx, dy pixels over len as the right stick (":l" the left one),
///                           through <see cref="MouseStick"/> with the default mouse settings
/// T is seconds ("12.5") or presented frames ("f1200"); len uses the same unit (default 0.25 s / 8 frames).
/// Frame timing is deterministic whatever the emulation speed (turbo runs). "f1200+3" is 3 seconds of wall time after
/// frame 1200 was presented (len in seconds): steps that must happen while the emulation is paused, when no frame
/// comes. In a window run those seconds are the window loop's (<see cref="WindowTick"/>): a stop of the window thread
/// counts as one update of at most 1/60 s, so a step the window reads (the save state picker) is never skipped. A key step on the pause hotkey (P by default) pauses or resumes the emulation once, when it starts, and one
/// on F10 takes a diagnostic capture, one on F11 toggles fullscreen, one on F8 / Ctrl+F8 starts or stops "Gravar tudo" /
/// the GPU dump (window runs), one on F5 / F6 / F7 (Shift+F5 / Shift+F7) is the save state key (window runs: F6 opens the picker) and one on F1 / F2 / F3 (Shift+F1 / Shift+F2 / Shift+F3: back) changes the internal resolution / frame
/// rate mode / MSAA mode (<see cref="GraphicsHotkeys"/>) (<see cref="TakeHostKeys"/>), e.g. "key@f300:P,key@f300+3:F10,key@f300+5:P"
/// pauses at frame 300, captures the paused frame and resumes 5 seconds after the pause. "key@T:Close" closes the window
/// as its X button does (window runs: the close waits for a recording being saved).
/// </summary>
sealed class ScriptedInput : IInputBackend, IMotionSource
{
    enum Kind
    {
        Button, Tap, BackTap, LStick, RStick, Tilt, Key, MouseLook, MouseStick, Heading
    }

    /// <param name="AfterSeconds">"fN+S": the step starts S wall-clock seconds after frame N (NaN: plain timing).</param>
    sealed record Step(Kind Kind, VitaButtons Button, bool Frames, double Start, double Length, float X, float Y, float X1 = float.NaN, float Y1 = float.NaN, string? KeyName = null)
    {
        public double AfterSeconds { get; init; } = double.NaN;
    }

    readonly HashSet<Step> _hostKeysFired = new();
    /// <summary>"fN+S" steps: the script clock when frame N was first seen.</summary>
    readonly Dictionary<Step, double> _frameSeenAt = new();

    readonly CompiledProfile _keyboard = new(DefaultMappings.Keyboard());
    readonly VirtualMotion _virtual = new();
    readonly Dictionary<Step, float> _mouseDone = new();
    readonly MouseStick _mouseStick = new();
    readonly Dictionary<Step, float> _mouseStickDone = new();

    readonly List<Step> _steps = new();
    readonly Stopwatch _wallClock = Stopwatch.StartNew();

    /// <summary>The script clock, seconds since the script started (the wall clock; a test passes its own).</summary>
    readonly Func<double> _seconds;

    public ScriptedInput(string script)
        : this(script, null)
    {
    }

    /// <param name="script">The script (see the class summary).</param>
    /// <param name="clockSeconds">The script clock in seconds (null: the wall clock), so a test decides when time
    /// passes instead of measuring the host.</param>
    internal ScriptedInput(string script, Func<double>? clockSeconds)
    {
        _seconds = clockSeconds ?? (() => _wallClock.Elapsed.TotalSeconds);
        var steps = script.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (int i = 0; i < steps.Length; i++)
        {
            // steps are comma separated, so a decimal comma (a script written with the pt-BR culture: "circle@52,5")
            // cuts a step in two; the piece after it starts with a digit
            if (i + 1 < steps.Length && steps[i + 1].Length > 0 && char.IsAsciiDigit(steps[i + 1][0]))
            {
                throw new FormatException($"bad input step '{steps[i]},{steps[i + 1]}': numbers use '.' as the decimal separator ('52.5', not '52,5')");
            }

            try
            {
                ParseStep(steps[i]);
            }
            catch (Exception e) when (e is FormatException or IndexOutOfRangeException or ArgumentException or OverflowException)
            {
                throw new FormatException($"bad input step '{steps[i]}' (name@time[:args], numbers with '.'): {e.Message}", e);
            }
        }
    }

    void ParseStep(string raw)
    {
        var inv = CultureInfo.InvariantCulture;
        {
            var at = raw.Split('@');
            if (at.Length != 2)
            {
                throw new FormatException("expected exactly one '@'");
            }

            var parts = at[1].Split(':');
            bool frames = parts[0].StartsWith('f');
            string when = parts[0];
            double after = double.NaN;
            if (frames && when.IndexOf('+') is > 0 and var plus)
            {
                after = double.Parse(when[(plus + 1)..], inv);
                when = when[..plus];
            }
            double start = double.Parse(frames ? when[1..] : when, inv);
            bool lenFrames = frames && double.IsNaN(after);
            double Len(int i) => parts.Length > i ? double.Parse(parts[i].TrimStart('f'), inv) : lenFrames ? 8 : 0.25;
            string name = at[0].ToLowerInvariant();
            switch (name)
            {
                case "tap" or "btap":
                    _steps.Add(new Step(name == "tap" ? Kind.Tap : Kind.BackTap, 0, frames, start, Len(3), float.Parse(parts[1], inv), float.Parse(parts[2], inv)));
                    break;
                case "swipe":
                    _steps.Add(new Step(Kind.Tap, 0, frames, start, parts.Length > 5 ? Len(5) : frames ? 30 : 0.5, float.Parse(parts[1], inv), float.Parse(parts[2], inv),
                        float.Parse(parts[3], inv), float.Parse(parts[4], inv)));
                    break;
                case "tilt":
                    _steps.Add(new Step(Kind.Tilt, 0, frames, start, Len(3), float.Parse(parts[1], inv), float.Parse(parts[2], inv)));
                    break;
                case "heading":
                    _steps.Add(new Step(Kind.Heading, 0, frames, start, Len(2), float.Parse(parts[1], inv), 0));
                    break;
                case "key":
                    _steps.Add(new Step(Kind.Key, 0, frames, start, Len(2), 0, 0, KeyName: parts[1]));
                    break;
                case "mlook":
                    _steps.Add(new Step(Kind.MouseLook, 0, frames, start, Len(3), float.Parse(parts[1], inv), float.Parse(parts[2], inv)));
                    break;
                case "mouse":
                    _steps.Add(new Step(Kind.MouseStick, 0, frames, start, Len(3), float.Parse(parts[1], inv), float.Parse(parts[2], inv),
                        KeyName: parts.Length > 4 && parts[4] == "l" ? "l" : "r"));
                    break;
                case "lstick" or "rstick":
                    _steps.Add(new Step(name == "lstick" ? Kind.LStick : Kind.RStick, 0, frames, start, Len(3), float.Parse(parts[1], inv), float.Parse(parts[2], inv)));
                    break;
                default:
                    _steps.Add(new Step(Kind.Button, Enum.Parse<VitaButtons>(name, true), frames, start, Len(1), 0, 0));
                    break;
            }
            if (!double.IsNaN(after))
            {
                _steps[^1] = _steps[^1] with
                {
                    AfterSeconds = after
                };
            }
        }
    }

    /// <summary>Longest time one update of the window loop adds to the clock of "fN+S" steps (one 60 Hz frame).</summary>
    public const double MaxWindowUpdateSeconds = 1.0 / 60;

    /// <summary>The clock of "fN+S" steps in a window run, seconds (NaN: no window update yet, the script clock).</summary>
    double _windowClock = double.NaN;
    /// <summary>The script clock at the last window update (window thread only).</summary>
    double _lastWindowUpdateAt;

    /// <summary>
    /// One update of the window loop (window runs: <see cref="Host.WindowHost.Tick"/>, on the window thread). From the
    /// first one on, "fN+S" steps count time on the window loop's clock: it follows the script clock but adds at most
    /// <see cref="MaxWindowUpdateSeconds"/> per update. The window loop reads those steps (the save state picker polls
    /// the controller once per update and needs an update with nothing pressed, then one with the button): a stop of the
    /// window thread (1320 ms on a 2-core CI runner with software Vulkan) used to let a 0.3 s step start and end with no
    /// update in between, so the picker never closed and the paused game never reached its next frame step. Steps in
    /// seconds from the start and steps in frames keep their clocks.
    /// </summary>
    internal void WindowTick()
    {
        double now = _seconds();
        double clock = Volatile.Read(ref _windowClock);
        if (double.IsNaN(clock))
        {
            // the first update starts at the script clock: frames seen before it keep their place
            clock = now;
        }
        else
        {
            clock += Math.Clamp(now - _lastWindowUpdateAt, 0, MaxWindowUpdateSeconds);
        }

        _lastWindowUpdateAt = now;
        Volatile.Write(ref _windowClock, clock);
    }

    /// <summary>The clock of "fN+S" steps: the window loop's in a window run, the script clock otherwise.</summary>
    double AfterFrameClock()
    {
        double window = Volatile.Read(ref _windowClock);
        return double.IsNaN(window) ? _seconds() : window;
    }

    /// <summary>Where the step's timeline is now and where it starts, in the step's unit.</summary>
    (double Now, double Start) Timeline(Step s)
    {
        if (double.IsNaN(s.AfterSeconds))
        {
            return (s.Frames ? VitaSharp.Core.Hle.Modules.Display.FramesPresented : _seconds(), s.Start);
        }

        double wall = AfterFrameClock();
        double seen;
        lock (_frameSeenAt)
        {
            if (!_frameSeenAt.TryGetValue(s, out seen))
            {
                if (VitaSharp.Core.Hle.Modules.Display.FramesPresented < s.Start)
                {
                    return (wall, double.PositiveInfinity);
                }

                _frameSeenAt[s] = seen = wall;
            }
        }
        return (wall, seen + s.AfterSeconds);
    }

    bool Active(Step s)
    {
        var (now, start) = Timeline(s);
        return now >= start && now < start + s.Length;
    }

    /// <summary>Name <see cref="TakeHostKeys"/> reports for a step on the pause hotkey.</summary>
    public const string PauseKey = "Pause";

    /// <summary>
    /// Emulator keys of the script that have started since the last call, in order: <see cref="PauseKey"/> for a step on
    /// the pause hotkey of the default keyboard profile (each toggles the pause once), "F10" for the diagnostic capture, "F8" / "Ctrl+F8" (window runs).
    /// The front-end polls this, also while the paused guest polls no input.
    /// </summary>
    public List<string>? TakeHostKeys()
    {
        List<string>? keys = null;
        foreach (var s in _steps)
        {
            if (s.Kind != Kind.Key || !IsHostKey(s.KeyName))
            {
                continue;
            }

            var (now, start) = Timeline(s);
            if (now >= start && _hostKeysFired.Add(s))
            {
                (keys ??= new()).Add(IsPauseKey(s.KeyName) ? PauseKey : s.KeyName!);
            }
        }
        return keys;
    }

    bool IsHostKey(string? key) => key is "F8" or "Ctrl+F8" or "Shift+F8" or "Close" or "F10" or "F11" or "F5" or "F6" or "F7" or "Shift+F5" or "Shift+F7" || (key != null && GraphicsHotkeys.IsHotkey(key)) || IsPauseKey(key);

    bool IsPauseKey(string? key)
    {
        foreach (ref readonly var b in _keyboard[VitaControl.PauseEmulation])
        {
            if (b.Kind == BindingKind.Key && b.Key == key)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The script has emulator key steps (the front-end then polls <see cref="TakeHostKeys"/>).</summary>
    public bool HasHostKeySteps => _steps.Exists(s => s.Kind == Kind.Key && IsHostKey(s.KeyName));

    /// <summary>The touch of a tap, or the point a swipe has reached.</summary>
    TouchPoint Touch(Step s, bool back)
    {
        if (float.IsNaN(s.X1))
        {
            return new TouchPoint(back ? 2 : 1, s.X, s.Y);
        }

        var (now, start) = Timeline(s);
        float t = (float)Math.Clamp((now - start) / Math.Max(s.Length, 1e-6), 0, 1);
        return new TouchPoint(back ? 2 : 1, s.X + (s.X1 - s.X) * t, s.Y + (s.Y1 - s.Y) * t);
    }

    static byte Axis(float v) => (byte)Math.Clamp((int)MathF.Round((v + 1) * 127.5f), 0, 255);

    public ControllerState GetController(int port)
    {
        var st = ControllerState.Neutral;
        foreach (var s in _steps)
        {
            if (!Active(s))
            {
                continue;
            }

            switch (s.Kind)
            {
                case Kind.Button:
                    st.Buttons |= s.Button;
                    break;
                case Kind.LStick:
                    st.Lx = Axis(s.X);
                    st.Ly = Axis(s.Y);
                    break;
                case Kind.RStick:
                    st.Rx = Axis(s.X);
                    st.Ry = Axis(s.Y);
                    break;
            }
        }
        if (MouseStickInput() is { } mouse)
        {
            if (mouse.Rx != 0 || mouse.Ry != 0)
            {
                st.Rx = mouse.State.Rx;
                st.Ry = mouse.State.Ry;
            }
            if (mouse.Lx != 0 || mouse.Ly != 0)
            {
                st.Lx = mouse.State.Lx;
                st.Ly = mouse.State.Ly;
            }
        }
        if (HeldKeys() is { } keys)
        {
            var m = InputMapper.Map(_keyboard, null, keys);
            st.Buttons |= m.State.Buttons;
            if (m.Lx != 0 || m.Ly != 0)
            {
                st.Lx = m.State.Lx;
                st.Ly = m.State.Ly;
            }
            if (m.Rx != 0 || m.Ry != 0)
            {
                st.Rx = m.State.Rx;
                st.Ry = m.State.Ry;
            }
        }
        return st;
    }

    /// <summary>The mouse steps' movement since the last poll through the mouse stick; null without mouse steps.</summary>
    MappedInput? MouseStickInput()
    {
        MouseMode mode = MouseMode.Off;
        lock (_mouseStick)
        {
            foreach (var s in _steps)
            {
                if (s.Kind != Kind.MouseStick)
                {
                    continue;
                }

                mode = s.KeyName == "l" ? MouseMode.LeftStick : MouseMode.RightStick;
                var (now, start) = Timeline(s);
                float t = (float)Math.Clamp((now - start) / Math.Max(s.Length, 1e-6), 0, 1);
                float done = _mouseStickDone.GetValueOrDefault(s);
                if (t <= done)
                {
                    continue;
                }

                _mouseStick.Add(s.X * (t - done), s.Y * (t - done));
                _mouseStickDone[s] = t;
            }
            return mode == MouseMode.Off ? null : _mouseStick.Mapped(mode);
        }
    }

    /// <summary>Keys of the active key steps; null when none is held.</summary>
    HashSet<string>? HeldKeys()
    {
        HashSet<string>? keys = null;
        foreach (var s in _steps)
        {
            if (s.Kind == Kind.Key && Active(s))
            {
                (keys ??= new()).Add(s.KeyName!);
            }
        }

        return keys;
    }

    public IReadOnlyList<TouchPoint> GetTouches(bool back)
    {
        var kind = back ? Kind.BackTap : Kind.Tap;
        foreach (var s in _steps)
        {
            if (s.Kind == kind && Active(s))
            {
                return [Touch(s, back)];
            }
        }

        return [];
    }

    // ------------------------------------------------------------------ motion

    readonly object _motionLock = new();
    long _motionLastUs = -1;
    float _pitch, _roll; // radians, current (ramped towards the active step)

    bool HasTiltSteps => _steps.Exists(s => s.Kind is Kind.Tilt or Kind.Heading);

    /// <summary>The script has a magnetometer (any heading step): its samples carry the Earth's field.</summary>
    bool HasHeadingSteps => _steps.Exists(s => s.Kind == Kind.Heading);

    public bool HasSensors
    {
        get
        {
            if (HasTiltSteps)
            {
                return true;
            }

            lock (_motionLock)
            {
                UpdateVirtual();
                return _virtual.Used;
            }
        }
    }

    /// <summary>Feeds the held keys and the mouse-look steps' progress to the virtual motion. Under _motionLock.</summary>
    void UpdateVirtual()
    {
        _virtual.SetControls(_keyboard, null, HeldKeys());
        foreach (var s in _steps)
        {
            if (s.Kind != Kind.MouseLook)
            {
                continue;
            }

            var (now, start) = Timeline(s);
            float t = (float)Math.Clamp((now - start) / Math.Max(s.Length, 1e-6), 0, 1);
            float done = _mouseDone.GetValueOrDefault(s);
            if (t <= done)
            {
                continue;
            }

            _virtual.AddMouse(s.X * (t - done), s.Y * (t - done));
            _mouseDone[s] = t;
        }
    }

    public int ReadSamples(Span<MotionSample> dest)
    {
        if (dest.Length == 0 || !HasSensors)
        {
            return 0;
        }

        lock (_motionLock)
        {
            if (!HasTiltSteps)
            {
                UpdateVirtual();
                return _virtual.Generate((long)(_seconds() * 1_000_000), dest);
            }
            long now = (long)(_seconds() * 1_000_000);
            if (_motionLastUs >= 0 && now - _motionLastUs < 2000)
            {
                return 0; // ~500 Hz at most
            }

            float dt = _motionLastUs < 0 ? 0 : (now - _motionLastUs) / 1e6f;
            _motionLastUs = now;
            float tp = 0, tr = 0, heading = 0;
            foreach (var s in _steps)
            {
                if (s.Kind == Kind.Tilt && Active(s))
                {
                    tp = s.X * MathF.PI / 180;
                    tr = s.Y * MathF.PI / 180;
                }

                if (s.Kind == Kind.Heading && Active(s))
                {
                    heading = s.X;
                }
            }

            float max = MathF.PI * dt; // 180 degrees/s
            float np = _pitch + Math.Clamp(tp - _pitch, -max, max), nr = _roll + Math.Clamp(tr - _roll, -max, max);
            var gyro = dt > 0 ? new Vector3((np - _pitch) / dt, (nr - _roll) / dt, 0) : Vector3.Zero;
            _pitch = np;
            _roll = nr;
            Vector3 field = HasHeadingSteps ? MotionAxes.EarthField(heading, _pitch, _roll) : Vector3.Zero;
            dest[0] = new MotionSample((ulong)now + 1, MotionAxes.TiltGravity(_pitch, _roll), gyro, field);
            return 1;
        }
    }

    public int GetTouches(bool back, Span<TouchPoint> dest)
    {
        var kind = back ? Kind.BackTap : Kind.Tap;
        if (dest.Length == 0)
        {
            return 0;
        }

        foreach (var s in _steps)
        {
            if (s.Kind == kind && Active(s))
            {
                dest[0] = Touch(s, back);
                return 1;
            }
        }

        return 0;
    }
}

/// <summary>The game's input while a system dialog is open over it: a neutral controller and no touches (the dialog
/// reads the script itself), else <paramref name="inner"/>.</summary>
sealed class DialogGatedInput(IInputBackend inner, Func<bool> dialogOpen) : IInputBackend
{
    public ControllerState GetController(int port) => dialogOpen() ? ControllerState.Neutral : inner.GetController(port);
    public IReadOnlyList<TouchPoint> GetTouches(bool back) => dialogOpen() ? [] : inner.GetTouches(back);
    public int GetTouches(bool back, Span<TouchPoint> dest) => dialogOpen() ? 0 : inner.GetTouches(back, dest);
}
