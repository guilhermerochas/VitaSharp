using System.Globalization;
using VitaSharp.Core.Host;
using VitaSharp.Core.Localization;
using VitaSharp.Core.Shell;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Kernel;

/// <summary>The choices of the power menu, left to right.</summary>
public enum PowerMenuItem
{
    Cancel,
    PowerOff,
}

/// <summary>
/// The power menu of a game booted on its own (no firmware shell). On the console the shell always runs: POWER held
/// 2 s gives ScePower's hold event (0x40000000), and the shell's power callback (shell.self 3.74 FUN_8123607e) opens
/// its power menu page (FUN_81236ca0, built from the power manage resource). On the handheld that is template_vita: "Cancel"
/// on the left and "Power Off", red, on the right, with neither marked when it opens. The controller drives it (left /
/// right, the system's enter button chooses, the other face button closes it) and the game behind it reads no button
/// while it is open. The PS TV has no such menu on the hold: it turns off (<see cref="PsTv"/>).
/// Here the system shows the same menu through the hosts (an overlay on the desktop,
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

    /// <summary>The highlighted choice; null until the first press of left or right (the page gives the focus to no
    /// button). Not proven on the console: that left marks "Cancel" and right "Power Off" as the first press, and what
    /// the enter button does before it (nothing here).</summary>
    public PowerMenuItem? Selected { get; private set; }

    /// <summary>The console is a PS TV, where the hold turns the system off without a menu.</summary>
    public bool PsTv { get; set; }

    /// <summary>The data folder with the installed firmware, whose own texts the menu shows; null: ours.</summary>
    public string? FsRoot { get; set; }

    /// <summary>Whether Circle is the system's enter button (/CONFIG/SYSTEM/button_assign 0); Cross otherwise. Read
    /// when the menu opens.</summary>
    public Func<bool>? CircleConfirms { get; set; }

    /// <summary>The system language (SCE_SYSTEM_PARAM_ID_LANG, /CONFIG/SYSTEM/language). Read when the menu opens:
    /// the shell's menu speaks the system's language, not the host's.</summary>
    public Func<int>? SystemLanguage { get; set; }

    /// <summary>The ids of the texts in the firmware's string tables: msg_cancel_vb and msg_power_off.</summary>
    private const string CancelTextId = "0xADCD9ADF";
    private const string PowerOffTextId = "0xFA617A89";

    private string? _firmwareCancel;
    private string? _firmwarePowerOff;
    private string? _locale;
    private string? _lastClose;

    /// <summary>The language of our own texts, for what the firmware does not give: Portuguese for the system's
    /// Portuguese (SCE_SYSTEM_PARAM_LANG_PORTUGUESE_BR 17 and _PT 7), English for the others (we write texts in these two only).</summary>
    public CultureInfo TextCulture { get; private set; } = CultureInfo.GetCultureInfo(Loc.English);

    /// <summary>The menu opened, closed or moved (any thread: the hosts redraw it).</summary>
    public event Action<SystemPowerMenu>? Changed;

    /// <summary>Opens the menu with nothing marked; the buttons already down (<paramref name="buttons"/>) count only
    /// once released and pressed again.</summary>
    public void Open(VitaButtons buttons)
    {
        _circleConfirms = CircleConfirms?.Invoke() == true;
        int language = SystemLanguage?.Invoke() ?? 1;
        TextCulture = CultureInfo.GetCultureInfo(language == 17 || language == 7 ? Loc.Portuguese : Loc.English);
        ReadFirmwareTexts(language);
        _previous = buttons;
        _touched = null;
        Selected = null;
        IsOpen = true;
        Log.Info($"[power] power menu opened (POWER held 2 s, no shell); {TextsLine()}");
        Changed?.Invoke(this);
    }

    /// <summary>Reads the two texts from the installed firmware, as the shell's page does.</summary>
    private void ReadFirmwareTexts(int language)
    {
        _locale = ShellAssets.StringLocale(language);
        _firmwareCancel = null;
        _firmwarePowerOff = null;
        if (FsRoot == null)
        {
            return;
        }

        var assets = new ShellAssets(FsRoot);
        _firmwareCancel = assets.String(ShellAssets.PowerManageRco, CancelTextId, _locale);
        _firmwarePowerOff = assets.String(ShellAssets.PowerManageRco, PowerOffTextId, _locale);
    }

    private string? FirmwareText(PowerMenuItem item) => item == PowerMenuItem.Cancel ? _firmwareCancel : _firmwarePowerOff;

    /// <summary>Closes the menu (a choice, the cancel button, standby or the power off).</summary>
    public void Close(string why)
    {
        if (!IsOpen)
        {
            return;
        }

        IsOpen = false;
        _touched = null;
        _lastClose = why;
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
        if ((pressed & enter) != 0 && Selected is { } chosen)
        {
            Close($"{Name(chosen)} chosen");
            return chosen;
        }

        if ((pressed & cancel) != 0)
        {
            Close("cancelled");
            return null;
        }

        if ((pressed & VitaButtons.Right) != 0 && Selected != PowerMenuItem.PowerOff)
        {
            Selected = PowerMenuItem.PowerOff;
            Changed?.Invoke(this);
        }
        else if ((pressed & VitaButtons.Left) != 0 && Selected != PowerMenuItem.Cancel)
        {
            Selected = PowerMenuItem.Cancel;
            Changed?.Invoke(this);
        }

        return null;
    }

    /// <summary>The F8 line: whether the menu is open and what is highlighted, how it last closed, the console model and
    /// where the texts came from.</summary>
    public string CaptureLine()
    {
        string state = IsOpen
            ? $"open, {(Selected is { } item ? Name(item) : "nothing")} selected (enter button {(_circleConfirms ? "circle" : "cross")})"
            : _lastClose == null ? "closed (never opened)" : $"closed (last: {_lastClose})";
        return $"power menu: {state}; model {(PsTv ? "PS TV (a hold turns it off, no menu)" : "handheld")}{(_locale == null ? "" : "; " + TextsLine())}";
    }

    private string TextsLine() => $"texts {_locale}: {TextSource(PowerMenuItem.Cancel)}, {TextSource(PowerMenuItem.PowerOff)}";

    private string TextSource(PowerMenuItem item) => $"{Name(item)} {(FirmwareText(item) == null ? "ours" : "from firmware")}";

    /// <summary>The English name of <paramref name="item"/> (logs and the capture).</summary>
    public static string Name(PowerMenuItem item) => item == PowerMenuItem.Cancel ? "Cancel" : "Power Off";

    /// <summary>The resource key of the text of <paramref name="item"/> (the hosts' menus).</summary>
    public static string TextKey(PowerMenuItem item) => item == PowerMenuItem.Cancel ? "PowerMenuCancel" : "PowerMenuPowerOff";

    /// <summary>The text of <paramref name="item"/> in the system's language: the installed firmware's, else ours
    /// (<see cref="TextCulture"/>).</summary>
    public string Text(PowerMenuItem item) => FirmwareText(item) ?? Loc.Get(TextKey(item), TextCulture);
}
