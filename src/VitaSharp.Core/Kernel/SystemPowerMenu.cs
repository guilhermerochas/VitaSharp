using System.Globalization;
using VitaSharp.Core.Host;
using VitaSharp.Core.Localization;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Kernel;

/// <summary>The choices of the power menu, top to bottom.</summary>
public enum PowerMenuItem
{
    Standby,
    PowerOff,
}

/// <summary>
/// The power menu of a game booted on its own (no firmware shell). On the console the shell always runs: POWER held
/// 2 s gives ScePower's hold event (0x40000000), and the shell's power callback (shell.self 3.74 FUN_8123607e) opens
/// its power menu page (FUN_81236ca0, built from the power manage resource): "Standby" and "Power Off". The controller
/// drives it (up / down, the system's enter button chooses, the other face button closes it) and the game behind it
/// reads no button while it is open. Here the system shows the same menu through the hosts (an overlay on the desktop,
/// a panel on Android) when no shell runs; with the shell its own page opens and this one stays closed.
/// </summary>
public sealed class SystemPowerMenu
{
    private VitaButtons _previous;
    private bool _circleConfirms;

    /// <summary>A choice made from outside the controller (a touch on the menu): the system acts on it at its next
    /// button sample.</summary>
    private object? _touched;

    /// <summary>Whether the menu is on screen.</summary>
    public bool IsOpen { get; private set; }

    /// <summary>The highlighted choice.</summary>
    public PowerMenuItem Selected { get; private set; }

    /// <summary>Whether Circle is the system's enter button (/CONFIG/SYSTEM/button_assign 0); Cross otherwise. Read
    /// when the menu opens.</summary>
    public Func<bool>? CircleConfirms { get; set; }

    /// <summary>The system language (SCE_SYSTEM_PARAM_ID_LANG, /CONFIG/SYSTEM/language). Read when the menu opens:
    /// the shell's menu speaks the system's language, not the host's.</summary>
    public Func<int>? SystemLanguage { get; set; }

    /// <summary>The language of the texts: Portuguese for the system's Portuguese (SCE_SYSTEM_PARAM_LANG_PORTUGUESE_BR
    /// 17 and _PT 7), English for the others (we write texts in these two only).</summary>
    public CultureInfo TextCulture { get; private set; } = CultureInfo.GetCultureInfo(Loc.English);

    /// <summary>The menu opened, closed or moved (any thread: the hosts redraw it).</summary>
    public event Action<SystemPowerMenu>? Changed;

    /// <summary>Opens the menu on its first choice; the buttons already down (<paramref name="buttons"/>) count only
    /// once released and pressed again.</summary>
    public void Open(VitaButtons buttons)
    {
        _circleConfirms = CircleConfirms?.Invoke() == true;
        int language = SystemLanguage?.Invoke() ?? 1;
        TextCulture = CultureInfo.GetCultureInfo(language == 17 || language == 7 ? Loc.Portuguese : Loc.English);
        _previous = buttons;
        _touched = null;
        Selected = PowerMenuItem.Standby;
        IsOpen = true;
        Log.Info("[power] power menu opened (POWER held 2 s, no shell)");
        Changed?.Invoke(this);
    }

    /// <summary>Closes the menu (a choice, the cancel button, standby or the power off).</summary>
    public void Close(string why)
    {
        if (!IsOpen)
        {
            return;
        }

        IsOpen = false;
        _touched = null;
        Log.Info($"[power] power menu closed ({why})");
        Changed?.Invoke(this);
    }

    /// <summary>A touch on <paramref name="item"/> (Android): chosen at the next button sample.</summary>
    public void Touch(PowerMenuItem item)
    {
        if (IsOpen)
        {
            Volatile.Write(ref _touched, item);
        }
    }

    /// <summary>One sample of the buttons while the menu is open: the choice made, if any (the menu closes on it, and
    /// on the cancel button).</summary>
    public PowerMenuItem? Update(VitaButtons buttons)
    {
        if (!IsOpen)
        {
            return null;
        }

        VitaButtons pressed = buttons & ~_previous;
        _previous = buttons;
        if (Interlocked.Exchange(ref _touched, null) is PowerMenuItem touched)
        {
            Selected = touched;
            Close($"{Name(touched)} touched");
            return touched;
        }

        VitaButtons enter = _circleConfirms ? VitaButtons.Circle : VitaButtons.Cross;
        VitaButtons cancel = _circleConfirms ? VitaButtons.Cross : VitaButtons.Circle;
        if ((pressed & enter) != 0)
        {
            PowerMenuItem chosen = Selected;
            Close($"{Name(chosen)} chosen");
            return chosen;
        }

        if ((pressed & cancel) != 0)
        {
            Close("cancelled");
            return null;
        }

        if ((pressed & VitaButtons.Down) != 0 && Selected == PowerMenuItem.Standby)
        {
            Selected = PowerMenuItem.PowerOff;
            Changed?.Invoke(this);
        }
        else if ((pressed & VitaButtons.Up) != 0 && Selected == PowerMenuItem.PowerOff)
        {
            Selected = PowerMenuItem.Standby;
            Changed?.Invoke(this);
        }

        return null;
    }

    /// <summary>The F8 line: whether the menu is open and what is highlighted.</summary>
    public string CaptureLine() => IsOpen
        ? $"power menu: open, {Name(Selected)} selected (enter button {(_circleConfirms ? "circle" : "cross")})"
        : "power menu: closed";

    /// <summary>The English name of <paramref name="item"/> (logs and the capture).</summary>
    public static string Name(PowerMenuItem item) => item == PowerMenuItem.Standby ? "Standby" : "Power Off";

    /// <summary>The resource key of the text of <paramref name="item"/> (the hosts' menus).</summary>
    public static string TextKey(PowerMenuItem item) => item == PowerMenuItem.Standby ? "PowerMenuStandby" : "PowerMenuPowerOff";

    /// <summary>The text of <paramref name="item"/> in the system's language (<see cref="TextCulture"/>).</summary>
    public string Text(PowerMenuItem item) => Loc.Get(TextKey(item), TextCulture);
}
