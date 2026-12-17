using System.Diagnostics;
using VitaSharp.Core.Util;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// The "PERF managed heap" line (Util/ManagedHeapGrowth.cs, the log's periodic PERF lines and the F8 capture's
/// context.txt): what full collections leave on the managed heap and how that grows. The test host's leak (29/11/2026)
/// was a heap left by full collections climbing to gigabytes, which only a heap dump showed.
/// </summary>
public sealed class ManagedHeapGrowthTests
{
    private const long Mb = 1048576;

    /// <summary>The generations after the last full collection, and the first, largest and last heap left by one with
    /// the growth per minute between the first and the last.</summary>
    [Fact]
    public void TheLineHasTheGenerationsAndTheGrowthAfterFullCollections()
    {
        long minute = Stopwatch.Frequency * 60;
        var first = new ManagedHeapGrowth.Sample(10, 0, 100 * Mb);
        var largest = new ManagedHeapGrowth.Sample(30, minute, 700 * Mb);
        var last = new ManagedHeapGrowth.Sample(40, 2 * minute, 500 * Mb);

        string line = ManagedHeapGrowth.Format(40, [1 * Mb, 2 * Mb, 300 * Mb, 190 * Mb, 8 * Mb], 900 * Mb, 50 * Mb, first, largest, last, 12);

        Assert.StartsWith("PERF managed heap: after the last full GC (#40) gen0 1 gen1 2 gen2 300 LOH 190 POH 8 MB, committed 900 MB, fragmented 50 MB;", line);
        Assert.Contains("heap left by full GCs: first 100 MB (#10), largest 700 MB (#30), last 500 MB (#40), 12 full GCs in 2.0 min, +200 MB/min", line);
    }

    /// <summary>Before any full collection the line says so instead of showing zeros as sizes.</summary>
    [Fact]
    public void TheLineSaysWhenNoFullCollectionWasSeen()
    {
        string line = ManagedHeapGrowth.Format(0, new long[5], 0, 0, null, null, null, 0);

        Assert.Equal("PERF managed heap: no full GC yet; heap left by full GCs: none seen yet", line);
    }

    /// <summary>Once started, every full collection is recorded: after two forced ones the line has the heap they left.</summary>
    [Fact]
    public void FullCollectionsAreRecordedOnceStarted()
    {
        ManagedHeapGrowth.Start();
        for (int i = 0; i < 3; i++)
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true);
            GC.WaitForPendingFinalizers();
        }

        string line = ManagedHeapGrowth.Line();

        Assert.StartsWith("PERF managed heap: after the last full GC (#", line);
        Assert.Contains("heap left by full GCs: first ", line);
        Assert.DoesNotContain("none seen yet", line);
    }

    /// <summary>A full collection is recorded although younger collections ran after it, as nearly always in a game: the
    /// line of a phone's 9 minutes with 12 background full collections said none had been seen.</summary>
    [Fact]
    public void AFullCollectionFollowedByYoungOnesIsRecorded()
    {
        long before = LastFullIndex();
        GC.Collect(2, GCCollectionMode.Forced, blocking: false);
        Assert.True(SpinWait.SpinUntil(() => LastFullIndex() > before, TimeSpan.FromSeconds(60)), "the full collection did not end");
        long full = LastFullIndex();
        GC.Collect(0, GCCollectionMode.Forced, blocking: true);
        GC.Collect(0, GCCollectionMode.Forced, blocking: true);

        string line = ManagedHeapGrowth.Line();

        System.Text.RegularExpressions.Match last = System.Text.RegularExpressions.Regex.Match(line, @"last \d+ MB \(#(\d+)\)");
        Assert.True(last.Success, line);
        Assert.True(long.Parse(last.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) >= full, $"full collection #{full} is not in: {line}");
    }

    private static long LastFullIndex() => Math.Max(GC.GetGCMemoryInfo(GCKind.FullBlocking).Index, GC.GetGCMemoryInfo(GCKind.Background).Index);
}
