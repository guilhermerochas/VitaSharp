using System.Globalization;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// What the "PERF clusters" sampler itself costs: it opened and closed two files per named thread five times a second
/// (~600 opens a second on a phone, 1.2-1.5 ms of each frame), idle threads included. The files stay open, a thread
/// that did not run costs one read, and no file stays open after its thread. A thread ready without a core does not run
/// either and is not an idle one: its wait stays in both windows. A folder of files stands for /proc.
/// </summary>
public sealed class ClusterSamplerCostTests : IDisposable
{
    /// <summary>Ids past every system's largest: no thread of this process has them.</summary>
    private const int Runner = 900_000_100;

    private const int IdleThreads = 60;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-clustercost-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<int, string> _names = [];
    private readonly ClusterSampler _sampler;

    public ClusterSamplerCostTests()
    {
        _sampler = new ClusterSampler(Path.Combine(_root, "task"), Path.Combine(_root, "cpu"), keepOpen: true);
        Core(0, 2_000_000, 1_000_000);
        Core(1, 1_400_000, 700_000);
        _names[Runner] = "runner";
        Sched(Runner, 10, 0, 1);
        OnCore(Runner, 0);
        for (int i = 1; i <= IdleThreads; i++)
        {
            _names[Runner + i] = $"idle {i}";
            Sched(Runner + i, 10, 0, 1);
            OnCore(Runner + i, 1);
        }
    }

    public void Dispose()
    {
        _sampler.Dispose();
        Directory.Delete(_root, true);
    }

    private void Core(int core, int maxKhz, int curKhz)
    {
        string directory = Path.Combine(_root, "cpu", $"cpu{core}", "cpufreq");
        Write(Path.Combine(directory, "cpuinfo_max_freq"), $"{maxKhz}\n");
        Write(Path.Combine(directory, "scaling_cur_freq"), $"{curKhz}\n");
    }

    private string ThreadFile(int tid, string name) => Path.Combine(_root, "task", tid.ToString(CultureInfo.InvariantCulture), name);

    /// <summary>The thread's totals so far: ms run, ms ready without a core, times it got one.</summary>
    private void Sched(int tid, long runMs, long waitMs, long turns) =>
        Write(ThreadFile(tid, "schedstat"), $"{runMs * 1_000_000} {waitMs * 1_000_000} {turns}\n");

    /// <summary>Field 39 of the thread's stat is its core.</summary>
    private void OnCore(int tid, int core)
    {
        string zeros = string.Join(' ', Enumerable.Repeat("0", 35));
        Write(ThreadFile(tid, "stat"), $"{tid} (a name) R {zeros} {core} 0 0\n");
    }

    /// <summary>Writes into the same file, which the sampler may have open.</summary>
    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        stream.Write(System.Text.Encoding.ASCII.GetBytes(text));
    }

    [Fact]
    public void AnIdleThreadCostsOneReadAndNoFileIsOpenedTwice()
    {
        _sampler.Sample(_names);
        Assert.Equal(1 + IdleThreads, _sampler.Reads); // each one's schedstat
        for (int sample = 1; sample <= 10; sample++)
        {
            Sched(Runner, 10 + (20 * sample), 0, 1 + sample);
            _sampler.Sample(_names);
        }

        // per sample: 61 schedstat, the runner's stat and its core's clock; once: that core's maximum clock
        Assert.Equal((11 * (1 + IdleThreads)) + (10 * 2) + 1, _sampler.Reads);
        Assert.Equal((1 + IdleThreads) + 3, _sampler.Opens); // it was 122 and more at every sample
        Assert.Equal(0, _sampler.FailedReads);
        Assert.Contains("runner 20% [2000 MHz cores 100% at 1000/2000 MHz] ready without a core 0.0 ms, 10 turns;", _sampler.Window.Line(1.0));
    }

    /// <summary>Its run time stands still like an idle thread's, and its wait grows: the thread the line is for. Each
    /// window has the wait since it started.</summary>
    [Fact]
    public void AThreadThatOnlyWaitsForACoreStaysInBothWindows()
    {
        _sampler.Sample(_names);
        Sched(Runner, 10, 300, 1);
        _sampler.Sample(_names);
        Assert.Contains("runner 0% ready without a core 300.0 ms, 0 turns;", _sampler.Window.Line(1.0));

        _sampler.Window.Clear(); // the periodic line was written, the recording goes on
        Sched(Runner, 10, 450, 1);
        _sampler.Sample(_names);
        Assert.Contains("runner 0% ready without a core 150.0 ms, 0 turns;", _sampler.Window.Line(1.0));
        Assert.Contains("runner 0% ready without a core 450.0 ms, 0 turns;", _sampler.CaptureWindow.Line(1.0));
        Assert.Equal(3 * (1 + IdleThreads), _sampler.Reads); // and it costs no more than an idle one
    }

    /// <summary>A file kept open still gives the thread's core and the clock of now.</summary>
    [Fact]
    public void AThreadThatChangesCoreIsChargedToEach()
    {
        _sampler.Sample(_names);
        Sched(Runner, 40, 0, 2);
        _sampler.Sample(_names);
        OnCore(Runner, 1);
        Sched(Runner, 50, 0, 3);
        _sampler.Sample(_names);
        Core(1, 1_400_000, 1_400_000);
        Sched(Runner, 60, 0, 4);
        _sampler.Sample(_names);
        Assert.Contains("runner 5% [2000 MHz cores 60% at 1000/2000 MHz] [1400 MHz cores 40% at 1050/1400 MHz]", _sampler.Window.Line(1.0));
    }

    /// <summary>A system without clocks (a virtual machine): asked once per core, not at every sample.</summary>
    [Fact]
    public void ACoreWithoutAClockIsAskedOnce()
    {
        OnCore(Runner, 7);
        _sampler.Sample(_names);
        for (int sample = 1; sample <= 5; sample++)
        {
            Sched(Runner, 10 + (20 * sample), 0, 1);
            _sampler.Sample(_names);
        }

        Assert.Equal(1, _sampler.FailedReads);
        Assert.Contains("runner 10% ", _sampler.Window.Line(1.0));
    }

    [Fact]
    public void NoFileStaysOpenAfterItsThread()
    {
        _sampler.Sample(_names);
        Assert.Equal(1 + IdleThreads, _sampler.OpenFiles);
        Sched(Runner, 20, 0, 2);
        _sampler.Sample(_names);
        Assert.Equal(1 + IdleThreads + 2, _sampler.OpenFiles); // the runner's stat and its core's clock

        Write(ThreadFile(Runner, "schedstat"), ""); // it ended with its name still there
        _sampler.Sample(_names);
        Assert.Equal(IdleThreads + 1, _sampler.OpenFiles);

        _names.Remove(Runner + 1); // it took its name back
        _sampler.Sample(_names);
        Assert.Equal(IdleThreads, _sampler.OpenFiles);

        _sampler.Dispose();
        Assert.Equal(0, _sampler.OpenFiles);
    }

    /// <summary>The system's own files (Linux): a kept file gives the new totals of a live thread and fails once the
    /// thread ended, and nothing of it stays open.</summary>
    [Fact]
    public void ARealThreadIsFollowedUntilItEnds()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/proc/thread-self/schedstat"))
        {
            return;
        }

        using var sampler = new ClusterSampler("/proc/self/task", "/sys/devices/system/cpu", keepOpen: true);
        using var spin = new SemaphoreSlim(0);
        using var spun = new SemaphoreSlim(0);
        int id = 0;
        var thread = new Thread(() =>
        {
            id = NativeThread.CurrentId();
            spun.Release();
            spin.Wait();
            long start = Environment.TickCount64;
            while (Environment.TickCount64 - start < 50)
            {
            }

            spun.Release();
            spin.Wait();
        });
        thread.Start();
        spun.Wait();
        var names = new Dictionary<int, string> { [id] = "real thread" };
        sampler.Sample(names);
        spin.Release();
        spun.Wait();
        sampler.Sample(names);
        Assert.Contains("real thread ", sampler.Window.Line(1.0));
        Assert.Contains("ready without a core", sampler.Window.Line(1.0));

        spin.Release();
        thread.Join();
        string directory = $"/proc/self/task/{id}";
        Assert.True(SpinWait.SpinUntil(() => !Directory.Exists(directory), TimeSpan.FromMinutes(1)), "the thread's folder is still there");
        long failed = sampler.FailedReads;
        int open = sampler.OpenFiles;
        sampler.Sample(names);
        Assert.Equal(failed + 1, sampler.FailedReads);
        Assert.Equal(open - 2, sampler.OpenFiles);
    }

    [Fact]
    public void TheTimerSamplesOnceASecond() => Assert.Equal(1000, HostClusters.SampleMs);
}
