namespace VitaSharp.Core.Memory;

/// <summary>
/// The pages whose marks cannot be trusted to come after the data: a consumer that keeps a copy of guest memory for many
/// sweeps and has no other check (<see cref="Gpu.GeometrySnapshot"/>, <see cref="Gpu.GeometrySnapshot.PageCopies"/>) copies
/// them every time.
///
/// A CPU store, <see cref="GuestMemory.Write{T}"/>, Copy, Fill and WriteCString mark their page after the data: a mark
/// cleared by a sweep always had its data before it (the one-sweep grace covers a store still in a core's buffer). A
/// writable span, reference or pointer marks when it is made, and the data follows at any time: after one sweep or after
/// a hundred, when the call waits in between. No number of sweeps of grace covers that, so a page handed out this way
/// once is recorded here, before its mark, and stays recorded: nothing has to know when its writer is done. A renderer
/// that writes memory without marking it (the words its shaders stored) records its pages the same way. Bulk writers that
/// mark again once the data landed (file reads: <see cref="BulkWrite"/>) are ordered like a store and record nothing.
///
/// The record is per guest address, whichever address space was written (a page recorded for one is copied for all).
/// </summary>
public static unsafe partial class DirtyPages
{
    private static byte[] s_handedOut = [];
    private static bool s_trackHandedOut;

    /// <summary>The record is kept. Set at start when a consumer needs it (tests switch it): copies made while it was off
    /// cannot be trusted, so every switch starts a new <see cref="HandedOutGeneration"/> with an empty record.</summary>
    public static bool TrackHandedOut
    {
        get => s_trackHandedOut;
        set
        {
            if (value)
            {
                s_handedOut = new byte[Pages];
            }

            HandedOutGeneration++;
            Volatile.Write(ref s_trackHandedOut, value);
        }
    }

    /// <summary>Changes whenever <see cref="TrackHandedOut"/> is set: a copy of another generation is not kept.</summary>
    public static int HandedOutGeneration { get; private set; }

    /// <summary><see cref="MarkRange(uint, uint)"/> for a writer that stores its data after this call: the pages are
    /// recorded first, then marked.</summary>
    public static void MarkHandedOut(uint addr, uint length)
    {
        if (s_trackHandedOut)
        {
            RecordHandedOut(addr, length);
        }

        MarkRange(addr, length);
    }

    /// <summary>Records the pages of [<paramref name="addr"/>, + <paramref name="length"/>) without marking them (nothing
    /// to do while the record is off).</summary>
    public static void RecordHandedOut(uint addr, uint length)
    {
        byte[] handedOut = s_handedOut;
        if (!s_trackHandedOut || length == 0 || handedOut.Length == 0)
        {
            return;
        }

        uint last = (uint)(Math.Min((ulong)addr + length - 1, uint.MaxValue) >> PageShift);
        for (uint page = addr >> PageShift; page <= last; page++)
        {
            if (handedOut[page] == 0)
            {
                handedOut[page] = 1; // only ever set: no writer can lose another's record
            }
        }
    }

    /// <summary>True when a page of [<paramref name="addr"/>, + <paramref name="length"/>) is recorded (tests).</summary>
    internal static bool IsHandedOut(uint addr, uint length)
    {
        if (length == 0 || s_handedOut.Length == 0)
        {
            return false;
        }

        uint first = addr >> PageShift;
        uint last = (uint)(Math.Min((ulong)addr + length - 1, uint.MaxValue) >> PageShift);
        return s_handedOut.AsSpan((int)first, (int)(last - first + 1)).IndexOfAnyExcept((byte)0) >= 0;
    }

    /// <summary>
    /// A writer that fills a whole range and is done when this is disposed (a file read): the range is marked when the
    /// span is taken, as <see cref="GuestMemory.Span(uint, int)"/> does, and all of it again after the data landed, also
    /// when the writer threw half way. So its data always comes before a mark and its pages need no record.
    /// </summary>
    public readonly ref struct BulkWrite(uint address, int length)
    {
        /// <summary>The range to fill; not to be used after <see cref="Dispose"/>.</summary>
        public Span<byte> Span
        {
            get
            {
                MarkRange(address, (uint)length);
                return new Span<byte>(GuestMemory.Base + address, length);
            }
        }

        public void Dispose()
        {
            if (s_trackHandedOut)
            {
                MarkRange(address, (uint)length);
            }
        }
    }

    /// <summary>Flags of <see cref="FindWritten"/>: the page is copied because of a write, or because it was handed out.</summary>
    internal const byte PageWritten = 1, PageHandedOut = 2;

    /// <summary>Pages [<paramref name="start"/>, <paramref name="end"/>) touches.</summary>
    internal static int PageCount(uint start, uint end) => (int)(((end - 1) >> PageShift) - (start >> PageShift)) + 1;

    /// <summary>
    /// For every range with <paramref name="kept"/> at 0 or above, in order, one flag per page in
    /// <paramref name="written"/>: not 0 when the page may differ from a copy made at the stamp
    /// <paramref name="stamp"/> (what an earlier call returned, taken before that copy). Returns the stamp for a copy made
    /// after this call. Only the pages asked for are read and no mark is cleared: no other consumer sees a difference.
    ///
    /// Under the sweep's lock, because a sweep clears a page's mark before it writes its version: between the two the page
    /// would look clean. A page counts as written when its version is the stamp's or a later one (one sweep of grace, see
    /// the class remarks), when it is marked now in any address space (shared memory is marked in the writer's table), when
    /// the page before it is (a store can cross the page end; a sweep gives both the version), when it was handed out, and
    /// when it belongs to a mirror pair (its marks may be at the other address until the next sweep).
    /// </summary>
    internal static uint FindWritten(ReadOnlySpan<uint> starts, ReadOnlySpan<uint> ends, ReadOnlySpan<int> kept, uint stamp, Span<byte> written)
    {
        lock (s_sweepLock)
        {
            GuestMemory? memory = GuestMemory.Instance;
            bool known = Enabled && s_trackHandedOut && memory != null;
            ReadOnlySpan<AddressSpace> spaces = known ? memory!.Spaces : default;
            ReadOnlySpan<(uint Mirror, uint Source, uint Pages)> mirrors = known ? memory!.MirrorPages : default;
            int at = 0;
            for (int i = 0; i < starts.Length; i++)
            {
                if (kept[i] < 0)
                {
                    continue;
                }

                uint first = starts[i] >> PageShift;
                int count = PageCount(starts[i], ends[i]);
                Span<byte> flags = written.Slice(at, count);
                at += count;
                if (!known)
                {
                    flags.Fill(PageWritten);
                    continue;
                }

                for (int p = 0; p < count; p++)
                {
                    uint page = first + (uint)p;
                    flags[p] = s_version[page] >= stamp ? PageWritten : s_handedOut[page] != 0 ? PageHandedOut : (byte)0;
                }

                foreach (AddressSpace space in spaces)
                {
                    byte* table = space.Base - TableBytes;
                    bool previous = first > 0 && table[first - 1] != 0;
                    for (int p = 0; p < count; p++)
                    {
                        bool marked = table[first + (uint)p] != 0;
                        if (marked || previous)
                        {
                            flags[p] = PageWritten;
                        }

                        previous = marked;
                    }
                }

                foreach ((uint mirror, uint source, uint pages) in mirrors)
                {
                    FlagPages(flags, first, mirror, pages);
                    FlagPages(flags, first, source, pages);
                }
            }

            return s_epoch;
        }
    }

    private static void FlagPages(Span<byte> flags, uint first, uint blockFirst, uint blockPages)
    {
        long from = Math.Max(first, blockFirst);
        long to = Math.Min((long)first + flags.Length, (long)blockFirst + blockPages);
        if (from < to)
        {
            flags.Slice((int)(from - first), (int)(to - from)).Fill(PageWritten);
        }
    }
}
