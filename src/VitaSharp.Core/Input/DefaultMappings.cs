namespace VitaSharp.Core.Input;

/// <summary>
/// Built-in mappings used when a device has no saved profile. They reproduce the emulator's historic fixed mapping,
/// so nothing changes for players who never open the controller settings.
/// </summary>
public static class DefaultMappings
{
    /// <summary>Keyboard: arrows = D-pad, X/Space = Cross, C = Circle, Z = Square, V = Triangle, Q/E = L/R,
    /// Enter = Start, Backspace/right Shift = Select, Home = PS button, WASD = left stick, IJKL = right stick,
    /// P = pause the emulation (Space is taken by Cross).</summary>
    public static ControllerProfile Keyboard()
    {
        var p = new ControllerProfile { Id = ControllerProfile.KeyboardId, Name = "Keyboard", Kind = ControllerKind.Keyboard };
        void K(VitaControl vitaControl, params string[] keys)
        {
            foreach (string k in keys)
            {
                p.Add(vitaControl, InputBinding.OfKey(k));
            }
        }
        K(VitaControl.Up, "Up");
        K(VitaControl.Down, "Down");
        K(VitaControl.Left, "Left");
        K(VitaControl.Right, "Right");
        K(VitaControl.Cross, "X", "Space");
        K(VitaControl.Circle, "C");
        K(VitaControl.Square, "Z");
        K(VitaControl.Triangle, "V");
        K(VitaControl.L, "Q");
        K(VitaControl.R, "E");
        K(VitaControl.Start, "Enter");
        K(VitaControl.Select, "Backspace", "ShiftRight");
        K(VitaControl.PS, "Home");
        K(VitaControl.Power, "End");
        K(VitaControl.VolumeUp, "KeypadAdd");
        K(VitaControl.VolumeDown, "KeypadSubtract");
        K(VitaControl.LStickUp, "W");
        K(VitaControl.LStickDown, "S");
        K(VitaControl.LStickLeft, "A");
        K(VitaControl.LStickRight, "D");
        K(VitaControl.RStickUp, "I");
        K(VitaControl.RStickDown, "K");
        K(VitaControl.RStickLeft, "J");
        K(VitaControl.RStickRight, "L");
        // keys are digital: no deadzone needed
        p.LeftStick.Deadzone = p.RightStick.Deadzone = 0;
        AddMotionKeys(p);
        AddHotkeys(p);
        return p;
    }

    /// <summary>Default key of the pause hotkey (<see cref="VitaControl.PauseEmulation"/>): P, free in the historic
    /// mapping (Space, the usual pause key of emulators, is a Cross key here).</summary>
    public const string PauseKey = "P";

    /// <summary>Binds the default pause key when the hotkey has no binding yet and the key is free (an older keyboard
    /// profile being upgraded).</summary>
    public static void AddHotkeys(ControllerProfile controllerProfile)
    {
        if (controllerProfile.Get(VitaControl.PauseEmulation).Any() || controllerProfile.GetCombos(VitaControl.PauseEmulation).Any())
        {
            return;
        }

        var b = InputBinding.OfKey(PauseKey);
        if (!controllerProfile.Bindings.Values.SelectMany(v => v).Contains(b.ToString()))
        {
            controllerProfile.Add(VitaControl.PauseEmulation, b);
        }
    }

    /// <summary>
    /// Default keys of the virtual motion: the numeric keypad (8/5/4/6 tilt forward/back/left/right, 7/9 twist,
    /// 2 re-centres) and, for keyboards without one, the T/G/F/H cluster (R/Y twist, B re-centres), all free in the
    /// historic mapping and away from the emulator's F8-F11 / Home keys.
    /// </summary>
    public static readonly (VitaControl Control, string[] Keys)[] MotionKeys =
    [
        (VitaControl.TiltForward, ["Keypad8", "T"]), (VitaControl.TiltBack, ["Keypad5", "G"]),
        (VitaControl.TiltLeft, ["Keypad4", "F"]), (VitaControl.TiltRight, ["Keypad6", "H"]),
        (VitaControl.TwistLeft, ["Keypad7", "R"]), (VitaControl.TwistRight, ["Keypad9", "Y"]),
        (VitaControl.MotionRecenter, ["Keypad2", "B"]),
        // "Ativar cartas VR" (only read while the option is on)
        (VitaControl.ArZoomIn, ["PageUp"]), (VitaControl.ArZoomOut, ["PageDown"]), (VitaControl.ArGrabCard, ["M"]),
        (VitaControl.ArPanel, ["Tab"]),
    ];

    /// <summary>Binds each default motion key that is free in the profile to its control, even when the control already
    /// has other keys (a profile saved with the keypad keys only gets T/G/F/H too); a key the profile already uses for
    /// something else stays with it (the player's choice) and is returned as a conflict (an older keyboard profile being
    /// upgraded).</summary>
    public static List<MotionKeyConflict> AddMotionKeys(ControllerProfile controllerProfile) => MotionKeysOf(controllerProfile, add: true);

    /// <summary>The default motion keys missing from their control because the profile uses them for another control
    /// (nothing is changed): the warning of the "Ambiente AR virtual" panel and of the log.</summary>
    public static List<MotionKeyConflict> MotionKeyConflicts(ControllerProfile controllerProfile) => MotionKeysOf(controllerProfile, add: false);

    private static List<MotionKeyConflict> MotionKeysOf(ControllerProfile controllerProfile, bool add)
    {
        var owners = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach ((string control, List<string> bindings) in controllerProfile.Bindings)
        {
            foreach (string binding in bindings)
            {
                owners.TryAdd(binding, control);
            }
        }

        var conflicts = new List<MotionKeyConflict>();
        foreach ((VitaControl vitaControl, string[] keys) in MotionKeys)
        {
            foreach (string key in keys)
            {
                string binding = InputBinding.OfKey(key).ToString();
                if (owners.TryGetValue(binding, out string? owner))
                {
                    if (owner != vitaControl.ToString())
                    {
                        conflicts.Add(new MotionKeyConflict(vitaControl, key, owner));
                    }

                    continue;
                }

                if (add)
                {
                    controllerProfile.Add(vitaControl, InputBinding.OfKey(key));
                    owners[binding] = vitaControl.ToString();
                }
            }
        }

        return conflicts;
    }

    /// <summary>
    /// Controller with a gamepad mapping (GLFW's SDL GameControllerDB): the standard layout is positional, so the
    /// bottom face button is Cross on every controller family — A on Xbox, Cross on DualShock/DualSense, B on Nintendo,
    /// exactly where Cross sits on a Vita. Bumpers and triggers both act as L/R (the handheld has a single pair).
    /// </summary>
    public static ControllerProfile Gamepad(string id, string name, ControllerKind kind)
    {
        var p = new ControllerProfile { Id = id, Name = name, Kind = kind };
        p.Add(VitaControl.Cross, InputBinding.Of(PadButton.South));
        p.Add(VitaControl.Circle, InputBinding.Of(PadButton.East));
        p.Add(VitaControl.Square, InputBinding.Of(PadButton.West));
        p.Add(VitaControl.Triangle, InputBinding.Of(PadButton.North));
        p.Add(VitaControl.L, InputBinding.Of(PadButton.LeftShoulder));
        p.Add(VitaControl.R, InputBinding.Of(PadButton.RightShoulder));
        SetTriggersAsShoulders(p, true);
        p.Add(VitaControl.Start, InputBinding.Of(PadButton.Start));
        p.Add(VitaControl.Select, InputBinding.Of(PadButton.Back));
        p.Add(VitaControl.PS, InputBinding.Of(PadButton.Guide)); // PS (DualShock/DualSense), Xbox guide, Home
        p.Add(VitaControl.Up, InputBinding.Of(PadButton.DpadUp));
        p.Add(VitaControl.Down, InputBinding.Of(PadButton.DpadDown));
        p.Add(VitaControl.Left, InputBinding.Of(PadButton.DpadLeft));
        p.Add(VitaControl.Right, InputBinding.Of(PadButton.DpadRight));
        p.Add(VitaControl.L3, InputBinding.Of(PadButton.LeftStick));
        p.Add(VitaControl.R3, InputBinding.Of(PadButton.RightStick));
        // "Ativar cartas VR": R3 also gives the right stick to the virtual Vita (handheld games ignore R3)
        p.Add(VitaControl.ArPadMove, InputBinding.Of(PadButton.RightStick));
        p.Add(VitaControl.LStickLeft, InputBinding.Of(PadAxis.LeftX, -1));
        p.Add(VitaControl.LStickRight, InputBinding.Of(PadAxis.LeftX, 1));
        p.Add(VitaControl.LStickUp, InputBinding.Of(PadAxis.LeftY, -1));
        p.Add(VitaControl.LStickDown, InputBinding.Of(PadAxis.LeftY, 1));
        p.Add(VitaControl.RStickLeft, InputBinding.Of(PadAxis.RightX, -1));
        p.Add(VitaControl.RStickRight, InputBinding.Of(PadAxis.RightX, 1));
        p.Add(VitaControl.RStickUp, InputBinding.Of(PadAxis.RightY, -1));
        p.Add(VitaControl.RStickDown, InputBinding.Of(PadAxis.RightY, 1));
        return p;
    }

    /// <summary>
    /// Joystick that is not in the mapping database: raw button/axis/hat indices. PlayStation controllers use the
    /// DualShock 4 / DualSense DirectInput layout; anything else gets the common generic USB pad layout.
    /// </summary>
    public static ControllerProfile RawJoystick(string id, string name, ControllerKind kind)
    {
        var p = new ControllerProfile { Id = id, Name = name, Kind = kind };
        void B(VitaControl vitaControl, int i) => p.Add(vitaControl, InputBinding.JoyButton(i));
        if (kind == ControllerKind.PlayStation)
        {
            B(VitaControl.Square, 0);
            B(VitaControl.Cross, 1);
            B(VitaControl.Circle, 2);
            B(VitaControl.Triangle, 3);
            B(VitaControl.L, 4);
            B(VitaControl.R, 5);
            B(VitaControl.L, 6);
            B(VitaControl.R, 7);
            B(VitaControl.Select, 8);
            B(VitaControl.Start, 9);
            B(VitaControl.L3, 10);
            B(VitaControl.R3, 11);
            B(VitaControl.PS, 12);
            Stick(p, 0, 1, VitaControl.LStickLeft);
            Stick(p, 2, 5, VitaControl.RStickLeft);
        }
        else
        {
            B(VitaControl.Cross, 0);
            B(VitaControl.Circle, 1);
            B(VitaControl.Square, 2);
            B(VitaControl.Triangle, 3);
            B(VitaControl.L, 4);
            B(VitaControl.R, 5);
            B(VitaControl.Select, 6);
            B(VitaControl.Start, 7);
            B(VitaControl.L3, 8);
            B(VitaControl.R3, 9);
            Stick(p, 0, 1, VitaControl.LStickLeft);
            Stick(p, 2, 3, VitaControl.RStickLeft);
        }
        p.Add(VitaControl.Up, InputBinding.JoyHat(0, 1));
        p.Add(VitaControl.Right, InputBinding.JoyHat(0, 2));
        p.Add(VitaControl.Down, InputBinding.JoyHat(0, 4));
        p.Add(VitaControl.Left, InputBinding.JoyHat(0, 8));
        return p;
    }

    private static void Stick(ControllerProfile controllerProfile, int ax, int ay, VitaControl first)
    {
        // first = the stick's ...Left control; the enum order is Up, Down, Left, Right
        VitaControl vitaControl = first - 2;
        controllerProfile.Add(vitaControl, InputBinding.JoyAxis(ay, -1));
        controllerProfile.Add(vitaControl + 1, InputBinding.JoyAxis(ay, 1));
        controllerProfile.Add(first, InputBinding.JoyAxis(ax, -1));
        controllerProfile.Add(first + 1, InputBinding.JoyAxis(ax, 1));
    }

    /// <summary>The default profile for a connected device.</summary>
    public static ControllerProfile For(string id, string name, ControllerKind kind, bool isGamepad)
        => isGamepad ? Gamepad(id, name, kind) : RawJoystick(id, name, kind);

    /// <summary>Adds or removes the analog triggers (L2/R2, LT/RT, ZL/ZR) as extra bindings of L and R.</summary>
    public static void SetTriggersAsShoulders(ControllerProfile controllerProfile, bool on)
    {
        var lt = InputBinding.Of(PadAxis.LeftTrigger);
        var rt = InputBinding.Of(PadAxis.RightTrigger);
        if (on)
        {
            controllerProfile.Add(VitaControl.L, lt);
            controllerProfile.Add(VitaControl.R, rt);
        }
        else
        {
            controllerProfile.Remove(VitaControl.L, lt);
            controllerProfile.Remove(VitaControl.R, rt);
        }
    }

    public static bool TriggersAsShoulders(ControllerProfile controllerProfile)
        => controllerProfile.Has(VitaControl.L, InputBinding.Of(PadAxis.LeftTrigger)) && controllerProfile.Has(VitaControl.R, InputBinding.Of(PadAxis.RightTrigger));
}

/// <summary>A default motion key the profile uses for another control (<see cref="DefaultMappings.MotionKeyConflicts"/>):
/// it stays there, and the panel and the log say so.</summary>
public readonly record struct MotionKeyConflict(VitaControl Control, string Key, string BoundTo)
{
    /// <summary>"F (TiltLeft) is bound to TouchFront", for the log and the F8 capture.</summary>
    public override string ToString() => $"{Key} ({Control}) is bound to {BoundTo}";
}
