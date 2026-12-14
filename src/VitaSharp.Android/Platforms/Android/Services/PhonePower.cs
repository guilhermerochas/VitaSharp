using Android.App;
using Android.Content;
using Android.OS;
using VitaSharp.Core.Util;
using VitaSharp.Mobile.Core.Performance;

namespace VitaSharp.Android.Services;

/// <summary>The phone's side of <see cref="PowerSavingNotice"/>: reads the battery saver and opens its screen. No
/// permission is needed, and the app never changes the option.</summary>
public static class PhonePower
{
    /// <summary>Whether the battery saver is on; null when the phone does not tell.</summary>
    public static bool? IsPowerSaving(Context context)
    {
        try
        {
            return (context.GetSystemService(Context.PowerService) as PowerManager)?.IsPowerSaveMode;
        }
        catch (Java.Lang.RuntimeException e)
        {
            Log.Warn($"Battery saver not read: {e.Message}");
            return null;
        }
    }

    /// <summary>Whether the phone's game mode for this app is the battery one (API 31+).</summary>
    public static bool IsBatteryGameMode(Context context)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(31))
        {
            return false;
        }

        try
        {
            return context.GetSystemService(Context.GameService) is GameManager games && (int)games.GameMode == 3; // GAME_MODE_BATTERY
        }
        catch (Java.Lang.RuntimeException e)
        {
            Log.Warn($"Game mode not read: {e.Message}");
            return false;
        }
    }

    /// <summary>"charging" or "on battery", for the log.</summary>
    public static string ChargeState(Context context)
    {
        try
        {
            if (context.GetSystemService(Context.BatteryService) is BatteryManager battery)
            {
                return battery.IsCharging ? "charging" : "on battery";
            }
        }
        catch (Java.Lang.RuntimeException e)
        {
            Log.Warn($"Charge state not read: {e.Message}");
        }

        return "charge unknown";
    }

    /// <summary>Opens the battery saver's screen, or the closest one this phone has; false when none opened.</summary>
    public static bool OpenSettings(Activity activity)
    {
        string? opened = PowerSavingNotice.OpenFirst(screen => TryOpen(activity, screen));
        Log.Info(opened != null ? $"Battery saver notice: opened {opened}" : "Battery saver notice: no settings screen opened");
        return opened != null;
    }

    // started and caught, not asked first: package visibility (API 30+) hides activities from resolveActivity. Any
    // refusal of the system counts: the caller is an async void, where an exception closes the app
    static bool TryOpen(Activity activity, string action)
    {
        try
        {
            activity.StartActivity(new Intent(action));
            return true;
        }
        catch (Java.Lang.RuntimeException e)
        {
            Log.Info($"Battery saver notice: {action} not available ({e.GetType().Name})");
            return false;
        }
    }
}
