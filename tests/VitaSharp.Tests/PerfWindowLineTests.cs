using System.Diagnostics;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// The PERF window line: GPU time per frame and the machine's and the process's CPU load since the previous line of the
/// same window (the desktop's periodic line, the Android periodic summary, the F8 context.txt), from synthetic samples.
/// </summary>
public sealed class PerfWindowLineTests
{
    private static readonly long s_second = Stopwatch.Frequency;

    [Fact]
    public void TheLineSaysTheWindowsGpuTimePerFrameAndTheMachineLoad()
    {
        // 600 frames in 10 s, 6 s of GPU time, the machine 75% busy, the process 2 of 8 CPUs
        var before = new PerfWindow.Mark(1000, 0, 4_000_000_000, 1_000, 4_000, 5_000);
        var now = new PerfWindow.Mark(1600, 10 * s_second, 10_000_000_000, 4_000, 8_000, 25_000);
        string line = PerfWindow.Format(before, now, 8);
        Assert.Equal("PERF window (frames 1000-1600, 10.0 s): GPU 10.00 ms/frame (busy 60% of the time); machine cpu 75% of 8 logical CPUs, this process 25%", line);
    }

    [Fact]
    public void WithoutTimestampsOrFramesOrMachineTimesTheLineSaysSo()
    {
        var before = new PerfWindow.Mark(10, 0, 0, -1, -1, 0);
        var now = new PerfWindow.Mark(10, s_second, 0, -1, -1, 0);
        Assert.Contains("GPU no timestamps; machine cpu unknown of 4 logical CPUs", PerfWindow.Format(before, now, 4));
        var gpuBefore = new PerfWindow.Mark(10, 0, 1_000_000, 0, 100, 0);
        var gpuNow = new PerfWindow.Mark(10, s_second, 51_000_000, 0, 100, 0);
        // no CPU time elapsed between the samples: the load is unknown, not a division by zero
        Assert.Contains("GPU 50 ms, no frame presented; machine cpu unknown", PerfWindow.Format(gpuBefore, gpuNow, 4));
    }

    [Fact]
    public void EachWindowCountsFromItsOwnPreviousLine()
    {
        var first = new PerfWindow();
        var second = new PerfWindow();
        Assert.Null(first.Line(0));
        Assert.Null(second.Line(0));
        GpuBusy.Add(3_000_000);
        Assert.StartsWith("PERF window (frames 0-30", first.Line(30));
        // the other window was not reset by the first one's line
        Assert.StartsWith("PERF window (frames 0-60", second.Line(60));
        Assert.StartsWith("PERF window (frames 30-90", first.Line(90));
    }

    [Theory]
    [InlineData("cpu  100 20 30 800 50 0 0 0 0 0", 150, 1000)]
    [InlineData("cpu 1 2 3 4", -1, -1)]
    [InlineData("cpu0 100 20 30 800 50", -1, -1)]
    [InlineData("cpu  100 x 30 800 50", -1, -1)]
    // guest/guest_nice are part of user/nice already: not counted twice
    [InlineData("cpu  100 20 30 800 50 5 5 0 70 10", 160, 1010)]
    public void ProcStatsFirstLineGivesBusyAndTotalTicks(string line, long busy, long total)
    {
        bool ok = PerfWindow.ParseProcStat(line, out long parsedBusy, out long parsedTotal);
        Assert.Equal(busy >= 0, ok);
        if (ok)
        {
            Assert.Equal(busy, parsedBusy);
            Assert.Equal(total, parsedTotal);
        }
    }

    [Fact]
    public void TheHostReportsItsCpuTimesOnTheDesktopSystems()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        Assert.True(PerfWindow.MachineCpuTimes(out long busy, out long total));
        Assert.InRange(busy, 0, total);
        Assert.True(total > 0);
    }
}
