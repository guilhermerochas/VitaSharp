using VitaSharp.Core.Host;

namespace VitaSharp.Core.Kernel;

/// <summary>
/// The POWER and PS button decisions of ScePower's button thread (FW 3.74 os0:kd/bootimage.skprx), on the buttons word and a
/// clock in microseconds:
/// <list type="bullet">
/// <item>released before the standby push time (2 s by default, vshPowerSetStandbyButtonPushTime): POWER_PRESS (the
/// shell puts the system in standby);</item>
/// <item>still held at the push time: POWER_HOLD (the shell's power menu); still held at 4 s after the press (when the
/// push time is shorter than 4 s; else 4 s after the hold): the kernel turns the system off;</item>
/// <item>PS held as well while POWER is down: PS+POWER (0x08000000), and nothing else until both are released;</item>
/// <item>PS alone: PS_PRESS (0x20000000) when it is released before its push time (1 s, vshPowerSetPsButtonPushTime),
/// PS_HOLD (0x10000000) when it is still down then, PS_START_PRESS (0x04000000) with START down. The shell's power
/// callback (shell.self 0x8123607E) does what the PS button does on the console from them: the LiveArea of the
/// application in front, the index of open pages from a LiveArea or the home screen, the quick menu on a hold.</item>
/// </list>
/// The firmware waits on the controller driver's button events; here every sample of the buttons is one call to
/// <see cref="Update"/>, so a test drives it with its own clock.
/// </summary>
public sealed class PowerButtonTracker
{
    public const long DefaultStandbyPushTimeUs = 2_000_000;
    private const long PowerOffAfterPressUs = 4_000_000;

    private enum Phase
    {
        Idle,
        Pressed,
        Held,
        PsPressed,
        WaitRelease,
    }

    public const long DefaultPsPushTimeUs = 1_000_000;

    private Phase _phase;
    private long _pressedAtUs;
    private long _powerOffAtUs;

    /// <summary>The press that is down turned the display on: its release is not a press.</summary>
    private bool _wakingPress;

    /// <summary>How long POWER must stay down to be a hold, in microseconds.</summary>
    public long StandbyPushTimeUs { get; set; } = DefaultStandbyPushTimeUs;

    /// <summary>How long PS must stay down to be a hold, in microseconds.</summary>
    public long PsPushTimeUs { get; set; } = DefaultPsPushTimeUs;

    /// <summary>The press that woke the system from standby is not a press of its own: nothing until it is released.</summary>
    public void IgnoreUntilReleased() => _phase = Phase.WaitRelease;

    /// <summary>A press of POWER or PS found the display off and turned it on: released early it is no press; held on,
    /// it is a hold (ScePower 0x81001C4C).</summary>
    public void WakeDisplay(VitaButtons buttons, long nowUs)
    {
        _phase = (buttons & VitaButtons.PsButton) != 0 ? Phase.PsPressed : Phase.Pressed;
        _pressedAtUs = nowUs;
        _wakingPress = true;
    }

    /// <summary>One sample of the buttons at <paramref name="nowUs"/>: the power callback events it produces (0 when
    /// none), and whether the kernel turns the system off now.</summary>
    public uint Update(VitaButtons buttons, long nowUs, out bool powerOff)
    {
        powerOff = false;
        bool power = (buttons & VitaButtons.PowerButton) != 0;
        bool ps = (buttons & VitaButtons.PsButton) != 0;
        switch (_phase)
        {
            case Phase.Idle:
                _wakingPress = false;
                if (ps)
                {
                    _phase = Phase.PsPressed;
                    _pressedAtUs = nowUs;
                    return PsCombination(power, buttons);
                }

                if (!power)
                {
                    return 0;
                }

                _phase = Phase.Pressed;
                _pressedAtUs = nowUs;
                return 0;
            case Phase.Pressed:
                if (power && ps)
                {
                    _phase = Phase.WaitRelease;
                    return PowerEvents.ButtonPsPowerPress;
                }

                if (!power)
                {
                    _phase = Phase.Idle;
                    return _wakingPress ? 0 : PowerEvents.ButtonPowerPress;
                }

                if (nowUs - _pressedAtUs < StandbyPushTimeUs)
                {
                    return 0;
                }

                _phase = Phase.Held;
                long more = StandbyPushTimeUs < PowerOffAfterPressUs ? PowerOffAfterPressUs - StandbyPushTimeUs : PowerOffAfterPressUs;
                _powerOffAtUs = _pressedAtUs + StandbyPushTimeUs + more;
                return PowerEvents.ButtonPowerHold;
            case Phase.PsPressed:
                if (!ps)
                {
                    _phase = Phase.Idle;
                    return _wakingPress ? 0 : PowerEvents.ButtonPsPress;
                }

                uint combination = PsCombination(power, buttons);
                if (combination == 0 && nowUs - _pressedAtUs >= PsPushTimeUs)
                {
                    _phase = Phase.WaitRelease;
                    return PowerEvents.ButtonPsHold;
                }

                return combination;
            case Phase.Held:
                if (!power)
                {
                    _phase = Phase.Idle;
                    return 0;
                }

                if (nowUs >= _powerOffAtUs)
                {
                    _phase = Phase.WaitRelease;
                    powerOff = true;
                }

                return 0;
            default:
                if (!power && !ps)
                {
                    _phase = Phase.Idle;
                }

                return 0;
        }
    }

    /// <summary>PS is down: the event of PS with POWER or START (nothing else comes until PS and POWER are released),
    /// 0 for PS alone.</summary>
    private uint PsCombination(bool power, VitaButtons buttons)
    {
        if (power)
        {
            _phase = Phase.WaitRelease;
            return PowerEvents.ButtonPsPowerPress;
        }

        if ((buttons & VitaButtons.Start) != 0)
        {
            _phase = Phase.WaitRelease;
            return PowerEvents.ButtonPsStartPress;
        }

        return 0;
    }
}
