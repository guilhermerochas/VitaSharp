#if VITASHARP_DEVELOPER
using VitaSharp.Core.Capture;
using VitaSharp.Core.Input;
using VitaSharp.Core.Util.Developer;
using Xunit.Abstractions;

namespace VitaSharp.Tests;

/// <summary>
/// Developer builds only (dotnet test -p:VitaSharpDeveloper=true): the rules of the automatic "Gravar tudo" captures
/// (Core/Util/Developer/AutoCapture*.cs) over a controlled clock, their cost per frame, and the report line. The
/// normal build has none of this (DeveloperGatingTests).
/// </summary>
public class AutoCaptureTests(ITestOutputHelper output)
{
    private const double FrameSeconds = 1.0 / 30;

    private static byte[] Picture(int width, int height, byte value, double litShare = 0)
    {
        var rgba = new byte[width * height * 4];
        int lit = (int)(width * height * litShare);
        for (int i = 0; i < width * height; i++)
        {
            byte v = i < lit ? (byte)200 : value;
            rgba[i * 4] = v;
            rgba[(i * 4) + 1] = v;
            rgba[(i * 4) + 2] = v;
            rgba[(i * 4) + 3] = 255;
        }

        return rgba;
    }

    /// <summary>Presents frames at 30 fps from <paramref name="from"/> for <paramref name="seconds"/>, running the
    /// music check every 250 ms as the driver does; the first cause returned, or null.</summary>
    private static string? Run(AutoCaptureRules rules, ref double now, double seconds, Func<double, AutoCapturePort[]> ports, bool frames = true)
    {
        double end = now + seconds;
        double nextTick = now;
        string? cause = null;
        while (now < end)
        {
            if (frames)
            {
                cause ??= rules.OnFrame(now, false, ScreenActivity.Active);
            }

            if (now >= nextTick)
            {
                cause ??= rules.CheckMusic(now, ports(now));
                nextTick += 0.25;
            }

            now += FrameSeconds;
        }

        return cause;
    }

    [Fact]
    public void MusicStopped_FiresOnceWhenAPlayingPortStopsWhileFramesArePresented()
    {
        var rules = new AutoCaptureRules();
        double now = 100;
        double lastOutput = 0;
        // 10 s of steady output (187.5/s), then the port gets nothing
        AutoCapturePort[] Playing(double t)
        {
            lastOutput = t;
            return [new AutoCapturePort("port 1 MAIN", (long)((t - 100) * 187.5), 0.005, 187.5)];
        }

        Assert.Null(Run(rules, ref now, 10, Playing));
        long outputs = (long)((now - 100) * 187.5);
        AutoCapturePort[] Stopped(double t) => [new AutoCapturePort("port 1 MAIN", outputs, t - lastOutput, 187.5)];
        // under the 2 s limit (the last output was up to one 250 ms tick before): nothing
        Assert.Null(Run(rules, ref now, 1.5, Stopped));
        string? cause = Run(rules, ref now, 1.0, Stopped);
        Assert.NotNull(cause);
        Assert.StartsWith("music stopped: audio port port 1 MAIN has had no output for 2.", cause);
        Assert.Contains("while the game presented", cause);
        Assert.True(rules.Fired(AutoCaptureKind.MusicStopped));
        // once per session
        Assert.Null(Run(rules, ref now, 5, Stopped));
    }

    [Fact]
    public void MusicStopped_NotWhileNoFrameIsPresented()
    {
        // the whole game stopped (a hang, the GPU) is the no-frame rule's case, not stopped music
        var rules = new AutoCaptureRules();
        double now = 100;
        Assert.Null(Run(rules, ref now, 5, t => [new AutoCapturePort("p", (long)((t - 100) * 187.5), 0.005, 187.5)]));
        double stopAt = now;
        Assert.Null(Run(rules, ref now, 6, t => [new AutoCapturePort("p", 937, t - stopAt, 187.5)], frames: false));
        Assert.False(rules.Fired(AutoCaptureKind.MusicStopped));
    }

    [Fact]
    public void MusicStopped_NotForAPortThatNeverPlayed()
    {
        // a VOICE port opened at boot and fed only when someone speaks: under a second of outputs is not music
        var rules = new AutoCaptureRules();
        double now = 100;
        Assert.Null(Run(rules, ref now, 20, t => [new AutoCapturePort("port 2 VOICE", 40, t - 100, 187.5)]));
    }

    [Fact]
    public void MusicStopped_NotWhenTheKindIsSwitchedOff()
    {
        var rules = new AutoCaptureRules();
        rules.Enable(AutoCaptureKind.MusicStopped, false);
        double now = 100;
        Assert.Null(Run(rules, ref now, 5, t => [new AutoCapturePort("p", (long)((t - 100) * 187.5), 0.005, 187.5)]));
        double stopAt = now;
        Assert.Null(Run(rules, ref now, 5, t => [new AutoCapturePort("p", 937, t - stopAt, 187.5)]));
    }

    [Theory]
    [InlineData(ScreenActivity.WaitingForInput, true)]
    [InlineData(ScreenActivity.Busy, true)]
    [InlineData(ScreenActivity.Loading, false)]
    [InlineData(ScreenActivity.Active, false)]
    [InlineData(ScreenActivity.Unknown, false)]
    public void BlackScreen_FiresAfterNBlackFramesOnlyWhenWaitingOrBusy(ScreenActivity state, bool fires)
    {
        var rules = new AutoCaptureRules { BlackFrames = 120 };
        double now = 100;
        for (int i = 0; i < 119; i++)
        {
            Assert.Null(rules.OnFrame(now += FrameSeconds, true, state));
        }

        string? cause = rules.OnFrame(now += FrameSeconds, true, state);
        Assert.Equal(fires, cause != null);
        if (fires)
        {
            Assert.Equal($"black screen: 120 presented frames in a row all black while the game is {InputWaitDetector.Label(state)}", cause);
            // once per session
            for (int i = 0; i < 300; i++)
            {
                Assert.Null(rules.OnFrame(now += FrameSeconds, true, state));
            }
        }
    }

    [Fact]
    public void BlackScreen_ALitFrameOrAStateChangeStartsTheCountAgain()
    {
        var rules = new AutoCaptureRules { BlackFrames = 120 };
        double now = 100;
        for (int round = 0; round < 5; round++)
        {
            for (int i = 0; i < 100; i++)
            {
                Assert.Null(rules.OnFrame(now += FrameSeconds, true, ScreenActivity.WaitingForInput));
            }

            // a lit frame (a fade, a blinking "press X") or a loading phase in between
            Assert.Null(rules.OnFrame(now += FrameSeconds, round % 2 == 0, round % 2 == 0 ? ScreenActivity.Loading : ScreenActivity.WaitingForInput));
        }

        Assert.False(rules.Fired(AutoCaptureKind.BlackScreen));
    }

    [Fact]
    public void NoFrame_FiresAfterTheLimitWithNothingLoading()
    {
        var rules = new AutoCaptureRules { NoFrameSeconds = 5 };
        double now = 100;
        Assert.Null(rules.CheckNoFrame(now, 0, ScreenActivity.Unknown));
        // before the first frame (boot) it never fires
        Assert.Null(rules.CheckNoFrame(now += 30, 0, ScreenActivity.Unknown));
        rules.OnFrame(now, false, ScreenActivity.Active);
        double last = now;
        string? cause = null;
        while (cause == null && now < last + 10)
        {
            now += 0.25;
            cause = rules.CheckNoFrame(now, 1000, ScreenActivity.Active);
        }

        Assert.NotNull(cause);
        Assert.InRange(now - last, 5, 5.5);
        Assert.StartsWith("no frame: nothing presented for 5.", cause);
        Assert.Null(rules.CheckNoFrame(now + 60, 1000, ScreenActivity.Active));
    }

    [Fact]
    public void NoFrame_NotWhileSomethingLoads()
    {
        var rules = new AutoCaptureRules { NoFrameSeconds = 5 };
        double now = 100;
        rules.OnFrame(now, false, ScreenActivity.Active);
        long load = 0;
        // files read every second for 30 s without a frame: a loading stall, not a hang
        for (int i = 0; i < 120; i++)
        {
            now += 0.25;
            if (i % 4 == 0)
            {
                load += 65536;
            }

            Assert.Null(rules.CheckNoFrame(now, load, ScreenActivity.Active));
        }

        // the detector's own LOADING state also holds it
        for (int i = 0; i < 40; i++)
        {
            Assert.Null(rules.CheckNoFrame(now += 0.25, load, ScreenActivity.Loading));
        }

        Assert.NotNull(rules.CheckNoFrame(now += 0.25, load, ScreenActivity.Busy));
    }

    [Fact]
    public void IsBlack_UsesTheAnomalyThresholds()
    {
        Assert.True(AutoCaptureRules.IsBlack(Picture(480, 272, 0), 480, 272));
        Assert.True(AutoCaptureRules.IsBlack(Picture(480, 272, 9), 480, 272));
        Assert.False(AutoCaptureRules.IsBlack(Picture(480, 272, 10), 480, 272));
        // a small lit logo (2% of the picture) is still a black screen; a 5% one is not
        Assert.True(AutoCaptureRules.IsBlack(Picture(480, 272, 0, 0.02), 480, 272));
        Assert.False(AutoCaptureRules.IsBlack(Picture(480, 272, 0, 0.05), 480, 272));
        Assert.False(AutoCaptureRules.IsBlack(new byte[16], 480, 272));
    }

    [Theory]
    [InlineData(null, false, false, false, false)]
    [InlineData("0", false, false, false, false)]
    [InlineData("1", true, true, true, true)]
    [InlineData("all", true, true, true, true)]
    [InlineData("music", true, true, false, false)]
    [InlineData("black, noframe", true, false, true, true)]
    public void Parse_ReadsTheKinds(string? value, bool any, bool music, bool black, bool noFrame)
    {
        Assert.Equal(any, AutoCapture.Parse(value, out bool[] kinds));
        Assert.Equal([music, black, noFrame], kinds);
    }

    [Fact]
    public void PerFrameCost_NoAllocationAndMicroseconds()
    {
        var rules = new AutoCaptureRules();
        byte[] gameplay = Picture(480, 272, 120);
        byte[] black = Picture(480, 272, 0);
        double now = 100;
        for (int i = 0; i < 1000; i++)
        {
            rules.OnFrame(now += FrameSeconds, AutoCaptureRules.IsBlack(gameplay, 480, 272), ScreenActivity.Active);
        }

        const int Frames = 20000;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < Frames; i++)
        {
            rules.OnFrame(now += FrameSeconds, AutoCaptureRules.IsBlack(gameplay, 480, 272), ScreenActivity.Active);
        }

        double litUs = clock.Elapsed.TotalMilliseconds * 1000 / Frames;
        clock.Restart();
        for (int i = 0; i < Frames; i++)
        {
            // the worst case: a black picture is read whole
            rules.OnFrame(now += FrameSeconds, AutoCaptureRules.IsBlack(black, 480, 272), ScreenActivity.Loading);
        }

        double blackUs = clock.Elapsed.TotalMilliseconds * 1000 / Frames;
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        output.WriteLine($"per frame: {litUs:F2} us (gameplay picture), {blackUs:F2} us (black picture, every sample read); allocated {allocated} bytes over {2 * Frames} frames");
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void Report_SaysWhyACaptureStartedByItself()
    {
        string dir = Path.Combine(Path.GetTempPath(), "vs_autocapture_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllLines(Path.Combine(dir, "input.tsv"),
            [
                InputEvent.Header,
                new InputEvent("mark", 1000, 10, 1, "start auto: music stopped: audio port port 1 MAIN has had no output for 2.1 s").ToString(),
                new InputEvent("mark", 9000, 90, 9, "stop auto: post-roll done").ToString(),
            ]);
            string report = CaptureAnalyzer.Analyze(dir, quiet: true);
            Assert.Contains("auto capture: music stopped: audio port port 1 MAIN has had no output for 2.1 s", report);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Report_HasNoAutoLineForACaptureThePlayerStarted()
    {
        string dir = Path.Combine(Path.GetTempPath(), "vs_autocapture_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllLines(Path.Combine(dir, "input.tsv"), [InputEvent.Header, new InputEvent("mark", 1000, 10, 1, "start hotkey").ToString()]);
            Assert.DoesNotContain("auto capture:", CaptureAnalyzer.Analyze(dir, quiet: true));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
#endif
