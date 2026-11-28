#if VITASHARP_DEVELOPER
using VitaSharp.Core.Input;
using VitaSharp.Mobile.Core.Developer;

namespace VitaSharp.Tests;

/// <summary>
/// Developer builds only (dotnet test -p:VitaSharpDeveloper=true): the bench matrix of the developer APK
/// (Mobile.Core/Developer/BenchMatrix.cs, BenchProbe.cs, BenchTable.cs): the file, the order of the boots, the env.txt
/// of a boot, and the game-side measure over synthetic samples (no game, no phone, a controlled clock).
/// </summary>
public class BenchMatrixTests
{
    private const string Sample = """
        game=PCSC00045 state=1   # Killzone (no line of this text may start with '#': the release build's preprocessor reads it)
        game=PCSA00029 boot script=waitinput:120|key:button_cross
        boots=3
        variants=base | fast=VITASHARP_X=1;VITASHARP_Y=two
        env=VITASHARP_PHASE_PROF=1
        wait=120
        ready=active
        ready-hold=4
        warmup=10
        windows=2
        window=20
        autocapture=music
        """;

    [Fact]
    public void Parse_ReadsEveryKey()
    {
        BenchMatrix matrix = BenchMatrix.Parse(Sample, "kz");
        Assert.Equal("kz", matrix.Name);
        Assert.Equal(2, matrix.Games.Count);
        Assert.Equal(new BenchMatrixGame("PCSC00045", 1, []).TitleId, matrix.Games[0].TitleId);
        Assert.Equal(1, matrix.Games[0].Slot);
        Assert.Equal(0, matrix.Games[1].Slot);
        Assert.Equal(["waitinput:120", "key:button_cross"], matrix.Games[1].Script);
        Assert.Equal(["base", "fast"], matrix.Variants.Select(v => v.Name));
        Assert.Empty(matrix.Variants[0].Env);
        Assert.Equal([new("VITASHARP_X", "1"), new KeyValuePair<string, string>("VITASHARP_Y", "two")], matrix.Variants[1].Env);
        Assert.Equal([new KeyValuePair<string, string>("VITASHARP_PHASE_PROF", "1")], matrix.Env);
        Assert.Equal(3, matrix.Boots);
        Assert.Equal(120, matrix.WaitSeconds);
        Assert.Equal(BenchReady.Active, matrix.Ready);
        Assert.Equal(4, matrix.ReadyHoldSeconds);
        Assert.Equal(10, matrix.WarmupSeconds);
        Assert.Equal(2, matrix.Windows);
        Assert.Equal(20, matrix.WindowSeconds);
        Assert.Equal("music", matrix.AutoCapture);
        Assert.Equal(120 + 10 + 40 + 60, matrix.BootTimeoutSeconds);
    }

    [Fact]
    public void Parse_DefaultsToOneBaseVariant()
    {
        BenchMatrix matrix = BenchMatrix.Parse("game=PCSC00045 state=2", "m");
        Assert.Equal(["base"], matrix.Variants.Select(v => v.Name));
        Assert.Equal(3, matrix.Boots);
        Assert.Equal(BenchReady.Active, matrix.Ready);
    }

    [Theory]
    [InlineData("boots=3")]
    [InlineData("game=PCSC00045")]
    [InlineData("game=PCSC00045 state=7")]
    [InlineData("game=PCSC00045 state=1\nvariants=a=NOT_OURS=1")]
    [InlineData("game=PCSC00045 state=1\nframes=10")]
    [InlineData("game=PCSC00045 state=1\nready=sometimes")]
    [InlineData("game=PCSC00045 state=1\njust text")]
    public void Parse_RefusesWhatItCannotRun(string text)
    {
        Assert.Throws<FormatException>(() => BenchMatrix.Parse(text, "m"));
    }

    [Fact]
    public void Runs_AlternateTheVariantsBootByBoot()
    {
        List<BenchMatrixRun> runs = BenchMatrix.Parse(Sample, "kz").Runs();
        Assert.Equal(3 * 2 * 2, runs.Count);
        Assert.Equal(Enumerable.Range(1, 12), runs.Select(r => r.Index));
        string order = string.Join(" ", runs.Select(r => $"{r.Boot}{r.Game.TitleId[^2..]}{r.Variant.Name[0]}"));
        Assert.Equal("145b 145f 129b 129f 245f 245b 229f 229b 345b 345f 329b 329f", order);
    }

    [Fact]
    public void EnvText_HasTheVariantTheProbeAndTheScript()
    {
        BenchMatrix matrix = BenchMatrix.Parse(Sample, "kz");
        List<BenchMatrixRun> runs = matrix.Runs();
        string killzone = matrix.EnvText(runs[1], "/data/bench/matrix/results/kz_1/002.row", "/data/bench/matrix/ui");
        Assert.Contains("VITASHARP_PHASE_PROF=1\n", killzone);
        Assert.Contains("VITASHARP_X=1\nVITASHARP_Y=two\n", killzone);
        Assert.Contains("VITASHARP_BENCH_RUN=/data/bench/matrix/results/kz_1/002.row\n", killzone);
        Assert.Contains("VITASHARP_INPUT_WAIT=1\n", killzone);
        Assert.Contains("VITASHARP_AUTO_CAPTURE=music\n", killzone);
        Assert.DoesNotContain("VITASHARP_ANDROID_UI_INPUT", killzone);
        string uncharted = matrix.EnvText(runs[2], "/r", "/data/bench/matrix/ui");
        Assert.DoesNotContain("VITASHARP_X", uncharted);
        Assert.Contains("VITASHARP_ANDROID_UI_INPUT=/data/bench/matrix/ui\n", uncharted);
        // the lines are what the app's env.txt reader takes
        Assert.Contains(Mobile.Core.Settings.EnvironmentFile.Parse(killzone), p => p.Key == "VITASHARP_BENCH_RUN");
    }

    [Fact]
    public void ProbeSpec_GoesBackIntoTheProbeSettings()
    {
        BenchMatrix matrix = BenchMatrix.Parse(Sample, "kz");
        BenchMatrixRun run = matrix.Runs()[2];
        string spec = matrix.ProbeSpec(run);
        BenchProbe probe = BenchProbe.FromSpec(spec, out Dictionary<string, string> fields);
        Assert.Equal("3", fields["run"]);
        Assert.Equal("PCSA00029", fields["title"]);
        Assert.Equal("boot", fields["start"]);
        Assert.Equal("base", fields["variant"]);
        Assert.Equal("1", fields["boot"]);
        // 4 s of ACTIVE are gameplay with this spec, 3 s are not
        double t = 0;
        Feed(probe, ref t, 3, ScreenActivity.Active, 30);
        Assert.True(double.IsNaN(probe.GameplayAfter));
        Feed(probe, ref t, 1.5, ScreenActivity.Active, 30);
        Assert.InRange(probe.GameplayAfter, 4, 4.6);
    }

    // a synthetic game: fps frames per second, one port at 187.5 outputs/s (stopping when asked); the counters are
    // kept as doubles so a rate is exact over any window
    private double _frames, _outputs, _underruns, _seen, _black, _lag, _lastOutput;

    private BenchSample Next(double t, ScreenActivity state, double fps, bool audio = true, bool black = false, double underrunsPerSecond = 0)
    {
        _frames += fps * 0.25;
        _seen += fps * 0.25;
        if (black)
        {
            _black += fps * 0.25;
        }

        if (audio)
        {
            _outputs += 187.5 * 0.25;
            _lastOutput = t;
        }

        _underruns += underrunsPerSecond * 0.25;
        _lag += 2;
        return new BenchSample(t, (long)Math.Round(_frames), (long)Math.Round(_seen), (long)Math.Round(_black), _lag, state,
            [new BenchPortSample("port 1 MAIN", (long)Math.Round(_outputs), (long)Math.Round(_underruns), t - _lastOutput, 187.5)]);
    }

    private bool Feed(BenchProbe probe, ref double t, double seconds, ScreenActivity state, double fps, bool audio = true, bool black = false, double underrunsPerSecond = 0)
    {
        double end = t + seconds;
        bool done = false;
        while (t < end - 1e-9 && !done)
        {
            t += 0.25;
            done = probe.Feed(Next(t, state, fps, audio, black, underrunsPerSecond));
        }

        return done;
    }

    [Fact]
    public void Probe_MeasuresTheWindowsAfterGameplayAndTheWarmup()
    {
        var probe = new BenchProbe(wait: 120, BenchReady.Active, readyHold: 5, warmup: 10, windows: 3, window: 30);
        double t = 0;
        // 20 s of loading, a flicker of ACTIVE that does not hold, then gameplay
        Assert.False(Feed(probe, ref t, 20, ScreenActivity.Loading, 0));
        Assert.False(Feed(probe, ref t, 2, ScreenActivity.Active, 30));
        Assert.False(Feed(probe, ref t, 1, ScreenActivity.Loading, 30));
        // ACTIVE from 23.25 s: held 5 s at 28.25 s (28 s after the first sample)
        Assert.False(Feed(probe, ref t, 5.25, ScreenActivity.Active, 30));
        Assert.InRange(probe.GameplayAfter, 27.9, 28.1);
        // warm-up (excluded: 60 fps here), then 3 windows at 30 fps with 6 underruns a minute
        Assert.False(Feed(probe, ref t, 10, ScreenActivity.Active, 60));
        Assert.True(Feed(probe, ref t, 100, ScreenActivity.Active, 30, underrunsPerSecond: 0.1));
        Dictionary<string, string> row = BenchProbe.Fields(probe.Row("003.png"));
        Assert.Equal("28.0", row["gameplay"]);
        Assert.Equal("30.0,30.0,30.0", row["fps"]);
        Assert.Equal("30.0", row["fps-mean"]);
        Assert.Equal("port 1 MAIN 187.5/187.5/s 6.0 underruns/min", row["audio"]);
        Assert.Equal("6.0", row["underruns-min"]);
        Assert.Equal("-", row["frozen-port"]);
        Assert.Equal("480.0", row["lag-ms-min"]);
        Assert.Equal("no", row["hung"]);
        Assert.Equal("0%", row["black"]);
        Assert.Equal("003.png", row["shot"]);
    }

    [Fact]
    public void Probe_TellsAFrozenPortAHungWindowAndBlackFrames()
    {
        var probe = new BenchProbe(wait: 60, BenchReady.Active, readyHold: 1, warmup: 0, windows: 3, window: 10);
        double t = 0;
        // gameplay at 1.25 s, the measure from 1.5 s: windows 1.5-11.5, 11.5-21.5, 21.5-31.5
        Feed(probe, ref t, 1.5, ScreenActivity.Active, 30);
        // window 1 normal; window 2 black and the port stops while frames go on (music stopped); window 3 no frame
        Feed(probe, ref t, 10, ScreenActivity.Active, 30);
        Feed(probe, ref t, 10, ScreenActivity.WaitingForInput, 30, audio: false, black: true);
        Assert.True(Feed(probe, ref t, 10, ScreenActivity.Busy, 0, audio: false));
        Dictionary<string, string> row = BenchProbe.Fields(probe.Row(""));
        Assert.Equal("yes", row["hung"]);
        Assert.Equal("port 1 MAIN at +10.0s", row["frozen-port"]);
        Assert.Equal("30.0,30.0,0.0", row["fps"]);
        Assert.Equal("50%", row["black"]);
        Assert.Equal("-", row["shot"]);
    }

    [Fact]
    public void Probe_NoGameplayWithinTheWait()
    {
        var probe = new BenchProbe(wait: 30, BenchReady.Active, readyHold: 5, warmup: 10, windows: 3, window: 30);
        double t = 0;
        Assert.True(Feed(probe, ref t, 60, ScreenActivity.WaitingForInput, 30));
        Assert.True(probe.NoGameplay);
        Assert.InRange(t, 30, 30.6);
        Dictionary<string, string> row = BenchProbe.Fields(probe.Row("", "no gameplay: WAITING FOR INPUT"));
        Assert.Equal("no", row["gameplay"]);
        Assert.Equal("-", row["fps"]);
        Assert.Equal("no gameplay: WAITING FOR INPUT", row["note"]);
    }

    [Fact]
    public void Table_LinesAndSummaryPerGameAndVariant()
    {
        static Dictionary<string, string> Row(int run, string variant, string gameplay, string fps, string underruns, string frozen, string hung) => new()
        {
            ["run"] = run.ToString(System.Globalization.CultureInfo.InvariantCulture), ["title"] = "PCSC00045", ["start"] = "state1", ["variant"] = variant,
            ["boot"] = "1", ["gameplay"] = gameplay, ["fps-mean"] = fps, ["underruns-min"] = underruns, ["frozen-port"] = frozen, ["hung"] = hung,
            ["lag-ms-min"] = "100.0",
        };

        string[] lines =
        [
            BenchTable.Header,
            BenchTable.Line(Row(1, "base", "30.0", "28.0", "4.0", "-", "no")),
            BenchTable.Line(Row(2, "fast", "29.0", "31.0", "0.0", "-", "no")),
            BenchTable.Line(Row(3, "fast", "28.0", "30.0", "1.0", "port 1 MAIN at +3.0s", "no")),
            BenchTable.Line(Row(4, "base", "no", "-", "-", "-", "no")),
            BenchTable.Line(Row(5, "base", "31.0", "26.0", "6.0", "-", "yes")),
            BenchTable.Line(Row(6, "fast", "30.0", "29.0", "2.0", "-", "no")),
        ];
        Assert.Equal(BenchTable.Columns.Length, lines[1].Split('\t').Length);
        Assert.Contains("\t-\t", lines[1]);
        string summary = BenchTable.Summary("kz", lines);
        Assert.Contains("bench matrix kz: 6 boots", summary);
        string baseLine = summary.Split('\n').Single(l => l.StartsWith("PCSC00045  base", StringComparison.Ordinal));
        Assert.Contains("2/3", baseLine);
        Assert.Contains("27.0 (26.0-28.0)", baseLine);
        Assert.Matches(@"5\.0\s+0\s+1\s+100\.0$", baseLine);
        string fastLine = summary.Split('\n').Single(l => l.StartsWith("PCSC00045  fast", StringComparison.Ordinal));
        Assert.Contains("3/3", fastLine);
        Assert.Contains("30.0 (29.0-31.0)", fastLine);
        Assert.Matches(@"1\.0\s+1\s+0\s+100\.0$", fastLine);
    }
}
#endif
