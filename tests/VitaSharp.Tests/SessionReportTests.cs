using VitaSharp.Core;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// <see cref="SessionReport"/>: the end-of-run lines the desktop Runner and the Android session write, and the periodic
/// subset Android puts in its log file while a game runs (the process is often killed instead of stopped).
/// </summary>
[Collection("guest")]
public sealed class SessionReportTests(GuestMemoryFixture fixture)
{
    /// <summary>What may stand between the GPU commands and the host process: the audio summary, and the lines of counters
    /// of the whole process, written only when some earlier session (another test) raised them.</summary>
    private static readonly string[] s_betweenGpuAndProcess =
    [
        "AUDIO summary", "[dbg]", "  frame rate ", "  IMMEDIATE flips held ", "  flips that waited ", "  scene gates opened early ", "PERF ngs: ", "PERF allocators: ",
    ];

    [Fact]
    public void EndOfRunAndPeriodicLines()
    {
        string root = Path.Combine(Path.GetTempPath(), "vitasharp-report-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        bool jitEnabled = VitaSharp.Core.Cpu.Jit.Enabled;
        string jitMode = VitaSharp.Core.Cpu.Jit.Mode;
        var emu = new Emulator(new EmulatorOptions { FsRoot = root, Memory = fixture.Memory, EnableJit = false, CpuBackend = "interp" });
        long presentWaits = VitaSharp.Core.Hle.Modules.Display.PresentWaits;
        try
        {
            VitaSharp.Core.Hle.Modules.Display.PresentWaits = presentWaits + 1; // as after a test that presented frames
            var lines = SessionReport.Lines(emu).ToList();
            Assert.StartsWith("Stopping. ", lines[0]);
            Assert.Contains(lines, l => l.StartsWith("  GPU commands: submitted ", StringComparison.Ordinal));
            Assert.Contains(lines, l => l.StartsWith("PERF cpu ", StringComparison.Ordinal));
            Assert.StartsWith("PERF allocated ", lines[^1]);
            Assert.Contains("ms per GC), gen0 before the last young GC ", lines[^1]);
            // the order the desktop always wrote: GPU commands, AUDIO summary, then the host process
            int gpu = lines.FindIndex(l => l.StartsWith("  GPU commands", StringComparison.Ordinal));
            int cpu = lines.FindIndex(l => l.StartsWith("PERF cpu ", StringComparison.Ordinal));
            Assert.True(gpu < cpu);
            Assert.All(lines.Skip(gpu + 1).Take(cpu - gpu - 1), l => Assert.True(s_betweenGpuAndProcess.Any(start => l.StartsWith(start, StringComparison.Ordinal)), l));

            var periodic = SessionReport.PeriodicLines(emu).ToList();
            Assert.StartsWith("PERF periodic summary: frame ", periodic[0]);
            Assert.Contains(periodic, l => l.StartsWith("  GPU commands: submitted ", StringComparison.Ordinal));
            Assert.Contains(periodic, l => l.StartsWith("PERF cpu ", StringComparison.Ordinal));
            Assert.Contains(periodic, l => l.StartsWith("  storage: ", StringComparison.Ordinal));
            Assert.DoesNotContain(periodic, l => l.StartsWith("Stopping.", StringComparison.Ordinal));
            // no part of the summary threw (its error line names the exception); the PERF exceptions line is the count
            // of the process's managed throws, which the periodic summary carries
            Assert.DoesNotContain(periodic, l => l.Contains("exception", StringComparison.OrdinalIgnoreCase) && !l.StartsWith("PERF exceptions: ", StringComparison.Ordinal));
            Assert.Contains(periodic, l => l.StartsWith("PERF exceptions: ", StringComparison.Ordinal));
            // the PERF window (GPU ms/frame, machine load) since the previous summary: the second summary has one
            var again = SessionReport.PeriodicLines(emu).ToList();
            Assert.Contains(again, l => l.StartsWith("PERF window (frames ", StringComparison.Ordinal));
            // the F8 capture's context.txt: the start section begins the window, the stop section's line covers it
            Core.Capture.CaptureContext.Describe(emu, "start of the recording");
            string stop = Core.Capture.CaptureContext.Describe(emu, "stop of the recording");
            Assert.Contains("PERF window (frames ", stop);
        }
        finally
        {
            VitaSharp.Core.Hle.Modules.Display.PresentWaits = presentWaits;
            emu.Dispose();
            VitaSharp.Core.Cpu.Jit.Enabled = jitEnabled;
            VitaSharp.Core.Cpu.Jit.Select(jitMode);
            TempFolder.DeleteIgnoringIoErrors(root);
        }
    }

    /// <summary>The GC detail of the PERF allocated line: the pause per collection and the young generation before the
    /// last young GC, which tells a phone log whether the GC runs with a tiny gen0 budget (VitaSharpGcGen0Size).</summary>
    [Fact]
    public void GcDetailReportsPausePerCollectionAndTheYoungGenerationSize()
    {
        byte[]? last = null;
        for (int i = 0; i < 4096; i++)
        {
            last = new byte[512];
        }
        GC.KeepAlive(last);
        GC.Collect(0, GCCollectionMode.Forced, blocking: true);

        string detail = SessionReport.GcDetail();

        Assert.Matches(@"^GC pause total \d+ ms \(\d+[.,]\d\d ms per GC\), gen0 before the last young GC [1-9]\d* KB, memory load \d+% \(GC high-load threshold [1-9]\d*%\); last young GC \(#[1-9]\d*, gen[01]\) paused \d+[.,]\d ms, promoted \d+ KB, \d+ pinned objects, (compacted|swept)$", detail);
    }
}
