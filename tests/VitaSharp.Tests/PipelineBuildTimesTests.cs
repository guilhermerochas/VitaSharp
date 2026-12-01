using System.Diagnostics;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// The workers' pipeline build times (F8/log): power-of-two buckets, driver cache hits under 2 ms, percentiles as
/// the upper bound of their bucket (never above the worst build), and no lost sample with several workers recording.
/// The samples are given in ticks, not measured: nothing depends on the host clock.
/// </summary>
public sealed class PipelineBuildTimesTests
{
    private static long Ticks(double ms) => (long)(ms * Stopwatch.Frequency / 1000.0);

    [Fact]
    public void EmptyReportsZero()
    {
        var times = new PipelineBuildTimes();

        Assert.Equal(0, times.Count);
        Assert.Equal(0, times.PercentileUpperMs(50));
        Assert.Contains("pipelines built by the workers 0 (0 driver cache hits", times.Describe());
    }

    [Fact]
    public void ColdAndWarmBuildsAreSplitAndRanked()
    {
        var times = new PipelineBuildTimes();
        // 6 driver cache hits (warm) and 4 cold compiles, as a half-warm session on the GTX 1650
        foreach (double ms in new[] { 0.3, 0.4, 0.9, 1.2, 1.5, 1.9, 40, 70, 90, 300 })
        {
            times.Record(Ticks(ms));
        }

        Assert.Equal(10, times.Count);
        Assert.Equal(6, times.CacheHits);
        Assert.Equal(2, times.PercentileUpperMs(50)); // 5th sample, 1.5 ms: bucket (1, 2]
        Assert.Equal(128, times.PercentileUpperMs(90)); // 9th sample, 90 ms: bucket (64, 128]
        Assert.Equal(300, times.WorstMs, 3);
        Assert.Equal(300, times.PercentileUpperMs(100), 3); // the last bucket's bound is the worst, not 512
        Assert.Contains("6 driver cache hits < 2 ms; p50 <= 2.0 ms, p90 <= 128.0 ms, worst 300.0 ms", times.Describe());
    }

    [Fact]
    public void BuildsSlowerThanTheLastBoundGoInTheLastBucket()
    {
        var times = new PipelineBuildTimes();
        times.Record(Ticks(5000));

        Assert.Equal(1, times.Count);
        Assert.Equal(0, times.CacheHits);
        Assert.Equal(5000, times.PercentileUpperMs(50), 3);
    }

    [Fact]
    public void ConcurrentWorkersLoseNoSample()
    {
        var times = new PipelineBuildTimes();
        const int Workers = 4;
        const int Each = 5000;
        using var start = new Barrier(Workers);
        var threads = new Thread[Workers];
        for (int t = 0; t < Workers; t++)
        {
            int worker = t;
            threads[t] = new Thread(() =>
            {
                start.SignalAndWait();
                for (int i = 0; i < Each; i++)
                {
                    times.Record(Ticks(i % 2 == 0 ? 1 : 10 + worker));
                }
            });
            threads[t].Start();
        }

        foreach (Thread thread in threads)
        {
            thread.Join();
        }

        Assert.Equal(Workers * Each, times.Count);
        Assert.Equal(Workers * Each / 2, times.CacheHits);
        Assert.Equal(13, times.WorstMs, 3);
    }
}
