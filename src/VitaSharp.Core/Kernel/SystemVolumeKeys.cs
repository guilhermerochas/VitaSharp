using VitaSharp.Core.Host;

namespace VitaSharp.Core.Kernel;

/// <summary>What one sample of the volume buttons asks the system for.</summary>
public enum VolumeKeyAction
{
    None,

    /// <summary>One step up (the bar shows).</summary>
    Up,

    /// <summary>One step down (the bar shows).</summary>
    Down,

    /// <summary>Both buttons held: the sound is muted (sceAVConfigMuteOn).</summary>
    Mute,

    /// <summary>Two seconds without a press: the bar closes and the volume is written to the registry
    /// (sceAVConfigWriteRegSystemVol).</summary>
    Close,
}

/// <summary>
/// The volume + and - buttons as the firmware's shell reads them over everything on screen (FW 3.74 shell.self
/// FUN_8114547a, run once per frame with the previous and the current buttons):
/// <list type="bullet">
/// <item>a new press steps the volume at once (FUN_811453a6 up when VOL+ is down, else FUN_811452fe down) and opens the
/// bar;</item>
/// <item>held, the first repeat comes 0.6 s after the press and then one every 0.1 s;</item>
/// <item>both held for more than 0.8 s: mute (sceAVConfigMuteOn); while both or either stay down after that, no step;</item>
/// <item>2 s after the last step with nothing down: the bar closes (FUN_81145cb4) and the volume goes to the registry
/// (sceAVConfigWriteRegSystemVol).</item>
/// </list>
/// Used where the firmware's shell does not run (a game booted on its own): the system then does for the buttons what
/// the shell does. Every sample is one call to <see cref="Update"/> on a clock in microseconds, so a test drives it.
/// </summary>
public sealed class SystemVolumeKeys
{
    public const long FirstRepeatUs = 600_000;
    public const long RepeatUs = 100_000;
    public const long MuteHoldUs = 800_000;
    public const long BarOpenUs = 2_000_000;

    /// <summary>The time both buttons must have been held for the release not to step (the shell's 0.2 s).</summary>
    private const long ComboSettleUs = 200_000;

    private bool _wasUp;
    private bool _wasDown;
    private bool _firstRepeat;
    private long _lastStepUs;
    private long _bothSinceUs = -1;
    private bool _comboDone;
    private bool _muteSent;

    /// <summary>The bar is on screen (a step came less than <see cref="BarOpenUs"/> ago or a button is down).</summary>
    public bool BarOpen { get; private set; }

    /// <summary>Forgets the buttons (a new session, or after standby).</summary>
    public void Reset()
    {
        _wasUp = false;
        _wasDown = false;
        _bothSinceUs = -1;
        _comboDone = false;
        _muteSent = false;
    }

    /// <summary>One sample of the buttons at <paramref name="nowUs"/>; <paramref name="muted"/> is the system's mute.</summary>
    public VolumeKeyAction Update(VitaButtons buttons, long nowUs, bool muted)
    {
        bool up = (buttons & VitaButtons.VolumeUp) != 0;
        bool down = (buttons & VitaButtons.VolumeDown) != 0;
        bool newUp = up && !_wasUp;
        bool newDown = down && !_wasDown;
        bool heldUp = up && _wasUp;
        bool heldDown = down && _wasDown;
        _wasUp = up;
        _wasDown = down;
        if (up && down)
        {
            if (_bothSinceUs < 0)
            {
                _bothSinceUs = nowUs;
            }

            if (nowUs - _bothSinceUs > ComboSettleUs)
            {
                _comboDone = true;
            }

            if (nowUs - _bothSinceUs > MuteHoldUs && !muted && !_muteSent)
            {
                _muteSent = true;
                _lastStepUs = nowUs;
                BarOpen = true;
                return VolumeKeyAction.Mute;
            }

            if (_comboDone)
            {
                _lastStepUs = nowUs;
                return VolumeKeyAction.None;
            }
        }
        else
        {
            _bothSinceUs = -1;
            _muteSent = false;
            if (_comboDone)
            {
                // the release of a held pair is no step
                if (!up && !down)
                {
                    _comboDone = false;
                }

                _lastStepUs = nowUs;
                return VolumeKeyAction.None;
            }
        }

        if (newUp || newDown)
        {
            _firstRepeat = true;
            return Step(up, nowUs);
        }

        if (heldUp ^ heldDown)
        {
            long wait = _firstRepeat ? FirstRepeatUs : RepeatUs;
            if (nowUs - _lastStepUs >= wait)
            {
                _firstRepeat = false;
                return Step(heldUp, nowUs);
            }

            return VolumeKeyAction.None;
        }

        if (!up && !down && BarOpen && nowUs - _lastStepUs >= BarOpenUs)
        {
            BarOpen = false;
            return VolumeKeyAction.Close;
        }

        return VolumeKeyAction.None;
    }

    private VolumeKeyAction Step(bool up, long nowUs)
    {
        _lastStepUs = nowUs;
        BarOpen = true;
        return up ? VolumeKeyAction.Up : VolumeKeyAction.Down;
    }
}
