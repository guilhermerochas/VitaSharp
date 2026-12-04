using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Host;
using VitaSharp.Core.Input;
using VitaSharp.Core.Memory;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The "waiting for input" detector: a still picture (identical, blinking between a few pictures, or a small spinner)
/// with input reads every frame and no loading is WAITING FOR INPUT (the line names the reads per source); with file
/// I/O, module loads or compilation it is LOADING; with neither, BUSY; a changing picture is ACTIVE. The synthetic
/// title reads the real HLE functions (sceTouchPeek, sceCtrlPeekBufferPositive, sceIoOpen/sceIoRead) and the counters
/// they feed. The guest time is passed explicitly: nothing depends on the host clock.
/// </summary>
[Collection("guest")]
public sealed class InputWaitDetectorTests(GuestMemoryFixture fixture) : IDisposable
{
    private const int W = 64, H = 36;
    private const long FrameUs = 16_667;

    private sealed class ScriptedInput : IInputBackend
    {
        public ControllerState GetController(int port) => ControllerState.Neutral;
        public IReadOnlyList<TouchPoint> GetTouches(bool back) => [];
    }

    private HleHarness? _harness;

    public void Dispose() => _harness?.Dispose();

    /// <summary>A picture of grey <paramref name="level"/> with a bright box at (<paramref name="boxX"/>, 8) of
    /// <paramref name="boxSize"/> pixels.</summary>
    private static byte[] Picture(byte level, int boxX = -1, int boxSize = 4)
    {
        byte[] px = new byte[W * H * 4];
        for (int i = 0; i < W * H; i++)
        {
            px[i * 4] = level;
            px[i * 4 + 1] = level;
            px[i * 4 + 2] = level;
            px[i * 4 + 3] = 255;
        }

        if (boxX >= 0)
        {
            for (int y = 8; y < 8 + boxSize; y++)
            {
                for (int x = boxX; x < boxX + boxSize && x < W; x++)
                {
                    int p = (y * W + x) * 4;
                    px[p] = 255;
                    px[p + 1] = 255;
                    px[p + 2] = 255;
                }
            }
        }

        return px;
    }

    /// <summary>Feeds <paramref name="frames"/> frames; <paramref name="step"/> gives frame i's picture and adds to the
    /// counters what the game did during it.</summary>
    private static InputWaitDetector Run(int frames, Func<int, ActivityCounters, (byte[] Picture, ActivityCounters Counters)> step, out List<ScreenActivity> changes)
    {
        var detector = new InputWaitDetector(60);
        var counters = default(ActivityCounters);
        changes = [];
        for (int i = 0; i < frames; i++)
        {
            (byte[] picture, counters) = step(i, counters);
            if (detector.Feed(i, 1000 + i, i * FrameUs, picture, W, H, counters))
            {
                changes.Add(detector.State);
            }
        }

        return detector;
    }

    [Fact]
    public void AStillPictureWithTouchReadsEveryFrameIsWaitingForInput()
    {
        byte[] still = Picture(40, boxX: 20);
        InputWaitDetector d = Run(200, (_, c) => (still, c with { FrontTouchReads = c.FrontTouchReads + 1, CtrlReads = c.CtrlReads + 1 }), out List<ScreenActivity> changes);
        Assert.Equal(ScreenActivity.WaitingForInput, d.State);
        Assert.Equal([ScreenActivity.WaitingForInput], changes);
        string line = d.Line("PCSX00000 'Synthetic'");
        Assert.StartsWith("WAITING FOR INPUT: PCSX00000 'Synthetic' — reads front touch 60/s, ctrl buttons 60/s, rear touch 0/s", line);
        Assert.EndsWith("screen static since frame 1000", line);
    }

    [Fact]
    public void BlinkingTextAndASmallSpinnerStayStill()
    {
        // "Press X" blinking every 15 frames (two pictures), then a spinner box moving over a few cells
        byte[] on = Picture(40, boxX: 20), off = Picture(40);
        InputWaitDetector blink = Run(200, (i, c) => ((i / 15) % 2 == 0 ? on : off, c with { CtrlReads = c.CtrlReads + 1 }), out _);
        Assert.Equal(ScreenActivity.WaitingForInput, blink.State);
        byte[][] spinner = [Picture(40, 2), Picture(40, 6), Picture(40, 10), Picture(40, 14)];
        InputWaitDetector spin = Run(200, (i, c) => (spinner[i % 4], c with { RearTouchReads = c.RearTouchReads + 1 }), out _);
        Assert.Equal(ScreenActivity.WaitingForInput, spin.State);
        Assert.Contains("rear touch 60/s", spin.Line("t"));
    }

    [Fact]
    public void FileReadsOrCompilationOnAStillPictureAreLoading()
    {
        byte[] still = Picture(40, boxX: 20);
        // 64 KB per frame = 3.75 MB/s while the game also polls the pad
        InputWaitDetector io = Run(200, (_, c) => (still, c with { FileBytes = c.FileBytes + 65536, CtrlReads = c.CtrlReads + 1 }), out _);
        Assert.Equal(ScreenActivity.Loading, io.State);
        Assert.StartsWith("LOADING: t — file reads 3840 KB/s", io.Line("t"));
        InputWaitDetector shaders = Run(200, (i, c) => (still, c with { ShaderCompiles = c.ShaderCompiles + (i % 10 == 0 ? 1 : 0), CtrlReads = c.CtrlReads + 1 }), out _);
        Assert.Equal(ScreenActivity.Loading, shaders.State);
        InputWaitDetector modules = Run(200, (i, c) => (still, c with { ModuleLoads = c.ModuleLoads + (i % 30 == 0 ? 1 : 0) }), out _);
        Assert.Equal(ScreenActivity.Loading, modules.State);
        // streamed music (~40 KB/s) is not loading
        InputWaitDetector music = Run(200, (i, c) => (still, c with { FileBytes = c.FileBytes + 700, CtrlReads = c.CtrlReads + 1 }), out _);
        Assert.Equal(ScreenActivity.WaitingForInput, music.State);
    }

    [Fact]
    public void AStillPictureWithoutReadsOrLoadingIsBusyAndAMovingOneIsActive()
    {
        byte[] still = Picture(40, boxX: 20);
        InputWaitDetector busy = Run(200, (_, c) => (still, c), out _);
        Assert.Equal(ScreenActivity.Busy, busy.State);
        Assert.StartsWith("BUSY: t — no input read", busy.Line("t"));
        InputWaitDetector moving = Run(200, (i, c) => (Picture((byte)(i * 7 % 256)), c with { CtrlReads = c.CtrlReads + 1 }), out _);
        Assert.Equal(ScreenActivity.Active, moving.State);
    }

    /// <summary>A picture of grey <paramref name="level"/> whose left <paramref name="columns"/> columns are drawn with
    /// a level that moves every frame (an animated region over a still screen).</summary>
    private static byte[] Animated(int frame, int columns)
    {
        byte[] px = Picture(40, boxX: 40);
        byte moving = (byte)(frame * 37 % 200 + 40);
        for (int y = 0; y < H; y++)
        {
            for (int x = 0; x < columns; x++)
            {
                int p = (y * W + x) * 4;
                px[p] = moving;
                px[p + 1] = moving;
                px[p + 2] = moving;
            }
        }

        return px;
    }

    /// <summary>Killzone: Mercenary's SECURITY SCAN: an animated scan region (here a fifth of the screen) over a still
    /// background while the game reads the front panel every frame and loads nothing waits for the player; the line
    /// says the screen is partly animated and how much of it moved.</summary>
    [Fact]
    public void APartlyAnimatedScreenThatReadsTheTouchPanelWaitsForInput()
    {
        // 12 of 64 columns = 6 of the 32 grid columns, 18.75% of the cells
        InputWaitDetector d = Run(800, (i, c) => (Animated(i, 12), c with { FrontTouchReads = c.FrontTouchReads + 1 }), out List<ScreenActivity> changes);
        Assert.Equal(ScreenActivity.WaitingForInput, d.State);
        // an animation until it has held PartlyAnimatedWindows windows, then a waiting screen
        Assert.Equal([ScreenActivity.Active, ScreenActivity.WaitingForInput], changes);
        string line = d.Line("PCSX00000");
        Assert.StartsWith("WAITING FOR INPUT: PCSX00000 — reads front touch 60/s", line);
        Assert.EndsWith("screen partly animated since frame 1000 (at most 19% of it moved)", line);
    }

    /// <summary>A 32x18 grid as a <see cref="W"/> x <see cref="H"/> picture (each cell a 2x2 block of its level: the
    /// detector samples one pixel per cell at this size).</summary>
    private static byte[] FromGrid(ReadOnlySpan<byte> grid)
    {
        byte[] px = new byte[W * H * 4];
        for (int y = 0; y < H; y++)
        {
            for (int x = 0; x < W; x++)
            {
                byte level = grid[y / 2 * InputWaitDetector.GridW + x / 2];
                int p = (y * W + x) * 4;
                px[p] = level;
                px[p + 1] = level;
                px[p + 2] = level;
                px[p + 3] = 255;
            }
        }

        return px;
    }

    /// <summary>The grid of a partly animated picture: background <paramref name="background"/>, with the first
    /// <paramref name="animatedCells"/> cells (from <paramref name="firstCell"/>) at <paramref name="level"/>.</summary>
    private static byte[] PartlyAnimatedGrid(byte background, int firstCell, int animatedCells, byte level)
    {
        byte[] grid = new byte[InputWaitDetector.GridW * InputWaitDetector.GridH];
        grid.AsSpan().Fill(background);
        for (int i = 0; i < animatedCells; i++)
        {
            grid[(firstCell + i) % grid.Length] = level;
        }

        return grid;
    }

    private const long FrameUs30 = 33_333;

    /// <summary>Feeds a 30 fps title (Killzone: Mercenary, God of War II on the Vita) that reads the front panel and the
    /// rear panel once and the buttons twice per frame (the rates their [input-wait] lines showed: front 30/s, ctrl
    /// 60/s, rear 30/s) and loads nothing; <paramref name="grid"/> gives frame i's luminance grid.</summary>
    private static InputWaitDetector Run30(int frames, Func<int, byte[]> grid, out List<ScreenActivity> changes)
    {
        var detector = new InputWaitDetector(60);
        var counters = default(ActivityCounters);
        changes = [];
        for (int i = 0; i < frames; i++)
        {
            counters = counters with
            {
                FrontTouchReads = counters.FrontTouchReads + 1,
                RearTouchReads = counters.RearTouchReads + 1,
                CtrlReads = counters.CtrlReads + 2,
                FileBytes = counters.FileBytes + 800,
            };
            if (detector.Feed(i, 1000 + i, i * FrameUs30, FromGrid(grid(i)), W, H, counters))
            {
                changes.Add(detector.State);
            }
        }

        return detector;
    }

    /// <summary>
    /// Measured on real screens (the per-frame grids of VITASHARP_INPUT_WAIT_TRACE runs; only the numbers are here):
    /// videos and gameplay that do NOT wait for the player change a part of the screen at a time, within 25% of the
    /// cells of their first picture, for at most 431 presented frames (Killzone: Mercenary's star map video; its
    /// briefing 310, God of War II combat 200, its cutscene 120) before they drift further; a screen that waits keeps
    /// animating in place (Killzone's SECURITY SCAN, a looped video: at most 21-24% of the cells, 2,543 frames). A
    /// partly animated picture that drifts every 431 frames is ACTIVE; one that loops in place for 1,200 frames waits.
    /// The shipped 3faba8bd rule (one window, 60 frames) called the drifting ones WAITING FOR INPUT.
    /// </summary>
    [Theory]
    [InlineData(431, 0.24)] // Killzone star map video
    [InlineData(310, 0.25)] // Killzone mission briefing
    [InlineData(200, 0.25)] // God of War II combat
    [InlineData(120, 0.17)] // God of War II opening cutscene
    public void APartlyAnimatedVideoOrGameplayThatDriftsIsNotWaiting(int runFrames, double animatedFraction)
    {
        int cells = InputWaitDetector.GridW * InputWaitDetector.GridH;
        int animated = (int)(animatedFraction * cells);
        // each run: a new background (every cell moves: the run ends) and a region that changes every frame
        InputWaitDetector d = Run30(2000, i =>
        {
            int run = i / runFrames;
            byte background = (byte)(40 + run % 2 * 60);
            byte level = (byte)(background + (i % 2 == 0 ? 0 : 40));
            return PartlyAnimatedGrid(background, run * 97, animated, level);
        }, out List<ScreenActivity> changes);
        Assert.DoesNotContain(ScreenActivity.WaitingForInput, changes);
        Assert.Equal(ScreenActivity.Active, d.State);
    }

    /// <summary>The waiting screens of the same runs: Killzone's SECURITY SCAN (a 47-frame video loop over 21% of the
    /// cells, front touch 30/s) and standing still in its gameplay (11%, particles) are WAITING FOR INPUT once the
    /// animation held <see cref="InputWaitDetector.PartlyAnimatedWindows"/> windows in place.</summary>
    [Theory]
    [InlineData(0.21, 47)] // SECURITY SCAN: AvPlayer jumps back every ~1.57 s
    [InlineData(0.11, 5)] // standing still in gameplay
    public void APartlyAnimatedScreenThatLoopsInPlaceWaits(double animatedFraction, int loopFrames)
    {
        int cells = InputWaitDetector.GridW * InputWaitDetector.GridH;
        int animated = (int)(animatedFraction * cells);
        InputWaitDetector d = Run30(1200, i => PartlyAnimatedGrid(40, 200, animated, (byte)(40 + i % loopFrames * 150 / loopFrames)), out List<ScreenActivity> changes);
        Assert.Equal(ScreenActivity.WaitingForInput, d.State);
        Assert.Equal(ScreenActivity.WaitingForInput, changes[^1]);
        Assert.Contains("reads front touch 30/s, ctrl buttons 60/s, rear touch 30/s; screen partly animated since frame 1000", d.Line("t"));
    }

    /// <summary>The neighbours: the same animation with the game loading is LOADING; with no input read it is an
    /// animation (ACTIVE, never BUSY); an animation over most of the screen (gameplay, a video) stays ACTIVE and the
    /// line says how much of the screen changed (the number to tune <see cref="InputWaitDetector.PartlyAnimatedCellsLimit"/>
    /// from an F8 capture).</summary>
    [Fact]
    public void APartlyAnimatedScreenLoadingOrWithoutReadsAndALargeAnimationAreNotWaiting()
    {
        InputWaitDetector loading = Run(800, (i, c) => (Animated(i, 12), c with { FrontTouchReads = c.FrontTouchReads + 1, FileBytes = c.FileBytes + 65536 }), out _);
        Assert.Equal(ScreenActivity.Loading, loading.State);
        InputWaitDetector noReads = Run(800, (i, c) => (Animated(i, 12), c), out List<ScreenActivity> noReadChanges);
        Assert.Equal(ScreenActivity.Active, noReads.State);
        Assert.DoesNotContain(ScreenActivity.Busy, noReadChanges);
        // 24 of 64 columns: 37.5% of the cells move
        InputWaitDetector large = Run(800, (i, c) => (Animated(i, 24), c with { FrontTouchReads = c.FrontTouchReads + 1 }), out _);
        Assert.Equal(ScreenActivity.Active, large.State);
        Assert.Matches(@"^ACTIVE: t — the picture changes \(frame \d+, 3[0-9]% of the screen against frame \d+\)", large.Line("t"));
    }

    [Fact]
    public void AChangeIsReportedOnlyOnceItHolds()
    {
        // still for 150 frames, then one different frame every 40 frames: no flapping back and forth
        byte[] still = Picture(40, boxX: 20), flash = Picture(200);
        InputWaitDetector d = Run(400, (i, c) => (i >= 150 && i % 40 == 0 ? flash : still, c with { CtrlReads = c.CtrlReads + 1 }), out List<ScreenActivity> changes);
        Assert.Equal(ScreenActivity.WaitingForInput, changes[0]);
        Assert.True(changes.Count <= 3, string.Join(",", changes));
        Assert.Equal(-1, new InputWaitDetector().StillSinceFrame);
        Assert.Equal(ScreenActivity.Unknown, new InputWaitDetector().State);
        Assert.NotEqual(ScreenActivity.Unknown, d.State);
    }

    /// <summary>The synthetic title: every frame it peeks the front panel and the pad through the real HLE functions and
    /// presents the same picture → WAITING FOR INPUT with the front touch and ctrl rates; then it reads a file every frame
    /// → LOADING. The counters come from the modules' hooks (<see cref="InputWaitMonitor.Counters"/>).</summary>
    [Fact]
    public void ASyntheticTitleThatPeeksTheTouchPanelWaitsAndOneThatReadsFilesLoads()
    {
        _harness = new HleHarness(fixture, "inputwait");
        _harness.Emu.Host.Input = new ScriptedInput();
        Touch touch = _harness.Module<Touch>();
        Ctrl ctrl = _harness.Module<Ctrl>();
        IoFileMgr io = _harness.Module<IoFileMgr>();
        string host = _harness.Emu.Vfs.Resolve("ux0:inputwait.bin", true)!;
        File.WriteAllBytes(host, new byte[1 << 20]);
        uint touchData = _harness.Alloc(0x90 * 4);
        uint pad = _harness.Alloc(0x40);
        uint buffer = _harness.Alloc(0x10000);
        Assert.Equal(0, Call(touch, "sceTouchSetSamplingState", 0, 1u));
        byte[] still = Picture(40, boxX: 20);
        InputWaitMonitor.CaptureStarted();
        try
        {
            Assert.True(InputWaitMonitor.Active);
            var detector = new InputWaitDetector(60);
            for (int i = 0; i < 120; i++)
            {
                Assert.True(Call(touch, "sceTouchPeek", 0, touchData, 1u) >= 0);
                Assert.Equal(1, Call(ctrl, "sceCtrlPeekBufferPositive", 0, pad, 1u));
                // the JIT's blocks are process-wide (other tests compile): left out of this title's counters
                detector.Feed(i, i, i * FrameUs, still, W, H, InputWaitMonitor.Counters(0) with { CodeBlocks = 0 });
            }

            Assert.Equal(ScreenActivity.WaitingForInput, detector.State);
            string line = detector.Line("PCSX00000");
            Assert.Contains("reads front touch 60/s, ctrl buttons 60/s", line);

            int fd = Call(io, "sceIoOpen", "ux0:inputwait.bin", 1, 0);
            Assert.True(fd > 0, $"0x{fd:X8}");
            for (int i = 120; i < 240; i++)
            {
                Assert.Equal(0x10000, Call(io, "sceIoRead", fd, buffer, 0x10000u));
                if (i % 15 == 14)
                {
                    Assert.Equal(0, Call(io, "sceIoLseek32", fd, 0, 0));
                }

                Assert.True(Call(touch, "sceTouchPeek", 0, touchData, 1u) >= 0);
                detector.Feed(i, i, i * FrameUs, still, W, H, InputWaitMonitor.Counters(0) with { CodeBlocks = 0 });
            }

            Assert.Equal(ScreenActivity.Loading, detector.State);
            // reported once it held a quarter of the window: the reads cover part of it by then
            Assert.Matches(@"^LOADING: PCSX00000 — file reads \d{3,} KB/s", detector.Line("PCSX00000"));
            Assert.Equal(0, Call(io, "sceIoClose", fd));
        }
        finally
        {
            InputWaitMonitor.CaptureStopped();
        }
    }

    /// <summary>The F8 report's "Screen state": the context.txt "screen:" line at the stop and the last [input-wait]
    /// changes of log.txt.</summary>
    [Fact]
    public void TheCaptureReportHasTheScreenState()
    {
        string dir = Path.Combine(Path.GetTempPath(), "vitasharp-inputwait-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllLines(Path.Combine(dir, "context.txt"), ["[start of the recording]", "screen: ACTIVE: A — the picture changes", "",
                "[stop of the recording]", "where: game A in front", "screen: WAITING FOR INPUT: A — reads front touch 60/s, ctrl buttons 0/s, rear touch 0/s; screen static since frame 77",
                "game keyboard: open, caret 2 of 5 characters"]);
            File.WriteAllLines(Path.Combine(dir, "log.txt"), ["12:00:00.000 [I] [input-wait] LOADING: A — file reads 900 KB/s", "other line",
                "12:00:01.000 [I] [input-wait] WAITING FOR INPUT: A — reads front touch 60/s"]);
            List<string> section = Core.Capture.CaptureAnalyzer.ScreenStateSection(dir, Core.Capture.CaptureAnalyzer.ContextSection(dir, stop: true));
            Assert.Equal("Screen state (waiting for input / loading / busy):", section[0]);
            Assert.Equal("  at the stop: WAITING FOR INPUT: A — reads front touch 60/s, ctrl buttons 0/s, rear touch 0/s; screen static since frame 77", section[1]);
            Assert.Equal("  game keyboard: open, caret 2 of 5 characters", section[2]);
            Assert.Equal(["    LOADING: A — file reads 900 KB/s", "    WAITING FOR INPUT: A — reads front touch 60/s"], section.Skip(4).Take(2));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    /// <summary>The process-wide monitor: its frames make the state a navigation script waits for (waitinput) and the
    /// line it logs; <see cref="InputWaitMonitor.WaitFor"/> returns at once when the state is already there.</summary>
    [Fact]
    public void TheMonitorReportsTheStateScriptsWaitFor()
    {
        InputWaitMonitor.Reset(16);
        InputWaitMonitor.Retain();
        try
        {
            byte[] still = Picture(40, boxX: 20);
            var counters = default(ActivityCounters);
            for (int i = 0; i < 40; i++)
            {
                counters = counters with { FrontTouchReads = counters.FrontTouchReads + 1 };
                InputWaitMonitor.OnFrame(i, i, still, W, H, counters, i * FrameUs);
            }

            Assert.Equal(ScreenActivity.WaitingForInput, InputWaitMonitor.State);
            Assert.True(InputWaitMonitor.WaitFor(ScreenActivity.WaitingForInput, TimeSpan.Zero));
            Assert.StartsWith("WAITING FOR INPUT: ", InputWaitMonitor.LastLine);
            Assert.Contains("reads front touch 60/s", InputWaitMonitor.Describe());
        }
        finally
        {
            InputWaitMonitor.Release();
            InputWaitMonitor.Reset();
        }
    }

    /// <summary>Killzone: Mercenary's SECURITY SCAN streams a looped mp4 through AvPlayer and opens files 2.0 times per
    /// second with 24 KB/s read while it waits for the thumb: with every open counted it flapped between WAITING FOR
    /// INPUT and LOADING every 2-6 s (OpensPerSecond = 2). Opening again one of the last files is not a new load; a
    /// new file is, and the LOADING line names the last file opened.</summary>
    [Fact]
    public void ReopeningTheSameFileIsNotLoadingAndTheLoadingLineNamesTheFile()
    {
        InputWaitMonitor.Reset(16);
        InputWaitMonitor.Retain();
        try
        {
            long before = InputWaitMonitor.Counters(0).FileOpens;
            for (int i = 0; i < 60; i++)
            {
                InputWaitMonitor.FileOpened("app0:movies/intro.mp4");
            }

            Assert.Equal(before + 1, InputWaitMonitor.Counters(0).FileOpens);
            for (int i = 0; i < InputWaitMonitor.RecentOpens; i++)
            {
                InputWaitMonitor.FileOpened($"app0:level/part{i}.pak");
            }

            Assert.Equal(before + 1 + InputWaitMonitor.RecentOpens, InputWaitMonitor.Counters(0).FileOpens);
            // pushed out by the 8 newer files: a new open again
            InputWaitMonitor.FileOpened("app0:movies/intro.mp4");
            Assert.Equal(before + 2 + InputWaitMonitor.RecentOpens, InputWaitMonitor.Counters(0).FileOpens);

            InputWaitMonitor.FileOpened("app0:level/part3.pak");
            byte[] still = Picture(40, boxX: 20);
            var counters = default(ActivityCounters);
            for (int i = 0; i < 40; i++)
            {
                counters = counters with { FrontTouchReads = counters.FrontTouchReads + 1, FileOpens = counters.FileOpens + 1 };
                InputWaitMonitor.OnFrame(i, i, still, W, H, counters, i * FrameUs);
            }

            Assert.Equal(ScreenActivity.Loading, InputWaitMonitor.State);
            Assert.EndsWith("; last file opened app0:level/part3.pak", InputWaitMonitor.LastLine);
        }
        finally
        {
            InputWaitMonitor.Release();
            InputWaitMonitor.Reset();
        }
    }

    /// <summary>VITASHARP_INPUT_WAIT_TRACE: a record keeps what the detector saw (hash, counters, grid), and replaying the
    /// records through <see cref="InputWaitDetector.FeedGrid"/> makes the same decisions as the pixels did.</summary>
    [Fact]
    public void ATraceRecordRoundTripsAndItsReplayDecidesLikeThePixels()
    {
        var live = new InputWaitDetector(60);
        var replay = new InputWaitDetector(60);
        var counters = default(ActivityCounters);
        byte[] buffer = new byte[InputWaitTrace.RecordBytes];
        for (int i = 0; i < 900; i++)
        {
            counters = counters with { FrontTouchReads = counters.FrontTouchReads + 1, FileOpens = counters.FileOpens + (i > 700 ? 1 : 0) };
            bool liveChanged = live.Feed(i, 50 + i, i * FrameUs, Animated(i, 12), W, H, counters);
            var record = new InputWaitTraceRecord(i, 50 + i, i * FrameUs, live.LastHash, counters, live.LastGrid.ToArray());
            InputWaitTrace.Encode(record, buffer);
            InputWaitTraceRecord back = InputWaitTrace.Decode(buffer);
            Assert.Equal(record.Counters, back.Counters);
            Assert.Equal(record.Hash, back.Hash);
            Assert.Equal(record.Grid, back.Grid);
            Assert.Equal(liveChanged, replay.FeedGrid(back.Present, back.GuestFrame, back.TimeUs, back.Hash, back.Grid, back.Counters));
            Assert.Equal(live.State, replay.State);
        }

        Assert.Equal(ScreenActivity.Loading, replay.State);
    }

    /// <summary>Off (no debug mode, no capture, no VITASHARP_INPUT_WAIT) the hooks count nothing.</summary>
    [Fact]
    public void OffTheHooksCountNothing()
    {
        if (InputWaitMonitor.Active)
        {
            return; // debug mode or VITASHARP_INPUT_WAIT=1 in this process: the contract below does not apply
        }

        _harness = new HleHarness(fixture, "inputwaitoff");
        _harness.Emu.Host.Input = new ScriptedInput();
        Ctrl ctrl = _harness.Module<Ctrl>();
        uint pad = _harness.Alloc(0x40);
        long before = InputWaitMonitor.Counters(0).CtrlReads;
        Assert.Equal(1, Call(ctrl, "sceCtrlPeekBufferPositive", 0, pad, 1u));
        Assert.Equal(before, InputWaitMonitor.Counters(0).CtrlReads);
        Assert.StartsWith("UNKNOWN: the detector is off", InputWaitMonitor.Describe());
    }
}
