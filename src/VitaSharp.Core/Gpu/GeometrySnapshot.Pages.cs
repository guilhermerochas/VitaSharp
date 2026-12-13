using System.Diagnostics;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Gpu;

/// <summary>
/// VITASHARP_GXM_HELD_PAGES (on by default on the phone, <see cref="GpuWorkerDefaults"/>): a snapshot keeps its copy when its draws ran, and the next held scene that takes it copies
/// only the pages written since (FIFA 13: 95 % of the ~8 MB copied for each held scene were the bytes of the scene before,
/// at the same addresses: static stadium and player meshes).
///
/// Every snapshot still owns all the bytes it serves: nothing points into another snapshot, so the pool holds as many
/// objects as scenes in flight, as without the switch. A range inside one the copy already has stays where it is, and its
/// pages are copied again only when <see cref="DirtyPages.FindWritten"/> cannot rule out a write since the copy was made;
/// the other ranges are copied whole into the room the kept ones leave; with no room left for one, the scene is copied
/// whole from the start, as without the switch.
/// </summary>
public sealed partial class GeometrySnapshot
{
    /// <summary>Snapshots made before one that holds another scene's copy is taken: the display queue's depth, as many as
    /// a game with scenes held behind the display has in flight anyway.</summary>
    private const int PagePool = 3;

    private static bool s_pageCopies;

    /// <summary><see cref="GpuWorkerDefaults.HeldPages"/> at start (tests switch it). Also keeps the record of handed-out pages it relies
    /// on (<see cref="DirtyPages.TrackHandedOut"/>).</summary>
    public static bool PageCopies
    {
        get => s_pageCopies;
        set
        {
            DirtyPages.TrackHandedOut = value;
            s_pageCopies = value;
        }
    }

    /// <summary>Compare what was kept with guest memory (VITASHARP_TEXDIRTY=verify; tests switch it).</summary>
    internal static bool VerifyPages { get; set; } = DirtyPages.Verify;

    /// <summary>Read at start, before any guest memory is written (<see cref="GuestMemory"/>'s constructor): the record of
    /// handed-out pages has to see every writer.</summary>
    internal static void InitPageCopies()
    {
        if (!s_pageCopies && GpuWorkerDefaults.HeldPages(Environment.GetEnvironmentVariable(EnvVars.GxmHeldPages), GpuWorkerDefaults.Phone))
        {
            PageCopies = true;
        }
    }

    // what the copy holds after its draws ran: the first _keptCount ranges of _starts, _ends and _offsets, copied from the
    // address space _keptSpace at the stamp _keptStamp; _takenAt orders the snapshots by age
    private int _filledCount, _keptCount, _keptSpace, _keptGeneration;
    private uint _keptStamp;
    private long _takenAt;

    /// <summary>The kicking thread's scratch arrays: the new ranges with their place in the copy (-1: to be placed), the
    /// places taken (start, end) in order, and a flag per page of the kept ranges.</summary>
    private sealed class PageScratch
    {
        public uint[] Starts = [], Ends = [];
        public int[] Offsets = [], Kept = [], TakenStarts = [], TakenEnds = [];
        public byte[] Written = [];

        public void Reserve(int ranges)
        {
            if (Starts.Length >= ranges)
            {
                return;
            }

            int length = (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)ranges);
            Starts = new uint[length];
            Ends = new uint[length];
            Offsets = new int[length];
            Kept = new int[length];
            TakenStarts = new int[length];
            TakenEnds = new int[length];
        }

        public void ReserveFlags(int pages)
        {
            if (Written.Length < pages)
            {
                Written = new byte[(int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)pages)];
            }
        }
    }

    [ThreadStatic]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE1006",
        Justification = "[ThreadStatic]: t_camelCase; .editorconfig cannot select the attribute")]
    private static PageScratch? t_scratch;

    private static long s_pageScenes, s_keptBytes, s_writtenBytes, s_handedOutBytes, s_unmatchedBytes, s_missedPages;
    private static long s_kicks, s_kickTicks, s_worstKickTicks;
    private static long s_lastKicks, s_lastKickTicks;

    /// <summary>PERF held scenes, with the switch: bytes left as an earlier scene copied them.</summary>
    public static long KeptBytes => Interlocked.Read(ref s_keptBytes);

    /// <summary>PERF held scenes, with the switch: bytes of kept ranges copied again because their page was written, and
    /// because it was handed out to the HLE (<see cref="DirtyPages.MarkHandedOut"/>).</summary>
    public static long WrittenBytes => Interlocked.Read(ref s_writtenBytes);

    /// <inheritdoc cref="WrittenBytes"/>
    public static long HandedOutBytes => Interlocked.Read(ref s_handedOutBytes);

    /// <summary>PERF held scenes, with the switch: bytes of the ranges the copy did not have.</summary>
    public static long UnmatchedBytes => Interlocked.Read(ref s_unmatchedBytes);

    /// <summary>VITASHARP_TEXDIRTY=verify: pages kept although guest memory differed and no write was recorded.</summary>
    public static long MissedPages => Interlocked.Read(ref s_missedPages);

    /// <summary>The PERF held scenes line's kick part (F8 report): what each held scene's geometry cost the game's thread
    /// since the last report (the worst one is a frame's hitch), and with the switch what was kept and why the rest was
    /// copied.</summary>
    public static string PageText(long frames)
    {
        long kicks = Interlocked.Read(ref s_kicks), ticks = Interlocked.Read(ref s_kickTicks);
        long worst = Interlocked.Exchange(ref s_worstKickTicks, 0);
        long window = kicks - Interlocked.Exchange(ref s_lastKicks, kicks);
        long windowTicks = ticks - Interlocked.Exchange(ref s_lastKickTicks, ticks);
        double milliseconds = 1000.0 / Stopwatch.Frequency;
        string cost = $"{windowTicks * milliseconds / Math.Max(window, 1):F3} ms per held scene, worst {worst * milliseconds:F3} ms (last {window} scenes)";
        if (!s_pageCopies)
        {
            return $"{cost}; every range copied whole";
        }

        double kilobytes = 1.0 / 1024 / Math.Max(frames, 1);
        string text = $"{cost}; by page (VITASHARP_GXM_HELD_PAGES=1, {Interlocked.Read(ref s_pageScenes)} scenes): {KeptBytes * kilobytes:F0} KB/frame kept, "
            + $"{WrittenBytes * kilobytes:F0} KB/frame copied again (page written), {HandedOutBytes * kilobytes:F0} KB/frame copied again (page handed out to the HLE), "
            + $"{UnmatchedBytes * kilobytes:F0} KB/frame not in the earlier copy";
        return VerifyPages ? $"{text}; verify: {MissedPages} pages differed without a recorded write" : text;
    }

    private static void CountKick(long start)
    {
        long ticks = Stopwatch.GetTimestamp() - start;
        Interlocked.Increment(ref s_kicks);
        Interlocked.Add(ref s_kickTicks, ticks);
        long worst = Interlocked.Read(ref s_worstKickTicks);
        while (ticks > worst)
        {
            long seen = Interlocked.CompareExchange(ref s_worstKickTicks, ticks, worst);
            if (seen == worst)
            {
                break;
            }

            worst = seen;
        }
    }

    /// <summary>Under the free list's lock: the free snapshot whose copy covers most bytes of <paramref name="merged"/>
    /// (scenes that alternate each find their own), the latest of equals; with none covering any, the one unused for longest,
    /// so that a scene does not take the copy another scene comes back to. -1: make one, the pool is below
    /// <see cref="PagePool"/>.</summary>
    private static int MostCovered(List<(uint Start, uint End)> merged, int space)
    {
        int best = -1;
        long most = 0;
        for (int i = 0; i < s_free.Count; i++)
        {
            GeometrySnapshot snapshot = s_free[i];
            if (!snapshot.Keeps(space))
            {
                continue;
            }

            long covered = 0;
            int old = 0;
            foreach ((uint start, uint end) in merged)
            {
                old = snapshot.RangeBefore(old, start);
                if (snapshot.Contains(old, start, end))
                {
                    covered += end - start;
                }
            }

            if (covered > most || (covered == most && best >= 0 && snapshot._takenAt > s_free[best]._takenAt))
            {
                best = i;
                most = covered;
            }
        }

        if (best >= 0)
        {
            return best;
        }

        if (s_free.Count + Volatile.Read(ref s_alive) < PagePool)
        {
            return -1;
        }

        return Oldest();
    }

    /// <summary>Under the free list's lock: the free snapshot unused for longest; -1 with none free. Not the one with room:
    /// with a single large array in the pool, two scenes would take it from each other at every kick. The array grows
    /// instead, once.</summary>
    private static int Oldest()
    {
        int oldest = -1;
        for (int i = 0; i < s_free.Count; i++)
        {
            if (oldest < 0 || s_free[i]._takenAt < s_free[oldest]._takenAt)
            {
                oldest = i;
            }
        }

        return oldest;
    }

    private bool Keeps(int space) => _keptCount > 0 && _keptSpace == space && _keptGeneration == DirtyPages.HandedOutGeneration;

    /// <summary>From <paramref name="index"/> on, the first kept range that ends after <paramref name="start"/>.</summary>
    private int RangeBefore(int index, uint start)
    {
        while (index < _keptCount && _ends[index] <= start)
        {
            index++;
        }

        return index;
    }

    private bool Contains(int index, uint start, uint end) => index < _keptCount && _starts[index] <= start && end <= _ends[index];

    /// <summary>A snapshot holding the bytes guest memory has now in <paramref name="merged"/> (sorted, apart), with as
    /// little copied as the free snapshots allow. <paramref name="copied"/>: the bytes copied.</summary>
    private static GeometrySnapshot TakePages(List<(uint Start, uint End)> merged, int total, out long copied)
    {
        int space = AddressSpace.Current?.Id ?? 0;
        GeometrySnapshot? snapshot = null;
        lock (s_free)
        {
            int index = MostCovered(merged, space);
            if (index >= 0)
            {
                snapshot = s_free[index];
                s_free.RemoveAt(index);
            }
        }

        if (snapshot == null)
        {
            snapshot = new GeometrySnapshot();
            Interlocked.Increment(ref s_made);
        }

        copied = snapshot.Fill(merged, total, space);
        return snapshot;
    }

    private long Fill(List<(uint Start, uint End)> merged, int total, int space)
    {
        int count = merged.Count;
        PageScratch scratch = t_scratch ??= new PageScratch();
        scratch.Reserve(count);
        uint[] starts = scratch.Starts, ends = scratch.Ends;
        int[] offsets = scratch.Offsets, kept = scratch.Kept;
        if (!Keeps(space))
        {
            _keptCount = 0;
        }

        bool newArray = _data.Length < total;
        if (newArray)
        {
            _data = new byte[CopyLength(total)];
            Interlocked.Increment(ref s_newArrays);
            Interlocked.Add(ref s_newArrayBytes, _data.Length);
            _keptCount = 0;
        }

        int old = 0, flagged = 0;
        for (int i = 0; i < count; i++)
        {
            (uint start, uint end) = merged[i];
            starts[i] = start;
            ends[i] = end;
            old = RangeBefore(old, start);
            bool contained = Contains(old, start, end);
            offsets[i] = contained ? _offsets[old] + (int)(start - _starts[old]) : -1;
            flagged += contained ? DirtyPages.PageCount(start, end) : 0;
        }

        // from here on the copy is changed: nothing of it is kept if this does not finish
        _keptCount = 0;
        Array.Copy(offsets, kept, count);
        if (!Place(scratch, count))
        {
            int offset = 0;
            for (int i = 0; i < count; i++)
            {
                kept[i] = -1;
                offsets[i] = offset;
                offset += (int)(ends[i] - starts[i]);
            }

            flagged = 0;
        }

        // asked before a byte is read: a write that lands later is marked later and gets a version past this stamp
        scratch.ReserveFlags(flagged);
        Span<byte> written = scratch.Written.AsSpan(0, flagged);
        uint before = _keptStamp;
        _keptStamp = DirtyPages.FindWritten(starts.AsSpan(0, count), ends.AsSpan(0, count), kept.AsSpan(0, count), before, written);
        long unmatched = 0, again = 0, handedOut = 0;
        int page = 0;
        for (int i = 0; i < count; i++)
        {
            int length = (int)(ends[i] - starts[i]);
            if (kept[i] < 0)
            {
                GuestMemory.ReadSpan(starts[i], length).CopyTo(_data.AsSpan(offsets[i]));
                unmatched += length;
                continue;
            }

            int pages = DirtyPages.PageCount(starts[i], ends[i]);
            CopyWrittenPages(starts[i], ends[i], offsets[i], written.Slice(page, pages), ref again, ref handedOut);
            page += pages;
        }

        if (_starts.Length < count)
        {
            _starts = new uint[starts.Length];
            _ends = new uint[starts.Length];
            _offsets = new int[starts.Length];
        }

        Array.Copy(starts, _starts, count);
        Array.Copy(ends, _ends, count);
        Array.Copy(offsets, _offsets, count);
        long copied = unmatched + again + handedOut;
        if (VerifyPages)
        {
            copied += VerifyKept(scratch, count, before);
        }

        if (!newArray)
        {
            Interlocked.Add(ref s_reusedBytes, copied);
        }

        _keptSpace = space;
        _keptGeneration = DirtyPages.HandedOutGeneration;
        _filledCount = count;
        _takenAt = Interlocked.Increment(ref s_pageScenes);
        Interlocked.Add(ref s_unmatchedBytes, unmatched);
        Interlocked.Add(ref s_writtenBytes, again);
        Interlocked.Add(ref s_handedOutBytes, handedOut);
        Interlocked.Add(ref s_keptBytes, total - copied);
        return copied;
    }

    /// <summary>The copy array's length for a scene of <paramref name="total"/> bytes: the next power of two, as without the
    /// switch, and a quarter more when that leaves less than an eighth of the scene free, so ranges that moved find room
    /// beside the kept ones.</summary>
    private static int CopyLength(int total)
    {
        long length = System.Numerics.BitOperations.RoundUpToPowerOf2((uint)total);
        if (length - total < total / 8)
        {
            length += length / 4;
        }

        return (int)Math.Min(length, Array.MaxLength);
    }

    /// <summary>Gives every range without a place (offset -1) one between the places kept; false when one does not fit.</summary>
    private bool Place(PageScratch scratch, int count)
    {
        int taken = 0;
        for (int i = 0; i < count; i++)
        {
            if (scratch.Offsets[i] >= 0)
            {
                scratch.TakenStarts[taken] = scratch.Offsets[i];
                scratch.TakenEnds[taken++] = scratch.Offsets[i] + (int)(scratch.Ends[i] - scratch.Starts[i]);
            }
        }

        if (taken == count)
        {
            return true;
        }

        Array.Sort(scratch.TakenStarts, scratch.TakenEnds, 0, taken);
        int gap = 0, at = 0;
        for (int i = 0; i < count; i++)
        {
            if (scratch.Offsets[i] >= 0)
            {
                continue;
            }

            int length = (int)(scratch.Ends[i] - scratch.Starts[i]);
            while ((gap < taken ? scratch.TakenStarts[gap] : _data.Length) - at < length)
            {
                if (gap == taken)
                {
                    return false;
                }

                at = scratch.TakenEnds[gap++];
            }

            scratch.Offsets[i] = at;
            at += length;
        }

        return true;
    }

    /// <summary>Copies the flagged pages of a kept range, neighbours together.</summary>
    private void CopyWrittenPages(uint start, uint end, int offset, ReadOnlySpan<byte> written, ref long again, ref long handedOut)
    {
        uint firstPage = start >> DirtyPages.PageShift;
        for (int p = 0; p < written.Length;)
        {
            byte flag = written[p];
            int run = p + 1;
            while (run < written.Length && written[run] == flag)
            {
                run++;
            }

            if (flag != 0)
            {
                uint from = (uint)Math.Max(start, (ulong)(firstPage + (uint)p) << DirtyPages.PageShift);
                uint to = (uint)Math.Min(end, (ulong)(firstPage + (uint)run) << DirtyPages.PageShift);
                GuestMemory.ReadSpan(from, (int)(to - from)).CopyTo(_data.AsSpan(offset + (int)(from - start)));
                if (flag == DirtyPages.PageHandedOut)
                {
                    handedOut += to - from;
                }
                else
                {
                    again += to - from;
                }
            }

            p = run;
        }
    }

    /// <summary>VITASHARP_TEXDIRTY=verify: compares the kept ranges with guest memory, as a whole copy would have them. A
    /// page that differs and has no write recorded even now (the game may store during the comparison, and marks right
    /// after) was missed: it is logged and copied. Returns the bytes copied.</summary>
    private long VerifyKept(PageScratch scratch, int count, uint stamp)
    {
        const uint PageBytes = 1u << DirtyPages.PageShift;
        long copied = 0;
        Span<uint> from = stackalloc uint[1], to = stackalloc uint[1];
        Span<int> asked = stackalloc int[1];
        Span<byte> written = stackalloc byte[1];
        asked[0] = 0;
        for (int i = 0; i < count; i++)
        {
            if (scratch.Kept[i] < 0)
            {
                continue;
            }

            for (ulong at = _starts[i]; at < _ends[i]; at = (at & ~(ulong)(PageBytes - 1)) + PageBytes)
            {
                from[0] = (uint)at;
                to[0] = (uint)Math.Min(_ends[i], (at & ~(ulong)(PageBytes - 1)) + PageBytes);
                int length = (int)(to[0] - from[0]);
                Span<byte> copy = _data.AsSpan(_offsets[i] + (int)(from[0] - _starts[i]), length);
                if (GuestMemory.ReadSpan(from[0], length).SequenceEqual(copy))
                {
                    continue;
                }

                Thread.SpinWait(1000);
                DirtyPages.FindWritten(from, to, asked, stamp, written);
                if (written[0] != 0)
                {
                    continue;
                }

                long missed = Interlocked.Increment(ref s_missedPages);
                if (missed <= 20)
                {
                    Log.Warn($"[gpu] verify: a held scene kept page 0x{from[0]:X8} (+{length} bytes) that guest memory no longer matches, with no write recorded (#{missed})");
                }

                GuestMemory.ReadSpan(from[0], length).CopyTo(copy);
                copied += length;
            }
        }

        return copied;
    }
}
