using System.Diagnostics;
using System.Globalization;

namespace VitaSharp.Core.Util;

/// <summary>
/// "PERF managed heap": what the managed heap keeps after full (generation 2) collections and how that grows. The
/// PERF allocated line has only the heap's size now, which mixes garbage not yet collected with what is really held; a
/// leak shows as the size left after each full collection climbing (the test host's leak, 29/11/2026: committed 8.3 GB,
/// generation 2 4.1 GB and the large object heap 3.9 GB after 42 full collections, read from a dump because no line had
/// it). The line gives the generations after the last full collection, the committed and fragmented memory, and the
/// size after the first, the largest and the last full collection seen since <see cref="Start"/>, with the growth per
/// minute. Costs one finalizer run per full collection (an object that re-registers itself, as the runtime's own
/// Gen2GcCallback); nothing per frame.
/// </summary>
public static class ManagedHeapGrowth
{
    /// <summary>The heap left after one full collection.</summary>
    internal readonly record struct Sample(long Index, long Timestamp, long LiveBytes);

    private static readonly object s_lock = new();
    private static Sample? s_first;
    private static Sample? s_last;
    private static Sample? s_largest;
    private static int s_fullCollections;
    private static int s_started;

    /// <summary>Starts following the full collections (the first session of the process; later calls do nothing).</summary>
    public static void Start()
    {
        if (Interlocked.Exchange(ref s_started, 1) == 0)
        {
            _ = new FullCollectionWatch();
        }
    }

    /// <summary>The size the last full collection left, recorded once per collection (the finalizer, or a report).</summary>
    private static void Record()
    {
        // not GCKind.Any: a background collection keeps the number it started with, and the young collections that ran
        // meanwhile have later ones, so "any" was nearly always one of those (a phone's 9 minutes with 12 full
        // collections: none seen)
        GCMemoryInfo info = LastFull();
        if (info.Index == 0)
        {
            return;
        }

        // without the free space between the objects: hundreds of MB after a game's load, filled later
        var sample = new Sample(info.Index, Stopwatch.GetTimestamp(), Math.Max(0, info.HeapSizeBytes - info.FragmentedBytes));
        lock (s_lock)
        {
            if (s_last is { } last && last.Index >= sample.Index)
            {
                return;
            }

            s_first ??= sample;
            s_last = sample;
            s_fullCollections++;
            if (s_largest is not { } largest || sample.LiveBytes > largest.LiveBytes)
            {
                s_largest = sample;
            }
        }
    }

    /// <summary>The last full collection, blocking or background (index 0: none yet).</summary>
    private static GCMemoryInfo LastFull()
    {
        GCMemoryInfo full = GC.GetGCMemoryInfo(GCKind.FullBlocking);
        GCMemoryInfo background = GC.GetGCMemoryInfo(GCKind.Background);
        return background.Index > full.Index ? background : full;
    }

    /// <summary>The managed arrays the renderer's caches hold (BC decode cache, ASTC encoded levels), set by the
    /// renderer: the core cannot see them. Static functions of static caches, so nothing of a session is kept.</summary>
    public static Func<(long BcBytes, long AstcBytes)>? RendererArrays { get; set; }

    /// <summary>The heap line's split by the owners that count what they hold (pure, unit-tested). Code blocks are
    /// mostly small objects, not the large object heap, so the split is of the whole managed heap; the ASTC disk
    /// read-ahead (native memory) and the texture content cache (GPU images) are not in it.</summary>
    internal static string Owners(long codeBytes, long geometryBytes, (long BcBytes, long AstcBytes)? renderer)
    {
        CultureInfo inv = CultureInfo.InvariantCulture;
        string rendererText = renderer is { } arrays
            ? string.Format(inv, ", BC decode cache {0:F0} MB, ASTC encoded levels {1:F0} MB", Mb(arrays.BcBytes), Mb(arrays.AstcBytes))
            : "";
        return string.Format(inv,
            "; managed heap by owner: code blocks ~{0:F0} MB (mostly small objects, not LOH), geometry copy arrays idle in the pool {1:F0} MB{2} (not in this heap: ASTC disk read-ahead is native memory, texture content cache is GPU images)",
            Mb(codeBytes), Mb(geometryBytes), rendererText);
    }

    /// <summary>The line now (the log's periodic PERF lines and the F8 capture's context.txt).</summary>
    public static string Line()
    {
        Record();
        GCMemoryInfo lastFull = LastFull();
        // the census of the PERF heap blocks line just before this one, when there was one: a pass over every block
        long codeBytes = Cpu.BlockCache.LastCensusBytes;
        if (codeBytes == 0)
        {
            codeBytes = Cpu.BlockCache.Census().EstimatedBytes;
        }

        string owners = Owners(codeBytes, Gpu.GeometrySnapshot.IdlePoolBytes, RendererArrays?.Invoke());
        lock (s_lock)
        {
            return Format(lastFull.Index, Generations(lastFull), lastFull.TotalCommittedBytes, lastFull.FragmentedBytes, s_first, s_largest, s_last, s_fullCollections, owners);
        }
    }

    private static long[] Generations(GCMemoryInfo info)
    {
        ReadOnlySpan<GCGenerationInfo> generations = info.GenerationInfo;
        long[] after = new long[5];
        for (int i = 0; i < Math.Min(after.Length, generations.Length); i++)
        {
            after[i] = generations[i].SizeAfterBytes;
        }

        return after;
    }

    /// <summary>The line from its numbers (pure, unit-tested). <paramref name="generationsAfter"/>: gen0, gen1, gen2,
    /// large and pinned object heaps after the last full collection (<paramref name="lastFullIndex"/>, 0 = none yet).</summary>
    internal static string Format(long lastFullIndex, long[] generationsAfter, long committedBytes, long fragmentedBytes,
        Sample? first, Sample? largest, Sample? last, int fullCollections, string owners = "")
    {
        CultureInfo inv = CultureInfo.InvariantCulture;
        string now = lastFullIndex == 0
            ? "no full GC yet"
            : string.Format(inv, "after the last full GC (#{0}) gen0 {1:F0} gen1 {2:F0} gen2 {3:F0} LOH {4:F0} POH {5:F0} MB, committed {6:F0} MB, fragmented {7:F0} MB",
                lastFullIndex, Mb(generationsAfter[0]), Mb(generationsAfter[1]), Mb(generationsAfter[2]), Mb(generationsAfter[3]), Mb(generationsAfter[4]),
                Mb(committedBytes), Mb(fragmentedBytes));
        if (first is not { } f || last is not { } l || largest is not { } top)
        {
            return $"PERF managed heap: {now}; heap left by full GCs: none seen yet{owners}";
        }

        double minutes = (l.Timestamp - f.Timestamp) / (double)Stopwatch.Frequency / 60.0;
        string rate = minutes > 0 ? string.Format(inv, ", {0:+0;-0;0} MB/min", Mb(l.LiveBytes - f.LiveBytes) / minutes) : "";
        return string.Format(inv,
            "PERF managed heap: {0}; heap left by full GCs: first {1:F0} MB (#{2}), largest {3:F0} MB (#{4}), last {5:F0} MB (#{6}), {7} full GCs in {8:F1} min{9} (a heap that keeps climbing after full GCs is held, not garbage: see the previous sessions line){10}",
            now, Mb(f.LiveBytes), f.Index, Mb(top.LiveBytes), top.Index, Mb(l.LiveBytes), l.Index, fullCollections, minutes, rate, owners);
    }

    private static double Mb(long bytes) => bytes / 1048576.0;

    /// <summary>An object no one keeps: its finalizer runs after the collection that found it dead, records it and
    /// re-registers, so once it reached generation 2 it runs after each full collection.</summary>
    private sealed class FullCollectionWatch
    {
        ~FullCollectionWatch()
        {
            if (Environment.HasShutdownStarted)
            {
                return;
            }

            Record();
            GC.ReRegisterForFinalize(this);
        }
    }
}
