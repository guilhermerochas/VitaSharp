#if VITASHARP_DEVELOPER
using System.Globalization;
using VitaSharp.Core.Input;

namespace VitaSharp.Core.Util.Developer;

/// <summary>What made a "Gravar tudo" capture start by itself (<see cref="AutoCapture"/>).</summary>
public enum AutoCaptureKind
{
    /// <summary>An audio port that was playing stopped receiving output while the game still presents frames.</summary>
    MusicStopped,
    /// <summary>Every presented frame black for a while, with the game waiting for input or busy (not loading).</summary>
    BlackScreen,
    /// <summary>No frame presented for a while and nothing loading.</summary>
    NoFrame,
}

/// <summary>One open audio port as the music rule sees it.</summary>
/// <param name="Name">the port's description (log and report)</param>
/// <param name="Outputs">guest outputs so far</param>
/// <param name="SecondsSinceOutput">host seconds (pauses excluded) since its last output, -1 when none</param>
/// <param name="ExpectedPerSecond">outputs per second its grain and rate give</param>
public readonly record struct AutoCapturePort(string Name, long Outputs, double SecondsSinceOutput, double ExpectedPerSecond);

/// <summary>
/// Developer builds only: the rules of the automatic captures, as pure logic over host time in seconds (the driver
/// passes <see cref="EmulationPause.ActiveHostTicks"/>, so a paused game never triggers; tests pass their own clock).
/// Each kind fires at most once per instance (one session). Frames: <see cref="OnFrame"/> on every presented frame;
/// the timed rules: <see cref="CheckNoFrame"/> and <see cref="CheckMusic"/> from the driver's tick. A returned string
/// is the cause, written to the log and to the capture's report.txt.
/// </summary>
public sealed class AutoCaptureRules
{
    /// <summary>A port that played is "stopped" after this many seconds without an output.</summary>
    public double MusicSilenceSeconds = 2;
    /// <summary>A port counts as playing once it made this many seconds of outputs.</summary>
    public double MusicPlayedSeconds = 1;
    /// <summary>"The game presents frames": the last frame at most this old, and at least <see cref="MusicMinFrames"/>
    /// frames during the silence.</summary>
    public double FramesRecentSeconds = 0.5;
    public int MusicMinFrames = 10;
    /// <summary>Consecutive black frames, with the game waiting for input or busy, that make a black screen.</summary>
    public int BlackFrames = 120;
    /// <summary>Seconds without a presented frame, with nothing loading, that make a missing frame.</summary>
    public double NoFrameSeconds = 5;

    private readonly bool[] _fired = new bool[3];
    private readonly bool[] _enabled = [true, true, true];
    private int _blackRun;
    private long _frames;
    private double _lastFrame = -1;
    private long _loadActivity = long.MinValue;
    private double _loadActivityAt;
    // the frames presented at each music check, to count the frames during a silence (a small ring, one slot per tick)
    private readonly double[] _frameTimes = new double[64];
    private readonly long[] _frameCounts = new long[64];
    private int _frameSlot;

    public AutoCaptureRules()
    {
        Array.Fill(_frameTimes, double.NaN);
    }

    /// <summary>Kinds switched off (VITASHARP_AUTO_CAPTURE lists the ones wanted).</summary>
    public void Enable(AutoCaptureKind kind, bool on) => _enabled[(int)kind] = on;

    /// <summary>Whether <paramref name="kind"/> already fired in this session.</summary>
    public bool Fired(AutoCaptureKind kind) => _fired[(int)kind];

    /// <summary>Frames presented so far.</summary>
    public long Frames => Volatile.Read(ref _frames);

    /// <summary>One presented frame: <paramref name="black"/> is <see cref="IsBlack"/> of its picture, <paramref name="state"/>
    /// the input-wait detector's state. The cause when this frame completes a black screen, else null.</summary>
    public string? OnFrame(double now, bool black, ScreenActivity state)
    {
        Volatile.Write(ref _lastFrame, now);
        Interlocked.Increment(ref _frames);
        if (!black || state is not (ScreenActivity.WaitingForInput or ScreenActivity.Busy))
        {
            _blackRun = 0;
            return null;
        }

        _blackRun++;
        if (_blackRun < BlackFrames || !Take(AutoCaptureKind.BlackScreen))
        {
            return null;
        }

        return string.Create(CultureInfo.InvariantCulture,
            $"black screen: {_blackRun} presented frames in a row all black while the game is {InputWaitDetector.Label(state)}");
    }

    /// <summary>The timed check for a missing frame: <paramref name="loadActivity"/> is any counter that grows while
    /// something loads (file bytes and opens, module loads, compiled code blocks). The cause, or null.</summary>
    public string? CheckNoFrame(double now, long loadActivity, ScreenActivity state)
    {
        if (loadActivity != _loadActivity)
        {
            _loadActivity = loadActivity;
            _loadActivityAt = now;
        }

        double last = Volatile.Read(ref _lastFrame);
        if (last < 0 || now - last <= NoFrameSeconds || now - _loadActivityAt <= NoFrameSeconds || state == ScreenActivity.Loading)
        {
            return null;
        }

        if (!Take(AutoCaptureKind.NoFrame))
        {
            return null;
        }

        return string.Create(CultureInfo.InvariantCulture,
            $"no frame: nothing presented for {now - last:F1} s and nothing loading for {now - _loadActivityAt:F1} s (last screen state {InputWaitDetector.Label(state)}, {Frames} frames before)");
    }

    /// <summary>The timed check for stopped music over the open ports. The cause, or null.</summary>
    public string? CheckMusic(double now, ReadOnlySpan<AutoCapturePort> ports)
    {
        long frames = Frames;
        _frameTimes[_frameSlot] = now;
        _frameCounts[_frameSlot] = frames;
        _frameSlot = (_frameSlot + 1) & (_frameTimes.Length - 1);
        double last = Volatile.Read(ref _lastFrame);
        if (_fired[(int)AutoCaptureKind.MusicStopped] || !_enabled[(int)AutoCaptureKind.MusicStopped] || last < 0 || now - last > FramesRecentSeconds)
        {
            return null;
        }

        foreach (AutoCapturePort port in ports)
        {
            double silence = port.SecondsSinceOutput;
            if (silence <= MusicSilenceSeconds || port.Outputs < Math.Max(2, port.ExpectedPerSecond * MusicPlayedSeconds))
            {
                continue;
            }

            long during = frames - FramesAt(now - silence);
            if (during < MusicMinFrames || !Take(AutoCaptureKind.MusicStopped))
            {
                continue;
            }

            return string.Create(CultureInfo.InvariantCulture,
                $"music stopped: audio port {port.Name} has had no output for {silence:F1} s after {port.Outputs} outputs, while the game presented {during} frames");
        }

        return null;
    }

    /// <summary>The frame count at the newest check taken at or before <paramref name="time"/> (the oldest kept when
    /// none is that old).</summary>
    private long FramesAt(double time)
    {
        long best = -1;
        double bestTime = double.MinValue;
        long oldest = long.MaxValue;
        double oldestTime = double.MaxValue;
        for (int i = 0; i < _frameTimes.Length; i++)
        {
            double t = _frameTimes[i];
            if (double.IsNaN(t))
            {
                continue;
            }

            if (t <= time && t > bestTime)
            {
                bestTime = t;
                best = _frameCounts[i];
            }

            if (t < oldestTime)
            {
                oldestTime = t;
                oldest = _frameCounts[i];
            }
        }

        return best >= 0 ? best : oldest == long.MaxValue ? 0 : oldest;
    }

    private bool Take(AutoCaptureKind kind)
    {
        int index = (int)kind;
        if (_fired[index] || !_enabled[index])
        {
            return false;
        }

        _fired[index] = true;
        return true;
    }

    /// <summary>A picture is black when more than 97% of a sample (every 4th pixel of every 4th row) has all three
    /// channels under 10: the debug-mode anomaly rule's threshold. Stops at the first 3% of lit samples, so a normal
    /// frame costs a few hundred reads.</summary>
    public static bool IsBlack(ReadOnlySpan<byte> rgba, int width, int height)
    {
        if (width <= 0 || height <= 0 || rgba.Length < width * height * 4)
        {
            return false;
        }

        int samples = ((width + 3) / 4) * ((height + 3) / 4);
        int litLimit = samples * 3 / 100;
        int lit = 0;
        for (int y = 0; y < height; y += 4)
        {
            ReadOnlySpan<byte> row = rgba.Slice(y * width * 4, width * 4);
            for (int x = 0; x < width; x += 4)
            {
                int o = x * 4;
                if (row[o] >= 10 || row[o + 1] >= 10 || row[o + 2] >= 10)
                {
                    lit++;
                    if (lit > litLimit)
                    {
                        return false;
                    }
                }
            }
        }

        return true;
    }
}
#endif
