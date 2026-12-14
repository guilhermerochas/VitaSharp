using VitaSharp.Core.Localization;
using VitaSharp.Mobile.Core.Settings;

namespace VitaSharp.Mobile.Core.Performance;

/// <summary>What the player chose in the battery saver notice.</summary>
public enum PowerSavingAnswer
{
    /// <summary>Closed without a choice: the game does not start.</summary>
    Cancel,

    /// <summary>Open the phone's battery saver screen, or say where the game mode is; the game does not start.</summary>
    OpenSettings,

    /// <summary>The game starts.</summary>
    Play,
}

/// <summary>
/// The notice before a game while the phone saves battery (docs/android/README.md, "Performance notices"): the saver may
/// lower the clocks, whether the phone is charging or not and whoever turned it on (the player, or the phone at a low
/// level). The phone's battery game mode (API 31+) counts too and has its own text. Answered once, it stays quiet until
/// both were seen off, so starting several games does not ask again; the answer is in the settings file, because Android
/// ends the screens' process while a game runs. The app never changes the phone's option. One per screens' activity (a
/// list that goes with its activity never answers), used from the UI thread only.
/// </summary>
public sealed class PowerSavingNotice
{
    private const string OpenValue = "open";
    private const string PlayValue = "play";
    private const string MuteValue = "mute";

    /// <summary>The notice is on screen: a second tap on "Play" does nothing.</summary>
    public bool Asking { get; private set; }

    /// <summary>The system screens that lead to the battery saver, the closest first: the saver's own (API 22, which may
    /// not exist on a phone), the battery usage and the settings' first page.</summary>
    public static IReadOnlyList<string> SettingsScreens { get; } =
    [
        "android.settings.BATTERY_SAVER_SETTINGS",
        "android.intent.action.POWER_USAGE_SUMMARY",
        "android.settings.SETTINGS",
    ];

    /// <summary>What the notice says: the battery saver's text, or the battery game mode's when the saver is off.</summary>
    public static string Title(bool saver)
    {
        return saver ? Loc.Get("MPowerSavingOn") : Loc.Get("MGameModeBattery");
    }

    /// <summary>The notice's answers; the picker's own "Cancel" is <see cref="PowerSavingAnswer.Cancel"/>. No system screen
    /// leads to the game mode, so the first answer then only says where it is.</summary>
    public static IReadOnlyList<Choice> Choices(bool saver) =>
    [
        new(OpenValue, saver ? Loc.Get("MPowerSavingOpen") : Loc.Get("MGameModeWhere")),
        new(PlayValue, Loc.Get("MPowerSavingPlay")),
        new(MuteValue, Loc.Get("MPowerSavingMute")),
    ];

    /// <summary>Whether a maker's own performance mode was measured to make games faster. Not measured yet: while this is
    /// false the app does not mention it.</summary>
    public static bool MakerModeHelps => false;

    /// <summary>Whether to ask before this game; <paramref name="powerSaving"/> is null when the phone does not tell. Both
    /// seen off: an earlier answer is forgotten in <paramref name="preferences"/>, which the caller saves.</summary>
    public static bool ShouldAsk(bool? powerSaving, bool batteryGameMode, AppPreferences preferences)
    {
        if (powerSaving == false && !batteryGameMode)
        {
            preferences.PowerSavingAnswered = false;
        }

        return (powerSaving == true || batteryGameMode) && preferences.PowerSavingNotice && !preferences.PowerSavingAnswered;
    }

    /// <summary>The notice opens.</summary>
    public void Begin()
    {
        Asking = true;
    }

    /// <summary>The notice closed with a value of <see cref="Choices"/>, or null. The answer and "Do not show again" go to
    /// <paramref name="preferences"/>, which the caller saves.</summary>
    public PowerSavingAnswer End(string? choice, AppPreferences preferences)
    {
        Asking = false;
        preferences.PowerSavingAnswered |= choice != null;
        if (choice == MuteValue)
        {
            preferences.PowerSavingNotice = false;
        }

        return choice switch
        {
            OpenValue => PowerSavingAnswer.OpenSettings,
            PlayValue or MuteValue => PowerSavingAnswer.Play,
            _ => PowerSavingAnswer.Cancel,
        };
    }

    /// <summary>Opens the first of <see cref="SettingsScreens"/> the phone has: <paramref name="open"/> returns false for
    /// one it does not. Null when none opened.</summary>
    public static string? OpenFirst(Func<string, bool> open)
    {
        foreach (string screen in SettingsScreens)
        {
            if (open(screen))
            {
                return screen;
            }
        }

        return null;
    }

    /// <summary>The hint about a maker's own performance mode; null while it does not help
    /// (<see cref="MakerModeHelps"/>).</summary>
    public static string? MakerModeHint(bool helps)
    {
        return helps ? Loc.Get("MMakerModeHint") : null;
    }
}
