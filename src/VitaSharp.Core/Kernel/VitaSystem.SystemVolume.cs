using VitaSharp.Core.Util;

namespace VitaSharp.Core.Kernel;

/// <summary>The volume bar the system shows over the screen: open or closed, the volume 0..30 and the mute.</summary>
public readonly record struct SystemVolumeIndicator(bool Visible, int Volume, bool Muted)
{
    /// <summary>The bar as one line of text (a host that draws it with its own widgets): the speaker (crossed out while
    /// muted), the 30 steps filled up to the volume and the number.</summary>
    public string BarText()
    {
        int filled = Muted ? 0 : Math.Clamp(Volume, 0, 30);
        string speaker = Muted ? "\U0001F507" : "\U0001F50A";
        return $"{speaker} {new string('\u25AE', filled)}{new string('\u25AF', 30 - filled)} {filled}";
    }
}

/// <summary>
/// The volume buttons where the firmware's shell does not run (a game booted on its own). On the console the shell
/// always runs and does this (shell.self FUN_8114547a, <see cref="SystemVolumeKeys"/>): each press steps the system
/// volume 0..30 (sceAVConfigSetSystemVol, which sets the codec's output level), shows the volume bar over whatever is on
/// screen, both buttons held mute the sound, and the volume is written to the registry (/CONFIG/SOUND/main_volume) when
/// the bar closes; at boot SceAVConfig applies the registry's volume. Without the shell the system does the same for the
/// buttons, so the level heard and the bar are the console's; with the shell nothing here runs (the firmware decides).
/// </summary>
public sealed partial class VitaSystem
{
    /// <summary>The handheld's volume when the registry has none (sceAVConfigGetSystemVol's default).</summary>
    public const int DefaultSystemVolume = 20;

    private string? _volumeRegistryRoot;

    /// <summary>The sound is muted (both volume buttons held, sceAVConfigMuteOn): the output is silent until a volume
    /// button is pressed again.</summary>
    public bool SystemMuted { get; private set; }

    /// <summary>The volume bar as it is now.</summary>
    public SystemVolumeIndicator VolumeIndicator { get; private set; }

    /// <summary>Raised when the volume bar opens, changes or closes (the host draws it over the game).</summary>
    public event Action<SystemVolumeIndicator>? VolumeIndicatorChanged;

    /// <summary>A system booted without the shell (a game alone): SceAVConfig applies the registry's volume at boot, so
    /// the level chosen in an earlier session is the one heard. The reference level (gain 1) is the handheld's default
    /// volume (<see cref="DefaultSystemVolume"/>): the codec's step size is not known, so above it nothing gets louder.
    /// The volume buttons are handled by the system from here on (<see cref="OnVolumeKey"/>).</summary>
    public void UseSystemVolumeWithoutShell(string fsRoot)
    {
        _volumeRegistryRoot = fsRoot;
        if (SystemVolume >= 0)
        {
            return;
        }

        bool stored = Firmware.Registry.For(fsRoot).TryGetInt("/CONFIG/SOUND", "main_volume", out int volume) && (uint)volume <= 30;
        StartVolume = DefaultSystemVolume;
        SetSystemVolume(stored ? volume : DefaultSystemVolume, "the registry at boot (no shell: the system plays its part)");
    }

    /// <summary>What the volume buttons asked for, where the shell does not run (the shell's FUN_8114547a).</summary>
    public void OnVolumeKey(VolumeKeyAction action)
    {
        if (action == VolumeKeyAction.None)
        {
            return;
        }

        if (SystemVolume < 0)
        {
            StartVolume = DefaultSystemVolume;
            SetSystemVolume(DefaultSystemVolume, "the volume buttons (no volume set before)");
        }

        switch (action)
        {
            case VolumeKeyAction.Up:
            case VolumeKeyAction.Down:
                if (SystemMuted)
                {
                    // muted, a press only sets the same volume again: the sound comes back at it
                    SetMuted(false, "a volume button");
                }
                else
                {
                    SetSystemVolume(Math.Clamp(SystemVolume + (action == VolumeKeyAction.Up ? 1 : -1), 0, 30), "the volume buttons (no shell)");
                }

                ShowVolume(true);
                break;
            case VolumeKeyAction.Mute:
                SetMuted(true, "both volume buttons held");
                ShowVolume(true);
                break;
            case VolumeKeyAction.Close:
                if (_volumeRegistryRoot != null)
                {
                    Firmware.Registry.For(_volumeRegistryRoot).SetInt("/CONFIG/SOUND", "main_volume", SystemVolume);
                    Log.Info($"[avconfig] system volume {SystemVolume} written to the registry (main_volume)");
                }

                ShowVolume(false);
                break;
        }
    }

    /// <summary>SceAVConfig's mute (sceAVConfigMuteOn sets it; the next sceAVConfigSetSystemVol clears it): the output is
    /// silent while it is on.</summary>
    public void SetSystemMute(bool muted, string by)
    {
        if (muted == SystemMuted)
        {
            return;
        }

        SetMuted(muted, by);
    }

    private void SetMuted(bool muted, string by)
    {
        SystemMuted = muted;
        SystemVolumeGain = muted ? 0f : GainOfSystemVolume(SystemVolume, StartVolume);
        Log.Info($"[avconfig] sound {(muted ? "muted" : "unmuted")} by {by}");
    }

    private void ShowVolume(bool visible)
    {
        var indicator = new SystemVolumeIndicator(visible, SystemVolume, SystemMuted);
        VolumeIndicator = indicator;
        VolumeIndicatorChanged?.Invoke(indicator);
    }

    /// <summary>The line of a capture (F8): the system volume, the mute, the bar and who handles the buttons.</summary>
    public string VolumeCaptureLine() =>
        $"volume: {(SystemVolume < 0 ? "none set (full level)" : $"{SystemVolume}/30")}{(SystemMuted ? ", muted" : "")}, output gain "
        + SystemVolumeGain.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)
        + $", bar {(VolumeIndicator.Visible ? "open" : "closed")}; buttons handled by {(Shell == null ? "the system (no shell)" : "the shell")}"
        + $"; standby {(Power.Suspended ? "yes (the game paused, the panel dark)" : "no")}";
}
