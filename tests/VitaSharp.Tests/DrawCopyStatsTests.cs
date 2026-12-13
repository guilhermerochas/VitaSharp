using VitaSharp.Core.Gpu;

namespace VitaSharp.Tests;

/// <summary>The PERF draw copies line of the session report (<see cref="DrawCopyStats"/>).</summary>
public sealed class DrawCopyStatsTests
{
    /// <summary>F8 / last.log: the copies' bytes and times by thread, over the frames since the last report.</summary>
    [Fact]
    public void ReportSplitsTheCopiesByThread()
    {
        long[] last = new long[16], now = new long[16];
        long millisecond = System.Diagnostics.Stopwatch.Frequency / 1000;
        for (int i = 0; i < 16; i++)
        {
            last[i] = 5;
            now[i] = 5 + i switch
            {
                0 or 1 => 10,
                6 or 9 or 10 or 11 or 13 or 14 or 15 => i * 10240L,
                _ => i * 10 * millisecond,
            };
        }

        string text = DrawCopyStats.Format(now, last, 10).Replace(',', '.');
        Assert.Contains("(last 10 frames. per frame): game thread at scene ends 1.00 scenes 2.000 ms: 1.00 held kicks. waited for the hold's lock 3.000 ms. uniforms 8.000 ms (copied 9 KB. zeroed 10 KB. reused 11 KB)", text, StringComparison.Ordinal);
        Assert.Contains("geometry ranges 4.000 ms. geometry copy 5.000 ms (6 KB). memory sweep 7.000 ms; GPU worker: uniforms 12.000 ms (copied 13 KB. zeroed 14 KB. reused 15 KB)", text, StringComparison.Ordinal);
    }
}
