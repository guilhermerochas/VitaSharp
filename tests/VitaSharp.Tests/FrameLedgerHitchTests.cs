using System.Diagnostics;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// The <c>[hitch]</c> log line (Util/FrameLedger.cs): a present long after the previous one names the host time of the
/// interval by cause, largest first, causes under 1 ms left out, the GC with its collection count, and says when no
/// measured cause took the time.
/// </summary>
public sealed class FrameLedgerHitchTests
{
    private static long Ms(double ms) => (long)(ms * Stopwatch.Frequency / 1000);

    [Fact]
    public void TheCausesAreListedLargestFirst()
    {
        long[] last = new long[(int)FrameLedger.Cat.Count];
        long[] totals = new long[(int)FrameLedger.Cat.Count];
        totals[(int)FrameLedger.Cat.TextureUpload] = Ms(180);
        totals[(int)FrameLedger.Cat.GcPause] = Ms(40);
        totals[(int)FrameLedger.Cat.JitCompile] = Ms(0.4);

        string? line = FrameLedger.HitchLine(812, 250, totals, last, 2);

        Assert.Equal("[hitch] present 812: 250 ms since the previous one; texUpload 180 ms, gc 40 ms (2 collections)", line);
    }

    [Fact]
    public void OnlyTheIntervalCounts()
    {
        long[] last = new long[(int)FrameLedger.Cat.Count];
        long[] totals = new long[(int)FrameLedger.Cat.Count];
        last[(int)FrameLedger.Cat.PipelineCreate] = Ms(500);
        totals[(int)FrameLedger.Cat.PipelineCreate] = Ms(530);

        string? line = FrameLedger.HitchLine(9, 120, totals, last, 0);

        Assert.Equal("[hitch] present 9: 120 ms since the previous one; pipeline 30 ms", line);
    }

    /// <summary>Call of Duty Declassified's 116 ms hitches named only guestGpuWait: the game waited for a GPU worker that
    /// was busy with something the ledger did not count. The worker's own command time (without the GPU-thread causes
    /// inside it), its display holds and what nothing on its timeline explains are now in the line.</summary>
    [Fact]
    public void TheGpuWorkersTimeAndTheUnattributedRestAreNamed()
    {
        long[] last = new long[(int)FrameLedger.Cat.Count];
        long[] totals = new long[(int)FrameLedger.Cat.Count];
        totals[(int)FrameLedger.Cat.GuestGpuWait] = Ms(91);
        totals[(int)FrameLedger.Cat.GpuWorker] = Ms(100); // 10 of them uploading textures
        totals[(int)FrameLedger.Cat.TextureUpload] = Ms(10);
        totals[(int)FrameLedger.Cat.GpuIdle] = Ms(5);
        totals[(int)FrameLedger.Cat.DisplayHold] = Ms(3);

        string? line = FrameLedger.HitchLine(10534, 116, totals, last, 0);

        Assert.Equal("[hitch] present 10534: 116 ms since the previous one; guestGpuWait 91 ms, gpuWorker 90 ms, texUpload 10 ms, gpuIdle 5 ms, displayHold 3 ms; "
            + "unattributed 8 ms (GPU worker time in none of its counters: between commands, or a command still running)", line);
    }

    /// <summary>The hitch of a capture's GPU dump (present 10828): the worker waited for the dump writer, which the line
    /// names as not the game's and leaves out of the unattributed rest.</summary>
    [Fact]
    public void TheDumpWritersWaitIsNamed()
    {
        long[] last = new long[(int)FrameLedger.Cat.Count];
        long[] totals = new long[(int)FrameLedger.Cat.Count];
        totals[(int)FrameLedger.Cat.GuestGpuWait] = Ms(322);
        totals[(int)FrameLedger.Cat.DumpWait] = Ms(333);
        totals[(int)FrameLedger.Cat.GpuWorker] = Ms(4);

        string? line = FrameLedger.HitchLine(10829, 340, totals, last, 0);

        Assert.Equal("[hitch] present 10829: 340 ms since the previous one; guestGpuWait 322 ms, gpuWorker 4 ms; not the game's: dumpWait 333 ms; "
            + "unattributed 3 ms (GPU worker time in none of its counters: between commands, or a command still running)", line);
    }

    /// <summary>A worker that explains the whole interval leaves nothing unattributed.</summary>
    [Fact]
    public void AWorkerTimelineThatAddsUpHasNoUnattributedRest()
    {
        long[] last = new long[(int)FrameLedger.Cat.Count];
        long[] totals = new long[(int)FrameLedger.Cat.Count];
        totals[(int)FrameLedger.Cat.GpuWorker] = Ms(110);
        totals[(int)FrameLedger.Cat.GpuIdle] = Ms(10);

        string? line = FrameLedger.HitchLine(5, 120, totals, last, 0);

        Assert.Equal("[hitch] present 5: 120 ms since the previous one; gpuWorker 110 ms, gpuIdle 10 ms", line);
    }

    [Fact]
    public void NoMeasuredCauseIsSaid()
    {
        long[] zero = new long[(int)FrameLedger.Cat.Count];

        string? line = FrameLedger.HitchLine(3, 400, zero, zero, 0);

        Assert.Equal("[hitch] present 3: 400 ms since the previous one; no measured cause (guest code, GPU, or an unmeasured host wait)", line);
    }

    [Fact]
    public void TheCaptureReportListsTheHitchesLongestFirst()
    {
        string dir = Path.Combine(Path.GetTempPath(), "vitasharp-hitch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllLines(Path.Combine(dir, "log.txt"),
            [
                "[20:26:01.000] [Info ] [Guest:killzone_vita] [hitch] present 10: 120 ms since the previous one; gc 30 ms (1 collections)",
                "[20:26:02.000] [Info ] [Guest:killzone_vita] something else",
                "[20:26:03.000] [Info ] [Guest:killzone_vita] [hitch] present 40: 900 ms since the previous one; texUpload 850 ms",
                "[20:26:03.100] [Info ] [GPU worker] [shadercache] present 1523: stalled 877 ms by shader/pipeline work: fs 0123456789ABCDEF/0000000000000001 new (waited for its background translation) 600 ms",
            ]);

            List<string> lines = VitaSharp.Core.Capture.CaptureAnalyzer.HitchLines(dir);

            Assert.Equal(6, lines.Count);
            Assert.StartsWith("Hitches in the log (2,", lines[1]);
            Assert.Equal("  present 40: 900 ms since the previous one; texUpload 850 ms", lines[2]);
            Assert.Equal("  present 10: 120 ms since the previous one; gc 30 ms (1 collections)", lines[3]);
            Assert.StartsWith("  shader/pipeline stalls of the GPU thread (1;", lines[4]);
            Assert.Equal("    present 1523: stalled 877 ms by shader/pipeline work: fs 0123456789ABCDEF/0000000000000001 new (waited for its background translation) 600 ms", lines[5]);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void NoHitchesNoSection()
    {
        string dir = Path.Combine(Path.GetTempPath(), "vitasharp-hitch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "log.txt"), "[20:26:01.000] [Info ] [1] nothing");

            Assert.Empty(VitaSharp.Core.Capture.CaptureAnalyzer.HitchLines(dir));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void TextureUploadsNameHowManyLevelsCameFromTheAstcDiskCache()
    {
        long[] last = new long[(int)FrameLedger.Cat.Count];
        long[] totals = new long[(int)FrameLedger.Cat.Count];
        totals[(int)FrameLedger.Cat.TextureUpload] = Stopwatch.Frequency / 4;

        string? line = FrameLedger.HitchLine(7, 300, totals, last, 0, 96, 4);

        Assert.NotNull(line);
        Assert.Contains("96 levels read from the ASTC disk cache on the GPU thread, 4 from its read-ahead", line);
    }

    /// <summary>A texture-load hitch says where its texUpload time went: ASTC encodes on the GPU thread, the disk
    /// cache's file reads there, the levels handed to the background writer (with the writer's own time, not the GPU
    /// thread's), and the rest (decode, staging copy). God of War Collection's 12.8 s texUpload had only the level
    /// counts, which could not tell the file writes on the GPU thread from the encodes.</summary>
    [Fact]
    public void TextureUploadsAreSplitByStage()
    {
        long[] last = new long[(int)FrameLedger.Cat.Count];
        long[] totals = new long[(int)FrameLedger.Cat.Count];
        totals[(int)FrameLedger.Cat.TextureUpload] = Ms(500);
        var tex = new FrameLedger.TexUploadDetail(EncodedLevels: 200, EncodeTicks: Ms(120), DiskIoTicks: Ms(30), WritesQueued: 200, WriteTicks: Ms(9000));

        string? line = FrameLedger.HitchLine(6375, 520, totals, last, 0, 3, 137, tex);

        Assert.NotNull(line);
        Assert.Contains("texUpload 500 ms (ASTC encode 120 ms for 200 levels, ASTC disk cache file reads 30 ms on the GPU thread, "
            + "3 levels read from the ASTC disk cache on the GPU thread, 137 from its read-ahead, "
            + "200 levels queued for the disk cache writer (its file writes 9000 ms, off the GPU thread), decode and staging copy 350 ms)", line);
    }

    /// <summary>Provisional ASTC mode: the hitch says how many levels were shown uncompressed while the transcoder
    /// threads encode them, how many are queued and the memory of the uncompressed images (the queue state a capture
    /// needs to tell a backlog of encodes from a GPU-thread stall).</summary>
    [Fact]
    public void ProvisionalTexturesAreCountedInTheUploadSplit()
    {
        long[] last = new long[(int)FrameLedger.Cat.Count];
        long[] totals = new long[(int)FrameLedger.Cat.Count];
        totals[(int)FrameLedger.Cat.TextureUpload] = Ms(12);
        var tex = new FrameLedger.TexUploadDetail(0, 0, 0, 0, 0, ProvisionalLevels: 20, ProvisionalBytes: 6L << 20, QueuedLevels: 14);

        string? line = FrameLedger.HitchLine(3785, 140, totals, last, 0, 0, 49, tex);

        Assert.NotNull(line);
        Assert.Contains("20 levels shown uncompressed while the transcoder threads encode them (14 levels queued, 6 MB of uncompressed images)", line);
        Assert.Contains("ASTC encode 0 ms for 0 levels", line);
    }

    [Fact]
    public void AnUploadWithoutTranscodingHasNoStageSplit()
    {
        long[] last = new long[(int)FrameLedger.Cat.Count];
        long[] totals = new long[(int)FrameLedger.Cat.Count];
        totals[(int)FrameLedger.Cat.TextureUpload] = Ms(150);

        string? line = FrameLedger.HitchLine(4, 160, totals, last, 0);

        Assert.Equal("[hitch] present 4: 160 ms since the previous one; texUpload 150 ms", line);
    }

    /// <summary>GC made while the emulation was paused (the frontend away while a capture was saved: 104 collections in
    /// Call of Duty: Declassified's 23 s pause) is not the game's: it leaves the gc of the next present's interval and is
    /// counted apart.</summary>
    [Fact]
    public void GcMadeWhilePausedIsSplitFromTheGamesGc()
    {
        var split = new FrameLedger.GcPauseSplit();
        split.Pause(Ms(10), 3);
        split.Resume(Ms(185), 107);

        Assert.Equal((Ms(15), 4), split.Active(Ms(190), 108));
        Assert.Equal((Ms(175), 104), split.Paused(Ms(190), 108));

        // during a pause, what the GC does is the pause's until it ends
        split.Pause(Ms(200), 110);
        Assert.Equal((Ms(25), 6), split.Active(Ms(260), 115));
        Assert.Equal((Ms(235), 109), split.Paused(Ms(260), 115));
    }

    [Fact]
    public void GcWhilePausedIsNamedAsNotTheGames()
    {
        long[] last = new long[(int)FrameLedger.Cat.Count];
        long[] totals = new long[(int)FrameLedger.Cat.Count];
        totals[(int)FrameLedger.Cat.GuestGpuWait] = Ms(22);
        totals[(int)FrameLedger.Cat.GcWhilePaused] = Ms(175);

        string? line = FrameLedger.HitchLine(11034, 120, totals, last, 0, pausedGcs: 104);

        Assert.Equal("[hitch] present 11034: 120 ms since the previous one; guestGpuWait 22 ms; "
            + "not the game's: gcPaused 175 ms (104 collections while the emulation was paused, outside the interval)", line);
    }

    [Fact]
    public void TheFrontendAwayIsNamedAsNotTheGames()
    {
        long[] last = new long[(int)FrameLedger.Cat.Count];
        long[] totals = new long[(int)FrameLedger.Cat.Count];
        totals[(int)FrameLedger.Cat.GuestGpuWait] = Ms(22);
        totals[(int)FrameLedger.Cat.FrontendAway] = Ms(256);

        string? line = FrameLedger.HitchLine(6539, 290, totals, last, 0);

        Assert.Equal("[hitch] present 6539: 290 ms since the previous one; guestGpuWait 22 ms; not the game's: frontendAway 256 ms", line);
    }

    [Fact]
    public void TheDumpWaitIsNamedAsNotTheGamesAndTakesTheIntervalsUnexplainedTime()
    {
        long[] last = new long[(int)FrameLedger.Cat.Count];
        long[] totals = new long[(int)FrameLedger.Cat.Count];
        totals[(int)FrameLedger.Cat.DumpWait] = Ms(310);

        string? line = FrameLedger.HitchLine(10828, 340, totals, last, 0);

        Assert.Equal("[hitch] present 10828: 340 ms since the previous one; not the game's: dumpWait 310 ms", line);
    }

    /// <summary>The capture report's hitch count says how many hitches name time that is not the game's, by cause.</summary>
    [Fact]
    public void TheCaptureReportCountsTheHitchesThatAreNotTheGames()
    {
        string dir = Path.Combine(Path.GetTempPath(), "vitasharp-hitch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllLines(Path.Combine(dir, "log.txt"),
            [
                "[01:25:01.000] [Info ] [Guest:cod] [hitch] present 6539: 290 ms since the previous one; guestGpuWait 22 ms; not the game's: frontendAway 256 ms",
                "[01:25:02.000] [Info ] [Guest:cod] [hitch] present 10828: 340 ms since the previous one; not the game's: dumpWait 310 ms",
                "[01:25:03.000] [Info ] [Guest:cod] [hitch] present 10900: 120 ms since the previous one; texUpload 90 ms",
            ]);

            List<string> lines = VitaSharp.Core.Capture.CaptureAnalyzer.HitchLines(dir);

            Assert.StartsWith("Hitches in the log (3,", lines[1]);
            Assert.EndsWith("; 2 of them name time that is not the game's: frontendAway 1, dumpWait 1):", lines[1]);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
