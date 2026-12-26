using System.Diagnostics;
using System.Globalization;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// What the title's driver cache gave this session, for the log and the F8 report: the time to read, check and merge its
/// file, and the driver's own answer for each pipeline (hit, miss, none) with the time each kind took. The time alone
/// cannot tell them apart: hits of a 520 MB cache took 12 to 20 ms on a GTX 1650. Lock-free, no allocation per pipeline.
/// </summary>
internal sealed class DriverCacheReport
{
    /// <summary>A pipeline that took longer counts as slow: with its entry in NVIDIA's own disk cache about 1 in 10 did,
    /// without it half of them.</summary>
    public const double SlowMs = 16;

    private readonly long[] _pipelines = new long[3];
    private readonly long[] _ticks = new long[3];
    private long _slow;
    private long _slowTicks;

    /// <summary>Ticks spent reading the file, checking it and merging it into the driver's cache.</summary>
    public long ReadTicks { get; set; }

    public long CheckTicks { get; set; }

    public long MergeTicks { get; set; }

    /// <summary>One pipeline created in <paramref name="ticks"/> Stopwatch ticks.</summary>
    public void Record(DriverCacheAnswer cacheAnswer, long ticks)
    {
        Interlocked.Increment(ref _pipelines[(int)cacheAnswer]);
        Interlocked.Add(ref _ticks[(int)cacheAnswer], ticks);
        if (Ms(ticks) > SlowMs)
        {
            Interlocked.Increment(ref _slow);
            Interlocked.Add(ref _slowTicks, ticks);
        }
    }

    public long Count(DriverCacheAnswer cacheAnswer) => Interlocked.Read(ref _pipelines[(int)cacheAnswer]);

    /// <summary>E.g. "driver cache file read 310 ms, checked 60 ms, merged 900 ms; pipelines by the driver's answer: 1638
    /// hits (14000 ms), 829 misses (97000 ms), 0 without an answer (0 ms); 829 slower than 16 ms (97000 ms)" (thread time, all threads added).</summary>
    public string Describe() => string.Create(CultureInfo.InvariantCulture,
        $"driver cache file read {Ms(ReadTicks):F0} ms, checked {Ms(CheckTicks):F0} ms, merged {Ms(MergeTicks):F0} ms; pipelines by the driver's answer: "
        + $"{Part(DriverCacheAnswer.Hit, "hits")}, {Part(DriverCacheAnswer.Miss, "misses")}, {Part(DriverCacheAnswer.Unknown, "without an answer")}; {Interlocked.Read(ref _slow)} slower than {SlowMs:F0} ms ({Ms(Interlocked.Read(ref _slowTicks)):F0} ms)");

    private string Part(DriverCacheAnswer cacheAnswer, string what) =>
        string.Create(CultureInfo.InvariantCulture, $"{Count(cacheAnswer)} {what} ({Ms(Interlocked.Read(ref _ticks[(int)cacheAnswer])):F0} ms)");

    private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
}
