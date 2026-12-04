namespace VitaSharp.Core.Util;

/// <summary>
/// The process's "always honour my timer requests" setting (<see cref="HostTimerResolution"/>) while a game needs it. The
/// process may be a libretro frontend's, so the last <see cref="End"/> puts the setting back as it was, and the other power
/// throttling settings are never touched.
/// </summary>
/// <param name="read">The process's power throttling masks; null when the system does not tell them.</param>
/// <param name="write">Sets them; returns the Win32 error (0 = done).</param>
internal sealed class TimerOptOut(Func<(uint ControlMask, uint StateMask)?> read, Func<uint, uint, int> write)
{
    private const uint Flag = HostTimerResolution.IgnoreTimerResolution;

    private readonly Lock _lock = new();
    private (uint ControlMask, uint StateMask) _before;
    private int _holders;
    private int _error;

    /// <summary>One more game needs it. Returns the Win32 error of the call that set it (0 = done).</summary>
    public int Begin()
    {
        lock (_lock)
        {
            if (_holders++ == 0)
            {
                _before = read() ?? default;
                _error = write(_before.ControlMask | Flag, _before.StateMask & ~Flag);
            }

            return _error;
        }
    }

    /// <summary>Ends one <see cref="Begin"/>; nothing without one (VITASHARP_TIMER_OPTOUT=0).</summary>
    public void End()
    {
        lock (_lock)
        {
            if (_holders > 0 && --_holders == 0 && _error == 0)
            {
                (uint control, uint state) = read() ?? default;
                write((control & ~Flag) | (_before.ControlMask & Flag), (state & ~Flag) | (_before.StateMask & Flag));
            }
        }
    }
}
