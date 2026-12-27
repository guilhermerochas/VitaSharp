using Android.App;
using Android.Content;
using Android.OS;
using VitaSharp.Core.Util;
using VitaSharp.Mobile.Core.Performance;

namespace VitaSharp.Android.Game;

/// <summary>
/// The game process's side of the Android game APIs (docs/android/README.md, "CPU cores and ADPF"):
/// <list type="bullet">
/// <item><b>Game state</b> (API 33+, <c>GameManager.setGameState</c>): loading (the boot, a load state) or gameplay,
/// so the system and the OEM game service (HyperOS Game Turbo, Samsung Game Booster) can boost loads and know a
/// loading screen from play.</item>
/// <item><b>Game mode</b> (API 31+, game_mode_config.xml): performance or battery, set by the user in the system's game
/// dashboard or by the OEM game service, read every few seconds because it can change while the game runs. Battery
/// mode asks the ADPF session for efficient cores and clocks (API 35+ <c>setPreferPowerEfficiency</c>); standard and
/// performance ask for speed.</item>
/// <item><b>Thermal headroom</b> (API 30+): logged every 30 s next to the PERF lines (how close the phone is to
/// throttling: 1.0 = severe throttling), with the thermal status, the battery's temperature and the power source
/// (<see cref="ThermalLine"/>).</item>
/// </list>
/// The game state and the battery-mode wish need <c>VITASHARP_ANDROID_GAME_STATE=1</c> (A/B; the mode and the thermal
/// line are always logged). Best effort: a failing call is logged once and ignored.
/// </summary>
public sealed class NativeGameState
{
    readonly GameManager? _games;
    readonly PowerManager? _power;
    readonly Context _context;
    bool _batteryFailed;
    int _mode = -1;
    int _loading = -1;
    float _headroom = float.NaN;
    bool? _powerSaving;
    bool _failed;
    readonly bool _enabled = System.Environment.GetEnvironmentVariable(EnvVars.AndroidGameState)?.Trim() is "1" or "on" or "true" or "yes";

    public NativeGameState(Context context)
    {
        _context = context;
        if (OperatingSystem.IsAndroidVersionAtLeast(31))
            _games = context.GetSystemService(Context.GameService) as GameManager;
        _power = context.GetSystemService(Context.PowerService) as PowerManager;
    }

    /// <summary>The current game mode is battery (or the ADPF session should otherwise prefer efficiency).</summary>
    public bool PreferPowerEfficiency => _enabled && _mode == 3; // GameManager.GAME_MODE_BATTERY

    /// <summary>The phone was told to save battery: the battery saver or the battery game mode; null when neither is on
    /// and the saver is unknown.</summary>
    public bool? PowerSaving => _mode == 3 ? true : _powerSaving; // GameManager.GAME_MODE_BATTERY

    /// <summary>The thermal status of the last <see cref="PollLimits"/> (0 before API 29).</summary>
    public int ThermalStatus { get; private set; }

    /// <summary>Reads the battery saver (it can turn itself on while the game runs) and the thermal status.</summary>
    public void PollLimits()
    {
        if (_power == null)
        {
            return;
        }

        if (OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            ThermalStatus = (int)_power.CurrentThermalStatus;
        }

        bool saving = _power.IsPowerSaveMode;
        if (saving != _powerSaving)
        {
            _powerSaving = saving;
            Log.Info($"Android battery saver: {(saving ? "on" : "off")}");
        }
    }

    /// <summary>Reads the game mode; true when it changed (the first read counts as a change).</summary>
    public bool PollMode()
    {
        if (_games == null || !OperatingSystem.IsAndroidVersionAtLeast(31))
            return false;
        int mode = (int)_games.GameMode;
        if (mode == _mode)
            return false;
        _mode = mode;
        Log.Info($"Android game mode: {ModeName(mode)}" + (PreferPowerEfficiency ? " (ADPF prefers power efficiency)" : ""));
        return true;
    }

    static string ModeName(int mode) => mode switch
    {
        1 => "standard",
        2 => "performance",
        3 => "battery",
        4 => "custom",
        _ => $"unsupported ({mode})",
    };

    /// <summary>GameManager.setGameState: loading or gameplay (only changes are sent).</summary>
    public void SetLoading(bool loading)
    {
        int v = loading ? 1 : 0;
        if (!_enabled || v == _loading || _failed || _games == null || !OperatingSystem.IsAndroidVersionAtLeast(33))
            return;
        _loading = v;
        try
        {
            // MODE_GAMEPLAY_UNINTERRUPTIBLE: the player is in the game (a phone call or notification interrupts play)
            using var state = new GameState(loading, (int)GameStateMode.GameplayUninterruptible);
            _games.SetGameState(state);
            if (loading)
                Log.Info("Android game state: loading");
        }
        catch (Exception e)
        {
            _failed = true;
            Log.Warn($"GameManager.setGameState failed: {e.Message}");
        }
    }

    /// <summary>Keeps the headroom of now for the next <see cref="LogThermal"/>: the system answers one question every
    /// 10 s and NaN to a second one right after, so asking for both values at once never gave either.</summary>
    public void ReadHeadroom()
    {
        if (_power != null && OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            _headroom = _power.GetThermalHeadroom(0);
            HostClusters.SetThermalHeadroom(_headroom);
        }
    }

    /// <summary>One line with the thermal status, the last headroom read (<see cref="ReadHeadroom"/>, 15 s before), the
    /// one forecast for 10 s from now, and the battery's temperature and power source of now.</summary>
    public void LogThermal()
    {
        if (_power == null || !OperatingSystem.IsAndroidVersionAtLeast(30))
            return;
        float soon = _power.GetThermalHeadroom(10);
        ReadBattery(out int? temperature, out int? plugged);
        Log.Info(ThermalLine.Format(_power.CurrentThermalStatus.ToString(), _headroom, soon, temperature, plugged));
    }

    // the sticky battery broadcast: no receiver is registered and no permission is needed
    void ReadBattery(out int? temperatureTenths, out int? plugged)
    {
        temperatureTenths = null;
        plugged = null;
        try
        {
            using var filter = new IntentFilter(Intent.ActionBatteryChanged);
            using Intent? battery = _context.RegisterReceiver(null, filter);
            if (battery == null)
            {
                return;
            }

            if (battery.HasExtra(BatteryManager.ExtraTemperature))
            {
                temperatureTenths = battery.GetIntExtra(BatteryManager.ExtraTemperature, 0);
            }

            if (battery.HasExtra(BatteryManager.ExtraPlugged))
            {
                plugged = battery.GetIntExtra(BatteryManager.ExtraPlugged, 0);
            }
        }
        catch (Java.Lang.RuntimeException e)
        {
            if (!_batteryFailed)
            {
                _batteryFailed = true;
                Log.Warn($"Battery state not read: {e.Message}");
            }
        }
    }
}
