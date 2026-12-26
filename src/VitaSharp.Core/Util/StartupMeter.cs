using System.Diagnostics;

namespace VitaSharp.Core.Util;

/// <summary>
/// How a session starts, for every front end (desktop, Android) without a profiler: when the first frame is
/// presented (seconds after the emulator was created, the user's click) and, over the first <see cref="Seconds"/>
/// after it, the frames presented, the slow ones (above <see cref="SlowMs"/> and <see cref="VerySlowMs"/>, with their
/// time above a 33.3 ms frame) and, of the slow ones, those with more than <see cref="JitMs"/> of JIT compilation while
/// the game ran in their interval or the one before (<see cref="FrameLedger.Cat.JitCompile"/>: what the ARM code
/// precompilation and the code cache are there to remove). One log line once the minute is over (or when the session
/// ends before it). Time is the emulation's (<see cref="EmulationPause.ActiveHostTicks"/>): a pause is not a slow frame.
/// Per frame it costs a few additions, during the first minute only.
/// </summary>
public sealed class StartupMeter
{
    /// <summary>The start of a session measured: how long a game takes to run smoothly is what the start-up work
    /// (code precompilation, shader cache) and the JIT compiling the code reached first decide.</summary>
    public const double Seconds = 60;

    public const double SlowMs = 50;
    public const double VerySlowMs = 100;
    public const double JitMs = 5;

    /// <summary>The meter of the running system (<see cref="Hle.Modules.Display"/> feeds it).</summary>
    public static readonly StartupMeter Current = new(Stopwatch.Frequency);

    private readonly double _ticksPerMs;
    private readonly object _lock = new();
    private volatile bool _started;
    private volatile bool _done;
    private long _boot;
    private long _last;
    private long _jitLast;
    private double _jitPrevious;
    private double _firstFrameSeconds = -1;
    private double _elapsedMs;
    private int _frames;
    private int _slow;
    private int _verySlow;
    private int _slowWithJit;
    private double _excessMs;
    private double _jitMs;
    private readonly long[] _stepTicks = new long[Enum.GetValues<Boot.BootStep>().Length];
    private int _stepsSet; // bit per step recorded in _stepTicks
    private Boot.BootStep _lastStep = Boot.BootStep.Starting;
    private int _gcAtBegin;
    private TimeSpan _gcPauseAtBegin;
    private string? _split;
    private volatile bool _splitLogged = true;
    private readonly List<(string Name, long End)> _parts = [];

    /// <param name="frequency">Ticks per second of the timestamps given.</param>
    public StartupMeter(long frequency)
    {
        _ticksPerMs = frequency / 1000.0;
    }

    /// <summary>A session starts (the emulator was created) at <paramref name="now"/>: the measure starts over.</summary>
    public void Begin(long now)
    {
        lock (_lock)
        {
            _started = true;
            _done = false;
            _boot = now;
            _last = 0;
            _jitLast = 0;
            _jitPrevious = 0;
            _firstFrameSeconds = -1;
            _elapsedMs = 0;
            _frames = 0;
            _slow = 0;
            _verySlow = 0;
            _slowWithJit = 0;
            _excessMs = 0;
            _jitMs = 0;
            _split = null;
            _parts.Clear();
            _gcAtBegin = GC.CollectionCount(0);
            _gcPauseAtBegin = GC.GetTotalPauseDuration();
        }
    }

    /// <summary>
    /// A boot step (<see cref="Boot.BootProgress"/>) started at <paramref name="now"/>. A step that is not after the
    /// last one starts a new sequence (a LoadExec loads the next executable: game, shader cache, code precompilation
    /// again), so the split at the first frame is the one of the boot that led to it.
    /// </summary>
    public void Step(Boot.BootStep step, long now)
    {
        lock (_lock)
        {
            if (step <= _lastStep)
            {
                _stepsSet = 0;
            }

            _stepTicks[(int)step] = now;
            _stepsSet |= 1 << (int)step;
            _lastStep = step;
        }
    }

    /// <summary>A part of creating the emulator ended at <paramref name="now"/> (it started where the previous one
    /// ended, the first at <see cref="Begin"/>): the seconds before the input step that no other line explained.</summary>
    public void Part(string name, long now)
    {
        lock (_lock)
        {
            _parts.Add((name, now));
        }
    }

    /// <summary>E.g. "emulator created in 1.85 s (CPU 0.02 s, guest memory 0.40 s, ...)"; null without parts.</summary>
    public string? DescribeParts()
    {
        lock (_lock)
        {
            if (_parts.Count == 0)
            {
                return null;
            }

            System.Globalization.CultureInfo inv = System.Globalization.CultureInfo.InvariantCulture;
            var sb = new System.Text.StringBuilder();
            long previous = _boot;
            foreach ((string name, long end) in _parts)
            {
                sb.Append(sb.Length == 0 ? "" : ", ").Append(name).Append(' ')
                    .Append(((end - previous) / (_ticksPerMs * 1000)).ToString("F2", inv)).Append(" s");
                previous = end;
            }

            return $"emulator created in {((previous - _boot) / (_ticksPerMs * 1000)).ToString("F2", inv)} s ({sb})";
        }
    }

    /// <summary>
    /// Where the time to the first frame went (log line at the first frame and the F8 capture's context.txt "boot:"):
    /// each boot step's seconds up to the next one, the time from the last step (the game runs: its own loading) to the
    /// first frame, and the garbage collections meanwhile. Null before the first frame.
    /// </summary>
    public string? Split
    {
        get
        {
            lock (_lock)
            {
                return _split;
            }
        }
    }

    /// <summary>The <see cref="Split"/> of a first frame not handed out yet, once; null otherwise.</summary>
    public string? TakeSplit()
    {
        if (_splitLogged)
        {
            return null; // every frame but the first: one read
        }

        lock (_lock)
        {
            if (_splitLogged || _split == null)
            {
                return null;
            }

            _splitLogged = true;
            return _split;
        }
    }

    private string DescribeSplit(long now)
    {
        System.Globalization.CultureInfo inv = System.Globalization.CultureInfo.InvariantCulture;
        var sb = new System.Text.StringBuilder("Startup split: ");
        long previous = 0;
        Boot.BootStep previousStep = Boot.BootStep.Starting;
        bool any = false;
        for (int i = 0; i < _stepTicks.Length; i++)
        {
            if ((_stepsSet & (1 << i)) == 0)
            {
                continue;
            }

            if (any)
            {
                sb.Append(Boot.BootProgress.Name(previousStep)).Append(' ')
                    .Append(((_stepTicks[i] - previous) / (_ticksPerMs * 1000)).ToString("F2", inv)).Append(" s, ");
            }

            previous = _stepTicks[i];
            previousStep = (Boot.BootStep)i;
            any = true;
        }

        if (any)
        {
            string last = previousStep == Boot.BootStep.Ready ? "the game's own start" : Boot.BootProgress.Name(previousStep);
            sb.Append(last).Append(" to the first frame ")
                .Append(((now - previous) / (_ticksPerMs * 1000)).ToString("F2", inv)).Append(" s; ");
        }

        sb.Append("first frame ").Append(_firstFrameSeconds.ToString("F2", inv)).Append(" s after the emulator started; ");
        int collections = GC.CollectionCount(0) - _gcAtBegin;
        double pausedMs = (GC.GetTotalPauseDuration() - _gcPauseAtBegin).TotalMilliseconds;
        sb.Append("GC meanwhile ").Append(collections.ToString(inv)).Append(" collections, ")
            .Append(pausedMs.ToString("F0", inv)).Append(" ms paused");
        if (DescribeParts() is { } parts)
        {
            sb.Append("; ").Append(parts);
        }

        return sb.ToString();
    }

    /// <summary>A frame was presented at <paramref name="now"/>, with <paramref name="jitTicks"/> of JIT compilation
    /// so far (a running total); returns the report line when this frame completes the first minute, else null. The
    /// first frame sets <see cref="Split"/> (<see cref="TakeSplit"/> hands it out once, for the log).</summary>
    public string? Present(long now, long jitTicks)
    {
        if (!_started || _done)
        {
            return null; // no lock: after the first minute (or before a session) a present costs two reads
        }

        lock (_lock)
        {
            if (!_started || _done)
            {
                return null;
            }

            if (_firstFrameSeconds < 0)
            {
                _firstFrameSeconds = (now - _boot) / (_ticksPerMs * 1000);
                _last = now;
                _jitLast = jitTicks;
                _split = DescribeSplit(now);
                _splitLogged = false;
                return null;
            }

            double interval = (now - _last) / _ticksPerMs;
            double jit = (jitTicks - _jitLast) / _ticksPerMs;
            _last = now;
            _jitLast = jitTicks;
            _elapsedMs += interval;
            _frames++;
            _jitMs += jit;
            if (interval > SlowMs)
            {
                _slow++;
                _excessMs += interval - 1000.0 / 30;
                if (interval > VerySlowMs)
                {
                    _verySlow++;
                }

                if (jit + _jitPrevious > JitMs)
                {
                    _slowWithJit++;
                }
            }

            _jitPrevious = jit;
            if (_elapsedMs < Seconds * 1000)
            {
                return null;
            }

            _done = true;
            return Describe(complete: true);
        }
    }

    /// <summary>The session ends: the report line when the first minute was not over yet (null when it was already
    /// reported, or no session started).</summary>
    public string? Finish()
    {
        lock (_lock)
        {
            if (!_started || _done)
            {
                return null;
            }

            _done = true;
            return Describe(complete: false);
        }
    }

    private string Describe(bool complete)
    {
        if (_firstFrameSeconds < 0)
        {
            return "Startup: no frame presented";
        }

        string span = complete ? $"first {Seconds:F0} s" : $"first {_elapsedMs / 1000:F1} s (the session ended)";
        return $"Startup: first frame {_firstFrameSeconds:F1} s after the emulator started; {span}: {_frames} frames, "
            + $"{_slow} over {SlowMs:F0} ms ({_verySlow} over {VerySlowMs:F0} ms, {_excessMs:F0} ms above 33.3 ms), "
            + $"{_slowWithJit} of them with JIT compilation over {JitMs:F0} ms, JIT compiling {_jitMs:F0} ms";
    }

    /// <summary><see cref="Present"/> on <see cref="Current"/> from the display, logging the line.</summary>
    public static void OnPresent()
    {
        StartupMeter meter = Current;
        if (!meter._started || meter._done)
        {
            return;
        }

        if (meter.Present(EmulationPause.ActiveHostTicks, FrameLedger.Total(FrameLedger.Cat.JitCompile)) is { } line)
        {
            Log.Info(line);
        }

        if (meter.TakeSplit() is { } split)
        {
            Log.Info(split);
        }
    }

    /// <summary><see cref="Step"/> on <see cref="Current"/> (<see cref="Boot.BootProgress.Report"/>).</summary>
    public static void OnStep(Boot.BootStep step) => Current.Step(step, EmulationPause.ActiveHostTicks);
}
