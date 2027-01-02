using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>"PERF gc window ... reference stores per frame" (Util/GcRefWrites.cs, VITASHARP_GC_REF_COUNT=1): the
/// reference stores of the per-draw paths and the 2 KB windows (write-barrier cards) they touched before the last young
/// GC. Under Native AOT with regions every reference store marks the written object's card, and a young GC scans every
/// marked card twice (the phone's FIFA: 7-18 ms of a 20-46 ms GC), so the windows are the number a cut has to lower.</summary>
[Collection(GcPacerCollection.Name)]
public sealed class GcRefWritesTests : IDisposable
{
    private readonly bool _wasEnabled = GcRefWrites.s_enabled;

    public GcRefWritesTests()
    {
        GcRefWrites.Reset();
    }

    public void Dispose()
    {
        GcRefWrites.s_enabled = _wasEnabled;
        GcRefWrites.Reset();
    }

    /// <summary>Off (the default) nothing is counted and the line has no suffix.</summary>
    [Fact]
    public void OffCountsNothing()
    {
        GcRefWrites.s_enabled = false;
        GcRefWrites.Note(GcRefWrites.Site.SceneGate, new object());
        GcRefWrites.NoteStore(GcRefWrites.Site.Queue);
        Assert.Equal(0, GcRefWrites.Writes(GcRefWrites.Site.SceneGate));
        Assert.Equal(0, GcRefWrites.Writes(GcRefWrites.Site.Queue));
        Assert.Null(GcRefWrites.Suffix(100));
    }

    /// <summary>Stores into one object touch one window however many they are; a young GC closes the interval, and
    /// the line gives the stores per frame and the windows of the interval before the last GC.</summary>
    [Fact]
    public void StoresIntoOneObjectTouchOneWindow()
    {
        GcRefWrites.s_enabled = true;
        GcRefWrites.Suffix(0);
        object target = new();
        GC.Collect(0, GCCollectionMode.Forced, blocking: true);
        // a collection between the stores (another thread's allocation) would split them: rounds until one interval
        // held all of them, at most 10
        string? line = null;
        for (int round = 0; round < 10; round++)
        {
            int gen0 = GC.CollectionCount(0);
            for (int i = 0; i < 8; i++)
            {
                GcRefWrites.Note(GcRefWrites.Site.DrawFields, target);
            }

            GcRefWrites.NoteStore(GcRefWrites.Site.Queue);
            if (GC.CollectionCount(0) != gen0)
            {
                continue;
            }

            GC.Collect(0, GCCollectionMode.Forced, blocking: true);
            // the first store after the GC closes the interval
            GcRefWrites.NoteStore(GcRefWrites.Site.Queue);
            line = GcRefWrites.Suffix(10);
            break;
        }

        Assert.NotNull(line);
        Assert.Contains(" DrawFields 1 ", line.Split("windows")[1], StringComparison.Ordinal);
        Assert.Contains(" Queue 0 ", line.Split("windows")[1], StringComparison.Ordinal);
        Assert.Contains(", all 1", line, StringComparison.Ordinal);
        Assert.True(GcRefWrites.Writes(GcRefWrites.Site.DrawFields) >= 8);
        GC.KeepAlive(target);
    }

    /// <summary>A short headless run reports once, at the end, with no window line yet: the counts still come out,
    /// on a line of their own; with a window line they are appended to it; off, nothing changes.</summary>
    [Fact]
    public void CountsComeOutWithoutAWindowLine()
    {
        GcRefWrites.s_enabled = true;
        GcRefWrites.Note(GcRefWrites.Site.SceneGate, new object());
        string? alone = GcRefWrites.WithWindow(null, 50);
        Assert.NotNull(alone);
        Assert.StartsWith("PERF gc refs (up to frame 50); reference stores per frame", alone, StringComparison.Ordinal);
        string? appended = GcRefWrites.WithWindow("PERF gc window (frames 50-60)", 60);
        Assert.StartsWith("PERF gc window (frames 50-60); reference stores per frame", appended, StringComparison.Ordinal);
        GcRefWrites.s_enabled = false;
        Assert.Null(GcRefWrites.WithWindow(null, 70));
        Assert.Equal("PERF gc window (frames 60-70)", GcRefWrites.WithWindow("PERF gc window (frames 60-70)", 70));
    }

    /// <summary>The suffix's layout (pure).</summary>
    [Fact]
    public void FormatGivesStoresPerFrameAndWindows()
    {
        string text = GcRefWrites.Format([200, 1200, 300, 300, 40], [10, 40, 0, 0, 3, 45], frames: 100);
        Assert.Equal("; reference stores per frame (VITASHARP_GC_REF_COUNT): SceneGate 2 DrawFields 12 Queue 3 Prefetch 3 UniformReuse 0, total 20; " +
            "2 KB windows touched before the last young GC: SceneGate 10 DrawFields 40 Queue 0 Prefetch 0 UniformReuse 3, all 45", text);
    }
}
