using VitaSharp.Core;
using VitaSharp.Core.Capture;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The pace a game asks of the display, per process: how many vblanks each sceDisplayWaitSetFrameBuf* waited for (the
/// vcount it asked) and how many vblanks passed between its flips. Jak and Daxter Collection asks 3 (20 frames a
/// second) on its own: without these counts the F8 report showed only the frame times, and a game that picks 20 fps
/// looked like a slow emulator. The guest clock is frozen and the frame rate unlimited (no wait): every flip falls in
/// the same vblank, so the counts never depend on the host clock.
/// </summary>
[Collection("guest")]
public sealed class DisplayPaceTests(GuestMemoryFixture fixture) : IDisposable
{
    private const uint NextFrame = 1;
    private readonly HleHarness _harness = new(fixture, "disppace");
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vitasharp-disppace-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        _harness.Dispose();
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, true);
        }
    }

    /// <summary>A display that presents nothing: the flips' presents complete at once.</summary>
    private sealed class NullDisplay : IGpuBackend
    {
        public long PresentCount => 0;
        public byte[]? ExportDumpState() => null;

        public void Execute(GpuCommand command)
        {
        }

        public void Dispose()
        {
        }
    }

    private uint FrameBuf()
    {
        uint pixels = _harness.Alloc(64 * 64 * 4);
        uint param = _harness.Alloc(0x20);
        GuestMemory.W32(param, 0x18);
        GuestMemory.W32(param + 4, pixels);
        GuestMemory.W32(param + 8, 64);
        GuestMemory.W32(param + 12, 0);
        GuestMemory.W32(param + 16, 64);
        GuestMemory.W32(param + 20, 64);
        return param;
    }

    /// <summary>One plain wait (vcount 1), then four frames as Jak's display callback makes them (wait for 3 vblanks,
    /// flip NEXTFRAME): the capture's stop section and the end-of-run log both give the two histograms.</summary>
    [Fact]
    public void TheVcountsAskedAndTheVblanksBetweenFlipsAreCountedPerProcess()
    {
        _harness.Emu.Gpu.Backend = new NullDisplay();
        FrameRateMode oldMode = FrameRate.Mode;
        FrameRate.Mode = FrameRateMode.Unlimited;
        Display display = _harness.Module<Display>();
        uint[] buffers = [FrameBuf(), FrameBuf()];
        GuestClock.Freeze();
        try
        {
            GuestRun run = _harness.Start(_ =>
            {
                Assert.Equal(0, Call(display, "sceDisplayWaitSetFrameBuf"));
                for (int frame = 0; frame < 4; frame++)
                {
                    Assert.Equal(0, Call(display, "sceDisplayWaitSetFrameBufMulti", 3u));
                    Assert.Equal(0, Call(display, "sceDisplaySetFrameBuf", buffers[frame & 1], NextFrame));
                }
            });
            _harness.Join(run);
        }
        finally
        {
            GuestClock.Thaw();
            FrameRate.Mode = oldMode;
        }

        _harness.Emu.Gpu.WaitIdle();
        _harness.Emu.Gpu.Backend = null;

        string pace = $"pid 0x{_harness.Emu.Pid:X}";
        const string Asked = "vcount asked by sceDisplayWaitSetFrameBuf* 1 x1, 3 x4; flips 4, vblanks between flips 0 x3";
        string stop = CaptureContext.Describe(_harness.Emu, "stop");
        string? line = stop.Split('\n').Select(l => l.TrimEnd('\r')).FirstOrDefault(l => l.StartsWith("display-pace: " + pace, StringComparison.Ordinal));
        Assert.NotNull(line);
        Assert.EndsWith(Asked, line);

        var log = Core.Util.SessionReport.Lines(_harness.Emu).ToList();
        Assert.Contains(log, l => l.StartsWith("PERF display pace: " + pace, StringComparison.Ordinal) && l.EndsWith(Asked, StringComparison.Ordinal));

        // the flips since the last report: the four of this run in the first, none in the next
        Assert.Contains(log, l => l.StartsWith("PERF display pace: " + pace, StringComparison.Ordinal) && l.EndsWith(": vblanks between flips since the last line: 0 x3", StringComparison.Ordinal));
        var next = Core.Util.SessionReport.Lines(_harness.Emu).ToList();
        Assert.Contains(next, l => l.StartsWith("PERF display pace: " + pace, StringComparison.Ordinal) && l.EndsWith(": vblanks between flips since the last line: none", StringComparison.Ordinal));
    }

    /// <summary>report.txt has a "Display pace" section with each process's line of context.txt's stop section.</summary>
    [Fact]
    public void TheReportListsEachProcessPace()
    {
        Directory.CreateDirectory(_dir);
        const string App = "pid 0x10 PCSE00000: vcount asked by sceDisplayWaitSetFrameBuf* 3 x1200; flips 1200, vblanks between flips 3 x1150, 4 x40, 6 x9";
        const string Shell = "pid 0x1 main: vcount asked by sceDisplayWaitSetFrameBuf* none; flips 3, vblanks between flips 1 x2";
        File.WriteAllLines(Path.Combine(_dir, "context.txt"),
        [
            "[start of the recording]",
            "where: title",
            "[stop of the recording]",
            "where: title",
            "display-pace: " + App,
            "display-pace: " + Shell,
        ]);

        string report = CaptureAnalyzer.Analyze(_dir, quiet: true);

        int section = report.IndexOf("Display pace (", StringComparison.Ordinal);
        Assert.True(section >= 0, "no Display pace section");
        Assert.True(report.IndexOf("  " + App, StringComparison.Ordinal) > section, "the application's line is not in the section");
        Assert.True(report.IndexOf("  " + Shell, StringComparison.Ordinal) > section, "the shell's line is not in the section");
    }
}
