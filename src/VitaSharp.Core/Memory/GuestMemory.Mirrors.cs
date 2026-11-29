namespace VitaSharp.Core.Memory;

/// <summary>
/// Mirror blocks: one memory at two guest addresses, as the Vita's ksceKernelAllocMemBlock makes them when its option
/// names a mirror source (attr 0x40, the source block at +0x20): the new block gets its own virtual range over the
/// source's physical pages (SceCompat 3.74 maps its "SceCompatCached" CDRAM a second time as "SceCompatUncached" and
/// "SceCompatCdram"). Here the source is a block of the shared memories (CDRAM, kernel memory) and the mirror is a
/// second host view of the same pages of that memory, mapped in the alias window [<see cref="MirrorStart"/>,
/// <see cref="MirrorEnd"/>) of every address space: a store through one address is the same byte at the other.
/// Windows keeps the window a placeholder and replaces pieces of it with views; Linux, Android and macOS map the memory
/// file over it. Views start at 64 KB boundaries (Windows' granularity), so a mirror keeps its source's offset inside
/// 64 KB. Without per-process spaces (no shared memory on the host) there is nothing to map twice: no mirror.
/// <para>
/// A page's mapping can also be taken away while its block stays allocated (<see cref="UnmapPages"/>,
/// ksceKernelUnmapMemBlock): its mapping-table byte goes to 0, so an access raises a data abort as on the console
/// (<see cref="Cpu.DataAborts"/>), and with host faults armed the pages are inaccessible on the host too.
/// </para>
/// </summary>
public sealed unsafe partial class GuestMemory
{
    /// <summary>The alias window mirrors are mapped in (between the kernel memory and CDRAM; nothing else uses it).</summary>
    public const uint MirrorStart = 0x5000_0000, MirrorEnd = 0x6000_0000;

    /// <summary>The window's halves: user mirrors below, kernel mirrors from here (on the Vita they come from the user
    /// and the kernel virtual spaces, each allocated in its own order: SceCompat's three uncached blocks follow each
    /// other, and so do its three kernel views, although it allocates them alternately).</summary>
    public const uint MirrorKernelStart = 0x5800_0000;

    /// <summary>The host's view granularity (Windows' allocation granularity; a multiple of every host page).</summary>
    private const uint AliasGranule = 0x10000;

    /// <summary>A mapped mirror: its block's range, the source's address and the 64 KB aligned window piece the views
    /// cover (<paramref name="ViewStart"/> in the window, <paramref name="ViewSize"/> bytes, over the source memory at
    /// <paramref name="ViewOffset"/>).</summary>
    private sealed record MirrorView(uint Address, uint Size, uint Source, uint ViewStart, uint ViewSize, nint Memory, ulong ViewOffset);

    private readonly SortedList<uint, uint> _freeMirrorUser = new() { { MirrorStart, MirrorKernelStart - MirrorStart } };
    private readonly SortedList<uint, uint> _freeMirrorKernel = new() { { MirrorKernelStart, MirrorEnd - MirrorKernelStart } };

    /// <summary>The free list of the window half holding <paramref name="addr"/>.</summary>
    private SortedList<uint, uint> FreeMirrorAt(uint addr) => addr < MirrorKernelStart ? _freeMirrorUser : _freeMirrorKernel;
    private readonly Dictionary<uint, MirrorView> _mirrors = new();

    // the mirrored page pairs for the dirty-page sweep (mirror page, source page, count), rebuilt when mirrors change
    private (uint Mirror, uint Source, uint Pages)[] _mirrorPages = [];

    /// <summary>The mirrors' page pairs (<see cref="DirtyPages.Sweep"/> gives a write through either page to both).</summary>
    internal ReadOnlySpan<(uint Mirror, uint Source, uint Pages)> MirrorPages => Volatile.Read(ref _mirrorPages);

    /// <summary>
    /// A mirror of [<paramref name="source"/>, + <paramref name="size"/>) (inside a CDRAM or kernel block): a new block
    /// named <paramref name="name"/> in the alias window over the same memory, in every address space, at an address
    /// whose alignment is at least <paramref name="align"/> (and the source's offset inside 64 KB). 0 when the range is
    /// not shared memory, the host maps no second view, or the window is full.
    /// </summary>
    public uint AllocMirror(uint source, uint size, string name, uint align = PageSize, bool kernel = false)
    {
        lock (_lock)
        {
            return MapNewMirror(source, size, name, Kernel.ProcessScope.CurrentPid, 0, align, kernel);
        }
    }

    /// <summary>A mirror at <paramref name="at"/> (its start; 0: the first free place aligned to
    /// <paramref name="align"/>) of [<paramref name="source"/>, + <paramref name="size"/>), owned by
    /// <paramref name="owner"/>; 0 when it cannot be made. Called under the lock.</summary>
    private uint MapNewMirror(uint source, uint size, string name, int owner, uint at, uint align, bool kernel)
    {
        size = AlignUp(Math.Max(size, 1), PageSize);
        if (!SeparateSpaces || (source & (PageSize - 1)) != 0)
        {
            return 0;
        }

        if (SharedBlockHolding(source, size) is not { Region: MemoryRegion.Cdram or MemoryRegion.Kernel })
        {
            return 0;
        }

        uint lead = source & (AliasGranule - 1);
        uint viewSize = AlignUp(lead + size, AliasGranule);
        uint viewAlign = Math.Max(AlignUp(Math.Max(align, PageSize), AliasGranule), AliasGranule);
        if (at != 0 && (at & (AliasGranule - 1)) != lead)
        {
            return 0;
        }

        uint viewStart = 0, freeStart = 0, freeLength = 0;
        SortedList<uint, uint> free = at != 0 ? FreeMirrorAt(at) : kernel ? _freeMirrorKernel : _freeMirrorUser;
        for (int i = 0; i < free.Count; i++)
        {
            uint start = free.Keys[i], length = free.Values[i];
            uint aligned = at != 0 ? at - lead : AlignUp(start, viewAlign);
            if (aligned >= start && aligned - start + (ulong)viewSize <= length)
            {
                Carve(free, start, length, aligned, viewSize);
                viewStart = aligned;
                freeStart = start;
                freeLength = length;
                break;
            }
        }

        if (viewStart == 0)
        {
            return 0;
        }

        nint memory = SharedMemoryAt(source, out ulong offset);
        var mirror = new MirrorView(viewStart + lead, size, source, viewStart, viewSize, memory, offset - lead);
        foreach (AddressSpace space in _spaces)
        {
            if (space.HasSharedViews && !MapIntoFreeRange(space, mirror, freeStart, freeStart + freeLength))
            {
                Util.Log.Warn($"Guest memory: mirror 0x{mirror.Address:X8} of 0x{source:X8} could not be mapped in {space}");
                return 0;
            }
        }

        _mirrors[mirror.Address] = mirror;
        ProtectShared(freeStart, freeLength, accessible: false); // the free parts' new backing, with host faults
        ProtectShared(mirror.Address, size, accessible: true);
        SetMapped(_sharedMapped, mirror.Address, size, true);
        SetMapped(_sharedUsed, mirror.Address, size, true);
        MarkPages(null, mirror.Address, size, PageMapped);
        DirtyPages.MarkRange(Primary.Base, mirror.Address, size);
        _shared[mirror.Address] = new Block(mirror.Address, size, name, MemoryRegion.Mirror, owner);
        CommittedBytes += size;
        RebuildMirrorPages();
        return mirror.Address;
    }

    /// <summary>The source address of the mirror block at <paramref name="addr"/> (its start), 0 when it is none.</summary>
    public uint MirrorSourceOf(uint addr)
    {
        lock (_lock)
        {
            return _mirrors.TryGetValue(addr, out MirrorView? mirror) ? mirror.Source : 0;
        }
    }

    /// <summary>
    /// The pages of [<paramref name="addr"/>, + <paramref name="size"/>) are no longer mapped although their block stays
    /// allocated (ksceKernelUnmapMemBlock): an access is a data abort (<see cref="Cpu.DataAborts"/>); with host faults
    /// armed the pages are inaccessible on the host too. A mirror over them keeps its own mapping.
    /// </summary>
    public void UnmapPages(uint addr, uint size)
    {
        uint start = addr & ~(PageSize - 1);
        uint length = AlignUp(addr + size, PageSize) - start;
        lock (_lock)
        {
            if (InSharedRegion(start))
            {
                _unmappedShared[start] = length;
                SetMapped(_sharedMapped, start, length, false);
                MarkPages(null, start, length, 0);
                if (SeparateSpaces)
                {
                    ProtectShared(start, length, accessible: false);
                }

                return;
            }

            AddressSpace space = CurrentOf(this);
            SetMapped(space._mappedPages, start, length, false);
            MarkPages(space, start, length, 0);
            if (space._hostFaults)
            {
                HostVirtualMemory.ProtectCommitted(space.Base + start, length, accessible: false);
            }
        }
    }

    /// <summary>True when the page of <paramref name="addr"/> is mapped in the calling thread's space (its mapping-table
    /// byte: a block maps it, or a data abort nobody handled let it through).</summary>
    public static bool IsPageMapped(uint addr) => MappedTable(Base)[addr >> 12] != 0;

    /// <summary>
    /// Where an unmapped address is, for the data abort log lines (and so the F8 capture's log): " in block '<name>'" when
    /// a block holds it (ksceKernelUnmapMemBlock took its pages out of the map, or a mirror whose source went), " in a free
    /// range of the alias window" in the mirrors' window where no mirror is, else "". Not on a hot path (data aborts only).
    /// </summary>
    public static string DescribeUnmapped(uint addr)
    {
        if (Instance is not { } memory)
        {
            return "";
        }

        if (memory.FindBlock(addr) is { } block)
        {
            return $" in block '{block.Name}' (0x{block.Address:X8} size 0x{block.Size:X})";
        }

        return addr >= MirrorStart && addr < MirrorEnd ? " in a free range of the alias window" : "";
    }

    /// <summary>The CDRAM or kernel block holding the whole range, or null. Called under the lock.</summary>
    private Block? SharedBlockHolding(uint addr, uint size)
    {
        foreach (Block block in _shared.Values)
        {
            if (addr >= block.Address && (ulong)addr + size <= (ulong)block.Address + block.Size)
            {
                return block;
            }
        }

        return null;
    }

    /// <summary>Maps the first <paramref name="size"/> bytes of the window placeholder [<paramref name="at"/>,
    /// <paramref name="placeholderEnd"/>) of <paramref name="space"/>: <paramref name="mirror"/>'s view, or with null the
    /// window's backing (what a free range is). Called under the lock.</summary>
    private bool MapPiece(AddressSpace space, uint at, uint size, uint placeholderEnd, MirrorView? mirror)
    {
        return HostVirtualMemory.MapAliasPiece(space.Base + at, size, placeholderEnd - at, mirror?.Memory ?? 0, mirror?.ViewOffset ?? 0,
            _aliasBacking, at - MirrorStart);
    }

    /// <summary>Maps <paramref name="mirror"/> inside the free window range [<paramref name="freeStart"/>,
    /// <paramref name="freeEnd"/>) of <paramref name="space"/>: the range's backing goes and the parts before and after
    /// the mirror get theirs again, so every byte of the window stays mapped on the host. Called under the lock.</summary>
    private bool MapIntoFreeRange(AddressSpace space, MirrorView mirror, uint freeStart, uint freeEnd)
    {
        HostVirtualMemory.UnmapAliasPiece(space.Base + freeStart);
        uint viewEnd = mirror.ViewStart + mirror.ViewSize;
        bool mapped = mirror.ViewStart == freeStart || MapPiece(space, freeStart, mirror.ViewStart - freeStart, freeEnd, null);
        mapped &= MapPiece(space, mirror.ViewStart, mirror.ViewSize, freeEnd, mirror);
        mapped &= viewEnd == freeEnd || MapPiece(space, viewEnd, freeEnd - viewEnd, freeEnd, null);
        return mapped;
    }

    /// <summary>
    /// A window range no mirror uses any more becomes free again, joined with its free neighbours: in every space the
    /// mirror's view and the neighbours' backing go, the placeholders join (Windows) and one backing view covers the
    /// joined range. Called under the lock.
    /// </summary>
    private void ReleaseWindowRange(uint start, uint size)
    {
        SortedList<uint, uint> free = FreeMirrorAt(start);
        uint joinedStart = start, joinedEnd = start + size;
        bool left = false, right = false;
        for (int i = 0; i < free.Count; i++)
        {
            uint freeStart = free.Keys[i], freeEnd = freeStart + free.Values[i];
            if (freeEnd == start)
            {
                joinedStart = freeStart;
                left = true;
            }
            else if (freeStart == start + size)
            {
                joinedEnd = freeEnd;
                right = true;
            }
        }

        foreach (AddressSpace space in _spaces)
        {
            if (!space.HasSharedViews)
            {
                continue;
            }

            HostVirtualMemory.UnmapAliasPiece(space.Base + start);
            if (left)
            {
                HostVirtualMemory.UnmapAliasPiece(space.Base + joinedStart);
            }

            if (right)
            {
                HostVirtualMemory.UnmapAliasPiece(space.Base + start + size);
            }

            HostVirtualMemory.CoalesceAliasWindow(space.Base + joinedStart, joinedEnd - joinedStart);
            if (!MapPiece(space, joinedStart, joinedEnd - joinedStart, joinedEnd, null))
            {
                Util.Log.Warn($"Guest memory: the alias window 0x{joinedStart:X8}..0x{joinedEnd:X8} could not be backed in {space}");
            }
        }

        AddFree(free, start, size);

        // the backing's pages are read/write: with host faults they must fault like the rest of the free window
        ProtectShared(joinedStart, joinedEnd - joinedStart, accessible: false);
    }

    /// <summary>A new space's window (two placeholders, one per half): every mirror's view, and the backing of the free
    /// ranges between them, as in the other spaces. Called under the lock.</summary>
    private void MapWindowInto(AddressSpace space)
    {
        foreach ((uint halfStart, uint halfEnd) in (ReadOnlySpan<(uint, uint)>)[(MirrorStart, MirrorKernelStart), (MirrorKernelStart, MirrorEnd)])
        {
            uint at = halfStart;
            bool mapped = true;
            foreach (MirrorView mirror in _mirrors.Values.OrderBy(m => m.ViewStart))
            {
                if (mirror.ViewStart < halfStart || mirror.ViewStart >= halfEnd)
                {
                    continue;
                }

                mapped &= mirror.ViewStart == at || MapPiece(space, at, mirror.ViewStart - at, halfEnd, null);
                mapped &= MapPiece(space, mirror.ViewStart, mirror.ViewSize, halfEnd, mirror);
                at = mirror.ViewStart + mirror.ViewSize;
            }

            mapped &= at == halfEnd || MapPiece(space, at, halfEnd - at, halfEnd, null);
            if (!mapped)
            {
                Util.Log.Warn($"Guest memory: the alias window could not be mapped in {space}");
            }
        }
    }

    /// <summary>Frees a mirror block: its views go, its window range is free again. Called under the lock.</summary>
    private void FreeMirror(Block block)
    {
        if (!_shared.Remove(block.Address))
        {
            return;
        }

        CommittedBytes -= block.Size;
        ForgetUnmapped(block.Address, block.Size);
        SetMapped(_sharedMapped, block.Address, block.Size, false);
        MarkPages(null, block.Address, block.Size, 0);
        DirtyPages.MarkRange(Primary.Base, block.Address, block.Size);
        if (!_mirrors.Remove(block.Address, out MirrorView? mirror))
        {
            return;
        }

        RebuildMirrorPages();
        ReleaseWindowRange(mirror.ViewStart, mirror.ViewSize);
    }

    /// <summary>The source block at [<paramref name="addr"/>, + <paramref name="size"/>) is being freed: the mirrors over
    /// it are unmapped (the firmware's "Force sceKernelUnmapMemBlock" of each mirror when the source goes): their pages
    /// abort; the blocks, and their host views, stay until freed (a placeholder in the window would fault on the host
    /// instead of reading zeros for an access no data abort guard checks). Called under the lock.</summary>
    private void UnmapMirrorsOver(uint addr, uint size)
    {
        if (_mirrors.Count == 0)
        {
            return;
        }

        ulong end = (ulong)addr + size;
        foreach (MirrorView mirror in _mirrors.Values.ToArray())
        {
            if (mirror.Source < end && (ulong)mirror.Source + mirror.Size > addr)
            {
                SetMapped(_sharedMapped, mirror.Address, mirror.Size, false);
                MarkPages(null, mirror.Address, mirror.Size, 0);
                ProtectShared(mirror.Address, mirror.Size, accessible: false);
            }
        }
    }

    /// <summary>Removes every mirror's view and joins the window again (the memory is being released).</summary>
    private void UnmapAllMirrors()
    {
        foreach (AddressSpace space in _spaces)
        {
            if (space.HasSharedViews)
            {
                foreach (MirrorView mirror in _mirrors.Values)
                {
                    HostVirtualMemory.UnmapAliasPiece(space.Base + mirror.ViewStart);
                }

                foreach (uint freeStart in _freeMirrorUser.Keys.Concat(_freeMirrorKernel.Keys))
                {
                    HostVirtualMemory.UnmapAliasPiece(space.Base + freeStart);
                }

                HostVirtualMemory.CoalesceAliasWindow(space.Base + MirrorStart, MirrorKernelStart - MirrorStart);
                HostVirtualMemory.CoalesceAliasWindow(space.Base + MirrorKernelStart, MirrorEnd - MirrorKernelStart);
            }
        }

        _mirrors.Clear();
    }

    // shared ranges whose pages ksceKernelUnmapMemBlock took out of the map (start -> size), for save states
    private readonly Dictionary<uint, uint> _unmappedShared = new();

    /// <summary>Forgets the unmapped ranges inside a freed shared block. Called under the lock.</summary>
    private void ForgetUnmapped(uint addr, uint size)
    {
        if (_unmappedShared.Count == 0)
        {
            return;
        }

        foreach (uint start in _unmappedShared.Keys.ToArray())
        {
            if (start >= addr && start - addr < size)
            {
                _unmappedShared.Remove(start);
            }
        }
    }

    /// <summary>Save states: the mirrors (address, size, source, name, owner, mapped) and the unmapped shared ranges. A
    /// mirror's memory is its source's, saved with it; this is only where it is mapped.</summary>
    internal void WriteMirrors(SaveState.SnapshotWriter w)
    {
        lock (_lock)
        {
            w.Write(_mirrors.Count);
            foreach (MirrorView mirror in _mirrors.Values)
            {
                Block block = _shared[mirror.Address];
                w.Write(mirror.Address);
                w.Write(mirror.Size);
                w.Write(mirror.Source);
                w.Write(block.Name);
                w.Write(block.Owner);
                w.Write(MappedTable(Primary.Base)[mirror.Address >> 12] != 0);
            }

            w.Write(_unmappedShared.Count);
            foreach ((uint start, uint size) in _unmappedShared)
            {
                w.Write(start);
                w.Write(size);
            }
        }
    }

    /// <summary>
    /// Makes the mirrors and unmapped shared ranges those <see cref="WriteMirrors"/> wrote, after the block table was
    /// restored (<see cref="RestoreBlocks(List{Block})"/>): mirrors the state does not have go, the missing ones are
    /// mapped again at their addresses over their sources, and the saved ranges are unmapped again.
    /// </summary>
    internal void RestoreMirrors(SaveState.SnapshotReader r)
    {
        int count = r.ReadInt32();
        var saved = new List<(uint Address, uint Size, uint Source, string Name, int Owner, bool Mapped)>(count);
        for (int i = 0; i < count; i++)
        {
            saved.Add((r.ReadUInt32(), r.ReadUInt32(), r.ReadUInt32(), r.ReadStringNotNull(), r.ReadInt32(), r.ReadBool()));
        }

        int ranges = r.ReadInt32();
        var unmapped = new List<(uint Start, uint Size)>(ranges);
        for (int i = 0; i < ranges; i++)
        {
            unmapped.Add((r.ReadUInt32(), r.ReadUInt32()));
        }

        lock (_lock)
        {
            foreach (MirrorView mirror in _mirrors.Values.ToArray())
            {
                if (!saved.Exists(s => s.Address == mirror.Address && s.Size == mirror.Size && s.Source == mirror.Source))
                {
                    FreeMirror(_shared[mirror.Address]);
                }
            }

            foreach ((uint address, uint size, uint source, string name, int owner, bool mapped) in saved)
            {
                if (!_mirrors.ContainsKey(address) && MapNewMirror(source, size, name, owner, address, PageSize, kernel: false) != address)
                {
                    throw new SaveState.SnapshotException($"mirror block 0x{address:X8} of 0x{source:X8} cannot be mapped again");
                }

                if (!mapped)
                {
                    SetMapped(_sharedMapped, address, size, false);
                    MarkPages(null, address, size, 0);
                    ProtectShared(address, size, accessible: false);
                }
            }
        }

        foreach ((uint start, uint size) in unmapped)
        {
            UnmapPages(start, size);
        }
    }

    private void RebuildMirrorPages()
    {
        var pages = new List<(uint, uint, uint)>(_mirrors.Count);
        foreach (MirrorView mirror in _mirrors.Values)
        {
            pages.Add((mirror.Address >> 12, mirror.Source >> 12, mirror.Size >> 12));
        }

        Volatile.Write(ref _mirrorPages, pages.ToArray());
    }
}
