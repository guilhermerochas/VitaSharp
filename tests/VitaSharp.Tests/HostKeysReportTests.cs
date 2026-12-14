using VitaSharp.Core.Capture;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// What the log and an F8 capture say about the present queue, the scene recorder's cores and the starved threads' turn
/// (VITASHARP_PRESENT_THREAD, VITASHARP_ANDROID_GXM_THREAD, VITASHARP_SCHED_STARVED_PICK): the state in effect, not
/// the one asked for, and each change of the thread that records the scenes. In the "guest" collection: the keys' state
/// is process-wide.
/// </summary>
[Collection("guest")]
public sealed class HostKeysReportTests(GuestMemoryFixture fixture) : IDisposable
{
    /// <summary>Thread ids past every system's largest: no thread of this process has them.</summary>
    private const int JobA = 900_000_101, JobB = 900_000_102, JobC = 900_000_103;

    private readonly string? _present = Environment.GetEnvironmentVariable(EnvVars.PresentThread);
    private readonly string? _recorder = Environment.GetEnvironmentVariable(EnvVars.AndroidGxmThread);
    private readonly string? _starved = Environment.GetEnvironmentVariable(EnvVars.SchedStarvedPick);
    private readonly bool _starvedPick = Scheduler.StarvedPick;
    private readonly bool _affinity = Scheduler.CoreAffinity;

    public void Dispose()
    {
        Ask(_present, _recorder, _starved);
        Scheduler.StarvedPick = _starvedPick;
        Scheduler.CoreAffinity = _affinity;
        GpuSubmitterThread.Changed = null;
        GpuSubmitterThread.Reset();
        foreach (int job in new[] { JobA, JobB, JobC })
        {
            NativeThread.Names.TryRemove(job, out _);
        }
    }

    /// <summary>A display that presents through <see cref="PresentPath"/>.</summary>
    private sealed class Display(string? path) : IGpuBackend
    {
        public long PresentCount => 0;

        public string? PresentPath => path;

        public byte[]? ExportDumpState() => null;

        public void Execute(GpuCommand command)
        {
        }

        public void Dispose()
        {
        }
    }

    private static void Ask(string? present, string? recorder, string? starved)
    {
        Environment.SetEnvironmentVariable(EnvVars.PresentThread, present);
        Environment.SetEnvironmentVariable(EnvVars.AndroidGxmThread, recorder);
        Environment.SetEnvironmentVariable(EnvVars.SchedStarvedPick, starved);
    }

    /// <summary>The periodic summary's lines and the capture's context.txt, with <paramref name="path"/> as the
    /// display's.</summary>
    private (string[] Log, string[] Context) Report(string? path)
    {
        using var harness = new HleHarness(fixture, "hostkeys");
        harness.Emu.Gpu.Backend = new Display(path);
        try
        {
            return ([.. SessionReport.PeriodicLines(harness.Emu)],
                [.. CaptureContext.Describe(harness.Emu, "stop").Split('\n').Select(l => l.TrimEnd('\r'))]);
        }
        finally
        {
            harness.Emu.Gpu.Backend = null;
        }
    }

    private void KeysSay(string? path, string expected)
    {
        (string[] log, string[] context) = Report(path);
        // twice in the periodic summary: at its start and among the host's lines
        Assert.Equal(2, log.Count(l => l.StartsWith("PERF measure keys: ", StringComparison.Ordinal) && l.EndsWith(expected, StringComparison.Ordinal)));
        Assert.Single(context, l => l.StartsWith("PERF measure keys: ", StringComparison.Ordinal) && l.EndsWith(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void WithoutTheKeysTheLineSaysTheDefaults()
    {
        Ask(null, null, null);
        Scheduler.StarvedPick = false;
        KeysSay("worker", ", VITASHARP_PRESENT_THREAD worker, VITASHARP_ANDROID_GXM_THREAD off, VITASHARP_SCHED_STARVED_PICK off");
        KeysSay(null, ", VITASHARP_PRESENT_THREAD no present yet, VITASHARP_ANDROID_GXM_THREAD off, VITASHARP_SCHED_STARVED_PICK off");
    }

    [Fact]
    public void TheLineSaysTheStateInEffect()
    {
        Ask("queue", "big", "1");
        Scheduler.StarvedPick = true;
        Scheduler.CoreAffinity = false;
        GpuSubmitterThread.Changed = static (_, _) => { };
        KeysSay("queue (a queue of its own)", ", VITASHARP_PRESENT_THREAD queue (a queue of its own) (asked queue), "
            + "VITASHARP_ANDROID_GXM_THREAD big (asked big), VITASHARP_SCHED_STARVED_PICK on (asked 1)");
    }

    /// <summary>Asked for and not in effect: no queue to spare, one kind of core (nobody listens to the recorder), and
    /// the affinity masks on (the rule never acts).</summary>
    [Fact]
    public void AKeyThatDidNotTakeEffectIsSaidSo()
    {
        Ask("queue", "big", "1");
        Scheduler.StarvedPick = true;
        Scheduler.CoreAffinity = true;
        KeysSay("worker (no queue to spare)", ", VITASHARP_PRESENT_THREAD worker (no queue to spare) (asked queue), "
            + "VITASHARP_ANDROID_GXM_THREAD off (asked big), VITASHARP_SCHED_STARVED_PICK off: the affinity masks are on (asked 1)");
    }

    [Fact]
    public void AnInvalidValueShowsNextToTheStateItLeft()
    {
        Ask("fila", "grande", "yes");
        Scheduler.StarvedPick = false;
        KeysSay("worker", ", VITASHARP_PRESENT_THREAD worker (asked fila), VITASHARP_ANDROID_GXM_THREAD off (asked grande), "
            + "VITASHARP_SCHED_STARVED_PICK off (asked yes)");
    }

    private static void Record(params int[] scenes)
    {
        foreach (int tid in scenes)
        {
            GpuSubmitterThread.SceneBegan(tid);
        }
    }

    private static void NameTheJobs()
    {
        NativeThread.Names[JobA] = "job A";
        NativeThread.Names[JobB] = "job B";
        NativeThread.Names[JobC] = "job C";
    }

    /// <summary>The line counts every change since the last report and names the two threads of the latest ones; the log's
    /// report and the capture's each have their own window.</summary>
    [Fact]
    public void TheChangesOfTheSceneRecorderAreCountedAndNamed()
    {
        NameTheJobs();
        GpuSubmitterThread.Reset();
        GpuSubmitterThread.Changed = static (_, _) => { };
        Record(JobA, JobA, JobB, JobC, JobC, JobA);
        (string[] log, string[] context) = Report("worker");
        foreach (string[] lines in new[] { log, context })
        {
            string line = Assert.Single(lines, l => l.StartsWith("PERF scene recorder", StringComparison.Ordinal));
            Assert.Matches(@": 4 changes of thread in the last \d+\.\d s \(\d+\.\d/s\), 4 in the session", line);
            Assert.Matches(@"'job C' \(900000103\) -> 'job A' \(900000101\) \d+\.\d s ago; 'job B' \(900000102\) -> 'job C' \(900000103\) \d+\.\d s ago; 'job A' \(900000101\) -> 'job B' \(900000102\) \d+\.\d s ago; none -> 'job A' \(900000101\)", line);
        }

        Record(JobB);
        (log, _) = Report("worker");
        Assert.Contains(": 1 changes of thread in the last ", Assert.Single(log, l => l.StartsWith("PERF scene recorder", StringComparison.Ordinal)));
    }

    /// <summary>Android may keep the process for the next game: its first report has nothing of the one before.</summary>
    [Fact]
    public void ANewSessionInTheSameProcessStartsFromZero()
    {
        NameTheJobs();
        GpuSubmitterThread.Reset();
        GpuSubmitterThread.Changed = static (_, _) => { };
        Record(JobA, JobB, JobA, JobB, JobA);
        Report("worker");

        GpuSubmitterThread.Reset();
        Record(JobC);
        (string[] log, string[] context) = Report("worker");
        foreach (string[] lines in new[] { log, context })
        {
            string line = Assert.Single(lines, l => l.StartsWith("PERF scene recorder", StringComparison.Ordinal));
            Assert.Contains(": 1 changes of thread in the last ", line);
            Assert.Contains(", 1 in the session", line);
            Assert.DoesNotContain("job A", line);
        }
    }

    /// <summary>Without the key nobody listens: nothing is counted and there is no line.</summary>
    [Fact]
    public void WithoutTheKeyThereIsNoRecorderLine()
    {
        GpuSubmitterThread.Reset();
        Record(JobA, JobB);
        (string[] log, string[] context) = Report("worker");
        Assert.DoesNotContain(log.Concat(context), l => l.StartsWith("PERF scene recorder", StringComparison.Ordinal));
    }

    /// <summary>A change costs no managed memory: it runs on the game's thread, several times a frame.</summary>
    [Fact]
    public void AChangeOfRecorderAllocatesNothing()
    {
        NameTheJobs();
        GpuSubmitterThread.Reset();
        GpuSubmitterThread.Changed = static (_, _) => { };
        Alternate(100); // everything made once is made
        long before = GC.GetAllocatedBytesForCurrentThread();
        Alternate(1000);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    private static void Alternate(int rounds)
    {
        for (int i = 0; i < rounds; i++)
        {
            GpuSubmitterThread.SceneBegan(JobA);
            GpuSubmitterThread.SceneBegan(JobB);
        }
    }

    /// <summary>report.txt shows the four lines of the stop without opening context.txt.</summary>
    [Fact]
    public void TheReportShowsTheKeysAndTheHostThreads()
    {
        string directory = Path.Combine(Path.GetTempPath(), "vitasharp-hostkeys-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string[] lines =
            [
                "PERF measure keys: VITASHARP_PRESENT_THREAD worker (no queue to spare) (asked queue)",
                "PERF scene recorder (VITASHARP_ANDROID_GXM_THREAD): 4 changes of thread in the last 10.0 s (0.4/s), 9 in the session",
                "PERF clusters (last 10.0 s): main 50%;",
                "PERF core line: waits over 2 ms 3",
            ];
            File.WriteAllLines(Path.Combine(directory, "context.txt"),
                ["[start of the recording]", "PERF core line: waits over 2 ms 1", "[stop of the recording]", "where: title", .. lines]);

            string report = CaptureAnalyzer.Analyze(directory, quiet: true);

            int section = report.IndexOf("Host threads and keys at the stop", StringComparison.Ordinal);
            Assert.True(section >= 0, "no section");
            Assert.All(lines, line => Assert.True(report.IndexOf("  " + line, StringComparison.Ordinal) > section, line));
            Assert.DoesNotContain("waits over 2 ms 1", report);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
