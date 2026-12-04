using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Host;

namespace VitaSharp.Libretro;

/// <summary>
/// The frontend's keyboard: what is typed while a game has the system's keyboard open (SceIme, whose text the game itself
/// shows), and the keys of the paired Bluetooth keyboard (SceHid, an option). Without a keyboard the pad answers: Cross
/// or Start is Enter and Circle closes, as in the desktop app, so a game never waits for keys that cannot come.
/// </summary>
internal sealed unsafe class RetroKeyboard : ITextInputBackend
{
    // enum retro_key
    public const uint KeyTab = 9;
    public const uint KeyReturn = 13;
    public const uint KeyEscape = 27;
    public const uint KeyKeypadEnter = 271;
    public const uint KeyUp = 273;
    public const uint KeyDown = 274;
    public const uint KeyRight = 275;
    public const uint KeyLeft = 276;
    private const uint KeyBackspace = 8;
    private const uint KeyDelete = 127;
    private const uint KeyHome = 278;
    private const uint KeyEnd = 279;

    /// <summary>RETROKMOD_SHIFT.</summary>
    private const ushort ModifierShift = 1;

    /// <summary>The keyboard of the running game (the callback is a C function: no instance).</summary>
    private static RetroKeyboard? s_current;

    private readonly Lock _lock = new();
    private readonly HashSet<uint> _held = [];
    private readonly HidKeyboard? _paired;
    private readonly SystemDialogs _dialogs;
    private TextEntry? _text;
    private Action<string, int>? _changed;
    private Action? _enter;
    private Action? _close;
    private VitaButtons _ignored;

    public RetroKeyboard(HidKeyboard? paired, SystemDialogs dialogs)
    {
        _paired = paired;
        _dialogs = dialogs;
        s_current = this;
        if (RetroCore.Environment != null)
        {
            // struct retro_keyboard_callback: one function pointer
            delegate* unmanaged[Cdecl]<byte, uint, uint, ushort, void> callback = &KeyEvent;
            RetroCore.Environment(RetroDeviceApi.EnvironmentSetKeyboardCallback, &callback);
        }
    }

    /// <summary>A key is held.</summary>
    public bool IsTyping
    {
        get
        {
            lock (_lock)
            {
                return _held.Count > 0;
            }
        }
    }

    public void Begin(string initial, int maxLength, int type, bool multiline, Action<string, int> onTextChanged, Action onEnter, Action onClose)
    {
        lock (_lock)
        {
            _text = new TextEntry("", initial, maxLength, type, multiline, false);
            _changed = onTextChanged;
            _enter = onEnter;
            _close = onClose;
            _ignored = (VitaButtons)uint.MaxValue; // until the buttons that opened it are released
        }
    }

    public void SetText(string text, int caret)
    {
        lock (_lock)
        {
            _text?.Set(text, caret);
        }
    }

    public void End()
    {
        lock (_lock)
        {
            _text = null;
        }
    }

    /// <summary>The game ended: the frontend keeps the callback.</summary>
    public void Remove()
    {
        s_current = null;
    }

    /// <summary>No key is held any more.</summary>
    public void ReleaseKeys()
    {
        uint[] held;
        lock (_lock)
        {
            held = [.. _held];
            _held.Clear();
        }

        foreach (uint key in held)
        {
            _paired?.Key(HidUsage(key), false, Hid.NowUs);
        }
    }

    /// <summary>The pad as the game gets it: while the keyboard is open it belongs to it, and the button that closed it
    /// reaches the game only when it is pressed again.</summary>
    public ControllerState Filter(ControllerState pad)
    {
        Action? action = null;
        lock (_lock)
        {
            VitaButtons held = pad.Buttons;
            if (_text == null)
            {
                _ignored &= held;
                pad.Buttons &= ~_ignored;
                return pad;
            }

            // the frontend's keyboard is also its pad: a letter must not press the button it is mapped to
            VitaButtons pressed = _held.Count == 0 ? held & ~_ignored : VitaButtons.None;
            _ignored = held;
            if ((pressed & (VitaButtons.Cross | VitaButtons.Start)) != 0)
            {
                action = _enter;
            }
            else if ((pressed & VitaButtons.Circle) != 0)
            {
                action = _close;
            }
        }

        action?.Invoke();
        return ControllerState.Neutral;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void KeyEvent(byte down, uint key, uint character, ushort modifiers)
    {
        s_current?.Key(down != 0, key, character, (modifiers & ModifierShift) != 0);
    }

    private void Key(bool down, uint key, uint character, bool shift)
    {
        bool isDialogs = down && _dialogs.TakesKey(key, character, shift);
        if (!isDialogs)
        {
            _paired?.Key(HidUsage(key), down, Hid.NowUs);
        }

        Action? action = null;
        lock (_lock)
        {
            if (down)
            {
                if (key != 0)
                {
                    _held.Add(key);
                }
            }
            else
            {
                _held.Remove(key);
            }

            if (down && !isDialogs && _text is { } text)
            {
                action = Type(text, key, character);
            }
        }

        action?.Invoke();
    }

    /// <summary>The key's effect on the text; what the game is told of it.</summary>
    private Action? Type(TextEntry text, uint key, uint character)
    {
        if (key is KeyReturn or KeyKeypadEnter && !text.Multiline)
        {
            return _enter;
        }

        if (key == KeyEscape)
        {
            return _close;
        }

        if (!Edit(text, key, character) || _changed is not { } tell)
        {
            return null;
        }

        (string now, int caret) = (text.Text, text.Caret);
        return () => tell(now, caret);
    }

    /// <summary>The key's effect on the text; whether there was one.</summary>
    internal static bool Edit(TextEntry text, uint key, uint character) => key switch
    {
        KeyBackspace => text.Backspace(),
        KeyDelete => text.Delete(),
        KeyLeft => text.Move(-1),
        KeyRight => text.Move(1),
        KeyHome => text.MoveTo(0),
        KeyEnd => text.MoveTo(text.Text.Length),
        KeyReturn or KeyKeypadEnter => text.Insert("\n"),
        _ => System.Text.Rune.TryCreate(character, out System.Text.Rune rune) && character >= ' ' && text.Insert(rune.ToString()),
    };

    /// <summary>The USB HID usage of an enum retro_key (0 = none).</summary>
    internal static byte HidUsage(uint key) => key switch
    {
        >= 'a' and <= 'z' => (byte)(0x04 + key - 'a'),
        >= '1' and <= '9' => (byte)(0x1E + key - '1'),
        '0' => 0x27,
        KeyReturn => 0x28,
        KeyEscape => 0x29,
        KeyBackspace => 0x2A,
        KeyTab => 0x2B,
        ' ' => 0x2C,
        '-' => 0x2D,
        '=' => 0x2E,
        '[' => 0x2F,
        ']' => 0x30,
        '\\' => 0x31,
        ';' => 0x33,
        '\'' => 0x34,
        '`' => 0x35,
        ',' => 0x36,
        '.' => 0x37,
        '/' => 0x38,
        301 => 0x39, // RETROK_CAPSLOCK
        >= 282 and <= 293 => (byte)(0x3A + key - 282), // RETROK_F1..F12
        316 => 0x46, // RETROK_PRINT
        302 => 0x47, // RETROK_SCROLLOCK
        19 => 0x48, // RETROK_PAUSE
        277 => 0x49, // RETROK_INSERT
        KeyHome => 0x4A,
        280 => 0x4B, // RETROK_PAGEUP
        KeyDelete => 0x4C,
        KeyEnd => 0x4D,
        281 => 0x4E, // RETROK_PAGEDOWN
        KeyRight => 0x4F,
        KeyLeft => 0x50,
        KeyDown => 0x51,
        KeyUp => 0x52,
        300 => 0x53, // RETROK_NUMLOCK
        >= 267 and <= 271 => (byte)(0x54 + key - 267), // RETROK_KP_DIVIDE, MULTIPLY, MINUS, PLUS, ENTER
        >= 257 and <= 265 => (byte)(0x59 + key - 257), // RETROK_KP1..KP9
        256 => 0x62, // RETROK_KP0
        266 => 0x63, // RETROK_KP_PERIOD
        323 => 0x64, // RETROK_OEM_102
        319 => 0x65, // RETROK_MENU
        272 => 0x67, // RETROK_KP_EQUALS
        306 => 0xE0, // RETROK_LCTRL
        304 => 0xE1, // RETROK_LSHIFT
        308 => 0xE2, // RETROK_LALT
        310 or 311 => 0xE3, // RETROK_LMETA, LSUPER
        305 => 0xE4, // RETROK_RCTRL
        303 => 0xE5, // RETROK_RSHIFT
        307 => 0xE6, // RETROK_RALT
        309 or 312 => 0xE7, // RETROK_RMETA, RSUPER
        _ => 0,
    };
}
