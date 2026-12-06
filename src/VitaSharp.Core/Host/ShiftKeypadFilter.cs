namespace VitaSharp.Core.Host;

/// <summary>
/// Keeps the physical Shift held while a keypad key is pressed with Shift on Windows with NumLock on.
/// <para>
/// Windows turns a keypad key pressed with Shift and NumLock on into its navigation key (Num8 becomes Up, Num4 Left,
/// Num5 Clear...: Shift cancels NumLock) by releasing Shift for the application: it posts a WM_KEYUP VK_SHIFT before
/// the key's WM_KEYDOWN and a WM_KEYDOWN VK_SHIFT after its WM_KEYUP, while the player keeps Shift held all along.
/// GLFW names keys by scancode (the keypad's 0x48 stays Keypad8, the real arrows are 0x148), but it passes the fake
/// Shift messages on: the window sees ShiftLeft up, Keypad8 down, ..., Keypad8 up, ShiftLeft down, so "Shift + Num8"
/// arrived as Num8 alone (the cards mode tilted instead of walking; a Shift bound to a Vita control let go).
/// </para>
/// <para>
/// The filter holds back a Shift release until the next key event of the same event poll (<see cref="EndOfEvents"/>):
/// a keypad key (digit or decimal) going down right after it means the release was the fake one and it is dropped; the
/// fake Shift press after the last such keypad key goes up is dropped too (Shift never let go). A real release while
/// the keypad key is held reaches the application at the end of that poll, and when no Shift press follows the keypad
/// key's release in its poll the held Shift is let go then. Everything else passes through unchanged and in order;
/// disabled (not Windows) every event passes at once.
/// </para>
/// </summary>
public sealed class ShiftKeypadFilter
{
    /// <summary>The Silk.NET names of the two Shift keys.</summary>
    public const string LeftShift = "ShiftLeft";
    public const string RightShift = "ShiftRight";

    private readonly bool _enabled;
    private readonly Action<string, int, bool> _deliver;
    private readonly Action<string>? _note;
    // Shift releases held back until the next event of the poll: name and scancode
    private readonly List<(string Key, int Scancode)> _pendingUps = new(2);
    // the Shift keys kept held over a fake release
    private readonly HashSet<string> _kept = new(2);
    // the keypad keys pressed while a Shift is kept
    private readonly HashSet<string> _keypadHeld = new(4);
    // the last keypad key went up: the fake Shift press is expected in this poll
    private bool _awaitingPress;
    // the modifiers as the window library reported them, for the capture's notes
    private readonly HashSet<string> _rawModifiers = new(4);

    /// <param name="enabled">Windows only (the translation is the Windows keyboard layer's); off, every event passes at
    /// once.</param>
    /// <param name="deliver">Gets every key event the application should see: key name, scancode, down.</param>
    /// <param name="note">Optional: one line per key event as the window library delivered it (key, scancode, state,
    /// modifiers held, what the filter did), for the F8 capture.</param>
    public ShiftKeypadFilter(bool enabled, Action<string, int, bool> deliver, Action<string>? note = null)
    {
        _enabled = enabled;
        _deliver = deliver;
        _note = note;
    }

    /// <summary>Whether a Shift is being kept held over a fake release (for tests and the capture).</summary>
    public bool KeepingShift => _kept.Count > 0;

    /// <summary>The keypad keys Windows translates with Shift and NumLock on (KBDNUMPAD: the digits and the decimal
    /// point), by their Silk.NET names.</summary>
    public static bool IsTranslatedKeypadKey(string key) => key is "Keypad0" or "Keypad1" or "Keypad2" or "Keypad3"
        or "Keypad4" or "Keypad5" or "Keypad6" or "Keypad7" or "Keypad8" or "Keypad9" or "KeypadDecimal";

    private static bool IsShift(string key) => key is LeftShift or RightShift;

    /// <summary>One key event from the window library (GLFW key name, its scancode, down or up).</summary>
    public void Key(string key, int scancode, bool down)
    {
        string? action = Process(key, scancode, down);
        Note(key, scancode, down, action);
    }

    /// <summary>The window library's event poll is over: a Shift release held back is delivered, and a Shift kept over
    /// a keypad key whose fake press did not come is let go (the player released Shift meanwhile).</summary>
    public void EndOfEvents()
    {
        FlushPendingUps();
        if (_awaitingPress)
        {
            _awaitingPress = false;
            ReleaseKept();
        }
    }

    private string? Process(string key, int scancode, bool down)
    {
        if (!_enabled)
        {
            _deliver(key, scancode, down);
            return null;
        }

        if (IsShift(key) && !down)
        {
            _pendingUps.Add((key, scancode));
            return "held back";
        }

        string? action = null;
        if (_pendingUps.Count > 0)
        {
            if (down && IsTranslatedKeypadKey(key))
            {
                foreach ((string shift, _) in _pendingUps)
                {
                    _kept.Add(shift);
                }

                _pendingUps.Clear();
                action = "Shift kept held (the release before it was the Windows NumLock translation's)";
            }
            else
            {
                FlushPendingUps();
            }
        }

        if (IsShift(key) && down && _kept.Remove(key))
        {
            // the press Windows sends back after the keypad key: Shift was never let go
            if (_kept.Count == 0)
            {
                _awaitingPress = false;
                _keypadHeld.Clear();
            }

            return "dropped (Shift kept held: the Windows NumLock translation's press)";
        }

        if (_kept.Count > 0 && IsTranslatedKeypadKey(key))
        {
            if (down)
            {
                _keypadHeld.Add(key);
                _awaitingPress = false;
            }
            else if (_keypadHeld.Remove(key) && _keypadHeld.Count == 0)
            {
                _awaitingPress = true;
            }
        }

        _deliver(key, scancode, down);
        return action;
    }

    private void FlushPendingUps()
    {
        if (_pendingUps.Count == 0)
        {
            return;
        }

        foreach ((string shift, int scancode) in _pendingUps)
        {
            _kept.Remove(shift);
            _deliver(shift, scancode, false);
        }

        _pendingUps.Clear();
        if (_kept.Count == 0)
        {
            _keypadHeld.Clear();
            _awaitingPress = false;
        }
    }

    private void ReleaseKept()
    {
        foreach (string shift in _kept)
        {
            _deliver(shift, 0, false);
        }

        _kept.Clear();
        _keypadHeld.Clear();
    }

    private void Note(string key, int scancode, bool down, string? action)
    {
        if (key is LeftShift or RightShift or "ControlLeft" or "ControlRight" or "AltLeft" or "AltRight" or "SuperLeft" or "SuperRight")
        {
            if (down)
            {
                _rawModifiers.Add(key);
            }
            else
            {
                _rawModifiers.Remove(key);
            }
        }

        if (_note == null)
        {
            return;
        }

        _note(Describe(key, scancode, down, _rawModifiers, action));
    }

    /// <summary>The capture's line of one host key event: "Keypad8 sc=0x048 down mods=ShiftLeft", then what the
    /// filter did with it, if anything.</summary>
    public static string Describe(string key, int scancode, bool down, IReadOnlyCollection<string> modifiers, string? action)
    {
        string mods = modifiers.Count == 0 ? "-" : string.Join("+", modifiers.Order(StringComparer.Ordinal));
        string text = $"{key} sc=0x{scancode:X3} {(down ? "down" : "up")} mods={mods}";
        return action == null ? text : text + " : " + action;
    }
}
