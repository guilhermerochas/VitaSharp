using System.Globalization;
using System.Runtime;
using System.Text.RegularExpressions;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>"PERF gc phases" (Util/GcPhaseTrace.cs, VITASHARP_GC_TRACE=1): where the time of each GC goes. The phone's
/// FIFA stutters are young GCs of 30-200 ms, and the log had only the last young GC every 10 s (~76 of ~300), with no
/// suspension, no marking by root kind and no thread that set the GC off: nothing to tell the older generation's card
/// scan from the suspension or from a GC run on a slow core.</summary>
public sealed partial class GcPhaseTraceTests
{
    [GeneratedRegex(@"gen(?<gen>\d) (?<count>\d+): pause p50/p90/max (?<pause>[\d.]+)/[\d.]+/[\d.]+ ms, suspend [\d.]+/[\d.]+/(?<suspendMax>[\d.]+) ms, GC [\d.]+/[\d.]+/[\d.]+ ms, mark mean stack [\d.]+ finalize [\d.]+ handles [\d.]+ older \(cards\) [\d.]+ ms, promoted mean (?<promoted>\d+) KB")]
    private static partial Regex GenerationPart();

    /// <summary>Forced collections of each generation, with survivors, show up in the next line: a count per
    /// generation, a suspension and the bytes promoted.</summary>
    [Fact]
    public void ForcedCollectionsOfEveryGenerationShowTheirPhases()
    {
        Assert.True(GcPhaseTrace.Start(force: true), "the GC event listener did not start");
        GcPhaseTrace.Line();
        // survivors, so the collections promote something
        object[] kept = new object[4096];
        for (int i = 0; i < kept.Length; i++)
        {
            kept[i] = new byte[256];
        }

        int[] counts = new int[3];
        double suspendMax = 0;
        long promotedGen2 = 0;
        var lines = new List<string>();
        // the runtime may raise an induced gen1 to a gen2 (its gen2 budget), and other tests collect meanwhile: rounds
        // until every generation showed up, at most 10
        for (int round = 0; round < 10 && (counts[0] == 0 || counts[1] == 0 || counts[2] == 0); round++)
        {
            int before = GcPhaseTrace.Traced;
            GC.Collect(0, GCCollectionMode.Forced, blocking: true);
            GC.Collect(1, GCCollectionMode.Forced, blocking: true);
            GC.Collect(2, GCCollectionMode.Forced, blocking: true);
            GC.KeepAlive(kept);
            // the runtime hands its events to the listener on a thread of its own, a little later; the deadline only
            // stops a run where they never come (the assertions below decide)
            DateTime deadline = DateTime.UtcNow.AddSeconds(30);
            while (GcPhaseTrace.Traced < before + 3 && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(20);
            }

            string? line = GcPhaseTrace.Line();
            Assert.NotNull(line);
            Assert.StartsWith("PERF gc phases (", line);
            Assert.Contains("triggered by ", line);
            lines.Add(line);
            foreach (Match m in GenerationPart().Matches(line))
            {
                int gen = int.Parse(m.Groups["gen"].Value, CultureInfo.InvariantCulture);
                counts[gen] += int.Parse(m.Groups["count"].Value, CultureInfo.InvariantCulture);
                suspendMax = Math.Max(suspendMax, double.Parse(m.Groups["suspendMax"].Value, CultureInfo.InvariantCulture));
                if (gen == 2)
                {
                    promotedGen2 = Math.Max(promotedGen2, long.Parse(m.Groups["promoted"].Value, CultureInfo.InvariantCulture));
                }
            }
        }

        string all = string.Join("\n", lines);
        Assert.True(counts[0] >= 1, all);
        Assert.True(counts[1] >= 1, all);
        Assert.True(counts[2] >= 1, all);
        Assert.True(suspendMax > 0, all);
        // the 4096 kept arrays (~1.1 MB) survive the gen2 GC
        Assert.True(promotedGen2 >= 1024, all);
    }

    /// <summary>The line from known GCs: percentiles and means per generation, the threads that set them off.</summary>
    [Fact]
    public void TheLineSplitsEachGenerationsPauseIntoItsPhases()
    {
        const long Ms = TimeSpan.TicksPerMillisecond;
        GcPhaseTrace.Record[] records =
        [
            new(0, 40 * Ms, 1 * Ms, 38 * Ms, 2 * Ms, 0, 1 * Ms, 30 * Ms, 2048 * 1024, 11),
            new(0, 60 * Ms, 3 * Ms, 55 * Ms, 4 * Ms, 0, 1 * Ms, 46 * Ms, 1024 * 1024, 11),
            new(1, 150 * Ms, 2 * Ms, 145 * Ms, 3 * Ms, 1 * Ms, 2 * Ms, 120 * Ms, 10240 * 1024, 22),
        ];

        string line = GcPhaseTrace.Format(10.0, records, 0, id => id == 11 ? "precompile" : "host#" + id);

        Assert.Equal("PERF gc phases (10.0 s, 3 GCs traced): gen0 2: pause p50/p90/max 40.0/60.0/60.0 ms, suspend 1.000/3.000/3.000 ms, GC 38.0/55.0/55.0 ms, mark mean stack 3.0 finalize 0.0 handles 1.0 older (cards) 38.0 ms, promoted mean 1536 KB (max 2048), after marking (plan, relocate, compact) 4.5 ms; "
            + "gen1 1: pause p50/p90/max 150.0/150.0/150.0 ms, suspend 2.000/2.000/2.000 ms, GC 145.0/145.0/145.0 ms, mark mean stack 3.0 finalize 1.0 handles 2.0 older (cards) 120.0 ms, promoted mean 10240 KB (max 10240), after marking (plan, relocate, compact) 19.0 ms; gen2 0; "
            + "triggered by 'precompile' 2 GCs (50.0 ms mean pause), 'host#22' 1 GCs (150.0 ms mean pause)", line);
    }

    /// <summary>Where each GC ran (0big-gc-f1): a workstation GC runs on the thread that set it off, so the line names
    /// that thread's core and the core's maximum clock (a phone's A55 against its A76), per thread and per core, and the
    /// GC time after the marking (plan, relocate, compact): the same work on a slow core shows as a longer pause there.</summary>
    [Fact]
    public void TheLineNamesTheCoreAndClockWhereEachGcRan()
    {
        const long Ms = TimeSpan.TicksPerMillisecond;
        GcPhaseTrace.Record[] records =
        [
            new(0, 12 * Ms, 1 * Ms, 10 * Ms, 2 * Ms, 0, 1 * Ms, 5 * Ms, 1024 * 1024, 50, 6),
            new(0, 10 * Ms, 1 * Ms, 8 * Ms, 2 * Ms, 0, 1 * Ms, 4 * Ms, 1024 * 1024, 50, 7),
            new(0, 40 * Ms, 2 * Ms, 37 * Ms, 4 * Ms, 0, 2 * Ms, 20 * Ms, 1024 * 1024, 11, 2),
            new(0, 30 * Ms, 2 * Ms, 27 * Ms, 4 * Ms, 0, 2 * Ms, 15 * Ms, 1024 * 1024, 11, -1),
        ];

        string line = GcPhaseTrace.Format(10.0, records, 0, id => id == 50 ? "GC pacer (nice 0)" : "main (nice 0)",
            core => core >= 6 ? 2_200_000 : 2_000_000);

        Assert.Contains(" KB (max 1024), after marking (plan, relocate, compact) 5.0 ms;", line);
        Assert.Contains("triggered by 'main (nice 0)' 2 GCs (35.0 ms mean pause, cores 2), 'GC pacer (nice 0)' 2 GCs (11.0 ms mean pause, cores 6,7)", line);
        Assert.EndsWith("; by core 2 (max 2000 MHz) 1 GCs (40.0 ms mean pause), 6 (max 2200 MHz) 1 GCs (12.0 ms mean pause), 7 (max 2200 MHz) 1 GCs (10.0 ms mean pause), unknown 1 GCs (30.0 ms mean pause)", line);

        // no core known (Windows, macOS, a thread gone before its GC's events arrived): the line as before
        string withoutCores = GcPhaseTrace.Format(10.0, [records[3]], 0, _ => "main", _ => 0);
        Assert.DoesNotContain("by core", withoutCores);
        Assert.EndsWith("triggered by 'main' 1 GCs (30.0 ms mean pause)", withoutCores);
    }

    /// <summary>The aggregator reads the core of the thread that set the GC off (GCTriggered's thread, else the
    /// suspending one) once per GC.</summary>
    [Fact]
    public void TheRecordKeepsTheTriggeringThreadsCore()
    {
        var aggregator = new GcPhaseTrace.Aggregator(16, tid => tid == 42 ? 7 : -1);
        FeedYoungGc(aggregator, 0);
        int core = int.MinValue;
        aggregator.TakeWindow((records, lost) =>
        {
            core = Assert.Single(records).TriggerCore;
            return "";
        });

        Assert.Equal(7, core);
    }

    /// <summary>The core field of /proc/self/task/TID/stat (field 39, after a comm with spaces).</summary>
    [Fact]
    public void TheCoreComesFromTheStatLine()
    {
        string[] fields = Enumerable.Repeat("0", 50).ToArray();
        fields[0] = "S";
        fields[36] = "6";
        Assert.Equal(6, HostThreadPlacement.ParseCore("1234 (GC pacer) " + string.Join(' ', fields)));
        Assert.Equal(-1, HostThreadPlacement.ParseCore("1234 (short) S 1 2"));
        fields[36] = "x6";
        Assert.Equal(-1, HostThreadPlacement.ParseCore("1234 (GC pacer) " + string.Join(' ', fields)));
    }

    /// <summary>The runtime's event sequence of one young GC (ClrEtwAll.man ids and payload order) becomes one record:
    /// pause from SuspendEEBegin to RestartEEEnd, suspension, GC time, marking by root kind, promotion out of the
    /// collected generations, the thread named by GCTriggered; a background GC's pause is left out.</summary>
    [Fact]
    public void TheEventSequenceOfAGcBecomesOneRecord()
    {
        var aggregator = new GcPhaseTrace.Aggregator(16);
        const long Ms = TimeSpan.TicksPerMillisecond;
        FeedYoungGc(aggregator, 1);
        // a background gen2 (type 1) between: not kept
        aggregator.OnEvent(GcPhaseTrace.Aggregator.GcSuspendEeBegin, 1000 * Ms, 5, [0u, 8u]);
        aggregator.OnEvent(GcPhaseTrace.Aggregator.GcStart, 1001 * Ms, 5, [8u, 2u, 0u, 1u]);
        aggregator.OnEvent(GcPhaseTrace.Aggregator.GcRestartEeEnd, 1002 * Ms, 5, [(ushort)0]);

        string line = aggregator.TakeWindow((records, lost) =>
        {
            GcPhaseTrace.Record r = Assert.Single(records);
            Assert.Equal(0, lost);
            Assert.Equal(new GcPhaseTrace.Record(1, 50 * Ms, 2 * Ms, 45 * Ms, 3 * Ms, 1 * Ms, 4 * Ms, 30 * Ms, (3 + 5) * 1024L, 42), r);
            return "ok";
        });

        Assert.Equal("ok", line);
        Assert.Equal(1, aggregator.Traced);
    }

    /// <summary>The listener's path allocates nothing of its own (the runtime's event arguments are its own).</summary>
    [Fact]
    public void TheListenerPathAllocatesNothing()
    {
        var aggregator = new GcPhaseTrace.Aggregator(4);
        FeedYoungGc(aggregator, 0);
        long before = ThreadAllocations.Start();
        for (int i = 0; i < 1000; i++)
        {
            FeedYoungGc(aggregator, 0);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(1001, aggregator.Traced);
        Assert.Equal("4 997", aggregator.TakeWindow((records, lost) => records.Length + " " + lost));
    }

    private static readonly object?[] s_triggered = [0u, (ushort)0];
    private static readonly object?[] s_suspend = [1u, 7u];
    private static readonly object?[] s_restart = [(ushort)0];
    private static readonly object?[] s_markStack = [0u, (ushort)0, 0u, 100UL];
    private static readonly object?[] s_markFinalize = [0u, (ushort)0, 1u, 0UL];
    private static readonly object?[] s_markHandles = [0u, (ushort)0, 2u, 0UL];
    private static readonly object?[] s_markOlder = [0u, (ushort)0, 3u, 0UL];
    private static readonly object?[] s_heapStats = [4096UL, 3072UL, 8192UL, 5120UL, 0UL, 9999UL];

    private static readonly object?[][] s_start = [[1u, 0u, 0u, 0u], [1u, 1u, 0u, 0u]];
    private static readonly object?[][] s_end = [[1u, 0u], [1u, 1u]];

    /// <summary>The events of one blocking GC of <paramref name="generation"/> (0 or 1), as the runtime raises them,
    /// from t=0: suspension 2 ms, GC 45 ms (marking: stack 3, finalize 1, handles 4, cards 30), pause 50 ms, set off by
    /// thread 42. Fixed payload boxes, so the feeding itself allocates nothing.</summary>
    private static void FeedYoungGc(GcPhaseTrace.Aggregator aggregator, int generation)
    {
        const long Ms = TimeSpan.TicksPerMillisecond;
        aggregator.OnEvent(GcPhaseTrace.Aggregator.GcTriggered, 0, 42, s_triggered);
        aggregator.OnEvent(GcPhaseTrace.Aggregator.GcSuspendEeBegin, 0, 9, s_suspend);
        aggregator.OnEvent(GcPhaseTrace.Aggregator.GcSuspendEeEnd, 2 * Ms, 9, s_restart);
        aggregator.OnEvent(GcPhaseTrace.Aggregator.GcStart, 3 * Ms, 9, s_start[generation]);
        aggregator.OnEvent(GcPhaseTrace.Aggregator.GcMarkWithType, 6 * Ms, 9, s_markStack);
        aggregator.OnEvent(GcPhaseTrace.Aggregator.GcMarkWithType, 7 * Ms, 9, s_markFinalize);
        aggregator.OnEvent(GcPhaseTrace.Aggregator.GcMarkWithType, 11 * Ms, 9, s_markHandles);
        aggregator.OnEvent(GcPhaseTrace.Aggregator.GcMarkWithType, 41 * Ms, 9, s_markOlder);
        aggregator.OnEvent(GcPhaseTrace.Aggregator.GcEnd, 48 * Ms, 9, s_end[generation]);
        aggregator.OnEvent(GcPhaseTrace.Aggregator.GcHeapStats, 48 * Ms, 9, s_heapStats);
        aggregator.OnEvent(GcPhaseTrace.Aggregator.GcRestartEeEnd, 50 * Ms, 9, s_restart);
    }

    /// <summary>On the Native AOT runtime (10.0.9) the listener gets the event's own id where the thread id belongs: the
    /// line named 'host#35' and 'host#9' (GCTriggered and GCSuspendEEBegin) in every session, with any thread collecting.
    /// Such an id is no thread.</summary>
    [Fact]
    public void AnEventIdInPlaceOfTheThreadIdIsNoThread()
    {
        const long Ms = TimeSpan.TicksPerMillisecond;
        foreach (bool triggered in new[] { true, false })
        {
            var aggregator = new GcPhaseTrace.Aggregator(4);
            if (triggered)
            {
                aggregator.OnEvent(GcPhaseTrace.Aggregator.GcTriggered, 0, GcPhaseTrace.Aggregator.GcTriggered, s_triggered);
            }

            aggregator.OnEvent(GcPhaseTrace.Aggregator.GcSuspendEeBegin, 0, GcPhaseTrace.Aggregator.GcSuspendEeBegin, s_suspend);
            aggregator.OnEvent(GcPhaseTrace.Aggregator.GcSuspendEeEnd, 1 * Ms, 8, s_restart);
            aggregator.OnEvent(GcPhaseTrace.Aggregator.GcStart, 1 * Ms, 1, s_start[0]);
            aggregator.OnEvent(GcPhaseTrace.Aggregator.GcEnd, 4 * Ms, 2, s_end[0]);
            aggregator.OnEvent(GcPhaseTrace.Aggregator.GcRestartEeEnd, 5 * Ms, 3, s_restart);

            int thread = -1;
            aggregator.TakeWindow((records, _) =>
            {
                thread = Assert.Single(records).TriggerThreadId;
                return "";
            });

            Assert.Equal(0, thread);
        }
    }

    /// <summary>The start of the log names the GC that really runs (GC.GetConfigurationVariables): the Android GC
    /// variants (server, the standalone clrgc library) are build choices, and a measure is worth nothing if the APK on
    /// the phone silently ran the default GC. This test process runs CoreCLR's own workstation GC; its heap layout is the
    /// runtime's choice on each host: regions on Windows and Linux (x64 and arm64), while the macOS arm64 runner of the
    /// CI reports no region range (GCRegionRange 0: a segments heap), so the line must say what the runtime reports.</summary>
    [Fact]
    public void TheStartupLinesNameTheEffectiveGc()
    {
        var lines = GcPhaseTrace.StartupLines().ToList();

        string effective = Assert.Single(lines, line => line.StartsWith("GC effective: ", StringComparison.Ordinal));
        Assert.StartsWith("GC effective: GC built-in, ", effective);
        Assert.Contains(GCSettings.IsServerGC ? "server with " : "workstation with 1 heap(s)", effective);
        bool regions = GC.GetConfigurationVariables().TryGetValue("GCRegionRange", out object? range)
            && range is IConvertible number && number.ToInt64(CultureInfo.InvariantCulture) > 0;
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
        {
            // the runtime's regions GC on these hosts: a key the line reads that the runtime renamed would show here
            Assert.True(regions, "the runtime reports no GCRegionRange on " + System.Runtime.InteropServices.RuntimeInformation.OSDescription);
        }

        Assert.Contains(regions ? "heap regions" : "heap segments", effective);
        Assert.EndsWith("write barrier cards region-aware (JIT)", effective);
    }

    /// <summary>The PERF gc window line always splits the young GCs into the card scan and the time after the marking
    /// (fila-android 378a): the phone's FIFA pauses are those two parts, and the log had them only with
    /// VITASHARP_GC_TRACE=1 (off here).</summary>
    [Fact]
    public void ThePerfGcWindowLineAlwaysSplitsTheYoungGcs()
    {
        Assert.NotEqual("1", Environment.GetEnvironmentVariable(EnvVars.GcTrace));
        GcPhaseTrace.StartupLines().ToList();
        var lines = new List<string>();
        bool split = false;
        // other tests may take a window meanwhile (the session report): a few rounds
        for (int round = 0; round < 3 && !split; round++)
        {
            GcWindow.Line(1000 * round);
            int before = GcPhaseTrace.Traced;
            GC.Collect(0, GCCollectionMode.Forced, blocking: true);
            // the runtime hands its events over on a thread of its own, a little later
            DateTime deadline = DateTime.UtcNow.AddSeconds(10);
            while (GcPhaseTrace.Traced <= before && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(20);
            }

            string? line = GcWindow.Line(1000 * round + 10);
            Assert.NotNull(line);
            lines.Add(line);
            Assert.Contains("; young GC phases", line);
            split = Regex.IsMatch(line, @"; young GC phases \((\d+) traced\): cards [\d.]+ ms, after marking [\d.]+ ms per GC$");
        }

        Assert.True(split, string.Join("\n", lines));
    }

    /// <summary>The effective GC from the runtime's variables, for the three Android builds (the keys and values of a
    /// phone's GC config line, 01/01): the default workstation regions GC, the server variant, the clrgc variant (GCName
    /// set, no regions range).</summary>
    [Fact]
    public void TheEffectiveLineTellsTheThreeAndroidVariantsApart()
    {
        var defaults = new Dictionary<string, object>
        {
            ["ConcurrentGC"] = true,
            ["GCName"] = "",
            ["GCPath"] = "",
            ["GCRegionRange"] = 16038510592L,
            ["HeapCount"] = 1L,
            ["ServerGC"] = false,
        };
        Assert.Equal("GC effective: GC built-in, workstation with 1 heap(s), concurrent on, heap regions, write barrier cards ephemeral range only (Native AOT): the whole heap with regions",
            GcPhaseTrace.Effective(defaults, jit: false));

        var server = new Dictionary<string, object>(defaults) { ["ServerGC"] = true, ["HeapCount"] = 2L };
        Assert.Equal("GC effective: GC built-in, server with 2 heap(s), concurrent on, heap regions, write barrier cards ephemeral range only (Native AOT): the whole heap with regions",
            GcPhaseTrace.Effective(server, jit: false));

        var clrgc = new Dictionary<string, object>(defaults) { ["GCName"] = "libclrgc.so", ["GCRegionRange"] = 0L };
        Assert.Equal("GC effective: GC libclrgc.so (standalone), workstation with 1 heap(s), concurrent on, heap segments, write barrier cards ephemeral range only (Native AOT)",
            GcPhaseTrace.Effective(clrgc, jit: false));

        Assert.EndsWith("write barrier cards region-aware (JIT)", GcPhaseTrace.Effective(defaults, jit: true));
    }

    /// <summary>The PERF gc window's young GC part: the mean card scan and time after the marking of the gen0/gen1 GCs
    /// the aggregator kept since the last window (a gen2 GC is not young), or why there are none.</summary>
    [Fact]
    public void TheWindowPartAveragesTheYoungGcsPhases()
    {
        var aggregator = new GcPhaseTrace.Aggregator(16);
        FeedYoungGc(aggregator, 0);
        FeedYoungGc(aggregator, 1);
        (int count, long older, long after) = aggregator.TakeYoung();

        // each: GC 45 ms = stack 3 + finalize 1 + handles 4 + cards 30 + 7 after the marking
        Assert.Equal("; young GC phases (2 traced): cards 30.0 ms, after marking 7.0 ms per GC", GcPhaseTrace.YoungPhases(true, 22, count, older, after));
        Assert.Equal((0, 0L, 0L), aggregator.TakeYoung());
        Assert.Equal("; young GC phases: no young GC traced", GcPhaseTrace.YoungPhases(true, 22, 0, 0, 0));
        Assert.Equal("; young GC phases: no GC event received from the runtime (a Native AOT build without EventSourceSupport raises none)", GcPhaseTrace.YoungPhases(true, 0, 0, 0, 0));
        Assert.Equal("; young GC phases: not traced (no GC event listener)", GcPhaseTrace.YoungPhases(false, 0, 0, 0, 0));
    }

    /// <summary>The F8 capture's report names the last PERF gc phases line next to the hitches.</summary>
    [Fact]
    public void TheCaptureReportCarriesTheLastGcPhasesLine()
    {
        string dir = Path.Combine(Path.GetTempPath(), "vitasharp-gcphases-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllLines(Path.Combine(dir, "log.txt"),
            [
                "[20:26:01.000] [Info ] [Session] PERF gc phases (10.0 s, 1 GCs traced): gen0 1: old",
                "[20:26:11.000] [Info ] [Session] PERF gc phases (10.0 s, 2 GCs traced): gen0 2: new",
            ]);

            List<string> lines = VitaSharp.Core.Capture.CaptureAnalyzer.HitchLines(dir);

            Assert.Contains("  GC phases over the last report's stretch (the last PERF gc phases line): (10.0 s, 2 GCs traced): gen0 2: new", lines);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
