using System.Diagnostics;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Gpu;

/// <summary>
/// How long a scene has waited for the display to leave its buffer, or a draw for its scene's end, in time the game lived
/// through. The display releases the buffer at one of the game's vblanks, and a game may end a scene only after a wait for
/// guest time, so the time the host has the game stopped (a pause, a save state, a libretro frontend's menu) does not
/// count: neither comes in it.
/// </summary>
internal struct HoldTime
{
    private long _host, _guest, _lived, _stopped;

    public static HoldTime Start()
    {
        return new HoldTime { _host = Stopwatch.GetTimestamp(), _guest = GuestClock.Ticks };
    }

    public readonly double LivedMs => _lived * 1000.0 / Stopwatch.Frequency;

    public readonly double StoppedMs => _stopped * 1000.0 / Stopwatch.Frequency;

    /// <summary>Adds the time since the last call: what the guest's clock went on, but no more than the host's (the clock
    /// jumps in turbo mode and when a state is loaded). With <paramref name="hostNeedsGpu"/> all of the host's counts.</summary>
    public void Advance(bool hostNeedsGpu)
    {
        long host = Stopwatch.GetTimestamp(), guest = GuestClock.Ticks;
        long passed = host - _host;
        long lived = hostNeedsGpu ? passed : Math.Clamp(guest - _guest, 0, passed);
        _lived += lived;
        _stopped += passed - lived;
        _host = host;
        _guest = guest;
    }
}
