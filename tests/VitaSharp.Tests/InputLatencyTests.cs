using Silk.NET.Vulkan;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Host;
using VitaSharp.Core.Input;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;
using VitaSharp.Mobile.Core.Input;
using VitaSharp.Mobile.Core.Performance;
using VitaSharp.Renderer.Vulkan;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// VITASHARP_LOW_LATENCY and the "input latency" line: the time from a finger or button to the picture on Android. The
/// activity and the phone's window do not run here: models of Android's input dispatch and of the display's queue of
/// images take the decisions the app takes.
/// </summary>
[Collection("guest")]
public sealed class InputLatencyTests : IDisposable
{
    private const long RefreshUs = 16_667;

    private readonly GuestMemoryFixture _fixture;

    public InputLatencyTests(GuestMemoryFixture fixture)
    {
        _fixture = fixture;
        InputLatency.Reset();
    }

    public void Dispose() => InputLatency.Reset();

    // ---- touch

    /// <summary>Android's ViewRootImpl: movements wait for the next refresh unless the window asked for them unbuffered;
    /// a press or release never waits, and takes the held movements with it.</summary>
    private sealed class Dispatcher(OnScreenPad pad, InputDelivery delivery)
    {
        private readonly List<((int, float, float)[] Fingers, long TimeUs)> _held = [];

        public void Move((int, float, float) finger, long timeUs)
        {
            _held.Add(([finger], timeUs));
            if (delivery != InputDelivery.Batched)
            {
                Refresh();
            }
        }

        public void PressOrRelease((int, float, float)[] fingers, long timeUs)
        {
            Refresh();
            pad.Update(fingers, timeUs);
        }

        public void Refresh()
        {
            foreach (((int, float, float)[] fingers, long timeUs) in _held)
            {
                pad.Update(fingers, timeUs);
            }

            _held.Clear();
        }
    }

    private static OnScreenControl LeftStick => OnScreenPad.DefaultLayout.First(control => control.Control == VitaControl.LStickUp);

    private static (int, float, float) On(OnScreenControl control, float across) =>
        (0, control.X + control.Width * across, control.Y + control.Height / 2);

    /// <summary>Fails without the fix: the stick's new position waits for the display's refresh.</summary>
    [Theory]
    [InlineData(26)]
    [InlineData(29)]
    [InlineData(30)]
    [InlineData(36)]
    public void AMovementReachesTheControllerBeforeTheNextRefresh(int apiLevel)
    {
        var pad = new OnScreenPad(() => 0);
        var dispatcher = new Dispatcher(pad, InputDeliveryChoice.For(asked: true, apiLevel));
        dispatcher.PressOrRelease([On(LeftStick, 0.5f)], 1000);
        Assert.InRange(pad.GetController(0).Lx, 126, 130);
        dispatcher.Move(On(LeftStick, 1f), 2000);
        Assert.Equal(255, pad.GetController(0).Lx);
    }

    /// <summary>Without the key Android's delivery stays as it was.</summary>
    [Theory]
    [InlineData(26)]
    [InlineData(36)]
    public void WithoutTheKeyMovementsComeWithTheRefresh(int apiLevel)
    {
        InputDelivery delivery = InputDeliveryChoice.For(asked: false, apiLevel);
        Assert.Equal(InputDelivery.Batched, delivery);
        var pad = new OnScreenPad(() => 0);
        var dispatcher = new Dispatcher(pad, delivery);
        dispatcher.PressOrRelease([On(LeftStick, 0.5f)], 1000);
        dispatcher.Move(On(LeftStick, 1f), 2000);
        Assert.InRange(pad.GetController(0).Lx, 126, 130);
        dispatcher.Refresh();
        Assert.Equal(255, pad.GetController(0).Lx);
    }

    /// <summary>The neighbour that cannot change: a press and a release act at once either way, after the movements before
    /// them.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PressesAndReleasesNeverWait(bool asked)
    {
        OnScreenControl cross = OnScreenPad.DefaultLayout.First(control => control.Control == VitaControl.Cross);
        var pad = new OnScreenPad(() => 0);
        var dispatcher = new Dispatcher(pad, InputDeliveryChoice.For(asked, 36));
        dispatcher.PressOrRelease([On(cross, 0.5f)], 1000);
        Assert.Equal(VitaButtons.Cross, pad.GetController(0).Buttons);
        dispatcher.Move(On(cross, 0.6f), 2000);
        dispatcher.PressOrRelease([], 3000);
        Assert.Equal(default, pad.GetController(0).Buttons);
    }

    [Fact]
    public void TheWaysOfAskingFollowTheAndroidVersion()
    {
        Assert.Equal(InputDelivery.PerGesture, InputDeliveryChoice.For(asked: true, 29));
        Assert.Equal(InputDelivery.PerSource, InputDeliveryChoice.For(asked: true, 30));
    }

    // ---- images

    /// <summary>The display's side of a swapchain: at every refresh it shows the oldest ready image (FIFO) or the newest
    /// (MAILBOX). Returns the longest time an image shown had been ready, and the most images ready at a refresh.</summary>
    private static (long LongestWaitUs, int MostWaiting) Show(PresentModeKHR mode, long[] readyUs)
    {
        var waiting = new Queue<long>();
        int next = 0, most = 0;
        long longest = 0;
        for (long refresh = RefreshUs; next < readyUs.Length || waiting.Count > 0; refresh += RefreshUs)
        {
            while (next < readyUs.Length && readyUs[next] <= refresh)
            {
                if (mode == PresentModeKHR.MailboxKhr)
                {
                    waiting.Clear();
                }

                waiting.Enqueue(readyUs[next++]);
            }

            most = Math.Max(most, waiting.Count);
            if (waiting.TryDequeue(out long shown))
            {
                longest = Math.Max(longest, refresh - shown);
            }
        }

        return (longest, most);
    }

    /// <summary>Two frames end within one refresh, and the next ones come one per refresh: with FIFO every one of them
    /// waits a refresh more.</summary>
    private static readonly long[] s_twoInOneRefresh = [2_000, 15_000, 20_000, 36_000, 53_000, 70_000, 86_000];

    /// <summary>Fails without the fix: a finished image waits for the display behind another one.</summary>
    [Fact]
    public void AFinishedImageNeverWaitsBehindAnother()
    {
        PresentModeKHR mode = VulkanRenderer.ChoosePresentMode(vsync: true, newestImage: true, [PresentModeKHR.FifoKhr, PresentModeKHR.MailboxKhr]);
        (long longest, int most) = Show(mode, s_twoInOneRefresh);
        Assert.Equal(1, most);
        Assert.InRange(longest, 0, RefreshUs);
    }

    /// <summary>The model sees the wait of the default mode.</summary>
    [Fact]
    public void WithFifoImagesWaitBehindOthers()
    {
        (long longest, int most) = Show(PresentModeKHR.FifoKhr, s_twoInOneRefresh);
        Assert.Equal(2, most);
        Assert.True(longest > RefreshUs);
    }

    /// <summary>Without the key, or on a surface that does not offer it, the modes are the ones from before.</summary>
    [Theory]
    [InlineData(true, false, true, true, PresentModeKHR.FifoKhr)]
    [InlineData(true, true, false, true, PresentModeKHR.FifoKhr)]
    [InlineData(false, false, true, true, PresentModeKHR.MailboxKhr)]
    [InlineData(false, false, false, true, PresentModeKHR.ImmediateKhr)]
    [InlineData(false, false, false, false, PresentModeKHR.FifoKhr)]
    [InlineData(false, true, true, true, PresentModeKHR.MailboxKhr)]
    public void TheOtherPresentModesStay(bool vsync, bool newestImage, bool mailbox, bool immediate, PresentModeKHR expected)
    {
        var modes = new List<PresentModeKHR> { PresentModeKHR.FifoKhr };
        if (mailbox)
        {
            modes.Add(PresentModeKHR.MailboxKhr);
        }

        if (immediate)
        {
            modes.Add(PresentModeKHR.ImmediateKhr);
        }

        Assert.Equal(expected, VulkanRenderer.ChoosePresentMode(vsync, newestImage, modes.ToArray()));
    }

    // ---- display

    /// <summary>Fails without the fix: a 60 fps game held the display at 60 Hz.</summary>
    [Theory]
    [InlineData(60f, 120f)]
    [InlineData(30f, 120f)]
    [InlineData(20f, 120f)]
    public void TheDisplayRunsAtTheFastestRateTheGameDivides(float gameRate, float expected) =>
        Assert.Equal(expected, DisplayRateChoice.For(gameRate, [60f, 90f, 120f, 144f], fastest: true));

    [Theory]
    [InlineData(60f, false, 60f)] // without the key: the game's rate
    [InlineData(45f, true, 90f)]
    [InlineData(50f, true, 50f)] // nothing it divides
    [InlineData(0f, true, 0f)]
    public void OtherwiseItRunsAtTheGamesRate(float gameRate, bool fastest, float expected) =>
        Assert.Equal(expected, DisplayRateChoice.For(gameRate, [60f, 90f, 120f], fastest));

    [Fact]
    public void ARateJustOffTheMultipleCounts()
    {
        Assert.Equal(119.88f, DisplayRateChoice.For(60f, [59.94f, 119.88f], fastest: true));
        Assert.Equal(60f, DisplayRateChoice.For(60f, [], fastest: true));
    }

    // ---- the key

    [Theory]
    [InlineData(null, false, false, false)]
    [InlineData("", false, false, false)]
    [InlineData("0", false, false, false)]
    [InlineData("1", true, true, false)] // the faster display only by name: it uses more battery
    [InlineData("input,images,display", true, true, true)]
    [InlineData(" 1\r", true, true, false)]
    [InlineData("input", true, false, false)]
    [InlineData("images", false, true, false)]
    [InlineData("display", false, false, true)]
    [InlineData("Input, DISPLAY", true, false, true)]
    [InlineData("inputs", false, false, false)]
    public void TheKeyTurnsOnEachPart(string? value, bool input, bool images, bool display) =>
        Assert.Equal(new LowLatency(input, images, display), LowLatency.Parse(value));

    // ---- the line

    [Fact]
    public void TheLineHasTheMedianAndThe95thPercentileOfEachPart()
    {
        for (int i = 1; i <= 100; i++)
        {
            InputLatency.HostEvent(InputLatency.Source.Touch, 1_000_000, 1_000_000 + i * 1000);
        }

        InputLatency.GuestRead(1_007_000);
        InputLatency.GuestRead(1_050_000); // nothing new: no age, but the newest read
        Assert.Equal(1_050_000, InputLatency.LastReadUs);
        InputLatency.Presented(1_050_000, 1_071_000);
        InputLatency.Presented(0, 1_071_000); // no read before it
        InputLatency.Shown(1_050_000, 1_071_000, 1_103_000, 1_086_000);
        string line = InputLatency.Line(closeWindow: false);
        Assert.Contains("touch event->app 50/95 ms (100)", line, StringComparison.Ordinal);
        Assert.Contains("controller event->app none", line, StringComparison.Ordinal);
        Assert.Contains("newest event's age at the game's read 7/7 ms (1)", line, StringComparison.Ordinal);
        Assert.Contains("read->present 21/21 ms (1)", line, StringComparison.Ordinal);
        Assert.Contains("present->screen 32/32 ms (1)", line, StringComparison.Ordinal);
        Assert.Contains("read->screen 53/53 ms (1)", line, StringComparison.Ordinal);
        Assert.Contains("shown later than it could be 17/17 ms (1)", line, StringComparison.Ordinal);
    }

    /// <summary>The line says how many touches and input events the window had (01/01: a match whose touch->game time
    /// read "none" could not tell a window without touches from a broken measure): fingers put down, touch events (each
    /// batched point of a move) and controller events, closed with the window like the times.</summary>
    [Fact]
    public void TheLineCountsTheWindowsTouchesAndEvents()
    {
        Assert.Contains("host input in the window: 0 touches (fingers put down), 0 touch events, 0 controller events", InputLatency.Line(closeWindow: false), StringComparison.Ordinal);
        InputLatency.TouchDown();
        InputLatency.TouchDown();
        for (int i = 0; i < 5; i++)
        {
            InputLatency.HostEvent(InputLatency.Source.Touch, 1_000_000, 1_004_000);
        }

        InputLatency.HostEvent(InputLatency.Source.Controller, 1_000_000, 1_002_000);
        Assert.Contains("host input in the window: 2 touches (fingers put down), 5 touch events, 1 controller events", InputLatency.Line(closeWindow: false), StringComparison.Ordinal);
        Assert.Contains("host input in the window: 2 touches (fingers put down), 5 touch events, 1 controller events", InputLatency.Line(closeWindow: true), StringComparison.Ordinal);
        Assert.Contains("host input in the window: 0 touches (fingers put down), 0 touch events, 0 controller events", InputLatency.Line(closeWindow: false), StringComparison.Ordinal);
    }

    /// <summary>The periodic log closes the window; a capture in between reads it and changes nothing.</summary>
    [Fact]
    public void OnlyThePeriodicLogClosesTheWindow()
    {
        InputLatency.Presented(1, 5_001);
        Assert.Contains("read->present 5/5 ms (1)", InputLatency.Line(closeWindow: false), StringComparison.Ordinal);
        Assert.Contains("read->present 5/5 ms (1)", InputLatency.Line(closeWindow: true), StringComparison.Ordinal);
        Assert.Contains("read->present none", InputLatency.Line(closeWindow: false), StringComparison.Ordinal);
        InputLatency.Presented(1, 9_001);
        Assert.Contains("read->present 9/9 ms (1)", InputLatency.Line(closeWindow: false), StringComparison.Ordinal);
    }

    [Fact]
    public void MeasuringAllocatesNothing()
    {
        Measure(1);
        long before = GC.GetAllocatedBytesForCurrentThread();
        Measure(1000);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    private static void Measure(int frames)
    {
        for (int i = 0; i < frames; i++)
        {
            long now = InputLatency.NowUs;
            InputLatency.HostEvent(InputLatency.Source.Controller, now - 3000, now);
            InputLatency.ControllerRead(1, "TEST00001", "peek", 1);
            InputLatency.GuestRead(now);
            InputLatency.Presented(InputLatency.LastReadUs, now);
            InputLatency.Shown(now, now, now, now);
        }
    }

    // ---- the game's side

    private sealed class Presents : IGpuBackend
    {
        public readonly List<long> InputReadUs = [];

        public long PresentCount => InputReadUs.Count;

        public byte[]? ExportDumpState() => null;

        public void Execute(GpuCommand command)
        {
            if (command is SignalCommand signal)
            {
                signal.Signal();
            }
            else if (command is PresentCommand present)
            {
                InputReadUs.Add(present.InputReadUs);
            }
        }

        public void Dispose()
        {
        }
    }

    [Fact]
    public void ReadsOfTheControllerAndThePanelsCount()
    {
        using var harness = new HleHarness(_fixture, "inputlatency");
        uint data = harness.Alloc(0x100);
        Assert.Equal(1, Call(harness.Module<Ctrl>(), "sceCtrlPeekBufferPositive", 0, data, 1u));
        long controller = InputLatency.LastReadUs;
        Assert.True(controller > 0);
        InputLatency.Reset();
        Touch touch = harness.Module<Touch>();
        Assert.Equal(0, Call(touch, "sceTouchSetSamplingState", 0, 1u));
        Assert.Equal(1, Call(touch, "sceTouchPeek", 0, data, 1u));
        Assert.True(InputLatency.LastReadUs > 0);
    }

    [Fact]
    public void TheLineHasEachWayAProcessReadsTheController()
    {
        using var harness = new HleHarness(_fixture, "ctrlreads");
        Ctrl ctrl = harness.Module<Ctrl>();
        uint data = harness.Alloc(32 * 4);
        Assert.Contains("; controller reads none", InputLatency.Line(closeWindow: false), StringComparison.Ordinal);
        Call(ctrl, "sceCtrlPeekBufferPositive", 0, data, 1u);
        Call(ctrl, "sceCtrlPeekBufferPositive", 0, data, 1u);
        Call(ctrl, "sceCtrlPeekBufferPositive", 0, data, 3u);
        Call(ctrl, "sceCtrlPeekBufferNegative", 0, data, 1u);
        Call(ctrl, "sceCtrlPeekBufferPositiveExt2", 0, data, 1u);
        harness.OnGuest(_ => Call(ctrl, "sceCtrlReadBufferPositive", 0, data, 2u));
        string pid = $"(pid 0x{harness.Emu.Pid:X})";
        string line = InputLatency.Line(closeWindow: true);
        Assert.Contains($"{pid} sceCtrlPeekBufferPositive n=1 x2 (total 2)", line, StringComparison.Ordinal);
        Assert.Contains($"{pid} sceCtrlPeekBufferPositive n=3 x1 (total 1)", line, StringComparison.Ordinal);
        Assert.Contains($"{pid} sceCtrlPeekBufferNegative n=1 x1 (total 1)", line, StringComparison.Ordinal);
        Assert.Contains($"{pid} sceCtrlPeekBufferPositiveExt2 n=1 x1 (total 1)", line, StringComparison.Ordinal);
        Assert.Contains($"{pid} sceCtrlReadBufferPositive n=2 x1 (total 1)", line, StringComparison.Ordinal);
        Call(ctrl, "sceCtrlPeekBufferPositive", 0, data, 1u);
        Assert.Contains($"{pid} sceCtrlPeekBufferPositive n=1 x1 (total 3)", InputLatency.Line(closeWindow: false), StringComparison.Ordinal);
    }

    [Fact]
    public void ProcessesAreCountedApartAndTheTableHasAnEnd()
    {
        InputLatency.ControllerRead(1, "", "peek", 1);
        InputLatency.ControllerRead(2, "TEST00001", "peek", 1);
        for (uint samples = 1; samples <= 2 * InputLatency.MostControllerReads; samples++)
        {
            InputLatency.ControllerRead(3, "", "peek", samples);
        }

        string line = InputLatency.Line(closeWindow: false);
        Assert.Contains(" process (pid 0x1) peek n=1 x1 (total 1),", line, StringComparison.Ordinal);
        Assert.Contains(" TEST00001 (pid 0x2) peek n=1 x1 (total 1),", line, StringComparison.Ordinal);
        Assert.Equal(InputLatency.MostControllerReads, line.Split("(pid ").Length - 1);
    }

    /// <summary>Fails without the fix: a frame keeps the read it was made from, although the game reads again for the
    /// next one while the frame waits in the display queue.</summary>
    [Fact]
    public void AQueuedFrameKeepsTheReadBeforeIt()
    {
        using var harness = new HleHarness(_fixture, "inputlatencyqueue");
        var presents = new Presents();
        harness.Emu.Gpu.Backend = presents;
        Gxm gxm = harness.Module<Gxm>();
        using var readAgain = new ManualResetEventSlim();
        uint frameBuffer = harness.Alloc(0x18);
        GuestMemory.W32(frameBuffer, 0x18);
        GuestMemory.W32(frameBuffer + 4, harness.Alloc(960 * 544 * 4));
        GuestMemory.W32(frameBuffer + 8, 960);
        GuestMemory.W32(frameBuffer + 16, 960);
        GuestMemory.W32(frameBuffer + 20, 544);
        uint callback = new VitaSharp.Core.Hle.HleGuestStubs(gxm, "inputlatency").Host("display callback", context =>
        {
            using (VitaSharp.Core.Kernel.Scheduler.Block())
            {
                readAgain.Wait();
            }

            Assert.Equal(0, Call(harness.Module<Display>(), "SetFrameBuf", frameBuffer, 1u));
            context.Return(0);
        });
        uint parameters = harness.Alloc(0x14), word = harness.Word(0);
        GuestMemory.W32(parameters + 4, 2);
        GuestMemory.W32(parameters + 8, callback);
        GuestMemory.W32(parameters + 12, 4);
        GuestMemory.W32(parameters + 16, 0x200000);
        Assert.Equal(0, Call(gxm, "sceGxmInitialize", parameters));
        try
        {
            Assert.Equal(0, Call(gxm, "sceGxmSyncObjectCreate", new Ptr<uint>(word)));
            uint first = GuestMemory.R32(word);
            Assert.Equal(0, Call(gxm, "sceGxmSyncObjectCreate", new Ptr<uint>(word)));
            uint second = GuestMemory.R32(word);
            uint data = harness.Word(0);
            harness.Emu.Running = true;
            harness.OnGuest(_ =>
            {
                InputLatency.GuestRead(1_000);
                Assert.Equal(0, Call(gxm, "sceGxmDisplayQueueAddEntry", first, second, data));
                InputLatency.GuestRead(2_000);
                readAgain.Set();
                Assert.Equal(0, Call(gxm, "sceGxmDisplayQueueFinish"));
                // a flip without the display queue: the newest read
                Assert.Equal(0, Call(harness.Module<Display>(), "SetFrameBuf", frameBuffer, 1u));
            });
            harness.Emu.Gpu.WaitIdle();
            Assert.Equal([1_000L, 2_000L], presents.InputReadUs);
        }
        finally
        {
            readAgain.Set();
            harness.Emu.Running = false;
            Call(gxm, "sceGxmTerminate");
            harness.Emu.Gpu.WaitIdle();
            harness.Emu.Gpu.Backend = null;
        }
    }

    // ---- the app's wiring (its sources are read: the activity does not run here)

    [Theory]
    [InlineData("GameActivity.cs", "InputDeliveryChoice.For(LowLatency.Asked.Input")]
    [InlineData("GameActivity.cs", "DecorView.RequestUnbufferedDispatch(")]
    [InlineData("GameActivity.cs", "InputLatency.HostEvent(InputLatency.Source.Controller")]
    [InlineData("GameActivity.cs", "InputLatency.Line(closeWindow: true)")]
    [InlineData("OnScreenControlsView.cs", "RequestUnbufferedDispatch(e)")]
    [InlineData("OnScreenControlsView.cs", "InputLatency.HostEvent(InputLatency.Source.Touch")]
    [InlineData("OnScreenControlsView.cs", "InputLatency.TouchDown()")]
    [InlineData("GameDisplayTuning.cs", "DisplayRateChoice.For(")]
    public void TheAppUsesTheTestedRules(string file, string call)
    {
        string source = File.ReadAllText(Path.Combine(TestRepoRoot.Get(), "src", "VitaSharp.Android", "Platforms", "Android", "Game", file));
        Assert.Contains(call, source, StringComparison.Ordinal);
    }
}
