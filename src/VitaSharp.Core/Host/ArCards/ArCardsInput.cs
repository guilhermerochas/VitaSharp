using VitaSharp.Core.Input;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Host.ArCards;

/// <summary>
/// How the front-end's mapped input drives the virtual Vita of "Ativar cartas VR" (<see cref="ArEnvironment"/>), shared
/// by the desktop and Android. Everything here is called only while the option is on (an environment exists); off, the
/// mapped input is never touched (<see cref="KeepRightStickFromGame"/> with no environment returns it as it was).
/// </summary>
public static class ArCardsInput
{
    /// <summary>Key names of Shift (KeyNames.cs): Shift + tilt keys / middle drag walk over the table. The left one
    /// always; the right one only while the keyboard profile binds it to nothing (the default profile makes it
    /// Select).</summary>
    public const string LeftShift = "ShiftLeft";
    public const string RightShift = "ShiftRight";

    /// <summary>The default motion keys of the keyboard profile that are bound to other controls ("T, F"), for the
    /// warning line of the "Ambiente AR virtual" panel; null when every default key is on its control. Set by the
    /// front-end whenever it loads the keyboard profile (<see cref="ReportKeyConflicts"/>).</summary>
    public static string? KeyNotice { get; private set; }

    /// <summary>Checks the keyboard profile for default motion keys bound to other controls: one log line each (the log
    /// and the F8 capture) and the panel's <see cref="KeyNotice"/>. The bindings are not changed: the player's choice
    /// stays.</summary>
    public static void ReportKeyConflicts(ControllerProfile keyboard)
    {
        List<MotionKeyConflict> conflicts = DefaultMappings.MotionKeyConflicts(keyboard);
        foreach (MotionKeyConflict conflict in conflicts)
        {
            Log.Info($"Input: default key {conflict} in the keyboard profile: kept (the cards mode and the virtual motion do not get it; change it in Controles)");
        }

        List<(string Key, VitaControl CardControl, string Other)> shared = SharedCardKeys(keyboard);
        foreach ((string key, VitaControl cardControl, string other) in shared)
        {
            Log.Info($"Input: key {key} is bound to {cardControl} and to {other}: with the VR cards on it does {cardControl} only (the game does not get {other} from it)");
        }

        IEnumerable<string> keys = conflicts.Select(c => c.Key).Concat(shared.Select(s => s.Key)).Distinct();
        KeyNotice = conflicts.Count + shared.Count == 0 ? null : string.Join(", ", keys);
    }

    /// <summary>The controls only the cards mode reads (zoom, hold the card, the panel): while the option is on, a key
    /// bound to one of them works for it alone (<see cref="GameKeys"/>).</summary>
    public static readonly VitaControl[] CardControls = [VitaControl.ArZoomIn, VitaControl.ArZoomOut, VitaControl.ArGrabCard, VitaControl.ArPanel];

    /// <summary>Keys bound both to a cards-mode control and to another control (M on "hold the card" and on PS).</summary>
    public static List<(string Key, VitaControl CardControl, string Other)> SharedCardKeys(ControllerProfile keyboard)
    {
        var shared = new List<(string, VitaControl, string)>();
        foreach (VitaControl cardControl in CardControls)
        {
            foreach (InputBinding binding in keyboard.Get(cardControl))
            {
                if (binding.Kind != BindingKind.Key || binding.Key is not { } key)
                {
                    continue;
                }

                string text = binding.ToString();
                foreach ((string control, List<string> bindings) in keyboard.Bindings)
                {
                    if (control != cardControl.ToString() && bindings.Contains(text))
                    {
                        shared.Add((key, cardControl, control));
                    }
                }
            }
        }

        return shared;
    }

    /// <summary>
    /// The keys the game's mapping reads. With the cards mode on (<paramref name="environment"/> not null), a key bound
    /// to a cards-mode control (<see cref="CardControls"/>) is that control's alone: holding M to drag a card does not
    /// also press the PS button the player bound M to (the PS button suspends the game). Off, or with no such key
    /// held, <paramref name="keys"/> itself; otherwise the other keys, copied into <paramref name="scratch"/> (no
    /// allocation).
    /// </summary>
    public static HashSet<string> GameKeys(CompiledProfile keyboard, HashSet<string> keys, ArEnvironment? environment, HashSet<string> scratch)
    {
        if (environment == null || !AnyCardKey(keyboard, keys))
        {
            return keys;
        }

        scratch.Clear();
        foreach (string key in keys)
        {
            if (!IsCardKey(keyboard, key))
            {
                scratch.Add(key);
            }
        }

        return scratch;
    }

    private static bool AnyCardKey(CompiledProfile keyboard, HashSet<string> keys)
    {
        foreach (string key in keys)
        {
            if (IsCardKey(keyboard, key))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsCardKey(CompiledProfile keyboard, string key)
    {
        foreach (VitaControl control in CardControls)
        {
            foreach (ref readonly InputBinding binding in keyboard[control])
            {
                if (binding.Kind == BindingKind.Key && binding.Key == key)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Whether <paramref name="key"/> is bound to any control of <paramref name="keyboard"/>.</summary>
    public static bool IsBound(CompiledProfile keyboard, string key)
    {
        foreach (VitaControl control in VitaControls.All)
        {
            foreach (ref readonly InputBinding binding in keyboard[control])
            {
                if (binding.Kind == BindingKind.Key && binding.Key == key)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>The held controls of the keyboard profile: tilt and twist keys (T/G/F/H, R/Y, the keypad), zoom
    /// (PageUp / PageDown), hold the card (M), re-centre (B, keypad 2), Shift.</summary>
    public static ArHeldControls Held(CompiledProfile keyboard, IReadOnlySet<string> keys)
    {
        float threshold = keyboard.Profile.ButtonThreshold is > 0 and <= 1 ? keyboard.Profile.ButtonThreshold : 0.5f;
        bool shift = keys.Contains(LeftShift) || (keys.Contains(RightShift) && !IsBound(keyboard, RightShift));

        return new ArHeldControls(
            V(VitaControl.TiltForward), V(VitaControl.TiltBack), V(VitaControl.TiltLeft), V(VitaControl.TiltRight),
            V(VitaControl.TwistLeft), V(VitaControl.TwistRight),
            V(VitaControl.ArZoomIn) >= threshold, V(VitaControl.ArZoomOut) >= threshold,
            shift, V(VitaControl.ArGrabCard) >= threshold, V(VitaControl.MotionRecenter) >= threshold,
            V(VitaControl.ArPanel) >= threshold);

        float V(VitaControl control) => InputMapper.Value(keyboard, control, null, keys);
    }

    /// <summary>
    /// Feeds a controller to the environment: its right stick and triggers, and the "move the Vita" button
    /// (<see cref="VitaControl.ArPadMove"/>, R3 by default; a saved profile from before the option, without that
    /// binding, uses R3). Returns whether the right stick now moves the Vita.
    /// </summary>
    public static bool FeedPad(ArEnvironment environment, CompiledProfile profile, PadSnapshot pad)
    {
        bool toggle = profile[VitaControl.ArPadMove].Length > 0
            ? InputMapper.Value(profile, VitaControl.ArPadMove, pad, null) >= 0.5f
            : pad.IsGamepad && pad.Buttons[(int)PadButton.RightStick];
        return environment.SetPad(pad.Axes[(int)PadAxis.RightX], pad.Axes[(int)PadAxis.RightY],
            pad.Axes[(int)PadAxis.LeftTrigger], pad.Axes[(int)PadAxis.RightTrigger], toggle);
    }

    /// <summary>
    /// While R3 has given the right stick to the virtual Vita, the controller's right stick and its triggers (L2/R2:
    /// walk and zoom) belong to the Vita: they are cleared from <paramref name="pad"/> before the game's mapping reads it
    /// (call after <see cref="FeedPad"/>). With no environment or the stick on the game the snapshot is left as it was.
    /// </summary>
    public static void HideVitaControlsFromGame(PadSnapshot pad, ArEnvironment? environment)
    {
        if (environment == null || !environment.PadMovesVita)
        {
            return;
        }

        pad.Axes[(int)PadAxis.RightX] = 0;
        pad.Axes[(int)PadAxis.RightY] = 0;
        pad.Axes[(int)PadAxis.LeftTrigger] = 0;
        pad.Axes[(int)PadAxis.RightTrigger] = 0;
    }

    /// <summary>While R3 has given the right stick to the virtual Vita, the game reads it centred. With no environment
    /// (the option off) or the stick on the game, <paramref name="mapped"/> is left as it was.</summary>
    public static void KeepRightStickFromGame(ref MappedInput mapped, ArEnvironment? environment)
    {
        if (environment == null || !environment.PadMovesVita)
        {
            return;
        }

        mapped.State.Rx = 128;
        mapped.State.Ry = 128;
        mapped.Rx = 0;
        mapped.Ry = 0;
    }
}
