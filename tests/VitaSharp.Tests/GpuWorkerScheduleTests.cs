using System.Diagnostics;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// The split of the GPU worker's time off its CPU in the PERF window line (Gpu/GpuWorkerSchedule.cs): from two known
/// pictures of its schedstat and status files in a test folder, and "not available" where those files do not exist.
/// </summary>
public sealed class GpuWorkerScheduleTests : IDisposable
{
    private const int Tid = 4321;

    private readonly string _root = Directory.CreateTempSubdirectory("vitasharp-schedstat").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private GpuWorkerSchedule Picture(string schedstat, long voluntary, long involuntary)
    {
        string directory = Directory.CreateDirectory(Path.Combine(_root, "4321")).FullName;
        File.WriteAllText(Path.Combine(directory, "schedstat"), schedstat + "\n");
        File.WriteAllText(Path.Combine(directory, "status"),
            $"Name:\tGPU worker\nState:\tS (sleeping)\nvoluntary_ctxt_switches:\t{voluntary}\nnonvoluntary_ctxt_switches:\t{involuntary}\n");
        return GpuWorkerSchedule.Read(_root, Tid);
    }

    /// <summary>The window line between two summaries 100 frames apart, with 2.36 s in commands and 1.98 s of CPU.</summary>
    private static string Line(GpuWorkerSchedule before, GpuWorkerSchedule now)
    {
        long second = Stopwatch.Frequency;
        var worker = new GpuWorkerMeter.Snapshot(second * 236 / 100, 0, 0, 0, 0, 0, 0, 1_980_000_000);
        var first = new PerfWindow.Mark(1000, 0, 0, -1, -1, 0, default, before);
        var last = new PerfWindow.Mark(1100, 10 * second, 0, -1, -1, 0, worker, now);
        return PerfWindow.Format(first, last, 8);
    }

    [Fact]
    public void TheWindowLineSplitsTheTimeOffTheCpu()
    {
        GpuWorkerSchedule before = Picture("5000000000 100000000 700", 1_000, 40);
        GpuWorkerSchedule now = Picture("7000000000 320000000 990", 1_250, 170);
        Assert.EndsWith("its CPU 19.8 ms/frame; off its CPU in commands 3.8 ms/frame: ready without a core 2.2, blocked 1.6, voluntary switches 2.5/frame, involuntary 1.3/frame",
            Line(before, now));
        Assert.Equal(new GpuWorkerSchedule(true, Tid, 320_000_000, 1_250, 170), now);
    }

    /// <summary>Waiting for a core also happens outside the commands: "blocked" never goes below 0.</summary>
    [Fact]
    public void BlockedIsNotNegative()
    {
        GpuWorkerSchedule before = Picture("5000000000 0 700", 0, 0);
        GpuWorkerSchedule now = Picture("7000000000 500000000 990", 0, 0);
        Assert.Contains("ready without a core 5.0, blocked 0.0,", Line(before, now));
    }

    [Fact]
    public void WithoutTheFilesTheLineSaysNotAvailable()
    {
        GpuWorkerSchedule missing = GpuWorkerSchedule.Read(_root, Tid);
        Assert.False(missing.Available);
        Assert.EndsWith("its CPU 19.8 ms/frame; off its CPU in commands: not available on this system", Line(missing, missing));
        // one end only, another worker thread, and a status file without the counters
        GpuWorkerSchedule present = Picture("1 2 3", 4, 5);
        Assert.EndsWith("not available on this system", Line(missing, present));
        Assert.EndsWith("not available on this system", Line(present with { Tid = Tid + 1 }, present));
        File.WriteAllText(Path.Combine(_root, "4321", "status"), "Name:\tGPU worker\n");
        Assert.False(GpuWorkerSchedule.Read(_root, Tid).Available);
        Assert.False(GpuWorkerSchedule.Read(_root, 0).Available);
    }

    /// <summary>The system's own reading of a running thread: there on Linux, not available on Windows and macOS. It
    /// asks about this test's thread: other tests' GPU queues change which worker is the last one.</summary>
    [Fact]
    public void TheHostsReadingExistsOnlyWhereTheKernelHasTheFiles()
    {
        bool expected = OperatingSystem.IsLinux() && File.Exists("/proc/self/schedstat");
        Assert.Equal(expected, GpuWorkerSchedule.Read("/proc/self/task", NativeThread.CurrentId()).Available);
        if (!OperatingSystem.IsLinux())
        {
            Assert.False(GpuWorkerSchedule.Read().Available);
        }
    }

    [Fact]
    public void TheGpuWorkerSaysWhichThreadItIs()
    {
        using var queue = new GpuQueue();
        queue.Submit(new CallbackCommand { Action = () => { } });
        queue.WaitIdle();
        Assert.True(GpuWorkerMeter.WorkerTid > 0);
    }
}
