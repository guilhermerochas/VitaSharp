using VitaSharp.Core.Gxm;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Gpu;

/// <summary>
/// A display-release hold of the GPU worker: a scene into a colour buffer still shown (or queued) by the display waits
/// for the flip away from it (its fragment sync object, <c>sceGxmBeginScene</c>). On the console only the fragment
/// phase waits: the vertex phase (index and vertex stream fetch, vertex uniform buffers) runs as soon as the scene is
/// kicked (<c>sceGxmEndScene</c> / <c>sceGxmMidSceneFlush</c>), and the game may reuse that memory right after (vita2d
/// resets its vertex pool at the start of every frame). The worker runs both phases of a draw at once, so while it is
/// held every draw queued behind the hold would read its geometry late, after the game rewrote it; those draws get a
/// <see cref="GeometrySnapshot"/> at the kick instead.
/// </summary>
public sealed class DisplayHold
{
    private volatile bool _done;

    /// <summary>The worker passed the hold (the buffer was released, or the wait gave up).</summary>
    public bool Done => _done;

    /// <summary>The hold is reused once the worker passed it (no allocation per held scene): each use has its own
    /// generation, and whoever keeps a hold beyond its use keeps the generation too (<see cref="Passed"/>).</summary>
    public int Generation { get; private set; }

    /// <summary>The use <paramref name="generation"/> of this hold was passed (also when the hold is in a later use).</summary>
    public bool Passed(int generation) => generation != Generation || _done;

    /// <summary>Guest thread: a new use of a hold the worker passed (<see cref="Done"/>).</summary>
    public void Reuse()
    {
        Generation++;
        _done = false;
    }

    /// <summary>GPU worker, after the wait: from here on the draws behind the hold read guest memory themselves. Waits for
    /// a snapshot the guest is taking under <see cref="Lock"/>, so no draw behind the hold runs before it is complete.</summary>
    public void Release()
    {
        lock (Lock)
        {
            _done = true;
        }
    }

    /// <summary>Held by the guest while it snapshots the draws behind the hold, and by <see cref="Release"/>.</summary>
    public readonly object Lock = new();
}

/// <summary>
/// The geometry of the draws of a kicked scene that the GPU worker had not run yet because it was held
/// (<see cref="DisplayHold"/>): the guest memory ranges they read (index buffers and vertex streams), copied at the
/// kick. While the worker executes one of those draws, <see cref="GuestMemory.ReadSpan(uint, int)"/> serves reads that
/// lie inside a range from the copy (<see cref="Current"/>); other reads go to guest memory as usual.
/// </summary>
public sealed partial class GeometrySnapshot
{
    /// <summary>Upper bound of the bytes one snapshot copies; a larger scene is left to read guest memory (logged once).</summary>
    public const int MaxBytes = 64 << 20;

    /// <summary>Gaps up to this size between two ranges are copied too, so neighbouring draws share one range.</summary>
    private const uint MergeGap = 4096;

    /// <summary>Snapshots alive (not yet released by all their draws): <see cref="GuestMemory.ReadSpan(uint, int)"/>
    /// looks at <see cref="Current"/> only while there are any.</summary>
    private static int s_alive;

    /// <summary>True while any snapshot is alive (one static read on the guest memory read path when none is).</summary>
    public static bool AnyAlive => Volatile.Read(ref s_alive) != 0;

    /// <summary>GPU worker: the snapshot of the draw being executed (null outside one).</summary>
    [ThreadStatic]
    private static GeometrySnapshot? s_current;

    public static GeometrySnapshot? Current
    {
        get => s_current;
        set => s_current = value;
    }

    // the snapshot's own arrays (longer than _count and the copy), kept with it when the last draw's Release gives it
    // back to s_free and grown by a later Take that needs more
    private uint[] _starts = [], _ends = [];
    private int[] _offsets = [];
    private int _count;
    private byte[] _data = [];
    private int _references;

    /// <summary>Snapshots whose draws all ran, with their arrays, for the next <see cref="Take"/>. The pair of the
    /// guest thread's Take and the GPU worker's Release used ArrayPool.Shared (rented on the guest thread, returned on
    /// the worker): God of War's allocation trace showed its Rent making new arrays in sceGxmEndScene, and the
    /// snapshot object was new each time. A few are kept, each with its copy array whatever its size (at most
    /// <see cref="MaxBytes"/> rounded up), and <see cref="Rent"/> takes the one whose copy array fits the scene best:
    /// the pool grows to the largest scenes in flight once and is reused from then on, as the stream buffers of
    /// Dolphin's video backends and Ryujinx's arena allocators are. A free pool keeping only copies up to 8 MB, taken
    /// last in first out, made FIFA 13's 7-9 MB held scenes allocate a new 8 or 16 MB array (large object heap) at
    /// most kicks: sceGxmEndScene 3.7-4.4 MB a frame for ~10 s of every match, gen 2 collections of 44-160 ms
    /// (Android, 11/12). VITASHARP_GXM_POOL=0 (A/B): that old pool.</summary>
    private static readonly List<GeometrySnapshot> s_free = new();
    private const int MaxFree = 8;
    private const int OldMaxKeptBytes = 8 << 20;
    private static readonly bool s_keepLargest = Environment.GetEnvironmentVariable(EnvVars.GxmPool) != "0";

    /// <summary>The guest thread's lists of <see cref="Take"/> (one held scene at a time per thread): a new pair per
    /// kicked scene, sized for its draws, was Dead Space's largest allocation in gameplay (sceGxmEndScene ~6.5 KB per
    /// frame on the PERF allocators line).</summary>
    [ThreadStatic]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE1006",
        Justification = "[ThreadStatic]: t_camelCase; .editorconfig cannot select the attribute")]
    private static List<(uint Start, uint End)>? t_merged;

    /// <summary>The ranges as they are found (<see cref="PackRange"/>).</summary>
    [ThreadStatic]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE1006",
        Justification = "[ThreadStatic]: t_camelCase; .editorconfig cannot select the attribute")]
    private static List<ulong>? t_ranges;

    private GeometrySnapshot()
    {
    }

    private static long s_taken, s_copiedBytes, s_made, s_newArrayBytes, s_newArrays, s_reusedBytes;

    /// <summary>PERF held scenes: snapshots taken, bytes copied into them, snapshot objects made (the rest were reused).</summary>
    public static long Taken => Interlocked.Read(ref s_taken);

    public static long CopiedBytes => Interlocked.Read(ref s_copiedBytes);

    public static long Made => Interlocked.Read(ref s_made);

    /// <summary>PERF held scenes: copy arrays made (new memory, large object heap above 85 KB) and their bytes.</summary>
    public static long NewArrays => Interlocked.Read(ref s_newArrays);

    public static long NewArrayBytes => Interlocked.Read(ref s_newArrayBytes);

    /// <summary>PERF held scenes: bytes copied into a copy array the pool already had (no allocation).</summary>
    public static long ReusedBytes => Interlocked.Read(ref s_reusedBytes);

    /// <summary>The PERF held scenes line's pool part (F8 report): copy arrays made and their size, against the bytes
    /// copied into arrays the pool kept. Arrays made that keep growing with the scenes copied mean the pool drops them.</summary>
    public static string PoolText() =>
        $"copy arrays made {NewArrays} ({NewArrayBytes / 1048576.0:F1} MB), copied into kept arrays {ReusedBytes / 1048576.0:F1} MB ({(s_keepLargest ? "best fit, kept" : "VITASHARP_GXM_POOL=0: last in first out, over 8 MB dropped")})";

    /// <summary>A free snapshot whose arrays hold <paramref name="ranges"/> ranges and <paramref name="bytes"/> bytes.</summary>
    private static GeometrySnapshot Rent(int ranges, int bytes)
    {
        GeometrySnapshot? snapshot = null;
        lock (s_free)
        {
            if (s_free.Count > 0)
            {
                int index = s_keepLargest ? BestFit(bytes) : s_free.Count - 1;
                snapshot = s_free[index];
                s_free.RemoveAt(index);
            }
        }

        if (snapshot == null)
        {
            snapshot = new GeometrySnapshot();
            Interlocked.Increment(ref s_made);
        }

        if (snapshot._starts.Length < ranges)
        {
            int length = (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)ranges);
            snapshot._starts = new uint[length];
            snapshot._ends = new uint[length];
            snapshot._offsets = new int[length];
        }

        if (snapshot._data.Length < bytes)
        {
            snapshot._data = new byte[(int)Math.Min(System.Numerics.BitOperations.RoundUpToPowerOf2((uint)bytes), (uint)Array.MaxLength)];
            Interlocked.Increment(ref s_newArrays);
            Interlocked.Add(ref s_newArrayBytes, snapshot._data.Length);
        }
        else
        {
            Interlocked.Add(ref s_reusedBytes, bytes);
        }

        return snapshot;
    }

    /// <summary>Under the free list's lock: the free snapshot with the smallest copy array that holds
    /// <paramref name="bytes"/>, else the one with the smallest array (it grows, the larger ones stay for larger scenes).</summary>
    private static int BestFit(int bytes)
    {
        int fit = -1, smallest = 0;
        for (int i = 0; i < s_free.Count; i++)
        {
            int length = s_free[i]._data.Length;
            if (length >= bytes && (fit < 0 || length < s_free[fit]._data.Length))
            {
                fit = i;
            }

            if (length < s_free[smallest]._data.Length)
            {
                smallest = i;
            }
        }

        return fit >= 0 ? fit : smallest;
    }

    /// <summary>The ranges copied (tests and traces).</summary>
    public int RangeCount => _count;

    /// <summary>The copy of [<paramref name="addr"/>, +<paramref name="length"/>) when the snapshot holds all of it.</summary>
    public bool TryGet(uint addr, long length, out ReadOnlySpan<byte> data)
    {
        ulong end = (ulong)addr + (ulong)Math.Max(length, 0);
        int lo = 0, hi = _count - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            if (_starts[mid] > addr)
            {
                hi = mid - 1;
            }
            else if (_ends[mid] <= addr)
            {
                lo = mid + 1;
            }
            else
            {
                if (end > _ends[mid])
                {
                    break;
                }

                data = new ReadOnlySpan<byte>(_data, _offsets[mid] + (int)(addr - _starts[mid]), (int)(end - addr));
                return true;
            }
        }
        data = default;
        return false;
    }

    /// <summary>True when the draw being executed on this thread reads [<paramref name="addr"/>, +<paramref name="length"/>)
    /// from its snapshot (renderers must not keep such a read in a cache keyed by guest memory pages).</summary>
    public static bool Serves(uint addr, long length) => AnyAlive && s_current is { } current && current.TryGet(addr, length, out _);

    /// <summary>One draw that used the snapshot was executed (or dropped); the last one gives the copy back.</summary>
    public void Release()
    {
        if (Interlocked.Decrement(ref _references) != 0)
        {
            return;
        }

        Interlocked.Decrement(ref s_alive);
        _count = 0;
        _keptCount = _filledCount; // GeometrySnapshot.Pages.cs: 0 unless the copy was filled by page
        if (!s_keepLargest && _data.Length > OldMaxKeptBytes)
        {
            _data = [];
            _keptCount = 0;
        }

        lock (s_free)
        {
            if (s_free.Count < MaxFree)
            {
                s_free.Add(this);
            }
        }
    }

    /// <summary>
    /// Guest thread, at the kick of a held scene: copies the index buffers and vertex streams of <paramref name="draws"/>
    /// and gives each draw the snapshot (<see cref="DrawCommand.Geometry"/>). The ranges are the ones a renderer reads:
    /// the indices, and for each stream the program reads, the vertices from the lowest to the highest index used (the
    /// instances, for an instanced stream), with room for the widest attribute. Null when there was nothing to copy, or
    /// more than <see cref="MaxBytes"/>.
    /// </summary>
    public static GeometrySnapshot? Take(List<DrawCommand> draws)
    {
        if (draws.Count == 0)
        {
            return null;
        }

        List<ulong> ranges = t_ranges ??= new List<ulong>();
        List<(uint Start, uint End)> merged = t_merged ??= new List<(uint Start, uint End)>();
        ranges.Clear();
        merged.Clear();
        long rangeStart = System.Diagnostics.Stopwatch.GetTimestamp();
        uint indexStamp = DirtyPages.Epoch; // before an index is read (GeometrySnapshot.IndexRange.cs)
        Span<uint> attributeEnds = stackalloc uint[16];
        foreach (DrawCommand draw in draws)
        {
            AddRanges(draw, ranges, attributeEnds);
        }

        if (ranges.Count == 0)
        {
            return null;
        }

        TestAfterIndexSearch?.Invoke();
        MergeRanges(ranges, merged);
        long total = 0;
        foreach ((uint start, uint end) in merged)
        {
            total += end - start;
        }

        if (total > MaxBytes)
        {
            Log.WarnOnce("gxm-geometry-snapshot-size", $"[gpu] a held scene's geometry is {total / 1048576} MB: left in guest memory (the draws read it when the GPU worker gets to them)");
            return null;
        }

        long copyStart = System.Diagnostics.Stopwatch.GetTimestamp();
        Interlocked.Add(ref DrawCopyStats.RangeTicks, copyStart - rangeStart);
        long copied = total;
        GeometrySnapshot snapshot = s_pageCopies && DirtyPages.Enabled
            ? TakePages(merged, (int)Math.Max(total, 1), out copied)
            : TakeWhole(merged, (int)Math.Max(total, 1));
        snapshot._count = merged.Count;
        Interlocked.Increment(ref s_taken);
        Interlocked.Add(ref s_copiedBytes, copied);
        Interlocked.Add(ref DrawCopyStats.GeometryBytes, copied);
        Interlocked.Add(ref DrawCopyStats.GeometryTicks, System.Diagnostics.Stopwatch.GetTimestamp() - copyStart);
        snapshot._references = draws.Count;
        Interlocked.Increment(ref s_alive);
        foreach (DrawCommand draw in draws)
        {
            draw.Geometry = snapshot;
        }

        if (CarryIndexRanges)
        {
            KeepIndexRanges(draws, snapshot, indexStamp);
        }

        CountKick(rangeStart);
        return snapshot;
    }

    /// <summary>A range as <see cref="MergeRanges"/> takes it: the start in the high half, the end in the low one.</summary>
    internal static ulong PackRange(uint start, uint end) => ((ulong)start << 32) | end;

    /// <summary>Sorts <paramref name="ranges"/> (as numbers: by start, without a call per comparison) and adds to
    /// <paramref name="merged"/> the ranges to copy, the ones closer than <see cref="MergeGap"/> joined.</summary>
    internal static void MergeRanges(List<ulong> ranges, List<(uint Start, uint End)> merged)
    {
        ranges.Sort();
        foreach (ulong range in ranges)
        {
            uint start = (uint)(range >> 32);
            uint end = (uint)range;
            if (merged.Count > 0 && start <= merged[^1].End + MergeGap)
            {
                merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, end));
            }
            else
            {
                merged.Add((start, end));
            }
        }
    }

    /// <summary>A snapshot with every range copied whole.</summary>
    private static GeometrySnapshot TakeWhole(List<(uint Start, uint End)> merged, int total)
    {
        GeometrySnapshot snapshot = Rent(merged.Count, total);
        snapshot._filledCount = 0;
        uint[] starts = snapshot._starts, ends = snapshot._ends;
        int[] offsets = snapshot._offsets;
        byte[] data = snapshot._data;
        int offset = 0;
        for (int i = 0; i < merged.Count; i++)
        {
            (uint start, uint end) = merged[i];
            starts[i] = start;
            ends[i] = end;
            offsets[i] = offset;
            GuestMemory.ReadSpan(start, (int)(end - start)).CopyTo(data.AsSpan(offset));
            offset += (int)(end - start);
        }

        return snapshot;
    }

    private static void AddRanges(DrawCommand draw, List<ulong> ranges, Span<uint> attributeEnds)
    {
        if (draw.IndexAddress == 0 || draw.IndexCount == 0)
        {
            return;
        }

        uint indexBytes = draw.IndexCount * (draw.Index32 ? 4u : 2u);
        AddRange(ranges, draw.IndexAddress, indexBytes);
        uint minIndex, maxIndex;
        if (draw.Index32)
        {
            (minIndex, maxIndex) = MinMax(GuestMemory.ReadSpan<uint>(draw.IndexAddress, (int)draw.IndexCount));
        }
        else
        {
            (ushort low, ushort high) = MinMax(GuestMemory.ReadSpan<ushort>(draw.IndexAddress, (int)draw.IndexCount));
            (minIndex, maxIndex) = (low, high);
        }

        draw.FoundIndexRange(minIndex, maxIndex);
        GxmVertexProgram program = draw.VertexProgram;
        attributeEnds.Clear();
        uint used = 0;
        foreach (GxmVertexAttribute attribute in program.Attributes)
        {
            if (attribute.StreamIndex >= 16)
            {
                continue;
            }

            // at most four bytes per component, a register (four components) at least: wider than any format reads
            uint bytes = 4u * Math.Max(4u, (attribute.ComponentCount + 3u) & ~3u);
            attributeEnds[attribute.StreamIndex] = Math.Max(attributeEnds[attribute.StreamIndex], attribute.Offset + bytes);
            used |= 1u << attribute.StreamIndex;
        }

        bool indexUsed = (program.Info.Program.Flags & Gxm.Shader.GxpProgram.FlagIndexUsed) != 0;
        for (int s = 0; s < 16 && s < program.Streams.Length; s++)
        {
            uint addr = draw.Streams[s];
            if ((used & (1u << s)) == 0 || addr == 0)
            {
                continue;
            }

            GxmVertexStream stream = program.Streams[s];
            bool instanced = stream.IndexSource is 2 or 3;
            uint first = instanced || indexUsed ? 0 : minIndex;
            uint last = instanced ? Math.Max(draw.InstanceCount, 1) - 1 : maxIndex;
            ulong start = addr + (ulong)first * stream.Stride;
            ulong length = (ulong)(last - first) * stream.Stride + attributeEnds[s] + 16;
            if (start + length <= uint.MaxValue)
            {
                AddRange(ranges, (uint)start, (uint)length);
            }
        }
    }

    /// <summary>The lowest and highest of <paramref name="values"/> (not empty), a vector of them at a time: one index at a
    /// time, the scan was the largest part of a held scene's kick on a phone (about 3 ms of 6 per kick).</summary>
    internal static (T Min, T Max) MinMax<T>(ReadOnlySpan<T> values)
        where T : unmanaged, System.Numerics.INumber<T>, System.Numerics.IMinMaxValue<T>
    {
        T min = T.MaxValue, max = T.MinValue;
        int i = 0;
        int lanes = System.Numerics.Vector<T>.Count;
        if (System.Numerics.Vector.IsHardwareAccelerated && values.Length >= lanes)
        {
            var low = new System.Numerics.Vector<T>(T.MaxValue);
            var high = new System.Numerics.Vector<T>(T.MinValue);
            for (; i <= values.Length - lanes; i += lanes)
            {
                var vector = new System.Numerics.Vector<T>(values.Slice(i, lanes));
                low = System.Numerics.Vector.Min(low, vector);
                high = System.Numerics.Vector.Max(high, vector);
            }

            for (int lane = 0; lane < lanes; lane++)
            {
                min = T.Min(min, low[lane]);
                max = T.Max(max, high[lane]);
            }
        }

        for (; i < values.Length; i++)
        {
            min = T.Min(min, values[i]);
            max = T.Max(max, values[i]);
        }

        return (min, max);
    }

    private static void AddRange(List<ulong> ranges, uint start, uint length)
    {
        if (length > 0 && (ulong)start + length <= uint.MaxValue)
        {
            ranges.Add(PackRange(start, start + length));
        }
    }
}
