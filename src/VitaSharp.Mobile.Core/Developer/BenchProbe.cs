#if VITASHARP_DEVELOPER
using System.Globalization;
using System.Text;
using VitaSharp.Core.Input;

namespace VitaSharp.Mobile.Core.Developer;

/// <summary>One audio port at one sample.</summary>
public readonly record struct BenchPortSample(string Name, long Outputs, long Underruns, double SecondsSinceOutput, double ExpectedPerSecond);

/// <summary>The counters of the running game at one moment (the game side reads them every 250 ms).</summary>
/// <param name="Time">host seconds, pauses excluded</param>
/// <param name="FramesShown">frames presented so far (Display.FramesShown)</param>
/// <param name="FramesSeen">frames the input-wait detector looked at so far</param>
/// <param name="BlackFrames">of those, the black ones (AutoCaptureRules.IsBlack)</param>
/// <param name="LagMs">ms the lag clock left out so far (PERF lag clock)</param>
/// <param name="State">the input-wait detector's state</param>
public readonly record struct BenchSample(double Time, long FramesShown, long FramesSeen, long BlackFrames, double LagMs, ScreenActivity State, BenchPortSample[] Ports);

/// <summary>
/// Developer builds only: the game side of one boot of a bench matrix (<see cref="BenchMatrix"/>), as pure logic over
/// <see cref="BenchSample"/>s (tests feed their own): waits for gameplay (the input-wait state of the matrix held
/// <c>ready-hold</c> seconds, at most <c>wait</c> seconds), lets <c>warmup</c> seconds pass, then measures
/// <c>windows</c> windows of <c>window</c> seconds: fps per window, per audio port outputs/s against the expected rate
/// and underruns/min, a port that stopped (no output for 2 s while frames are presented: when, from the start of the
/// measure), the lag clock's ms per minute, a window without a frame (hung) and the share of black frames. The row
/// is <see cref="Row"/>; the runner (Developer/BenchActivity.cs) turns rows into the table.
/// </summary>
public sealed class BenchProbe
{
    /// <summary>env.txt switch of a matrix boot: the row file the game writes (its first line is the probe spec).</summary>
    public const string RunVariable = "VITASHARP_BENCH_RUN";
    /// <summary>A port is frozen after this many seconds without output while frames are presented.</summary>
    public const double FrozenSeconds = 2;

    private readonly double _wait, _hold, _warmup, _window;
    private readonly int _windows;
    private readonly BenchReady _ready;
    private double _start = double.NaN, _readySince = double.NaN, _gameplayAt = double.NaN, _measureFrom = double.NaN;
    private BenchSample _windowStart, _measureStart, _last;
    private readonly List<double> _fps = [];
    private readonly Dictionary<string, (long Outputs, long Underruns, double Expected)> _portStart = [];
    private string _frozen = "-";
    private bool _hung, _measuring;

    public BenchProbe(double wait, BenchReady ready, double readyHold, double warmup, int windows, double window)
    {
        _wait = wait;
        _ready = ready;
        _hold = readyHold;
        _warmup = warmup;
        _windows = windows;
        _window = window;
    }

    /// <summary>From the probe spec line of <see cref="BenchMatrix.ProbeSpec"/>.</summary>
    public static BenchProbe FromSpec(string spec, out Dictionary<string, string> fields)
    {
        fields = Fields(spec);
        Dictionary<string, string> f = fields;
        double Get(string key, double fallback) => f.TryGetValue(key, out string? v) && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : fallback;
        BenchReady ready = f.TryGetValue("ready", out string? r) && Enum.TryParse(r, true, out BenchReady parsed) ? parsed : BenchReady.Active;
        return new BenchProbe(Get("wait", 180), ready, Get("ready-hold", 5), Get("warmup", 20), (int)Get("windows", 3), Get("window", 30));
    }

    /// <summary>Tab-separated key=value fields.</summary>
    public static Dictionary<string, string> Fields(string line)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string part in line.Split('\t', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq > 0)
            {
                fields[part[..eq]] = part[(eq + 1)..];
            }
        }

        return fields;
    }

    /// <summary>Seconds from the first sample to gameplay, NaN before (or never).</summary>
    public double GameplayAfter => _gameplayAt - _start;

    /// <summary>True once the row is complete (measured, or no gameplay within the wait).</summary>
    public bool Done { get; private set; }

    /// <summary>True when the boot never reached gameplay.</summary>
    public bool NoGameplay { get; private set; }

    /// <summary>One sample; true when the boot is done.</summary>
    public bool Feed(in BenchSample sample)
    {
        if (Done)
        {
            return true;
        }

        if (double.IsNaN(_start))
        {
            _start = sample.Time;
        }

        if (double.IsNaN(_gameplayAt))
        {
            bool ready = sample.FramesShown > 0 && _ready switch
            {
                BenchReady.Active => sample.State == ScreenActivity.Active,
                BenchReady.Waiting => sample.State == ScreenActivity.WaitingForInput,
                _ => sample.State is not (ScreenActivity.Loading or ScreenActivity.Unknown),
            };
            if (!ready)
            {
                _readySince = double.NaN;
            }
            else if (double.IsNaN(_readySince))
            {
                _readySince = sample.Time;
            }

            if (ready && sample.Time - _readySince >= _hold)
            {
                _gameplayAt = sample.Time;
                _measureFrom = sample.Time + _warmup;
            }
            else if (sample.Time - _start > _wait)
            {
                NoGameplay = true;
                Done = true;
                _last = sample;
                return true;
            }

            _last = sample;
            return false;
        }

        if (sample.Time < _measureFrom)
        {
            _last = sample;
            return false;
        }

        if (!_measuring)
        {
            _measuring = true;
            _measureStart = sample;
            _windowStart = sample;
            foreach (BenchPortSample port in sample.Ports)
            {
                _portStart[port.Name] = (port.Outputs, port.Underruns, port.ExpectedPerSecond);
            }

            _last = sample;
            return false;
        }

        // a port that played and stopped while frames are still presented (the first one, when)
        bool presenting = sample.FramesShown > _last.FramesShown;
        if (_frozen == "-" && presenting)
        {
            foreach (BenchPortSample port in sample.Ports)
            {
                if (port.SecondsSinceOutput > FrozenSeconds && port.Outputs > port.ExpectedPerSecond)
                {
                    _frozen = string.Create(CultureInfo.InvariantCulture, $"{port.Name} at +{sample.Time - _measureStart.Time - port.SecondsSinceOutput:F1}s");
                    break;
                }
            }
        }

        if (sample.Time - _windowStart.Time >= _window)
        {
            double seconds = sample.Time - _windowStart.Time;
            long frames = sample.FramesShown - _windowStart.FramesShown;
            _hung |= frames == 0;
            _fps.Add(frames / seconds);
            _windowStart = sample;
            if (_fps.Count >= _windows)
            {
                Done = true;
            }
        }

        _last = sample;
        return Done;
    }

    /// <summary>The row's fields (key=value, tab-separated; <see cref="BenchTable"/> reads them).</summary>
    public string Row(string screenshot, string note = "")
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.Append(inv, $"gameplay={(NoGameplay || double.IsNaN(_gameplayAt) ? "no" : GameplayAfter.ToString("F1", inv))}");
        sb.Append(inv, $"\tfps={(_fps.Count == 0 ? "-" : string.Join(",", _fps.Select(f => f.ToString("F1", inv))))}");
        sb.Append(inv, $"\tfps-mean={(_fps.Count == 0 ? "-" : _fps.Average().ToString("F1", inv))}");
        double minutes = _measuring ? (_last.Time - _measureStart.Time) / 60 : 0;
        var audio = new List<string>();
        double underrunsPerMinute = 0;
        if (_measuring && minutes > 0)
        {
            foreach (BenchPortSample port in _last.Ports)
            {
                if (!_portStart.TryGetValue(port.Name, out (long Outputs, long Underruns, double Expected) start))
                {
                    start = (0, 0, port.ExpectedPerSecond);
                }

                double perSecond = (port.Outputs - start.Outputs) / (minutes * 60);
                double underruns = (port.Underruns - start.Underruns) / minutes;
                underrunsPerMinute += underruns;
                audio.Add(string.Create(inv, $"{port.Name} {perSecond:F1}/{port.ExpectedPerSecond:F1}/s {underruns:F1} underruns/min"));
            }
        }

        sb.Append(inv, $"\taudio={(audio.Count == 0 ? "-" : string.Join("; ", audio))}");
        sb.Append(inv, $"\tunderruns-min={(audio.Count == 0 ? "-" : underrunsPerMinute.ToString("F1", inv))}");
        sb.Append(inv, $"\tfrozen-port={_frozen}");
        sb.Append(inv, $"\tlag-ms-min={(minutes > 0 ? ((_last.LagMs - _measureStart.LagMs) / minutes).ToString("F1", inv) : "-")}");
        sb.Append(inv, $"\thung={(_hung ? "yes" : "no")}");
        long seen = _measuring ? _last.FramesSeen - _measureStart.FramesSeen : 0;
        sb.Append(inv, $"\tblack={(seen > 0 ? ((double)(_last.BlackFrames - _measureStart.BlackFrames) / seen).ToString("P0", inv).Replace(" ", "", StringComparison.Ordinal) : "-")}");
        sb.Append(inv, $"\tshot={(screenshot.Length > 0 ? screenshot : "-")}");
        if (note.Length > 0)
        {
            sb.Append(inv, $"\tnote={note.Replace('\t', ' ').Replace('\n', ' ')}");
        }

        return sb.ToString();
    }
}
#endif
