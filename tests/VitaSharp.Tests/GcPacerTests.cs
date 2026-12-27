using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// Frame-boundary young collections (Util/GcPacer, VITASHARP_GC_PACE): FIFA 13's match on the phone paused 44-55 ms
/// per GC (160 ms with background shader compiles busy) because each workstation collection ran on the thread that
/// crossed the gen0 budget, a nice-10 precompile thread or a guest thread on a slow core; the same collection run by
/// a nice-0 thread took 8.8 ms. With the switch, the gen0 collection runs on the pacer's own thread right after a
/// present; without it nothing changes.
/// </summary>
[Collection(GcPacerCollection.Name)]
public sealed class GcPacerTests : IDisposable
{
    private readonly long _interval = GcPacer.MinIntervalMs;

    public GcPacerTests()
    {
        GcPacer.Configure(0);
        GcPacer.MinIntervalMs = 0;
        GcPacer.Gen0Only = false;
    }

    public void Dispose()
    {
        GcPacer.Configure(0);
        GcPacer.MinIntervalMs = _interval;
        GcPacer.Gen0Only = false;
    }

    /// <summary>FIFA 13's match on the phone (26/12/2026): 24 frame-boundary GCs per 30 s of 17-20 ms each, one with
    /// 345 KB of gen0 for the 3 MB counted; the rest were large objects, which a young collection does not free. With
    /// VITASHARP_GC_PACE_GEN0 the first paced collection measures the gen0 share of the count and the next ones wait for
    /// the gen0 part alone to reach the threshold: a stream of large objects no longer sets one off at every present.</summary>
    [Fact]
    public void AStreamOfLargeObjectsNoLongerSetsOffAYoungCollectionAtEveryPresent()
    {
        GcPacer.Gen0Only = true;
        GcPacer.Configure(256);
        const int Rounds = 100;
        int before = GcPacer.PacedCollections;
        for (int round = 0; round < Rounds; round++)
        {
            GcPacer.OnPresent();
            GC.KeepAlive(new byte[512 * 1024]);
            Churn(8 * 1024);
            GcPacer.OnPresent();
            int requested = GcPacer.PacedCollections;
            SpinWait.SpinUntil(() => GcPacer.PacedCollections > requested, TimeSpan.FromMilliseconds(20));
        }

        int paced = GcPacer.PacedCollections - before;
        Assert.True(paced >= 1, "the first request still runs: the share is unknown until a collection measured it");
        Assert.True(paced <= Rounds / 3, $"{paced} frame-boundary GCs in {Rounds} presents of mostly large objects");
        Assert.InRange(GcPacer.Gen0SharePermille, GcPacer.LeastShare, GcPacer.FullShare / 2);
    }

    /// <summary>The other side, which must not change: with only small objects the share stays whole and the pacer asks
    /// as before, at the threshold.</summary>
    [Fact]
    public void SmallObjectsKeepTheWholeCountWithTheGen0Share()
    {
        GcPacer.Gen0Only = true;
        GcPacer.Configure(256);
        int before = GcPacer.PacedCollections;
        for (int round = 0; round < 20; round++)
        {
            GcPacer.OnPresent();
            Churn(512 * 1024);
            GcPacer.OnPresent();
            int requested = GcPacer.PacedCollections;
            SpinWait.SpinUntil(() => GcPacer.PacedCollections > requested, TimeSpan.FromSeconds(2));
        }

        Assert.True(GcPacer.PacedCollections - before >= 10, $"{GcPacer.PacedCollections - before} frame-boundary GCs for 20 presents past the threshold");
        Assert.True(GcPacer.Gen0SharePermille >= GcPacer.FullShare / 2, $"share {GcPacer.Gen0SharePermille}");
    }

    [Theory]
    [InlineData(3_000_000, 1000, 3_000_000)]
    [InlineData(3_000_000, 100, 300_000)]
    [InlineData(3_145_728, 115, 361_758)]
    [InlineData(long.MaxValue / 2, 1000, long.MaxValue / 2)]
    public void TheGen0PartIsTheCountTimesTheShare(long counted, int share, long expected)
    {
        Assert.Equal(expected, GcPacer.Gen0Part(counted, share));
    }

    [Theory]
    [InlineData(345 * 1024, 3072 * 1024, 112)] // the FIFA line: 345 KB of gen0 for 3 MB counted
    [InlineData(3769 * 1024, 3072 * 1024, 1000)] // more gen0 than counted (allocation contexts): whole
    [InlineData(0, 3072 * 1024, 50)] // nothing in gen0: the least share, never zero
    [InlineData(1024, 0, 1000)] // nothing counted: whole
    public void TheShareIsTheGen0SizeOverTheCount(long gen0Before, long counted, int expected)
    {
        Assert.Equal(expected, GcPacer.MeasuredShare(gen0Before, counted));
    }

    [Theory]
    [InlineData(9, 8, 3, 3, true)] // a young GC that was not the pacer's: the budget ran out first
    [InlineData(8, 8, 3, 3, false)] // the pacer's own
    [InlineData(9, 8, 3, 4, false)] // a full GC (large objects' budget): says nothing of gen0
    public void OnlyAYoungCollectionOfTheBudgetGivesTheWholeCountBack(int gen0Now, int gen0AfterPaced, int gen2Before, int gen2Now, bool expected)
    {
        Assert.Equal(expected, GcPacer.BudgetRanOutFirst(gen0Now, gen0AfterPaced, gen2Before, gen2Now));
    }

    [Fact]
    public void TheGcWindowSaysTheGen0ShareOnlyWithTheSwitch()
    {
        Assert.Equal(", 11.2% of the bytes counted went to gen0 (VITASHARP_GC_PACE_GEN0)", GcPacer.ShareDetail(true, 112));
        Assert.Equal("", GcPacer.ShareDetail(false, 112));
    }

    [Fact]
    public void PacedCollectionRunsOnThePacerThreadAtThePresent()
    {
        GcPacer.Configure(256);
        int before = GcPacer.PacedCollections;
        int gen0Before = GC.CollectionCount(0);

        // other test classes allocate in parallel and may start a collection between two presents (the pacer then
        // counts again from there), so present a few times; the wait below only guards against a hang
        for (int round = 0; round < 50 && GcPacer.PacedCollections == before; round++)
        {
            GcPacer.OnPresent();
            Churn(512 * 1024);
            GcPacer.OnPresent();
            SpinWait.SpinUntil(() => GcPacer.PacedCollections > before, TimeSpan.FromSeconds(2));
        }

        Assert.True(GcPacer.PacedCollections > before, "no frame-boundary collection after allocating past the threshold");
        Assert.True(GC.CollectionCount(0) > gen0Before);
        Assert.NotEqual(Environment.CurrentManagedThreadId, GcPacer.LastPacedThreadId);
        Assert.NotEqual(0, GcPacer.LastPacedThreadId);

        // the pacer's thread says what it is: a phone's placement puts the GC role on the fast cores (0big-gc-f1)
        Assert.Contains(NativeThread.Roles, entry => entry.Value == NativeThread.Role.Gc
            && NativeThread.Names.TryGetValue(entry.Key, out string? name) && name == GcPacer.ThreadName);
    }

    /// <summary>A title that loads allocates hundreds of MB of large objects, counted but not part of the gen0 budget:
    /// on the phone 408 MB in 10 s would ask for a collection at nearly every present.</summary>
    [Fact]
    public void ABurstOfLargeObjectsDoesNotCollectAtEveryPresent()
    {
        GcPacer.MinIntervalMs = 3_600_000;
        GcPacer.Configure(256);
        int before = GcPacer.PacedCollections;
        for (int round = 0; round < 100; round++)
        {
            GcPacer.OnPresent();
            GC.KeepAlive(new byte[512 * 1024]);
            GcPacer.OnPresent();
            Thread.Sleep(1); // the pacer's thread gets its turn
        }

        Assert.InRange(GcPacer.PacedCollections - before, 0, 1);

        // the interval over, the next request goes through
        GcPacer.MinIntervalMs = 0;
        int held = GcPacer.PacedCollections;
        for (int round = 0; round < 50 && GcPacer.PacedCollections == held; round++)
        {
            GcPacer.OnPresent();
            Churn(512 * 1024);
            GcPacer.OnPresent();
            SpinWait.SpinUntil(() => GcPacer.PacedCollections > held, TimeSpan.FromSeconds(2));
        }

        Assert.True(GcPacer.PacedCollections > held, "no collection after the interval");
    }

    [Fact]
    public void OffByDefaultCollectsNothing()
    {
        GcPacer.Configure(0);
        int before = GcPacer.PacedCollections;
        for (int round = 0; round < 20; round++)
        {
            GcPacer.OnPresent();
            Churn(512 * 1024);
            GcPacer.OnPresent();
        }

        Assert.False(GcPacer.Enabled);
        Assert.Equal(before, GcPacer.PacedCollections);
    }

    [Theory]
    [InlineData(0, 3072 * 1024, false)]
    [InlineData(3072 * 1024 - 1, 3072 * 1024, false)]
    [InlineData(3072 * 1024, 3072 * 1024, true)]
    [InlineData(5000 * 1024, 3072 * 1024, true)]
    [InlineData(5000 * 1024, 0, false)]
    public void ThePolicyCollectsOnlyPastTheThreshold(long allocatedSince, long threshold, bool expected)
    {
        Assert.Equal(expected, GcPacer.ShouldCollect(allocatedSince, threshold));
    }

    [Fact]
    public void APresentBelowTheThresholdAllocatesNothingAndCollectsNothing()
    {
        GcPacer.Configure(1L << 30);
        int before = GcPacer.PacedCollections;
        GcPacer.OnPresent();
        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            GcPacer.OnPresent();
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - allocatedBefore);
        Assert.Equal(before, GcPacer.PacedCollections);

        // the same with the gen0 share (VITASHARP_GC_PACE_GEN0): still two counters and a field per present
        GcPacer.Gen0Only = true;
        GcPacer.OnPresent();
        allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            GcPacer.OnPresent();
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - allocatedBefore);
    }

    [Fact]
    public void TheGcWindowSplitsTheFrameBoundaryCollectionsFromTheOthers()
    {
        long second = System.Diagnostics.Stopwatch.Frequency;
        var before = new GcWindow.Mark(Frame: 600, Timestamp: 10 * second, Bytes: 800L << 20, Gen0: 120, Gen1: 40, Gen2: 10, PauseMs: 3400, PacedGcs: 5, PacedPauseMs: 50);
        var now = new GcWindow.Mark(Frame: 2400, Timestamp: 40 * second, Bytes: (800L << 20) + 1800 * 50 * 1024, Gen0: 144, Gen1: 46, Gen2: 10, PauseMs: 3808, PacedGcs: 25, PacedPauseMs: 250);

        string line = GcWindow.Format(before, now, 29.4);

        Assert.Equal("PERF gc window (frames 600-2400, 30.0 s): 50.0 KB/frame, GC gen0 +24 gen1 +6 gen2 +0, pause 408 ms (1.4% of the time, 17.0 ms per GC), longest pause in one frame 29.4 ms"
            + "; at the frame boundary (VITASHARP_GC_PACE) 20 GCs, 10.0 ms per GC; on the thread that crossed the gen0 budget 4 GCs, 52.0 ms per GC", line);
    }

    /// <summary>The log and the F8 report say what the frame-boundary collections promoted, the longest of them and the
    /// cores they ran on: a slow core doubles the pause of the same work.</summary>
    [Fact]
    public void TheGcWindowNamesTheWorkAndTheCoresOfTheFrameBoundaryCollections()
    {
        string detail = GcPacer.Detail(4, 8L << 20, 31 * TimeSpan.TicksPerMillisecond, (1ul << 2) | (1ul << 6), static core => core == 6 ? 2_200_000 : 0);

        Assert.Equal("; frame-boundary GCs promoted 2048 KB each on average, the longest 31.0 ms, on cores 2 6 (max 2200 MHz)", detail);
    }

    /// <summary>Where the system does not tell the core, the line does not invent one; without collections it says
    /// nothing.</summary>
    [Fact]
    public void TheGcWindowDetailLeavesOutWhatIsNotKnown()
    {
        Assert.Equal("; frame-boundary GCs promoted 512 KB each on average, the longest 2.5 ms",
            GcPacer.Detail(1, 512 * 1024, 25 * TimeSpan.TicksPerMillisecond / 10, 0, static _ => 0));
        Assert.Equal("", GcPacer.Detail(0, 0, 0, 0, static _ => 0));
    }

    /// <summary>On a phone with one fast core the pacer's thread waits for it behind the main thread: when the gen0
    /// budget ran out meanwhile, a second collection would only pause the game again.</summary>
    [Fact]
    public void ACollectionThatRanBeforeThePacerGotItsCoreIsNotRepeated()
    {
        Assert.True(GcPacer.StillNeeded(gen0AtRequest: 7, gen0Now: 7));
        Assert.False(GcPacer.StillNeeded(gen0AtRequest: 7, gen0Now: 8));
    }

    private static void Churn(int bytes)
    {
        for (int done = 0; done < bytes; done += 1024)
        {
            GC.KeepAlive(new byte[1000]);
        }
    }
}

/// <summary>The pacer is process-wide state: its tests do not run in parallel with each other.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class GcPacerCollection
{
    public const string Name = "GcPacer";
}
