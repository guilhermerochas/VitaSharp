using VitaSharp.Core.Host;

namespace VitaSharp.Core.Input;

/// <summary>
/// Every input of the PS Vita (and PS TV) that a host control can be bound to. The analog sticks are split into four
/// half-axis directions each, so a stick can be driven by an analog axis, by buttons or by keys alike.
/// </summary>
public enum VitaControl
{
    Up, Down, Left, Right,
    Cross, Circle, Square, Triangle,
    L, R, Start, Select, PS,
    /// <summary>Stick clicks: only the PS TV has them (DualShock 3/4 on the TV), handheld games ignore them.</summary>
    L3, R3,
    /// <summary>The triggers of a PS TV's DualShock 3/4; the handheld has none.</summary>
    L2, R2,
    LStickUp, LStickDown, LStickLeft, LStickRight,
    RStickUp, RStickDown, RStickLeft, RStickRight,
    /// <summary>Holds a finger on the front touch screen at the profile's touch point.</summary>
    TouchFront,
    /// <summary>Holds a finger on the rear touch pad at the profile's touch point.</summary>
    TouchBack,
    /// <summary>Virtual motion (<see cref="VirtualMotion"/>): while held, the emulated Vita tilts its top edge away
    /// from the player (forward) / towards the player (back), lowers its left / right edge, or twists about the
    /// screen normal, up to the profile's maximum angle; released, it eases back to neutral.</summary>
    TiltForward, TiltBack, TiltLeft, TiltRight, TwistLeft, TwistRight,
    /// <summary>Virtual motion: brings the mouse-look rotation back to neutral.</summary>
    MotionRecenter,
    /// <summary>"Ativar cartas VR" (<see cref="Host.ArCards.ArEnvironment"/>): bring the virtual Vita closer to / farther
    /// from the table, hold to drag the card under the pointer, and the controller button that gives the right stick to
    /// the virtual Vita (R3 by default). Only read while the option is on.</summary>
    ArZoomIn, ArZoomOut, ArGrabCard, ArPadMove,
    /// <summary>"Ativar cartas VR": opens / closes the "Ambiente AR virtual" panel over the game (Tab by default).</summary>
    ArPanel,
    /// <summary>The POWER button on the top edge: a press puts the system in standby (and wakes it), a hold of 2 s
    /// opens the shell's power menu, held on the system turns off (<see cref="Kernel.SystemPower"/>).</summary>
    Power,
    /// <summary>The volume + and - buttons on the top edge (SCE_CTRL_VOLUP / SCE_CTRL_VOLDOWN): the system (the shell's
    /// volume bar) reads them, an application never does, like the PS and POWER buttons.</summary>
    VolumeUp, VolumeDown,
    /// <summary>Host hotkey, not a Vita input: pressing it pauses the whole emulation, pressing it again resumes it
    /// (<see cref="EmulationPause"/>). Keyboard default: P. On a controller a binding may be a combination of buttons
    /// held together (<see cref="InputCombo"/>); controllers have none by default.</summary>
    PauseEmulation,
}

public static class VitaControls
{
    public const int Count = (int)VitaControl.PauseEmulation + 1;

    public static readonly VitaControl[] All = Enum.GetValues<VitaControl>();

    /// <summary>The SCE_CTRL button bit of a digital control, None for stick directions and touch.</summary>
    public static VitaButtons Button(VitaControl vitaControl) => vitaControl switch
    {
        VitaControl.Up => VitaButtons.Up,
        VitaControl.Down => VitaButtons.Down,
        VitaControl.Left => VitaButtons.Left,
        VitaControl.Right => VitaButtons.Right,
        VitaControl.Cross => VitaButtons.Cross,
        VitaControl.Circle => VitaButtons.Circle,
        VitaControl.Square => VitaButtons.Square,
        VitaControl.Triangle => VitaButtons.Triangle,
        VitaControl.L => VitaButtons.LTrigger,
        VitaControl.R => VitaButtons.RTrigger,
        VitaControl.Start => VitaButtons.Start,
        VitaControl.Select => VitaButtons.Select,
        VitaControl.PS => VitaButtons.PsButton,
        VitaControl.Power => VitaButtons.PowerButton,
        VitaControl.VolumeUp => VitaButtons.VolumeUp,
        VitaControl.VolumeDown => VitaButtons.VolumeDown,
        VitaControl.L3 => VitaButtons.L3,
        VitaControl.R3 => VitaButtons.R3,
        VitaControl.L2 => VitaButtons.L2,
        VitaControl.R2 => VitaButtons.R2,
        _ => VitaButtons.None,
    };

    public static bool IsStickDirection(VitaControl vitaControl) => vitaControl is >= VitaControl.LStickUp and <= VitaControl.RStickRight;

    /// <summary>Controls of the virtual motion sensors (keyboard tilt), not of the Vita's buttons.</summary>
    public static bool IsMotion(VitaControl vitaControl) => vitaControl is >= VitaControl.TiltForward and <= VitaControl.MotionRecenter;

    /// <summary>Emulator hotkeys (pause), handled by the front-end and never seen by the game.</summary>
    public static bool IsHotkey(VitaControl vitaControl) => vitaControl == VitaControl.PauseEmulation;

    /// <summary>Controls of the virtual Vita of "Ativar cartas VR" (zoom, drag a card, the stick toggle), never seen by
    /// the game.</summary>
    public static bool IsArCards(VitaControl vitaControl) => vitaControl is >= VitaControl.ArZoomIn and <= VitaControl.ArPanel;

    /// <summary>English label for the configuration screen.</summary>
    public static string Label(VitaControl vitaControl) => vitaControl switch
    {
        VitaControl.Up => "D-pad up",
        VitaControl.Down => "D-pad down",
        VitaControl.Left => "D-pad left",
        VitaControl.Right => "D-pad right",
        VitaControl.Cross => "Cross",
        VitaControl.Circle => "Circle",
        VitaControl.Square => "Square",
        VitaControl.Triangle => "Triangle",
        VitaControl.L => "L",
        VitaControl.R => "R",
        VitaControl.Start => "Start",
        VitaControl.Select => "Select",
        VitaControl.PS => "PS button",
        VitaControl.L3 => "L3 (PS TV)",
        VitaControl.R3 => "R3 (PS TV)",
        VitaControl.L2 => "L2 (PS TV)",
        VitaControl.R2 => "R2 (PS TV)",
        VitaControl.LStickUp => "Left stick up",
        VitaControl.LStickDown => "Left stick down",
        VitaControl.LStickLeft => "Left stick left",
        VitaControl.LStickRight => "Left stick right",
        VitaControl.RStickUp => "Right stick up",
        VitaControl.RStickDown => "Right stick down",
        VitaControl.RStickLeft => "Right stick left",
        VitaControl.RStickRight => "Right stick right",
        VitaControl.TouchFront => "Front touch (tap point)",
        VitaControl.TouchBack => "Rear touch (tap point)",
        VitaControl.TiltForward => "Tilt forward",
        VitaControl.TiltBack => "Tilt back",
        VitaControl.TiltLeft => "Tilt left",
        VitaControl.TiltRight => "Tilt right",
        VitaControl.TwistLeft => "Twist left",
        VitaControl.TwistRight => "Twist right",
        VitaControl.MotionRecenter => "Re-centre motion",
        VitaControl.ArZoomIn => "VR cards: closer",
        VitaControl.ArZoomOut => "VR cards: farther",
        VitaControl.ArGrabCard => "VR cards: hold the card under the mouse",
        VitaControl.ArPadMove => "VR cards: right stick moves the Vita",
        VitaControl.ArPanel => "VR cards: open / close the AR environment panel",
        VitaControl.Power => "POWER button",
        VitaControl.VolumeUp => "Volume +",
        VitaControl.VolumeDown => "Volume -",
        VitaControl.PauseEmulation => "Pause emulation",
        _ => vitaControl.ToString(),
    };
}
