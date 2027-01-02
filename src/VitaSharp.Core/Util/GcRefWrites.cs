using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace VitaSharp.Core.Util;

/// <summary>
/// Diagnostic (<see cref="EnvVars.GcRefCount"/>=1, off by default): the object-reference stores into long-lived objects
/// of the per-draw paths, per frame, and the 2 KB windows of the heap they touched since the last young GC. Under
/// Native AOT with regions every reference store into any object marks the card of the written object's 2 KB window
/// (the barrier only checks the ephemeral range, which a regions GC sets to the whole heap after each collection:
/// .claude/knowledge-android/gc-pausa-17ms.md), and a young GC scans every marked card twice; several stores into one
/// window cost one card, so the windows, not the stores, are what a young GC pays for. Null stores mark nothing and
/// are not counted.
/// </summary>
public static unsafe class GcRefWrites
{
    /// <summary>The counted store sites.</summary>
    public enum Site
    {
        /// <summary>Hle/Modules/Gxm SubmitDraw: the draw's scene (<c>DrawCommand.Scene</c>/<c>Gate</c>).</summary>
        SceneGate,
        /// <summary>Hle/Modules/Gxm SubmitDraw: the draw's programs and uniform chunk.</summary>
        DrawFields,
        /// <summary>Gpu/GpuQueue: the command put into the worker's queue.</summary>
        Queue,
        /// <summary>Gpu/GpuQueue.Prefetch: the pending prefetch entry.</summary>
        Prefetch,
        /// <summary>Hle/Modules/Gxm.UniformReuse: the reuse table's block and scene.</summary>
        UniformReuse,
    }

    private const int SiteCount = 5;
    private const int CardShift = 11;

    /// <summary>Whether the counter runs (read once; tests switch it).</summary>
    public static bool Enabled => s_enabled;

    internal static bool s_enabled = Environment.GetEnvironmentVariable(EnvVars.GcRefCount) == "1";

    private static readonly object s_lock = new();
    private static readonly long[] s_writes = new long[SiteCount];
    private static readonly HashSet<nint>[] s_cards = NewSets();
    private static readonly HashSet<nint> s_allCards = [];
    private static readonly int[] s_lastIntervalCards = new int[SiteCount + 1];
    private static int s_gen0 = -1;
    private static long s_lastFrame;
    private static readonly long[] s_lastWrites = new long[SiteCount];

    private static HashSet<nint>[] NewSets()
    {
        var sets = new HashSet<nint>[SiteCount];
        for (int i = 0; i < SiteCount; i++)
        {
            sets[i] = [];
        }

        return sets;
    }

    /// <summary>Counts a store of a non-null reference into <paramref name="target"/> (no-op when off).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Note(Site site, object target)
    {
        if (Enabled)
        {
            Record(site, target);
        }
    }

    /// <summary>Counts a store whose target object is not reachable here (a queue's internal segment): no window.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void NoteStore(Site site)
    {
        if (Enabled)
        {
            Record(site, null);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Record(Site site, object? target)
    {
        nint window = target is null ? 0 : Address(target) >> CardShift;
        int gen0 = GC.CollectionCount(0);
        lock (s_lock)
        {
            if (gen0 != s_gen0)
            {
                CloseInterval();
                s_gen0 = gen0;
            }

            s_writes[(int)site]++;
            if (target is not null)
            {
                s_cards[(int)site].Add(window);
                s_allCards.Add(window);
            }
        }
    }

    private static nint Address(object target)
    {
        return *(nint*)Unsafe.AsPointer(ref target);
    }

    private static void CloseInterval()
    {
        for (int i = 0; i < SiteCount; i++)
        {
            s_lastIntervalCards[i] = s_cards[i].Count;
            s_cards[i].Clear();
        }

        s_lastIntervalCards[SiteCount] = s_allCards.Count;
        s_allCards.Clear();
    }

    /// <summary>The counts since the previous call, for the PERF gc window line (null when off).</summary>
    public static string? Suffix(long frame)
    {
        if (!Enabled)
        {
            return null;
        }

        long[] writes = new long[SiteCount];
        int[] cards = new int[SiteCount + 1];
        long frames;
        lock (s_lock)
        {
            frames = Math.Max(1, frame - s_lastFrame);
            s_lastFrame = frame;
            for (int i = 0; i < SiteCount; i++)
            {
                writes[i] = s_writes[i] - s_lastWrites[i];
                s_lastWrites[i] = s_writes[i];
                cards[i] = s_lastIntervalCards[i];
            }

            cards[SiteCount] = s_lastIntervalCards[SiteCount];
        }

        return Format(writes, cards, frames);
    }

    /// <summary>The PERF gc window line with the counts appended; without a window line (the first report of a run),
    /// a "PERF gc refs" line of the counts alone; null when there is neither.</summary>
    public static string? WithWindow(string? gcWindow, long frame)
    {
        string? suffix = Suffix(frame);
        if (gcWindow != null)
        {
            return gcWindow + suffix;
        }

        return suffix == null ? null : string.Create(CultureInfo.InvariantCulture, $"PERF gc refs (up to frame {frame}){suffix}");
    }

    /// <summary>The suffix from the counts (pure, unit-tested).</summary>
    internal static string Format(long[] writes, int[] cards, long frames)
    {
        CultureInfo inv = CultureInfo.InvariantCulture;
        var text = new StringBuilder("; reference stores per frame (VITASHARP_GC_REF_COUNT):");
        long total = 0;
        for (int i = 0; i < SiteCount; i++)
        {
            total += writes[i];
            text.Append(inv, $" {(Site)i} {writes[i] / (double)frames:F0}");
        }

        text.Append(inv, $", total {total / (double)frames:F0}; 2 KB windows touched before the last young GC:");
        for (int i = 0; i < SiteCount; i++)
        {
            text.Append(inv, $" {(Site)i} {cards[i]}");
        }

        text.Append(inv, $", all {cards[SiteCount]}");
        return text.ToString();
    }

    /// <summary>Clears the counters (tests).</summary>
    internal static void Reset()
    {
        lock (s_lock)
        {
            Array.Clear(s_writes);
            Array.Clear(s_lastWrites);
            Array.Clear(s_lastIntervalCards);
            foreach (HashSet<nint> set in s_cards)
            {
                set.Clear();
            }

            s_allCards.Clear();
            s_gen0 = -1;
            s_lastFrame = 0;
        }
    }

    /// <summary>The stores counted at <paramref name="site"/> since the start (tests).</summary>
    internal static long Writes(Site site)
    {
        lock (s_lock)
        {
            return s_writes[(int)site];
        }
    }
}
