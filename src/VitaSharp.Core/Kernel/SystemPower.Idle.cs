using VitaSharp.Core.Host;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Kernel;

/// <summary>
/// ScePower's own idle timers (3.74, read in the module, study only): slot 0 puts the system in standby (0x810068C4),
/// slot 2 turns the display off (0x810065EC); slot 1 dims the panel (0x8100667C), which is counted but not drawn.
/// SceAVConfig sets their times from /CONFIG/POWER_SAVING/suspend_interval: the display off at it, the standby 15 s
/// later, 0 = never. The bits of a tick's type are the slots it restarts (0 = all), so music, which ticks type 1, keeps
/// the system running with the display off.
/// <para>On the console they always run. Here they act only under the shell's power switch mode (the one that turns the
/// display off on a POWER press): a game started without the shell never loses its picture.</para>
/// <para>They are looked at by the thread that reads the system's buttons, in guest time. The slots of other modules
/// (kscePowerSetIdleCallback) are PowerKernel's.</para>
/// </summary>
public sealed partial class SystemPower
{
    /// <summary>The system's slots of <see cref="ScePowerState"/>'s idle timers.</summary>
    public const int StandbyTimer = 0, DimTimer = 1, DisplayOffTimer = 2;

    /// <summary>A slot's states: not checked yet, counting, fired, to fire at the next check.</summary>
    internal const byte IdleNotChecked = 0xFF, IdleCounting = 0, IdleFired = 1, IdleForced = 2;

    /// <summary>What a slot of the system has for a callback address (never a guest function's).</summary>
    internal const uint SystemIdleCallback = 1;

    /// <summary>A slot a tick of type 0 leaves alone; a slot no tick restarts while the shell keeps the display off.</summary>
    private const uint IdleFlagNotAll = 0x200, IdleFlagDisplay = 0x400;

    private const long SecondUs = 1_000_000;
    private const long StandbyAfterDisplayOffUs = 15 * SecondUs;
    private const int SystemIdleTimers = 3;

    /// <summary>How far from the centre a stick counts as moved (a controller at rest is not exactly there).</summary>
    private const int StickMoved = 32;

    private readonly string[] _idleResetBy = ["boot", "boot", "boot"];

    /// <summary>The shell decides when the display goes off.</summary>
    private bool ShellTurnsDisplayOff => ((Modes.PowerSwMode | Modes.PowerSwMode2) & DisplayOffOnPress) != 0;

    /// <summary>sceAVConfigSetAutoSuspend: a tick, then the display off after <paramref name="seconds"/> without one and
    /// the standby 15 s later; 0 = never.</summary>
    public void SetAutoSuspend(uint seconds, bool dims, string askedBy)
    {
        Tick(0, askedBy, systemOnly: true);
        long displayOffUs = seconds * SecondUs;
        long dimUs = seconds == 0 ? 0 : seconds == 60 ? 45 * SecondUs : 60 * SecondUs;
        SetSystemTimes(seconds == 0 ? 0 : displayOffUs + StandbyAfterDisplayOffUs, dimUs, displayOffUs, dims, askedBy);
    }

    /// <summary>sceAVConfigSetAutoSuspend2: every timer at <paramref name="seconds"/>, without a tick.</summary>
    public void SetIdleTimes(uint seconds, bool dims, string askedBy)
    {
        long timeUs = seconds * SecondUs;
        SetSystemTimes(timeUs, timeUs, timeUs, dims, askedBy);
    }

    private void SetSystemTimes(long standbyUs, long dimUs, long displayOffUs, bool dims, string askedBy)
    {
        lock (Modes)
        {
            SetSystemTime(StandbyTimer, standbyUs, 0, askedBy);
            SetSystemTime(DisplayOffTimer, displayOffUs, IdleFlagDisplay, askedBy);
            if (dims)
            {
                SetSystemTime(DimTimer, dimUs, IdleFlagDisplay, askedBy);
            }
        }

        Log.Info($"[power] idle: display off after {displayOffUs / SecondUs} s, standby after {standbyUs / SecondUs} s (0 = never; by {askedBy})");
    }

    private void SetSystemTime(int slot, long timeUs, uint flags, string askedBy)
    {
        if (Modes.IdleCallback[slot] == 0)
        {
            Modes.IdleCallback[slot] = SystemIdleCallback;
            Modes.IdleFlags[slot] = flags;
            Modes.IdleStartUs[slot] = GuestClock.Microseconds;
            Modes.IdleState[slot] = IdleCounting;
            _idleResetBy[slot] = askedBy;
        }

        if (Modes.IdleCallback[slot] == SystemIdleCallback)
        {
            Modes.IdleTimeoutUs[slot] = timeUs;
        }
    }

    /// <summary>kscePowerTick(type), which sceKernelPowerTick is: the slots in <paramref name="type"/> (0: all without
    /// flag 0x200) and those that share their time start over. True when one of them is another module's: its check is
    /// the caller's to arm. <paramref name="systemOnly"/> leaves those alone.</summary>
    public bool Tick(uint type, string by, bool systemOnly = false)
    {
        bool others = false;
        lock (Modes)
        {
            uint slots = type;
            for (int slot = 0; slot < ScePowerState.IdleTimerCount; slot++)
            {
                if (type == 0 && (Modes.IdleFlags[slot] & IdleFlagNotAll) == 0)
                {
                    slots |= 1u << slot;
                }
            }

            uint shared = 0;
            for (int slot = 0; slot < ScePowerState.IdleTimerCount; slot++)
            {
                if ((slots >> slot & 1) != 0)
                {
                    shared |= Modes.IdleShareMask[slot];
                }
            }

            slots |= shared;
            long now = GuestClock.Microseconds;
            for (int slot = 0; slot < ScePowerState.IdleTimerCount; slot++)
            {
                bool kept = (Modes.IdleFlags[slot] & IdleFlagDisplay) != 0 && ShellTurnsDisplayOff && !DisplayOn;
                if ((slots >> slot & 1) == 0 || kept)
                {
                    continue;
                }

                if (Modes.IdleCallback[slot] == SystemIdleCallback)
                {
                    Modes.IdleStartUs[slot] = now;
                    Modes.IdleState[slot] = IdleCounting;
                    _idleResetBy[slot] = by;
                }
                else if (!systemOnly)
                {
                    others |= Modes.IdleCallback[slot] != 0;
                    if (!Modes.IdleTickPending[slot])
                    {
                        Modes.IdleTickPending[slot] = true;
                        Modes.IdleStartUs[slot] = now;
                    }
                }
            }
        }

        return others;
    }

    /// <summary>The player did something on the PC: a button, a stick or a touch is a tick, as SceCtrl's and SceTouch's
    /// are.</summary>
    public void OnInput(IInputBackend input)
    {
        if (Modes.IdleCallback[StandbyTimer] != SystemIdleCallback)
        {
            return;
        }

        if (Moved(input.GetController(0)) || OtherPlayerMoved(input))
        {
            Tick(0, "the controls", systemOnly: true);
            return;
        }

        Span<TouchPoint> touch = stackalloc TouchPoint[1];
        if (input.GetTouches(false, touch) > 0 || input.GetTouches(true, touch) > 0)
        {
            Tick(0, "a touch", systemOnly: true);
        }
    }

    private static bool OtherPlayerMoved(IInputBackend input)
    {
        if (input is IMultiControllerInput controllers)
        {
            for (int index = 1; index < controllers.ControllerCount; index++)
            {
                if (Moved(controllers.GetPad(index)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool Moved(in ControllerState controller) =>
        controller.Buttons != VitaButtons.None || StickAway(controller.Lx) || StickAway(controller.Ly)
        || StickAway(controller.Rx) || StickAway(controller.Ry);

    private static bool StickAway(byte axis) => Math.Abs(axis - 128) > StickMoved;

    /// <summary>Turns the display off and goes to standby when their times passed.</summary>
    public void CheckIdle()
    {
        if (Suspended)
        {
            return;
        }

        ResumeWaitingStandby();
        if (!ShellTurnsDisplayOff)
        {
            RestartSystemTimers();
            return;
        }

        if (TakeIdle(DisplayOffTimer))
        {
            SetDisplay(false, "inactivity");
        }

        if (TakeIdle(StandbyTimer))
        {
            Log.Info("[power] inactivity: standby");
            Suspend();
        }
    }

    /// <summary>Without the shell the time does not count: none of it has passed when the shell takes over.</summary>
    private void RestartSystemTimers()
    {
        lock (Modes)
        {
            for (int slot = 0; slot < SystemIdleTimers; slot++)
            {
                if (Modes.IdleCallback[slot] == SystemIdleCallback)
                {
                    Modes.IdleStartUs[slot] = GuestClock.Microseconds;
                }
            }
        }
    }

    private bool TakeIdle(int slot)
    {
        lock (Modes)
        {
            byte state = Modes.IdleState[slot];
            if (Modes.IdleCallback[slot] != SystemIdleCallback || Modes.IdleTimeoutUs[slot] == 0 || state == IdleFired)
            {
                return false;
            }

            if (state != IdleForced && GuestClock.Microseconds - Modes.IdleStartUs[slot] < Modes.IdleTimeoutUs[slot])
            {
                return false;
            }

            Modes.IdleState[slot] = IdleFired;
            return true;
        }
    }

    private string IdleLine() =>
        !ShellTurnsDisplayOff ? "idle timers off (no shell)" : $"idle: display off {IdleLeft(DisplayOffTimer)}, standby {IdleLeft(StandbyTimer)}";

    private string IdleLeft(int slot)
    {
        lock (Modes)
        {
            long timeoutUs = Modes.IdleTimeoutUs[slot];
            if (Modes.IdleCallback[slot] != SystemIdleCallback || timeoutUs == 0)
            {
                return "never";
            }

            long leftUs = Math.Max(0, Modes.IdleStartUs[slot] + timeoutUs - GuestClock.Microseconds);
            string left = Modes.IdleState[slot] == IdleFired ? "done" : $"in {leftUs / SecondUs} s";
            return $"{left} of {timeoutUs / SecondUs} s (reset by {_idleResetBy[slot]})";
        }
    }
}
