using System.Globalization;

namespace VitaSharp.Mobile.Core.Performance;

/// <summary>What the game process reads every two seconds for <see cref="HeatNotice"/>.</summary>
/// <param name="Seconds">a clock that only goes forward</param>
/// <param name="Frames">the frames the game has shown</param>
/// <param name="TargetFps">the rate the game runs at when nothing holds it back (<see cref="FrameRateEstimator"/>)</param>
/// <param name="SessionClock">the clock the system allows the fastest cores, as a share of the highest it allowed them in
/// this session (null when it is unknown)</param>
/// <param name="HardwareClock">the same as a share of those cores' own maximum</param>
/// <param name="ThermalStatus">PowerManager's thermal status, 0 to 6 (0 before API 29)</param>
/// <param name="PowerSaving">the battery saver or the battery game mode is on; null when the phone does not tell</param>
/// <param name="Paused">the emulation is paused (pause menu, another app in front)</param>
/// <param name="ClockObserved">the clocks are what the cores reached (the system does not tell the limit): they are in the
/// line, and never show the message, because a light scene can look like a limit</param>
public readonly record struct HeatSample(
    double Seconds, long Frames, double TargetFps, double? SessionClock, double? HardwareClock, int ThermalStatus, bool? PowerSaving, bool Paused,
    bool ClockObserved = false);

/// <summary>
/// The message during a game when the phone's heat slows it down (docs/android/README.md, "Performance notices"), at most
/// once per game screen, also when the emulated system reboots into a new session. It needs both sides for
/// <see cref="WindowSeconds"/> in a row: the system holds the fast cores back, and the game runs below its own rate and
/// below what it reached in this session with the cores free. A short dip, a game at full speed, a pause, or a phone told
/// to save battery say nothing, and after a message the next games stay quiet for <see cref="RestHours"/>. Fed by the
/// placement timer, never by a game thread; <see cref="Describe"/> is the line of the log and of the F8 capture.
/// </summary>
public sealed class HeatNotice
{
    /// <summary>How long the phone and the game have to be slow.</summary>
    public const double WindowSeconds = 20;

    /// <summary>A clock below this share counts as held back (a first small step does not).</summary>
    public const double HeldClock = 0.9;

    /// <summary>A game at this share of its rate runs at full speed.</summary>
    public const double FullSpeed = 0.95;

    /// <summary>Two samples further apart than this are not one stretch of play (the process was frozen).</summary>
    public const double LongestStep = 10;

    /// <summary>After a message, the games started in this time do not repeat it.</summary>
    public const double RestHours = 24;

    // PowerManager.THERMAL_STATUS_MODERATE and THERMAL_STATUS_SEVERE ("UX is largely impacted")
    private const int Moderate = 2;
    private const int Severe = 3;

    private readonly Lock _lock = new();
    private HeatSample _last;
    private bool _haveLast;
    private double _speed = double.NaN;
    private double _windowSeconds;
    private double _windowFrames;
    private double _windowShown;
    private double _freeSeconds;
    private double _freeShown;
    private double _freeFps;
    private double _playedSeconds;
    private double _savingSeconds;
    private double _heldSeconds;
    private double _warmSeconds;
    private double _severeSeconds;
    private DateTime? _shownAt;

    /// <summary>What the player was told before the game and the phone's state then, for <see cref="Describe"/>.</summary>
    public string AtStart { get; set; } = "";

    /// <summary>The message was shown on this game screen.</summary>
    public bool Shown
    {
        get
        {
            lock (_lock)
            {
                return _shownAt != null;
            }
        }
    }

    /// <summary>Whether enough time passed since the message of an earlier game (<see cref="RestHours"/>), both in UTC. A
    /// time in the future (the phone's clock was set back) does not keep it quiet.</summary>
    public static bool Rested(DateTime? shownAt, DateTime now)
    {
        return shownAt is not { } at || at > now || (now - at).TotalHours >= RestHours;
    }

    /// <summary>A new session on the same game screen: its counters start over, the message is not repeated. The times of
    /// <see cref="Describe"/> go on, they are the game screen's.</summary>
    public void BeginSession()
    {
        lock (_lock)
        {
            _haveLast = false;
            _speed = double.NaN;
            _freeFps = 0;
            ResetWindow();
            ResetFree();
        }
    }

    /// <summary>Takes a sample; true when the message is to be shown now.</summary>
    public bool Sample(in HeatSample sample, bool enabled, DateTime now)
    {
        lock (_lock)
        {
            double seconds = sample.Seconds - _last.Seconds;
            long frames = sample.Frames - _last.Frames;
            bool follows = _haveLast && !_last.Paused && seconds is > 0 and <= LongestStep;
            _last = sample;
            _haveLast = true;
            if (follows && !sample.Paused)
            {
                CountLimits(sample, seconds);
            }

            if (!follows || sample.Paused || frames <= 0 || sample.TargetFps <= 0)
            {
                _speed = double.NaN;
                ResetWindow();
                ResetFree();
                return false;
            }

            _speed = frames / seconds / sample.TargetFps;
            if (sample.PowerSaving == true)
            {
                ResetWindow();
                ResetFree();
                return false;
            }

            if (!HeldByHeat(sample))
            {
                ResetWindow();
                MeasureFree(seconds, frames);
                return false;
            }

            ResetFree();
            _windowSeconds += seconds;
            _windowFrames += frames / sample.TargetFps;
            _windowShown += frames;
            if (_windowSeconds < WindowSeconds)
            {
                return false;
            }

            double speed = _windowFrames / _windowSeconds;
            double fps = _windowShown / _windowSeconds;
            ResetWindow();
            // a game that never ran faster with the cores free is not slowed by the heat: a 30 fps game that waits for one
            // vblank twice looks like half of 60
            bool asFastAsFree = _freeFps > 0 && fps >= _freeFps * FullSpeed;
            if (speed >= FullSpeed || asFastAsFree || !enabled || _shownAt != null)
            {
                return false;
            }

            _shownAt = now;
            return true;
        }
    }

    /// <summary>The line of the log and the F8 capture: each signal of the last sample, how long each limit was in force
    /// on this game screen (pauses left out) and the notices shown.</summary>
    public string Describe()
    {
        lock (_lock)
        {
            string start = AtStart.Length > 0 ? AtStart + "; " : "";
            string shown = _shownAt is { } at ? "shown at " + at.ToString("HH:mm:ss", CultureInfo.InvariantCulture) : "not shown";
            if (!_haveLast)
            {
                return $"PERF limits: {start}no sample yet; heat notice {shown}";
            }

            string saving = _last.PowerSaving switch
            {
                true => "on",
                false => "off",
                null => "unknown",
            };
            string speed = double.IsNaN(_speed) ? "n/a" : string.Create(CultureInfo.InvariantCulture, $"{_speed * 100:F0}%");
            string clocks = _last is { SessionClock: { } ofSession, HardwareClock: { } ofHardware }
                ? string.Create(CultureInfo.InvariantCulture, $"{(_last.ClockObserved ? "reach" : "allowed")} {ofSession * 100:F0}% of this session's highest and {ofHardware * 100:F0}% of their maximum")
                : "allowed unknown";
            string paused = _last.Paused ? " (paused)" : "";
            return string.Create(CultureInfo.InvariantCulture,
                $"PERF limits: {start}power saving {saving}, thermal status {_last.ThermalStatus}, fast cores {clocks}, speed {speed} of {_last.TargetFps:F0} fps{paused}; in force: power saving {_savingSeconds:F0} s, fast cores held {_heldSeconds:F0} s, thermal status 2 or more {_warmSeconds:F0} s, 3 or more {_severeSeconds:F0} s, of {_playedSeconds:F0} s played; heat notice {shown}");
        }
    }

    private void CountLimits(in HeatSample sample, double seconds)
    {
        _playedSeconds += seconds;
        if (sample.PowerSaving == true)
        {
            _savingSeconds += seconds;
        }

        if (sample.SessionClock < HeldClock || sample.HardwareClock < HeldClock)
        {
            _heldSeconds += seconds;
        }

        if (sample.ThermalStatus >= Moderate)
        {
            _warmSeconds += seconds;
        }

        if (sample.ThermalStatus >= Severe)
        {
            _severeSeconds += seconds;
        }
    }

    /// <summary>The best rate the game kept for <see cref="WindowSeconds"/> while nothing held the cores back.</summary>
    private void MeasureFree(double seconds, long frames)
    {
        _freeSeconds += seconds;
        _freeShown += frames;
        if (_freeSeconds >= WindowSeconds)
        {
            _freeFps = Math.Max(_freeFps, _freeShown / _freeSeconds);
            ResetFree();
        }
    }

    /// <summary>The clocks fell during this session, or were low from its start on a phone that says it is warm, or the
    /// phone says the heat slows it a lot (the GPU included, whose clock no file tells).</summary>
    private static bool HeldByHeat(in HeatSample sample)
    {
        return (!sample.ClockObserved && sample.SessionClock < HeldClock)
            || (!sample.ClockObserved && sample.HardwareClock < HeldClock && sample.ThermalStatus >= Moderate)
            || sample.ThermalStatus >= Severe;
    }

    private void ResetWindow()
    {
        _windowSeconds = 0;
        _windowFrames = 0;
        _windowShown = 0;
    }

    private void ResetFree()
    {
        _freeSeconds = 0;
        _freeShown = 0;
    }
}
