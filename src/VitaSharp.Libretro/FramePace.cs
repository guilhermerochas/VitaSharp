using VitaSharp.Core;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Util;

namespace VitaSharp.Libretro;

/// <summary>
/// Guest time as the frontend gives it: one vblank period per call of retro_run. The guest lives a period while the
/// frontend shows the picture of the one before, as PPSSPP's and Dolphin's emulator threads do, and its clock then stands
/// still until the next call. A frontend that stops calling (its menu) has the guest's threads stopped after a moment.
/// </summary>
internal sealed class FramePace : IDisposable
{
    /// <summary>How much faster than real time the clock runs within a period: a display a little faster than the Vita's
    /// 59.94 Hz (60 Hz) does not fall behind.</summary>
    private const double Headroom = 1.01;

    /// <summary>After this long without a call the guest's threads are stopped; the clock already stood still.</summary>
    private static readonly TimeSpan s_away = TimeSpan.FromMilliseconds(250);

    private readonly Lock _lock = new();
    private readonly Timer _awayTimer;
    private bool _inFrame;
    private bool _paused;
    private bool _ended;

    /// <summary>The vblank the guest may live until.</summary>
    private long _vblank;

    public FramePace()
        : this(() => EmulationPause.ActiveHostTicks, s_away)
    {
    }

    /// <summary>Tests: the host clock (Stopwatch ticks, standing still while paused) and the delay before the threads
    /// stop.</summary>
    internal FramePace(Func<long> activeHostTicks, TimeSpan away)
    {
        _activeHostTicks = activeHostTicks;
        _away = away;
        _awayTimer = new Timer(_ => StopThreads());
    }

    /// <summary>Host time the frontend took beyond a vblank period before the last <see cref="Enter"/> (Stopwatch
    /// ticks, pauses excluded): charged to <see cref="FrameLedger.Cat.FrontendAway"/>.</summary>
    internal long LastFrontendAwayTicks { get; private set; }

    private static readonly long s_periodTicks = (long)(VBlank.PeriodSeconds * System.Diagnostics.Stopwatch.Frequency);
    private readonly Func<long> _activeHostTicks;
    private readonly TimeSpan _away;
    private bool _left;
    private long _leftAt;

    /// <summary>The guest time at which vblank number <paramref name="vblank"/> starts (a tick more: never rounded below
    /// it).</summary>
    private static long StartOf(long vblank) => GuestClock.FromSeconds(vblank * VBlank.PeriodSeconds) + 1;

    /// <summary>The start of the period that the next <see cref="EndPeriod"/> ends.</summary>
    public long PeriodStart => StartOf(_vblank - 1);

    /// <summary>The game starts: its clock stops here, until the first period.</summary>
    public void Start()
    {
        GuestClock.RunUntil(GuestClock.Ticks);
        _vblank = VBlank.Count;
        GuestClock.RunUntil(StartOf(_vblank)); // a tick more when it stopped right at the vblank
    }

    /// <summary>A call of retro_run: waits for the guest to have lived the period it was given last, and returns its end
    /// (guest clock ticks).</summary>
    public long EndPeriod()
    {
        Enter();
        long end = StartOf(_vblank);
        GuestClock.WaitUntil(end);
        return end;
    }

    /// <summary>Gives the guest its next period, at <paramref name="speed"/> times real time.</summary>
    public void NextPeriod(double speed)
    {
        GuestClock.Speed = speed * Headroom;
        _vblank++;
        GuestClock.RunUntil(StartOf(_vblank));
        Leave();
    }

    /// <summary>The last <see cref="Enter"/> found the threads stopped: the frontend was away (its menu).</summary>
    public bool WasAway { get; private set; }

    /// <summary>The frontend called: the guest's threads run until <see cref="Leave"/>.</summary>
    public void Enter()
    {
        lock (_lock)
        {
            _inFrame = true;
            WasAway = _paused;
            // the frontend's time beyond a period (its menu, a dragged window; the pause after s_away stands the clock
            // still) is not the game's: the next present's [hitch] names it apart
            long now = _activeHostTicks();
            LastFrontendAwayTicks = _left ? Math.Max(now - _leftAt - s_periodTicks, 0) : 0;
            _left = false;
            if (LastFrontendAwayTicks > 0)
            {
                FrameLedger.Add(FrameLedger.Cat.FrontendAway, LastFrontendAwayTicks);
            }
            if (_paused)
            {
                _paused = false;
                EmulationPause.Resume("the frontend is back");
            }
        }
    }

    /// <summary>The call is over: the threads stop if no other one comes soon.</summary>
    public void Leave()
    {
        lock (_lock)
        {
            _inFrame = false;
            _left = true;
            _leftAt = _activeHostTicks();
            _awayTimer.Change(_away, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>A state was saved or loaded, for which the guest may have lived past its period, or (a load that failed
    /// and went back) lost the rest of it: it has its period again, and the next one starts where it is.</summary>
    public void CatchUp()
    {
        _vblank = Math.Max(_vblank, VBlank.Count);
        GuestClock.RunUntil(StartOf(_vblank));
    }

    /// <summary>The clock follows the host again.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            _ended = true;
            if (_paused)
            {
                _paused = false;
                EmulationPause.Resume("the game ends");
            }
        }

        _awayTimer.Dispose();
        GuestClock.Speed = 1;
        GuestClock.RunFreely();
    }

    private void StopThreads()
    {
        lock (_lock)
        {
            if (!_inFrame && !_ended && !_paused)
            {
                _paused = EmulationPause.Pause("the frontend does not call retro_run", @internal: true);
            }
        }
    }
}
