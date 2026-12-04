using VitaSharp.Core.Host;
using VitaSharp.Core.Host.ArCards;
using VitaSharp.Core.Input;

namespace VitaSharp.Libretro;

/// <summary>
/// What moves the virtual Vita of the AR cards, as on the desktop and only while their option is on: the desktop's keys, and
/// with the pad its right stick after R3 (L2 walks, R2 goes closer and farther), until R3 gives it back to the game. L3 or Tab
/// opens and closes the panel. The Vita has none of these buttons, so the game loses none.
/// </summary>
internal sealed class ArControls(ArCardsSwitch cards, SystemDialogs dialogs)
{
    private static readonly CompiledProfile s_keyboard = new(DefaultMappings.Keyboard());

    private readonly Lock _lock = new();
    private readonly HashSet<string> _keys = [];
    private bool _tabHeld;
    private bool _l3Held;

    /// <summary>A key went down or up.</summary>
    /// <param name="usage">Its USB HID usage.</param>
    /// <param name="down">It went down, and not in a dialog.</param>
    public void Key(byte usage, bool down)
    {
        if (HidUsages.ToKeyName(usage) is not { } name)
        {
            return;
        }

        bool tab;
        lock (_lock)
        {
            if (!(down ? _keys.Add(name) : _keys.Remove(name)))
            {
                return; // the frontend repeats a held key
            }

            ArHeldControls held = ArCardsInput.Held(s_keyboard, _keys);
            cards.Active?.SetKeys(_keys, held with { Panel = false });
            tab = held.Panel && !_tabHeld;
            _tabHeld = held.Panel;
        }

        if (tab)
        {
            TogglePanel();
        }
    }

    /// <summary>The pad as the rest of the core gets it: once per retro_run.</summary>
    public ControllerState Filter(ControllerState pad, bool l2, bool r2, bool l3, bool r3)
    {
        bool pressed = l3 && !_l3Held;
        _l3Held = l3;
        if (cards.Active is not { } environment)
        {
            dialogs.CloseArPanel();
            return pad;
        }

        if (pressed)
        {
            TogglePanel();
        }

        if (environment.SetPad((pad.Rx - 128) / 127f, (pad.Ry - 128) / 127f, l2 ? 1 : 0, r2 ? 1 : 0, r3))
        {
            pad.Rx = pad.Ry = 128;
        }

        return pad;
    }

    private void TogglePanel()
    {
        if (cards.Active is { } environment)
        {
            dialogs.ToggleArPanel(environment);
        }
    }
}
