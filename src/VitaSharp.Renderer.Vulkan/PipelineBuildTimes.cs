namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// How long the driver took for each pipeline the shader workers built (program load, draw prefetch, prewarm), in
/// power-of-two buckets: the count, how many were driver cache hits, the 50th/90th percentile and the worst. The
/// split cold/warm is what tells a first session from a second one in a capture: on the GTX 1650 a pipeline the driver
/// has to compile takes 30-420 ms, one its disk cache already holds takes well under <see cref="CacheHitMs"/>. Before
/// this the log only had the sum of the workers' pipeline time (FrameLedger BgPipeline). Lock-free (Interlocked on
/// fixed buckets), no allocation per sample: the workers record from several threads.
/// </summary>
internal sealed class PipelineBuildTimes
{
    /// <summary>A build shorter than this counts as a driver cache hit.</summary>
    public const double CacheHitMs = 2;

    /// <summary>Upper bound of each bucket, in ms; the last bucket holds everything slower.</summary>
    private static readonly double[] s_bucketMs = [0.5, 1, 2, 4, 8, 16, 32, 64, 128, 256, 512, 1024, 2048, double.PositiveInfinity];

    private readonly long[] _buckets = new long[s_bucketMs.Length];
    private long _count;
    private long _cacheHits;
    private long _worstTicks;
    private long _totalTicks;

    public long Count => Interlocked.Read(ref _count);

    public long CacheHits => Interlocked.Read(ref _cacheHits);

    public double WorstMs => TicksToMs(Interlocked.Read(ref _worstTicks));

    public double TotalMs => TicksToMs(Interlocked.Read(ref _totalTicks));

    /// <summary>Records one build of <paramref name="ticks"/> Stopwatch ticks.</summary>
    public void Record(long ticks)
    {
        double ms = TicksToMs(ticks);
        int bucket = 0;
        while (ms > s_bucketMs[bucket])
        {
            bucket++;
        }

        Interlocked.Increment(ref _buckets[bucket]);
        Interlocked.Increment(ref _count);
        Interlocked.Add(ref _totalTicks, ticks);
        if (ms < CacheHitMs)
        {
            Interlocked.Increment(ref _cacheHits);
        }

        long worst = Interlocked.Read(ref _worstTicks);
        while (ticks > worst)
        {
            long seen = Interlocked.CompareExchange(ref _worstTicks, ticks, worst);
            if (seen == worst)
            {
                break;
            }

            worst = seen;
        }
    }

    /// <summary>Upper bound, in ms, of the bucket holding the <paramref name="percent"/> percentile (0 with no
    /// samples), never above the worst build.</summary>
    public double PercentileUpperMs(int percent)
    {
        long count = Count;
        if (count == 0)
        {
            return 0;
        }

        long rank = (count * percent + 99) / 100;
        long seen = 0;
        for (int i = 0; i < _buckets.Length; i++)
        {
            seen += Interlocked.Read(ref _buckets[i]);
            if (seen >= rank)
            {
                return Math.Min(s_bucketMs[i], WorstMs);
            }
        }

        return WorstMs;
    }

    /// <summary>The log/F8 text, e.g. "pipelines built by the workers 12 (3 driver cache hits &lt; 2 ms; p50 &lt;= 64 ms,
    /// p90 &lt;= 256 ms, worst 230.4 ms, 1234 ms in all)".</summary>
    public string Describe() => string.Create(System.Globalization.CultureInfo.InvariantCulture,
        $"pipelines built by the workers {Count} ({CacheHits} driver cache hits < {CacheHitMs:F0} ms; p50 <= {PercentileUpperMs(50):F1} ms, p90 <= {PercentileUpperMs(90):F1} ms, worst {WorstMs:F1} ms, {TotalMs:F0} ms in all)");

    private static double TicksToMs(long ticks) => ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
}
