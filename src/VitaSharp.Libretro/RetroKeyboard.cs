using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using VitaSharp.Core;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Host;

namespace VitaSharp.Libretro;

/// <summary>The frontend's keyboard: what is typed in the system's dialogs and the keyboard of a game (<see cref="SystemDialogs"/>),
/// and the keys of the paired Bluetooth keyboard (SceHid, an option).</summary>
internal sealed unsafe class RetroKeyboard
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

    /// <summary>The keys that went down while the emulation was paused (the frontend away), until the next frame
    /// (<see cref="NextFrame"/>): the frontend sent them once it was back.</summary>
    private readonly HashSet<uint> _downWhilePaused = [];
    private readonly HidKeyboard? _paired;
    private readonly SystemDialogs _dialogs;
    private readonly ArControls _arControls;

    public RetroKeyboard(HidKeyboard? paired, SystemDialogs dialogs, ArControls arControls)
    {
        _paired = paired;
        _dialogs = dialogs;
        _arControls = arControls;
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

    /// <summary>The game ended: the frontend keeps the callback.</summary>
    public void Remove()
    {
        s_current = null;
    }

    /// <summary>No key is held any more; with <paramref name="keepNew"/>, but the ones that went down while the emulation
    /// was paused: the frontend sent them once it was back, and their release will come too.</summary>
    public void ReleaseKeys(bool keepNew = false)
    {
        var held = new List<uint>();
        lock (_lock)
        {
            foreach (uint key in _held)
            {
                if (!keepNew || !_downWhilePaused.Contains(key))
                {
                    held.Add(key);
                }
            }

            _held.ExceptWith(held);
        }

        foreach (uint key in held)
        {
            _paired?.Key(HidUsage(key), false, Hid.NowUs);
            _arControls.Key(HidUsage(key), false);
        }
    }

    /// <summary>A frame was read: the keys held now are held from before the next time the frontend is away.</summary>
    public void NextFrame()
    {
        lock (_lock)
        {
            _downWhilePaused.Clear();
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void KeyEvent(byte down, uint key, uint character, ushort modifiers)
    {
        s_current?.Key(down != 0, key, character, (modifiers & ModifierShift) != 0);
    }

    private void Key(bool down, uint key, uint character, bool shift)
    {
        if (CoreCapture.TakeKey(down, key))
        {
            return; // the capture's key (F12), for no one else
        }

        bool isDialogs = down && _dialogs.TakesKey(key, character, shift);
        if (!isDialogs)
        {
            _paired?.Key(HidUsage(key), down, Hid.NowUs);
            _arControls.Key(HidUsage(key), down);
        }

        lock (_lock)
        {
            if (down)
            {
                if (key != 0 && _held.Add(key))
                {
                    if (EmulationPause.IsPaused)
                    {
                        _downWhilePaused.Add(key);
                    }

                    RetroInput.KeyPressed();
                }
            }
            else
            {
                _held.Remove(key);
                _downWhilePaused.Remove(key);
            }
        }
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
