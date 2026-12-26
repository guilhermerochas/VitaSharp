using System.Diagnostics;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Util;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// What the study of FIFA 13's fall on the phone missed in the log: the "previous sessions" line the PERF managed heap
/// line sends its reader to, the heap's split by owner, and the values since the last line of the totals that count
/// from the start.
/// </summary>
[Collection("guest")]
public sealed class SinceLastLineReportTests(GuestMemoryFixture fixture) : IDisposable
{
    private const long Mb = 1048576;
    private static readonly long s_ms = Stopwatch.Frequency / 1000;
    private readonly HleHarness _harness = new(fixture, "sinceline");

    public void Dispose() => _harness.Dispose();

    [Fact]
    public void TwoPeriodicSummariesCarryTheNewValues()
    {
        for (int report = 0; report < 2; report++)
        {
            List<string> lines = [.. SessionReport.PeriodicLines(_harness.Emu)];
            int heap = lines.FindIndex(static line => line.StartsWith("PERF managed heap: ", StringComparison.Ordinal));
            Assert.True(heap >= 0);
            Assert.StartsWith("previous sessions: ", lines[heap + 1]);
            Assert.Contains("; managed heap by owner: code blocks ~", lines[heap]);
            Assert.Contains(lines, static line => line.StartsWith("PERF guest waits", StringComparison.Ordinal) && line.Contains(" since the last line (", StringComparison.Ordinal));
            Assert.Single(lines, static line => line.StartsWith("PERF lag clock: ", StringComparison.Ordinal) && line.Contains("; since the last line: ", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void WithNoSessionEndedThePreviousSessionsLineStillSaysSo()
    {
        Assert.Equal("previous sessions: none ended in this process", SessionLifetime.Format(0, []));
        Assert.Equal("previous sessions: 2 ended in this process, none held", SessionLifetime.Format(2, []));
    }

    [Fact]
    public void TheHeapLineSplitsTheHeapByOwner()
    {
        const string NotIn = " (not in this heap: ASTC disk read-ahead is native memory, texture content cache is GPU images)";
        Assert.Equal(
            "; managed heap by owner: code blocks ~120 MB (mostly small objects, not LOH), geometry copy arrays idle in the pool 102 MB, BC decode cache 19 MB, ASTC encoded levels 32 MB" + NotIn,
            ManagedHeapGrowth.Owners(120 * Mb, 102 * Mb, (19 * Mb, 32 * Mb)));
        Assert.Equal(
            "; managed heap by owner: code blocks ~5 MB (mostly small objects, not LOH), geometry copy arrays idle in the pool 0 MB" + NotIn,
            ManagedHeapGrowth.Owners(5 * Mb, 0, null));
        Assert.EndsWith("none seen yet; X", ManagedHeapGrowth.Format(0, new long[5], 0, 0, null, null, null, 0, "; X"));
    }

    [Fact]
    public void TwoGuestWaitLinesGiveTheValuesBetweenThem()
    {
        var window = new TotalsWindow(13);
        // five sites (ticks, count), the display holds (ticks, count), frames
        long[] first = [0, 0, 100 * s_ms, 200, 0, 0, 0, 0, 0, 0, 50 * s_ms, 100, 100];
        Assert.Equal(
            " since the last line (100 frames): Notification 0.00 (0.00); DisplayQueue 1.00 (2.00); Finish 0.00 (0.00); Throttle 0.00 (0.00); Other 0.00 (0.00); GPU worker held for the display 0.50 (1.00);",
            GpuQueue.GuestWaitSince(window, first));
        long[] second = [0, 0, 600 * s_ms, 300, 0, 0, 0, 0, 0, 0, 50 * s_ms, 100, 150];
        Assert.Equal(
            " since the last line (50 frames): Notification 0.00 (0.00); DisplayQueue 10.00 (2.00); Finish 0.00 (0.00); Throttle 0.00 (0.00); Other 0.00 (0.00); GPU worker held for the display 0.00 (0.00);",
            GpuQueue.GuestWaitSince(window, second));
    }

    [Fact]
    public void TwoLagLinesGiveTheValuesBetweenThem()
    {
        var window = new TotalsWindow(3);
        Assert.Equal("; since the last line: 100.0 ms left out in 10 steps, 4 asks cut", GuestClock.LagSince(window, 100 * s_ms, 10, 4));
        Assert.Equal("; since the last line: 25.0 ms left out in 2 steps, 0 asks cut", GuestClock.LagSince(window, 125 * s_ms, 12, 4));
        window.Reset();
        Assert.Equal("; since the last line: 5.0 ms left out in 1 steps, 0 asks cut", GuestClock.LagSince(window, 5 * s_ms, 1, 0));
    }
}
