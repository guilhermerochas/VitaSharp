using System.Diagnostics;
using VitaSharp.Core.Host;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Kernel;

/// <summary>
/// The system's power side: the POWER button (<see cref="PowerButtonTracker"/>), the power callbacks
/// (<see cref="PowerCallbacks"/>), the idle timers (SystemPower.Idle.cs), standby (the console's suspend:
/// scePowerRequestSuspend) and power off (scePowerRequestStandby, or POWER held until the kernel turns the system off).
/// <para>What a short POWER press does is the power switch mode's (ScePower 0x81001C4C, <see cref="PressMode"/>): the
/// kernel starts at "suspend", which is what a game launched directly gets; the shell sets "display off" once it runs
/// (vshPowerSetPowerSwMode(4)) and reacts to the display going off by asking for the power save mode
/// (sceAppMgrSetPowerSaveMode). A hold is notified, and the shell opens its power menu from it (on the PS TV it turns
/// the system off); without the shell the system does the same itself (<see cref="Menu"/>).</para>
/// <para>Display off (ScePower 0x8100644C): the panel is dark and the buttons and the touch panels read nothing, the
/// system runs on (music plays), and the next POWER or PS press only turns it on.</para>
/// <para>Standby stops the emulation (<see cref="EmulationPause"/>; the guest clock stops) until POWER is pressed
/// again. The state carries SYSTEM_SUSPEND while suspended; on the way back the processes are told SYSTEM_RESUMING
/// (a state bit) and then SYSTEM_RESUME (an event), which applications get with their mask.</para>
/// </summary>
public sealed partial class SystemPower : IDisposable
{
    private const int PollMs = 10;
    private const string StandbyReason = "standby";

    private readonly object _lock = new();
    private Thread? _poller;
    private volatile bool _stop;
    private Func<IInputBackend?>? _input;
    private bool _wasPowerDown;
    private bool _wasPsDown;
    private bool _holdSeen;

    /// <summary>The bits of the power switch mode a short POWER press looks at.</summary>
    private const uint SuspendOnPress = 2;
    private const uint DisplayOffOnPress = 4;

    /// <summary>What ScePower keeps for the system (the power switch mode among it).</summary>
    public ScePowerState Modes { get; } = new();

    public PowerCallbacks Callbacks { get; } = new();
    public PowerButtonTracker Button { get; } = new();

    /// <summary>The system is in standby.</summary>
    public bool Suspended { get; private set; }

    /// <summary>The panel is lit. Off: a dark screen, no buttons and no touch for anyone; the programs go on.</summary>
    public bool DisplayOn { get; private set; } = true;

    /// <summary>The panel shows a picture: the display is on and the system is not in standby (the console's standby
    /// turns the panel off with everything else).</summary>
    public bool PanelLit => DisplayOn && !Suspended;

    /// <summary>Raised when standby darkens the panel (before the emulation stops) and when its end lights it again.</summary>
    public event Action? PanelChanged;

    /// <summary>Who turned the display on or off last ("boot" before anyone did).</summary>
    public string DisplaySetBy { get; private set; } = "boot";

    /// <summary>The shell's power save mode (sceAppMgrSetPowerSaveMode) and who set it last.</summary>
    public string PowerSaveMode { get; private set; } = "off (never set)";

    /// <summary>The power save mode holds the application in front suspended.</summary>
    public bool ApplicationHeld { get; private set; }

    /// <summary>The line of a capture (F8): the display, the power save mode and who asked for each.</summary>
    public string CaptureLine() =>
        $"power: display {(DisplayOn ? "on" : "off")} (by {DisplaySetBy}); power save mode {PowerSaveMode}; POWER press: {PressMode()}; {IdleLine()}{LockLine()}";

    /// <summary>Raised after the display went on (true) or off (false).</summary>
    public event Action<bool>? DisplayChanged;

    /// <summary>Raised after the system goes to standby (true) or comes back from it (false).</summary>
    public event Action<bool>? StandbyChanged;

    /// <summary>Raised once when the system turns off: the session is over (the host closes the game).</summary>
    public event Action? PoweredOff;

    /// <summary>
    /// Raised once when the system reboots (kscePowerRequestSoftReset, the syscon's cold or soft reset): on the console
    /// the syscon resets the application processor and the boot runs again, so everything in memory is gone and the
    /// system starts from its boot target (the shell, or the title it was started with). The host ends this session
    /// and boots a new one with the same target in the same window or screen, without closing the application.
    /// </summary>
    public event Action? Rebooted;

    private int _poweredOff;
    private int _rebooted;

    /// <summary>Starts reading the POWER button from <paramref name="input"/> (the host's controller, port 0) on a host
    /// thread, which keeps running while the emulation is in standby.</summary>
    public void Start(Func<IInputBackend?> input, Func<bool>? shellRunning = null)
    {
        lock (_lock)
        {
            if (_poller != null)
            {
                return;
            }

            _input = input;
            ShellRunning ??= shellRunning;
            _stop = false;
            _poller = new Thread(Poll)
            {
                IsBackground = true,
                Name = "System buttons",
            };
            _poller.Start();
        }
    }

    private void Poll()
    {
        long frequency = Stopwatch.Frequency;
        while (!_stop)
        {
            try
            {
                if (_input?.Invoke() is { } input)
                {
                    long nowUs = Stopwatch.GetTimestamp() * 1_000_000 / frequency;
                    OnHostButtons(input.GetController(0).Buttons, nowUs);
                    OnInput(input);
                }

                CheckIdle();
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Log.Warn($"[power] button poll: {e.Message}");
            }

            Thread.Sleep(PollMs);
        }
    }

    /// <summary>Whether the firmware's shell runs (the system sets it when it starts the poller; a test sets it).</summary>
    public Func<bool>? ShellRunning { get; set; }

    /// <summary>The volume buttons where the shell does not run (the shell's own reading of them,
    /// <see cref="SystemVolumeKeys"/>).</summary>
    public SystemVolumeKeys VolumeKeys { get; } = new();

    /// <summary>Raised with what the volume buttons asked for while the firmware's shell does not run (the system then
    /// does what the shell does on the console: <see cref="VitaSystem.OnVolumeKey"/>).</summary>
    public event Action<VolumeKeyAction>? VolumeKeyPressed;

    /// <summary>Whether the sound is muted, for the volume buttons' mute (the system sets it; a test may).</summary>
    public Func<bool>? Muted { get; set; }

    /// <summary>The power menu the system opens on a POWER hold when no shell runs (with the shell, its own).</summary>
    public SystemPowerMenu Menu { get; } = new();

    /// <summary>One sample of the host's buttons (the poller's, or a test's with its own clock). The host's POWER key
    /// reaches the button thread in every mode, as the console's does: with the firmware's shell running, the shell's
    /// power switch mode decides (display off, its power menu); a game booted on its own gets the kernel's own (a press
    /// puts the system in standby, the next press brings it back where it was; held until the kernel's power off, the
    /// session ends). Without the shell the volume buttons are read here as the shell reads them
    /// (<see cref="VolumeKeyPressed"/>); with it, the shell reads them itself (Ctrl).</summary>
    public void OnHostButtons(VitaButtons buttons, long nowUs)
    {
        if (Menu.IsOpen && !Suspended)
        {
            if (Menu.Update(buttons) == PowerMenuItem.PowerOff)
            {
                Log.Info("[power] power menu: Power Off");
                PowerOff();
            }
        }

        if (ShellRunning?.Invoke() != true && !Suspended && DisplayOn)
        {
            VolumeKeyAction action = VolumeKeys.Update(buttons, nowUs, Muted?.Invoke() == true);
            if (action != VolumeKeyAction.None)
            {
                VolumeKeyPressed?.Invoke(action);
            }
        }

        _holdSeen = false;
        OnButtons(buttons, nowUs);
        if (_holdSeen && ShellRunning?.Invoke() != true && !Suspended && !Menu.IsOpen && Volatile.Read(ref _poweredOff) == 0)
        {
            // the shell's power callback (shell.self 3.74 FUN_8123607e) opens its power menu on the hold, or on the PS TV
            // asks for the power off; without the shell the system does the same
            if (Menu.PsTv)
            {
                Log.Info("[power] POWER held 2 s on a PS TV: the system turns off");
                PowerOff();
            }
            else
            {
                Menu.Open(buttons);
            }
        }
    }

    /// <summary>One sample of the buttons (the poller's, or a test's with its own clock).</summary>
    public void OnButtons(VitaButtons buttons, long nowUs)
    {
        bool powerDown = (buttons & VitaButtons.PowerButton) != 0;
        bool psDown = (buttons & VitaButtons.PsButton) != 0;
        bool pressed = powerDown && !_wasPowerDown;
        bool psPressed = psDown && !_wasPsDown;
        _wasPowerDown = powerDown;
        _wasPsDown = psDown;
        if (Suspended)
        {
            // the power button wakes the system (syscon); that press is not one of its own
            if (pressed)
            {
                Button.IgnoreUntilReleased();
                Resume();
            }

            return;
        }

        if (!DisplayOn && (pressed || psPressed))
        {
            Button.WakeDisplay(buttons, nowUs);
            SetDisplay(true, psPressed ? "the PS button" : "the POWER button");
            return;
        }

        uint events = Button.Update(buttons, nowUs, out bool powerOff);
        if (events == PowerEvents.ButtonPowerPress)
        {
            PowerPressed();
        }
        else if (events != 0)
        {
            Notify(events);
            _holdSeen |= (events & PowerEvents.ButtonPowerHold) != 0;
        }

        if (powerOff)
        {
            Log.Info("[power] POWER held: the kernel turns the system off");
            PowerOff();
        }
    }

    private void Notify(uint events)
    {
        Log.Info($"[power] button event 0x{events:X8} -> {Callbacks.Listeners(events)}");
        Callbacks.Post(0, 0, events);
    }

    /// <summary>A short POWER press, as the power switch mode says.</summary>
    private void PowerPressed()
    {
        uint mode = Modes.PowerSwMode | Modes.PowerSwMode2;
        if ((mode & DisplayOffOnPress) != 0)
        {
            // the firmware's button thread notifies both before any callback runs: the shell sees one notification
            // with the display off and the press in it (it tells a press from an idle timeout by that)
            SetDisplay(false, "the POWER button", PowerEvents.ButtonPowerPress);
        }
        else
        {
            Notify(PowerEvents.ButtonPowerPress);
            if ((mode & SuspendOnPress) != 0)
            {
                Suspend();
            }
        }
    }

    private string PressMode()
    {
        uint mode = Modes.PowerSwMode | Modes.PowerSwMode2;
        return (mode & DisplayOffOnPress) != 0 ? "turns the display off" : (mode & SuspendOnPress) != 0 ? "standby" : "only notified";
    }

    /// <summary>Turns the panel on or off (scePowerRequestDisplayOn/Off, the POWER button), with the notification of it
    /// and <paramref name="events"/>. Asked for what it already is: nothing.</summary>
    public void SetDisplay(bool on, string askedBy, uint events = 0)
    {
        lock (_lock)
        {
            if (DisplayOn == on)
            {
                return;
            }

            DisplayOn = on;
            DisplaySetBy = askedBy;
            _standbyWaits &= !on; // the player is back
        }

        Log.Info($"[power] display {(on ? "on" : "off")} (by {askedBy})");
        if (on)
        {
            Callbacks.Post(PowerEvents.AppSuspend, 0, PowerEvents.AppResuming | events);
            Tick(0, askedBy, systemOnly: true);
        }
        else
        {
            Callbacks.Post(PowerEvents.AppResuming, PowerEvents.AppSuspend, events);
        }

        DisplayChanged?.Invoke(on);
    }

    /// <summary>Notes the shell's power save mode, for the log and the captures.</summary>
    public void NotePowerSaveMode(bool enabled, bool suspendsApplication, string askedBy)
    {
        ApplicationHeld = enabled && suspendsApplication;
        PowerSaveMode = $"{(enabled ? "on" : "off")}{(enabled && suspendsApplication ? ", the application in front suspended" : "")} (by {askedBy})";
        Log.Info($"[power] power save mode {PowerSaveMode}");
    }

    /// <summary>Standby (scePowerRequestSuspend, a POWER press, inactivity): the emulation stops until POWER is pressed
    /// again. While a program holds a power lock, it waits for the release.</summary>
    public void Suspend()
    {
        lock (_lock)
        {
            if (Suspended || WaitsForLocks())
            {
                return;
            }

            Callbacks.Post(0, PowerEvents.SystemSuspend, 0);
            Suspended = true;
        }
        Log.Info("[power] standby");
        Menu.Close("standby");
        PanelChanged?.Invoke();
        EmulationPause.Pause(StandbyReason, @internal: true);
        StandbyChanged?.Invoke(true);
    }

    /// <summary>Back from standby: the emulation runs again and the processes are told the system resumed.</summary>
    public void Resume()
    {
        lock (_lock)
        {
            if (!Suspended)
            {
                return;
            }

            Suspended = false;
        }
        Log.Info("[power] resume from standby");
        EmulationPause.Resume(StandbyReason);
        PanelChanged?.Invoke();
        Callbacks.Post(PowerEvents.SystemSuspend, PowerEvents.SystemResuming, 0);
        SetDisplay(true, "the end of standby"); // it may have been off before (0x8100181C)
        Tick(0, "the end of standby", systemOnly: true);
        Callbacks.Post(PowerEvents.SystemResuming, 0, PowerEvents.SystemResume);
        StandbyChanged?.Invoke(false);
    }

    /// <summary>The system turns off (scePowerRequestStandby, POWER held): the session ends.</summary>
    public void PowerOff()
    {
        if (Interlocked.Exchange(ref _poweredOff, 1) != 0)
        {
            return;
        }

        if (Suspended)
        {
            Resume();
        }

        Log.Info("[power] power off: the session ends");
        Menu.Close("power off");
        PoweredOff?.Invoke();
    }

    /// <summary>The system reboots: the session ends and the host boots the system again (<see cref="Rebooted"/>). A
    /// host that cannot boot again (none listens) ends the session as at power off.</summary>
    public void Reboot()
    {
        if (Volatile.Read(ref _poweredOff) != 0 || Interlocked.Exchange(ref _rebooted, 1) != 0)
        {
            return;
        }

        if (Suspended)
        {
            Resume();
        }

        Action? rebooted = Rebooted;
        if (rebooted == null)
        {
            Log.Info("[power] reboot: no host boots the system again: the session ends");
            PowerOff();
            return;
        }

        Log.Info("[power] reboot: the session ends and the system boots again");
        rebooted();
    }

    public void Dispose()
    {
        Thread? poller;
        lock (_lock)
        {
            _stop = true;
            poller = _poller;
            _poller = null;
        }
        poller?.Join(1000);
    }
}
