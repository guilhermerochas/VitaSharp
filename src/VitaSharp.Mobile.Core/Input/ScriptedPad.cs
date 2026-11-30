using System.Diagnostics;
using System.Globalization;
using VitaSharp.Core.Host;
using VitaSharp.Core.Input;
using VitaSharp.Core.Util;

namespace VitaSharp.Mobile.Core.Input;

/// <summary>
/// Scripted controller input for unattended device runs (VITASHARP_ANDROID_INPUT in env.txt; a phone may refuse
/// <c>adb shell input</c> without a developer security setting). Comma-separated steps, the desktop --input syntax
/// for buttons and sticks: <c>button@T[:len]</c> (cross, circle, square, triangle, start, select, up, down, left, right,
/// ltrigger, rtrigger), <c>lstick@T:x:y[:len]</c> / <c>rstick@...</c> (x, y in -1..1) and <c>tap@T:x:y[:len]</c> /
/// <c>btap@...</c> (front/rear touch at normalised x, y). T and len are seconds since
/// the game first polled the pad (len 0.25 s by default). Combined with the on-screen pad and controllers.
/// <c>savestate@T:slot</c> / <c>loadstate@T:slot</c> raise <see cref="StateRequested"/> once (the pause menu's
/// "Salvar estado" / "Carregar estado" for unattended save state checks).
/// <see cref="LivePath"/> adds steps while the game runs.
/// </summary>
public sealed class ScriptedPad
{
    private sealed record Step(VitaButtons Button, int Stick, double Start, double Length, float X, float Y);

    private List<Step> _steps = [];
    private List<(bool Save, int Slot, double At)> _states = [];

    /// <summary>A <c>savestate</c>/<c>loadstate</c> step is due: (save, slot). Raised once per step, on the thread that
    /// polls the pad when it is due (games read the pad from several threads at once).</summary>
    public event Action<bool, int>? StateRequested;
    private Stopwatch? _clock;
    private double _nextPoll;

    /// <summary>Taking the live file and the due state steps: two threads polling at once took the same step (a load ran
    /// twice) or both read the live file before either deleted it.</summary>
    private readonly object _gate = new();

    /// <summary>A file polled while the game runs (VITASHARP_ANDROID_INPUT_LIVE): its steps, in the same syntax with T
    /// relative to the moment it is read, are added and the file is deleted. Lets a script on the PC react to the
    /// screen (adb push) where the phone refuses <c>adb shell input</c>.</summary>
    public string? LivePath { get; init; }

    public ScriptedPad(string script) => _steps = Parse(script, 0, _states);

    private static List<Step> Parse(string script, double offset, List<(bool, int, double)> states)
    {
        var steps = new List<Step>();
        foreach (string raw in script.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string[] at = raw.Split('@');
            if (at.Length != 2)
            {
                throw new FormatException($"bad input step '{raw}'");
            }

            string[] p = at[1].Split(':');
            double start = offset + Number(p[0], raw);
            string name = at[0].ToLowerInvariant();
            if (name is "savestate" or "loadstate")
            {
                states.Add((name == "savestate", p.Length > 1 ? Slot(p[1], raw) : 1, start));
                continue;
            }
            if (name is "tap" or "btap")
            {
                if (p.Length < 3)
                {
                    throw new FormatException($"bad tap step '{raw}'");
                }

                steps.Add(new Step(0, name == "tap" ? 3 : 4, start, p.Length > 3 ? Number(p[3], raw) : 0.25,
                    (float)Number(p[1], raw), (float)Number(p[2], raw)));
                continue;
            }
            if (name is "lstick" or "rstick")
            {
                if (p.Length < 3)
                {
                    throw new FormatException($"bad stick step '{raw}'");
                }

                steps.Add(new Step(0, name == "lstick" ? 1 : 2, start, p.Length > 3 ? Number(p[3], raw) : 0.25,
                    (float)Number(p[1], raw), (float)Number(p[2], raw)));
                continue;
            }
            VitaButtons button = name switch
            {
                "cross" => VitaButtons.Cross,
                "circle" => VitaButtons.Circle,
                "square" => VitaButtons.Square,
                "triangle" => VitaButtons.Triangle,
                "start" => VitaButtons.Start,
                "select" => VitaButtons.Select,
                "up" => VitaButtons.Up,
                "down" => VitaButtons.Down,
                "left" => VitaButtons.Left,
                "right" => VitaButtons.Right,
                "ltrigger" or "l" => VitaButtons.LTrigger,
                "rtrigger" or "r" => VitaButtons.RTrigger,
                _ => throw new FormatException($"unknown button '{at[0]}' in step '{raw}'"),
            };
            steps.Add(new Step(button, 0, start, p.Length > 1 ? Number(p[1], raw) : 0.25, 0, 0));
        }
        return steps;
    }

    /// <summary>A number of a step (seconds, coordinates; invariant culture, '.' as the decimal separator). A bad one is
    /// a FormatException naming the step: the only exception <see cref="Parse"/> throws.</summary>
    private static double Number(string text, string raw)
    {
        if (!double.TryParse(text, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out double value))
        {
            throw new FormatException($"bad number '{text}' in step '{raw}'");
        }

        return value;
    }

    /// <summary>The save state slot of a step; out of range (int) is a FormatException, not an OverflowException.</summary>
    private static int Slot(string text, string raw)
    {
        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int slot))
        {
            throw new FormatException($"bad slot '{text}' in step '{raw}'");
        }

        return slot;
    }

    public int Count => _steps.Count;

    /// <summary>Takes the live file's steps (under <see cref="_gate"/>).</summary>
    private void PollLive(double t)
    {
        _nextPoll = t + 0.25;
        try
        {
            if (!File.Exists(LivePath))
            {
                return;
            }

            string text = File.ReadAllText(LivePath!);
            File.Delete(LivePath!);
            // copy on write: AddTouches may run on another thread
            var steps = new List<Step>(_steps);
            var states = new List<(bool, int, double)>(_states);
            steps.AddRange(Parse(text.Replace('\n', ',').Replace('\r', ','), t, states));
            _steps = steps;
            _states = states;
        }
        catch (FormatException e)
        {
            // the file is already gone: the script on the PC learns from the log that its steps were refused
            LastLiveError = e.Message;
            Log.Warn($"Scripted input: the live file was refused ({e.Message}); its steps were dropped");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // the PC is still writing the file (adb push) or it went away: the next poll reads it
        }
    }

    /// <summary>Why the last live file was refused (null: none was).</summary>
    internal string? LastLiveError { get; private set; }

    /// <summary>Applies the steps active now to <paramref name="controllerState"/> (buttons OR-ed, sticks replaced).</summary>
    public ControllerState Apply(ControllerState controllerState)
    {
        double t = Now();
        List<(bool Save, int Slot, double At)>? due = null;
        lock (_gate)
        {
            if (LivePath != null && t >= _nextPoll)
            {
                PollLive(t);
            }

            if (_states.Count > 0)
            {
                due = TakeDueStates(t);
            }
        }

        if (due != null)
        {
            foreach ((bool save, int slot, double _) in due)
            {
                StateRequested?.Invoke(save, slot);
            }
        }

        foreach (Step st in _steps)
        {
            if (t < st.Start || t >= st.Start + st.Length)
            {
                continue;
            }

            controllerState.Buttons |= st.Button;
            static byte AxisByte(float v) => (byte)Math.Clamp((int)MathF.Round(128 + v * 127), 0, 255);
            if (st.Stick == 1)
            {
                controllerState.Lx = AxisByte(st.X);
                controllerState.Ly = AxisByte(st.Y);
            }
            else if (st.Stick == 2)
            {
                controllerState.Rx = AxisByte(st.X);
                controllerState.Ry = AxisByte(st.Y);
            }
        }
        return controllerState;
    }

    /// <summary>Removes and returns the state steps due at <paramref name="t"/> (null when none), under <see cref="_gate"/>.</summary>
    private List<(bool Save, int Slot, double At)>? TakeDueStates(double t)
    {
        List<(bool Save, int Slot, double At)> due = _states.FindAll(s => s.At <= t);
        if (due.Count == 0)
        {
            return null;
        }

        _states = _states.FindAll(s => s.At > t);
        return due;
    }

    /// <summary>Seconds since the game first polled the pad (one clock, whichever thread polls first).</summary>
    private double Now()
    {
        if (_clock == null)
        {
            Interlocked.CompareExchange(ref _clock, Stopwatch.StartNew(), null);
        }

        return _clock!.Elapsed.TotalSeconds;
    }

    /// <summary>Adds the touches of the tap steps active now (front: tap, rear: btap), each step its own contact.</summary>
    public void AddTouches(ref MappedInput mappedInput)
    {
        double t = Now();
        for (int i = 0; i < _steps.Count; i++)
        {
            Step st = _steps[i];
            if (st.Stick < 3 || t < st.Start || t >= st.Start + st.Length)
            {
                continue;
            }

            mappedInput.AddTouch(st.Stick == 4, new TouchPoint(TouchIdBase + i, st.X, st.Y));
        }
    }

    /// <summary>Host contact ids of scripted taps (above the on-screen pad's and the gamepads').</summary>
    private const int TouchIdBase = 100;
}
