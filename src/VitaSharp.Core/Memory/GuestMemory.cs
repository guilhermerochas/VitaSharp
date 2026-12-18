using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Memory;

public enum MemoryRegion
{
    /// <summary>Main LPDDR2 user memory (eboot, heaps, stacks, user memblocks): private to the process's address space.</summary>
    User,
    /// <summary>CDRAM (video memory) memblocks: shared by every address space.</summary>
    Cdram,
    /// <summary>Emulator-internal allocations (HLE trampolines, kernel objects visible to the guest): shared by every
    /// address space.</summary>
    Kernel,
    /// <summary>A fixed range outside the three allocator regions (<see cref="GuestMemory.MapFixed"/>: tests and tools).</summary>
    Fixed,
    /// <summary>A mirror block (<see cref="GuestMemory.AllocMirror"/>): a second view of a CDRAM or kernel block's
    /// memory in the alias window, shared by every address space.</summary>
    Mirror,
}

/// <summary>
/// Guest memory of the emulated system: the allocator of the three regions (user, CDRAM, kernel) and the address spaces of
/// the processes (<see cref="AddressSpace"/>), each mapping the 32-bit guest address space 1:1 onto a host reservation
/// (fastmem: host pointer = space base + guest address). Pages are committed on allocation and, on Windows, lazily on
/// first touch through a native vectored exception handler.
/// <para>
/// The CDRAM and kernel regions are shared: one host memory mapped into every space, one allocator. User memory is
/// private: a block exists only in the space of the process that allocated it. Relocatable allocations still take
/// ranges no space uses (so a guest address names the same data for the GPU's caches whichever process submitted it);
/// only executables linked at fixed addresses (<see cref="TryAllocAt"/> with exclusive = false) share addresses with
/// other processes' blocks, in their own space.
/// </para>
/// The static accessors read and write the current host thread's space (<see cref="AddressSpace.Current"/>).
/// </summary>
public sealed unsafe partial class GuestMemory : IDisposable
{
    public const uint PageSize = 0x1000;
    internal const ulong ReserveSize = 0x1_0000_0000 + LowAliasBytes; // 4 GiB + the slack above the top

    /// <summary>
    /// Size of the slack above guest address 0xFFFFFFFF, which is a second view of the space's first guest bytes: an access
    /// that runs past the top (a 16-byte NEON load at 0xFFFFFFF8, a word at 0xFFFFFFFE, or a base + offset access of the
    /// ARM64 backend's shared pointer, <see cref="Cpu.Native.Arm64Emitter.A64Opt.BaseOffset"/>) reads and writes guest
    /// addresses 0, 1, ... as the console's 32-bit address wrap does, with no check per access. 64 KiB: the Windows
    /// allocation granularity and a multiple of every host page size (4 and 16 KB). Spaces without views (one shared
    /// space) have plain slack instead (<see cref="TopWraps"/> false).
    /// </summary>
    internal const ulong LowAliasBytes = 0x1_0000;

    /// <summary>Every address space maps its slack above 4 GiB as a view of its first <see cref="LowAliasBytes"/>, so an
    /// access past the top wraps to guest address 0 (false until a space exists, and once one has no views).</summary>
    public static bool TopWraps { get; private set; }
    /// <summary>
    /// The page dirty table (<see cref="DirtyPages"/>) sits right below guest address 0, inside the same reservation,
    /// so native code reaches it from the guest base register with a 32-bit displacement.
    /// </summary>
    private const ulong DirtyTableBytes = DirtyPages.TableBytes;

    /// <summary>
    /// The page mapping table (<see cref="Cpu.DataAborts"/>): one byte per 4 KB guest page right below the dirty table,
    /// nonzero while the page can be accessed (it belongs to a block, or a data abort no handler took was let through).
    /// Generated code reaches it from the guest base register like the dirty table.
    /// </summary>
    internal const ulong MappedTableBytes = DirtyPages.Pages;

    /// <summary>Offset of the mapping table below guest address 0.</summary>
    internal const ulong MappedTableOffset = DirtyTableBytes + MappedTableBytes;

    /// <summary>Mapping table values: a page of a block; a page a data abort nobody handled let through (it reads zeros,
    /// as without handlers).</summary>
    internal const byte PageMapped = 1, PageTolerated = 2;

    // the current thread's space base (null = the first process's): read by every static accessor
    [SuppressMessage("Style", "IDE1006", Justification = "[ThreadStatic]: t_camelCase; .editorconfig cannot select the attribute")]
    [ThreadStatic] internal static byte* t_base;
    private static byte* s_primaryBase;

    /// <summary>The first space's base while no host thread works in another space (<see cref="ThreadSpaces"/>), else
    /// null: then each thread looks its own up.</summary>
    internal static byte* s_everyThreadsBase;

    /// <summary>Host address of guest address 0 in the calling thread's address space.</summary>
    public static byte* Base
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            byte* everyThreads = s_everyThreadsBase;
            if (everyThreads != null)
            {
                return everyThreads; // a game run directly: no thread-static lookup
            }

            byte* b = t_base;
            return b != null ? b : s_primaryBase;
        }
    }

    /// <summary>The first process's address space (also the only one when <see cref="SeparateSpaces"/> is false).</summary>
    public AddressSpace Primary { get; }

    /// <summary>True when every process gets its own address space (<see cref="CreateSpace"/>); false when the host cannot
    /// map shared memory twice or VITASHARP_SHARED_ADDRESS_SPACE=1: then all processes share <see cref="Primary"/>.</summary>
    public bool SeparateSpaces { get; }

    private readonly object _lock = new();
    private readonly nint _kernelMemory, _cdramMemory;

    // Windows: the alias window's backing where no mirror is (a SEC_RESERVE section as large as the window), see
    // HostVirtualMemory.MapAliasPiece; 0 elsewhere (fresh anonymous pages back it)
    private readonly nint _aliasBacking;
    private readonly Dictionary<uint, Block> _shared = new();   // CDRAM and kernel blocks (in every space)
    private readonly SortedList<uint, uint> _freeUser = new();   // start -> size: ranges no space uses
    private readonly SortedList<uint, uint> _freeCdram = new();
    private readonly SortedList<uint, uint> _freeKernel = new();
    private readonly List<AddressSpace> _spaces = new();
    private readonly Stack<AddressSpace> _idle = new();
    private AddressSpace[] _spaceSnapshot = [];
    private readonly ulong[] _sharedMapped = new ulong[(1 << 20) / 64];
    // One bit per 4 KB page of the shared regions: set once a block was ever there (its pages may hold old data), for
    // hosts that cannot zero shared memory without touching it (see Commit)
    private readonly ulong[] _sharedUsed = new ulong[(1 << 20) / 64];

    /// <summary>An allocated range; <paramref name="Owner"/> is the process that allocated it (0 = the system),
    /// <paramref name="Space"/> the address space of a private block (null: CDRAM and kernel blocks are in all).</summary>
    public sealed record Block(uint Address, uint Size, string Name, MemoryRegion Region, int Owner = 0, AddressSpace? Space = null);

    /// <summary>The system's guest memory (debug tools).</summary>
    public static GuestMemory? Instance { get; private set; }

    public const uint UserStart = 0x8100_0000, UserEnd = 0xE000_0000;
    public const uint CdramStart = 0x6000_0000, CdramEnd = 0x7000_0000;
    public const uint KernelStart = 0x4000_0000, KernelEnd = 0x5000_0000;

    public long CommittedBytes { get; private set; }

    /// <param name="separateSpaces">Per-process address spaces; null = unless VITASHARP_SHARED_ADDRESS_SPACE=1.</param>
    public GuestMemory(bool? separateSpaces = null)
    {
        if (s_primaryBase != null)
        {
            throw new InvalidOperationException("Only one guest memory per process");
        }

        Gpu.GeometrySnapshot.InitPageCopies();
        bool separate = separateSpaces ?? Environment.GetEnvironmentVariable(EnvVars.SharedAddressSpace) != "1";
        if (separate)
        {
            _kernelMemory = HostVirtualMemory.CreateSharedMemory(KernelEnd - KernelStart, "kernel");
            _cdramMemory = HostVirtualMemory.CreateSharedMemory(CdramEnd - CdramStart, "cdram");
            if (OperatingSystem.IsWindows())
            {
                _aliasBacking = HostVirtualMemory.CreateSharedMemory(MirrorEnd - MirrorStart, "alias");
            }

            separate = _kernelMemory != 0 && _cdramMemory != 0 && (_aliasBacking != 0 || !OperatingSystem.IsWindows());
        }
        AddressSpace? primary = separate ? NewSpace(true) : null;
        if (primary == null)
        {
            separate = false;
            primary = NewSpace(false)!;
        }
        SeparateSpaces = separate;
        Primary = primary;
        Primary.Label = "first process";
        s_primaryBase = Primary.Base;
        ThreadSpaces.Begin(s_primaryBase);
        Instance = this;
        _freeUser.Add(UserStart, UserEnd - UserStart);
        _freeCdram.Add(CdramStart, CdramEnd - CdramStart);
        _freeKernel.Add(KernelStart, KernelEnd - KernelStart);
        if (!separate && separateSpaces != false && Environment.GetEnvironmentVariable(EnvVars.SharedAddressSpace) != "1")
        {
            Log.Info("Guest memory: the host cannot map shared memory twice; all processes share one address space");
        }
    }

    /// <summary>Reserves a new space; with <paramref name="views"/> the shared regions are views of the system's memory.
    /// Null when that mapping fails.</summary>
    private AddressSpace? NewSpace(bool views)
    {
        nuint total = unchecked((nuint)(ReserveSize + MappedTableOffset));
        nint lowMemory = 0;
        byte* reservation;
        bool lazy;
        (nint, nuint, bool)[] parts;
        if (views)
        {
            // the space's own first 64 KiB, mapped at guest address 0 and again in the slack above 4 GiB
            lowMemory = HostVirtualMemory.CreateSharedMemory(LowAliasBytes, "low");
            if (lowMemory == 0)
            {
                return null;
            }

            ReadOnlySpan<HostVirtualMemory.View> v =
            [
                new((nuint)MappedTableOffset, (nuint)LowAliasBytes, lowMemory),
                new((nuint)(MappedTableOffset + KernelStart), KernelEnd - KernelStart, _kernelMemory),
                new((nuint)(MappedTableOffset + MirrorStart), MirrorKernelStart - MirrorStart, 0),
                new((nuint)(MappedTableOffset + MirrorKernelStart), MirrorEnd - MirrorKernelStart, 0),
                new((nuint)(MappedTableOffset + CdramStart), CdramEnd - CdramStart, _cdramMemory),
                new(unchecked((nuint)(MappedTableOffset + 0x1_0000_0000)), (nuint)LowAliasBytes, lowMemory),
            ];
            reservation = HostVirtualMemory.ReserveWithViews(total, v, out lazy, out parts);
            if (reservation == null)
            {
                HostVirtualMemory.ReleaseSharedMemory(lowMemory);
                return null;
            }
        }
        else
        {
            reservation = HostVirtualMemory.Reserve(total, out lazy);
            parts = [((nint)reservation, total, false)];
        }
        HostVirtualMemory.Commit(reservation, (nuint)MappedTableOffset);
        byte* @base = reservation + MappedTableOffset;
        if (!lazy)
        {
            HostVirtualMemory.InstallLazyCommitHandler(@base, ReserveSize);
            Cpu.Native.HostFaultAborts.KeepInFront(); // data abort faults are seen before this space's lazy commit
        }

        var space = new AddressSpace(@base, parts, views) { _lowMemory = lowMemory };
        TopWraps = lowMemory != 0 && (_spaces.Count == 0 || TopWraps);
        Cpu.Native.HostFaultAborts.AddWindow(@base); // the host fault handler checks this window (Linux, Android)
        CopySharedMapping(space);
        if (views)
        {
            MapWindowInto(space);
        }

        _spaces.Add(space);
        _spaceSnapshot = _spaces.ToArray();
        return space;
    }

    /// <summary>
    /// An address space for a new process: a fresh one (or one a process that ended left), with the shared regions
    /// mapped. Without <see cref="SeparateSpaces"/> it is <see cref="Primary"/>.
    /// </summary>
    public AddressSpace CreateSpace(string label)
    {
        if (!SeparateSpaces)
        {
            return Primary;
        }

        lock (_lock)
        {
            if (_idle.TryPop(out AddressSpace? addressSpace))
            {
                addressSpace.Renew();
                ClearLowPages(addressSpace);
            }
            else
            {
                addressSpace = NewSpace(true) ?? throw new OutOfMemoryException("cannot reserve another guest address space");
            }

            ThreadSpaces.SpaceCreated();
            addressSpace.Label = label;
            Log.Info($"Guest memory: {addressSpace} created");
            return addressSpace;
        }
    }

    /// <summary>A reused space's first <see cref="LowAliasBytes"/> (no block holds them; a stray access of the last process
    /// may have written them) read zero again, as a fresh space's do.</summary>
    private static void ClearLowPages(AddressSpace space)
    {
        if (space._lowMemory == 0)
        {
            return;
        }

        bool armed = space._hostFaults;
        if (armed)
        {
            SetLowAccess(space, accessible: true);
        }

        if (!HostVirtualMemory.ZeroSharedPages(space._lowMemory, 0, space.Base, (nuint)LowAliasBytes))
        {
            new Span<byte>(space.Base, (int)LowAliasBytes).Clear();
        }

        if (armed)
        {
            SetLowAccess(space, accessible: false);
        }
    }

    /// <summary>The low view's pages no block maps (all of them), at guest address 0 and in the slack above 4 GiB.</summary>
    private static void SetLowAccess(AddressSpace space, bool accessible)
    {
        byte* table = MappedTable(space.Base);
        for (uint page = 0; page < LowAliasBytes / PageSize; page++)
        {
            if (accessible || table[page] == 0)
            {
                HostVirtualMemory.ProtectCommitted(space.Base + (ulong)page * PageSize, PageSize, accessible);
                HostVirtualMemory.ProtectCommitted(space.Base + 0x1_0000_0000 + (ulong)page * PageSize, PageSize, accessible);
            }
        }
    }

    /// <summary>The process using <paramref name="space"/> ended and its blocks were freed: the space is kept for the next
    /// process (reservations are never handed back while the system runs: a straggling host thread may still touch it).</summary>
    public void ReleaseSpace(AddressSpace space)
    {
        if (ReferenceEquals(space, Primary) || !SeparateSpaces)
        {
            return;
        }

        lock (_lock)
        {
            if (space._blocks.Count > 0)
            {
                Log.Warn($"Guest memory: {space} still has {space._blocks.Count} blocks; it is not reused");
                return;
            }
            space.Label = "";
            if (!_idle.Contains(space))
            {
                _idle.Push(space);
            }
        }
    }

    /// <summary>Every address space (the dirty-page sweep, fault reports).</summary>
    public ReadOnlySpan<AddressSpace> Spaces => Volatile.Read(ref _spaceSnapshot);

    /// <summary>The space a host address belongs to, or null.</summary>
    public AddressSpace? SpaceOfHost(ulong hostAddress)
    {
        foreach (AddressSpace addressSpace in Spaces)
        {
            if (addressSpace.ContainsHost(hostAddress))
            {
                return addressSpace;
            }
        }

        return null;
    }

    private static AddressSpace CurrentOf(GuestMemory guestMemory) => AddressSpace.Current ?? guestMemory.Primary;

    // ---------------- raw access (the calling thread's space)

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte* Ptr(uint addr) => Base + addr;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T Read<T>(uint addr) where T : unmanaged => Unsafe.ReadUnaligned<T>(Base + addr);

    /// <summary>A read through <paramref name="memory"/>, the <see cref="Base"/> its caller took once: code that reads
    /// many words in a row looks the thread's space up one time (a thread-static lookup once a second space exists).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static T ReadAt<T>(byte* memory, uint addr) where T : unmanaged => Unsafe.ReadUnaligned<T>(memory + addr);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Write<T>(uint addr, T value) where T : unmanaged
    {
        byte* b = Base;
        Unsafe.WriteUnaligned(b + addr, value);
        DirtyPages.Mark(b, addr); // after the store (see DirtyPages); a store crossing into the next page is covered by the sweep
    }

    /// <summary>Writable reference: the pages are marked written (callers may store through it).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ref T Ref<T>(uint addr) where T : unmanaged
    {
        DirtyPages.MarkHandedOut(addr, (uint)sizeof(T));
        return ref Unsafe.AsRef<T>(Base + addr);
    }

    public static uint R32(uint a) => Read<uint>(a);
    public static void W32(uint a, uint v) => Write(a, v);

    /// <summary>
    /// Writable view of guest memory. The range is marked written (conservatively: the caller may store through the
    /// span), so code that only reads must use <see cref="ReadSpan(uint, int)"/>.
    /// </summary>
    public static Span<byte> Span(uint addr, int length)
    {
        DirtyPages.MarkHandedOut(addr, (uint)length);
        return new(Base + addr, length);
    }

    /// <inheritdoc cref="Span(uint, int)"/>
    public static Span<T> Span<T>(uint addr, int count) where T : unmanaged
    {
        DirtyPages.MarkHandedOut(addr, (uint)((long)count * sizeof(T)));
        return new(Base + addr, count);
    }

    /// <summary>Read-only view of guest memory (the pages are not marked written).</summary>
    /// <remarks>On the GPU worker, a draw kicked while the worker was held reads the ranges of its
    /// <see cref="Gpu.GeometrySnapshot"/> from that copy (one flag check when no snapshot is alive).</remarks>
    public static ReadOnlySpan<byte> ReadSpan(uint addr, int length)
    {
        if (Gpu.GeometrySnapshot.AnyAlive && Gpu.GeometrySnapshot.Current is { } snapshot && snapshot.TryGet(addr, length, out ReadOnlySpan<byte> copy))
        {
            if (Gpu.GpuDumpRecorder.TapEnabled)
            {
                Gpu.GpuDumpRecorder.TapCopy(addr, copy);
            }

            return copy;
        }

        if (Gpu.GpuDumpRecorder.TapEnabled)
        {
            Gpu.GpuDumpRecorder.Tap(addr, length); // GPU dump recording (one flag check when off)
        }

        return new(Base + addr, length);
    }
    /// <inheritdoc cref="ReadSpan(uint, int)"/>
    public static ReadOnlySpan<T> ReadSpan<T>(uint addr, int count) where T : unmanaged
    {
        if (Gpu.GeometrySnapshot.AnyAlive && Gpu.GeometrySnapshot.Current is { } snapshot && snapshot.TryGet(addr, (long)count * sizeof(T), out ReadOnlySpan<byte> copy))
        {
            if (Gpu.GpuDumpRecorder.TapEnabled)
            {
                Gpu.GpuDumpRecorder.TapCopy(addr, copy);
            }

            return System.Runtime.InteropServices.MemoryMarshal.Cast<byte, T>(copy);
        }

        if (Gpu.GpuDumpRecorder.TapEnabled)
        {
            Gpu.GpuDumpRecorder.Tap(addr, (long)count * sizeof(T));
        }

        return new(Base + addr, count);
    }

    public static string ReadCString(uint addr, int max = 4096)
    {
        if (addr == 0)
        {
            return "";
        }

        byte* p = Base + addr;
        int n = 0;
        while (n < max && p[n] != 0)
        {
            n++;
        }

        return Encoding.UTF8.GetString(p, n);
    }

    /// <summary>Whether the guest C string at <paramref name="addr"/> is <paramref name="value"/>: the result of
    /// <c>ReadCString(addr) == value</c> without the managed copy (ASCII compared in place, anything else decoded).</summary>
    public static bool CStringEquals(uint addr, string value)
    {
        const int MaxLength = 4096;
        if (addr == 0)
        {
            return value.Length == 0;
        }

        if (value.Length >= MaxLength)
        {
            return ReadCString(addr, MaxLength) == value;
        }

        byte* p = Base + addr;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c == 0 || c >= 0x80)
            {
                return ReadCString(addr, MaxLength) == value;
            }

            if (p[i] != c)
            {
                return false;
            }
        }

        return p[value.Length] == 0;
    }

    public static void WriteCString(uint addr, string s, int max = int.MaxValue)
    {
        int len = Encoding.UTF8.GetByteCount(s);
        Span<byte> bytes = len <= 256 ? stackalloc byte[256] : new byte[len]; // short names: no garbage
        Encoding.UTF8.GetBytes(s, bytes);
        int n = Math.Min(len, max - 1);
        byte* b = Base;
        bytes[..n].CopyTo(new Span<byte>(b + addr, n));
        b[addr + (uint)n] = 0;
        DirtyPages.MarkRange(addr, (uint)n + 1);
    }

    public static void Copy(uint dst, uint src, uint len)
    {
        byte* b = Base;
        Buffer.MemoryCopy(b + src, b + dst, len, len);
        DirtyPages.MarkRange(dst, len);
        if (Cpu.WriteWatch.Enabled)
        {
            Cpu.WriteWatch.HitRange(dst, len);
        }
    }

    public static void Fill(uint dst, byte value, uint len)
    {
        new Span<byte>(Base + dst, (int)len).Fill(value);
        DirtyPages.MarkRange(dst, len);
        if (Cpu.WriteWatch.Enabled)
        {
            Cpu.WriteWatch.HitRange(dst, len);
        }
    }

    // ---------------- allocation

    private SortedList<uint, uint> FreeList(MemoryRegion r) => r switch
    {
        MemoryRegion.Cdram => _freeCdram,
        MemoryRegion.Kernel => _freeKernel,
        _ => _freeUser,
    };

    private static bool IsSharedRegion(MemoryRegion r) => r is MemoryRegion.Cdram or MemoryRegion.Kernel or MemoryRegion.Mirror;

    /// <summary>Allocates in <paramref name="region"/>: user memory in the calling thread's address space (a range no
    /// other space uses either), CDRAM and kernel memory in all of them.</summary>
    public uint Alloc(uint size, string name, MemoryRegion region = MemoryRegion.User, uint align = PageSize)
    {
        if (size == 0)
        {
            size = 1;
        }

        size = AlignUp(size, PageSize);
        align = Math.Max(align, PageSize);
        lock (_lock)
        {
            SortedList<uint, uint> free = FreeList(region);
            for (int i = 0; i < free.Count; i++)
            {
                uint start = free.Keys[i], len = free.Values[i];
                uint aligned = AlignUp(start, align);
                if (aligned < start || aligned - start + (ulong)size > len)
                {
                    continue;
                }

                Carve(free, start, len, aligned, size);
                return Commit(CurrentOf(this), aligned, size, name, region);
            }
        }
        throw new OutOfMemoryException($"Guest {region} memory exhausted allocating 0x{size:X} for {name}");
    }

    /// <summary>
    /// Allocates at a fixed address. Returns 0 when the range is not free. <paramref name="exclusive"/> = false (an
    /// executable linked at fixed addresses) only needs the range free in the calling thread's address space: other
    /// processes may use the same user addresses in theirs.
    /// </summary>
    public uint TryAllocAt(uint addr, uint size, string name, bool exclusive = true)
    {
        uint start = addr & ~(PageSize - 1);
        uint end = AlignUp(addr + size, PageSize);
        lock (_lock)
        {
            foreach (MemoryRegion region in new[] { MemoryRegion.User, MemoryRegion.Cdram, MemoryRegion.Kernel })
            {
                SortedList<uint, uint> free = FreeList(region);
                for (int i = 0; i < free.Count; i++)
                {
                    uint fs = free.Keys[i], fl = free.Values[i];
                    if (start >= fs && (ulong)end <= (ulong)fs + fl)
                    {
                        Carve(free, fs, fl, start, end - start);
                        Commit(CurrentOf(this), start, end - start, name, region);
                        return addr;
                    }
                }
            }
            if (exclusive || !SeparateSpaces || start < UserStart || end > UserEnd || end <= start)
            {
                return 0;
            }
            // the range is used by other processes: it is free when this space has nothing there
            AddressSpace space = CurrentOf(this);
            foreach (Block b in space._blocks.Values)
            {
                if (start < b.Address + b.Size && b.Address < end)
                {
                    return 0;
                }
            }
            // the parts no space uses leave the shared free list
            for (int i = _freeUser.Count - 1; i >= 0; i--)
            {
                uint fs = _freeUser.Keys[i], fl = _freeUser.Values[i];
                ulong fe = (ulong)fs + fl;
                if (fe <= start || fs >= end)
                {
                    continue;
                }

                uint os = Math.Max(fs, start), oe = (uint)Math.Min(fe, end);
                Carve(_freeUser, fs, fl, os, oe - os);
            }
            Commit(space, start, end - start, name, MemoryRegion.User);
            return addr;
        }
    }

    /// <summary>Maps a fixed range that lies outside the user/CDRAM/kernel regions (CPU tests place code at low
    /// addresses) in the calling thread's space. Returns false when it overlaps a region or an existing block.</summary>
    public bool MapFixed(uint addr, uint size, string name)
    {
        uint start = addr & ~(PageSize - 1), end = AlignUp(addr + size, PageSize);
        static bool Overlaps(uint s, uint e, uint rs, uint re) => s < re && rs < e;
        if (Overlaps(start, end, UserStart, UserEnd) || Overlaps(start, end, CdramStart, CdramEnd) || Overlaps(start, end, KernelStart, KernelEnd))
        {
            return false;
        }

        lock (_lock)
        {
            AddressSpace space = CurrentOf(this);
            foreach (Block b in space._blocks.Values)
            {
                if (Overlaps(start, end, b.Address, b.Address + b.Size))
                {
                    return false;
                }
            }

            Commit(space, start, end - start, name, MemoryRegion.Fixed);
        }
        return true;
    }

    private static void Carve(SortedList<uint, uint> free, uint fs, uint fl, uint start, uint size)
    {
        free.Remove(fs);
        if (start > fs)
        {
            free.Add(fs, start - fs);
        }

        ulong tail = (ulong)fs + fl - ((ulong)start + size);
        if (tail > 0)
        {
            free.Add(start + size, (uint)tail);
        }
    }

    /// <summary>
    /// Makes [<paramref name="addr"/>, + <paramref name="size"/>) of <paramref name="space"/> committed and reading zero
    /// without touching its pages: clearing by hand made every page resident at once, also the parts the guest never
    /// uses (a game takes its whole heap at boot; a save state is mostly zero pages). Used for a new block and for the
    /// zero pages a save state restores.
    /// </summary>
    private void ZeroWithoutTouching(AddressSpace space, uint addr, uint size, bool shared)
    {
        byte* host = space.Base + addr; // a shared region is the same memory in every space
        if (shared && SeparateSpaces)
        {
            // a view of shared memory (it cannot be decommitted through one view): the range is made to read zero without
            // touching the pages that already do (Killzone Mercenary: all of its ~100 MB of CDRAM at boot). Windows
            // clears only the section pages that were ever committed, Linux and Android punch the range out of the
            // memory file; elsewhere the pages a block ever used (or that are in memory after a stray access) are
            // cleared by hand.
            nint memory = SharedMemoryAt(addr, out ulong offset);
            if (!HostVirtualMemory.ZeroSharedPages(memory, offset, host, size))
            {
                ClearUsedSharedPages(space.Base, addr, size);
            }

            HostVirtualMemory.Commit(host, size);
        }
        else
        {
            // dropping whatever the range holds and committing again reads back as zeros: Windows decommits
            // (MEM_DECOMMIT), Linux, Android and macOS map fresh anonymous pages over the range (mmap MAP_FIXED, not
            // madvise, which does not zero on macOS) and clear the partial host pages at its edges.
            HostVirtualMemory.Decommit(host, size);
            HostVirtualMemory.Commit(host, size);
        }
    }

    private uint Commit(AddressSpace space, uint addr, uint size, string name, MemoryRegion region)
    {
        bool shared = IsSharedRegion(region);
        if (shared && SeparateSpaces)
        {
            ProtectShared(addr, size, accessible: true);
        }

        ZeroWithoutTouching(space, addr, size, shared);
        if (shared && SeparateSpaces)
        {
            SetMapped(_sharedUsed, addr, size, true);
        }

        SetMapped(shared ? _sharedMapped : space._mappedPages, addr, size, true);
        MarkPages(shared ? null : space, addr, size, PageMapped);
        DirtyPages.MarkRange(space.Base, addr, size);
        var block = new Block(addr, size, name, region, Kernel.ProcessScope.CurrentPid, shared ? null : space);
        if (shared)
        {
            _shared[addr] = block;
        }
        else
        {
            space._blocks[addr] = block;
        }

        CommittedBytes += size;
        return addr;
    }

    /// <summary>Frees every block except those of process <paramref name="keepOwner"/> (null: every block): a LoadExec
    /// of the only process keeps what the kernel process owns, since the kernel outlives it.</summary>
    public void FreeAllExcept(int? keepOwner)
    {
        Block[] all;
        lock (_lock)
        {
            all = AllBlocks().Where(b => keepOwner == null || b.Owner != keepOwner).ToArray();
        }

        foreach (Block b in all)
        {
            Free(b);
        }
    }

    /// <summary>Frees the blocks process <paramref name="pid"/> allocated (its exit); returns the bytes released.</summary>
    public long FreeOwnedBy(int pid)
    {
        Block[] owned;
        lock (_lock)
        {
            owned = AllBlocks().Where(b => b.Owner == pid).ToArray();
        }

        foreach (Block b in owned)
        {
            Free(b);
        }

        return owned.Sum(b => (long)b.Size);
    }

    /// <summary>The blocks process <paramref name="pid"/> allocated in the shared regions (CDRAM, kernel memory), as
    /// (address, size): the memory that goes with it when it ends although every address space maps it (the GPU's
    /// caches of that memory go too).</summary>
    public (uint Address, uint Size)[] SharedBlocksOwnedBy(int pid)
    {
        lock (_lock)
        {
            var owned = new List<(uint Address, uint Size)>();
            foreach (Block block in _shared.Values)
            {
                if (block.Owner == pid)
                {
                    owned.Add((block.Address, block.Size));
                }
            }

            return [.. owned];
        }
    }

    private IEnumerable<Block> AllBlocks()
    {
        foreach (Block b in _shared.Values)
        {
            yield return b;
        }

        foreach (AddressSpace addressSpace in _spaces)
        {
            foreach (Block b in addressSpace._blocks.Values)
            {
                yield return b;
            }
        }
    }

    /// <summary>Where the freed blocks are told to the GPU's backend (null: no GPU uses this memory).</summary>
    public Gpu.ReleasedMemory? Released { get; internal set; }

    /// <summary>Frees the block at <paramref name="addr"/> of the calling thread's space (or a CDRAM / kernel block).</summary>
    public void Free(uint addr)
    {
        Block? b;
        lock (_lock)
        {
            if (!CurrentOf(this)._blocks.TryGetValue(addr, out b) && !_shared.TryGetValue(addr, out b))
            {
                return;
            }
        }

        Free(b);
    }

    private void Free(Block b)
    {
        lock (_lock)
        {
            if (b.Region == MemoryRegion.Mirror)
            {
                FreeMirror(b);
                return;
            }

            bool shared = b.Space == null;
            if (shared ? !_shared.Remove(b.Address) : !b.Space!._blocks.Remove(b.Address))
            {
                return;
            }

            if (shared)
            {
                UnmapMirrorsOver(b.Address, b.Size);
                ForgetUnmapped(b.Address, b.Size);
            }

            CommittedBytes -= b.Size;
            AddressSpace space = b.Space ?? Primary;
            byte* host = space.Base + b.Address;
            if (shared && SeparateSpaces)
            {
                nint memory = SharedMemoryAt(b.Address, out ulong offset);
                HostVirtualMemory.DiscardShared(memory, offset, host, b.Size); // a view: its pages stay committed
            }
            else
            {
                HostVirtualMemory.Decommit(host, b.Size);
            }

            SetMapped(shared ? _sharedMapped : space._mappedPages, b.Address, b.Size, false);
            MarkPages(shared ? null : space, b.Address, b.Size, 0);
            if (shared && SeparateSpaces)
            {
                ProtectShared(b.Address, b.Size, accessible: false);
            }
            else if (!OperatingSystem.IsWindows() && space._hostFaults)
            {
                // POSIX: the decommitted pages are mapped read/write again; inaccessible, they fault (HostFaultAborts)
                ProtectUnmapped(space, b.Address, b.Size);
            }

            DirtyPages.MarkRange(space.Base, b.Address, b.Size);
            Released?.Add(b.Address, b.Size, b.Space);
            if (b.Region == MemoryRegion.Fixed)
            {
                return;
            }

            if (b.Region == MemoryRegion.User && SeparateSpaces)
            {
                ReturnUserRange(b.Address, b.Size);
            }
            else
            {
                AddFree(FreeList(b.Region), b.Address, b.Size);
            }
        }
    }

    /// <summary>A private user block was freed: the parts of its range no other space uses become free again.</summary>
    private void ReturnUserRange(uint start, uint size)
    {
        ulong end = (ulong)start + size;
        List<(uint S, ulong E)>? used = null;
        foreach (AddressSpace addressSpace in _spaces)
        {
            foreach (Block b in addressSpace._blocks.Values)
            {
                if (b.Region == MemoryRegion.User && b.Address < end && (ulong)b.Address + b.Size > start)
                {
                    (used ??= new()).Add((b.Address, (ulong)b.Address + b.Size));
                }
            }
        }

        if (used == null)
        {
            AddFree(_freeUser, start, size);
            return;
        }
        used.Sort();
        ulong at = start;
        foreach ((uint s, ulong e) in used)
        {
            if (s > at)
            {
                AddFree(_freeUser, (uint)at, (uint)(Math.Min(s, end) - at));
            }

            at = Math.Max(at, e);
            if (at >= end)
            {
                break;
            }
        }
        if (at < end)
        {
            AddFree(_freeUser, (uint)at, (uint)(end - at));
        }
    }

    private static void AddFree(SortedList<uint, uint> free, uint start, uint size)
    {
        if (size == 0)
        {
            return;
        }
        // merge with neighbours
        int idx = 0;
        while (idx < free.Count && free.Keys[idx] < start)
        {
            idx++;
        }

        if (idx > 0 && free.Keys[idx - 1] + free.Values[idx - 1] == start)
        {
            start = free.Keys[idx - 1];
            size += free.Values[idx - 1];
            free.RemoveAt(idx - 1);
            idx--;
        }
        if (idx < free.Count && start + size == free.Keys[idx])
        {
            size += free.Values[idx];
            free.RemoveAt(idx);
        }
        free.Add(start, size);
    }

    /// <summary>The block containing <paramref name="addr"/> in the calling thread's space (or in the shared regions).</summary>
    public Block? FindBlock(uint addr)
    {
        lock (_lock)
        {
            foreach (Block b in CurrentOf(this)._blocks.Values)
            {
                if (addr >= b.Address && addr - b.Address < b.Size)
                {
                    return b;
                }
            }

            foreach (Block b in _shared.Values)
            {
                if (addr >= b.Address && addr - b.Address < b.Size)
                {
                    return b;
                }
            }
        }
        return null;
    }

    /// <summary>Snapshot of the allocated blocks of every space (debug tools).</summary>
    public List<Block> Blocks()
    {
        lock (_lock)
        {
            return AllBlocks().OrderBy(b => b.Address).ToList();
        }
    }

    // One bit per 4 KB page: set while the page belongs to an allocated block. Data accesses to other pages still
    // succeed (lazy commit reads zeros), but instruction fetches check it so a jump to a bad address faults instead
    // of sliding through gigabytes of zero words ("andeq r0, r0, r0") and translating each 192-instruction block.
    // The shared regions have one bitmap, every space its own for the rest.
    private static void SetMapped(ulong[] bits, uint addr, uint size, bool mapped)
    {
        for (ulong p = addr / PageSize, end = ((ulong)addr + size + PageSize - 1) / PageSize; p < end; p++)
        {
            ref ulong w = ref bits[p >> 6];
            if (mapped)
            {
                w |= 1UL << (int)(p & 63);
            }
            else
            {
                w &= ~(1UL << (int)(p & 63));
            }
        }
    }

    /// <summary>
    /// Data aborts found by host faults (<see cref="Cpu.Native.HostFaultAborts"/>): every page of <paramref name="space"/>
    /// no block maps becomes inaccessible on the host, so a native access to it faults. Private pages are decommitted
    /// (one a stray host access touches later is committed again by the lazy commit handler, as before); the shared
    /// regions are views of one memory that cannot be decommitted through a view, so their committed unmapped pages are
    /// made inaccessible in this space's views, and from now on the pages of every freed shared block too
    /// (<see cref="ProtectShared"/>). Done again at each call (a stray access may have committed pages since).
    /// </summary>
    public void ArmHostFaults(AddressSpace space)
    {
        lock (_lock)
        {
            space._hostFaults = true;
            byte* table = MappedTable(space.Base);
            uint page = 0;
            const uint Pages = 1u << 20;
            while (page < Pages)
            {
                if (table[page] != 0)
                {
                    page++;
                    continue;
                }

                uint end = page + 1;
                bool shared = InView(space, page);
                while (end < Pages && table[end] == 0 && InView(space, end) == shared)
                {
                    end++;
                }

                byte* host = space.Base + ((ulong)page << 12);
                nuint size = (nuint)(end - page) << 12;
                if (shared && space.HasSharedViews)
                {
                    HostVirtualMemory.ProtectCommitted(host, size, accessible: false);
                    if (InLowView(space, page))
                    {
                        HostVirtualMemory.ProtectCommitted(host + 0x1_0000_0000, size, accessible: false); // its alias above 4 GiB
                    }
                }
                else
                {
                    DecommitPrivate(space, host, size);
                    if (!OperatingSystem.IsWindows())
                    {
                        HostVirtualMemory.ProtectCommitted(host, size, accessible: false); // POSIX: decommitted reads zeros
                    }
                }

                page = end;
            }
        }
    }

    /// <summary>Whether guest page <paramref name="page"/> of <paramref name="space"/> is in a view (the shared regions, the
    /// low view): it cannot be decommitted, only protected.</summary>
    private static bool InView(AddressSpace space, uint page) => InSharedRegion(page << 12) || InLowView(space, page);

    private static bool InLowView(AddressSpace space, uint page) => space._lowMemory != 0 && page < LowAliasBytes / PageSize;

    /// <summary>POSIX host faults: the pages of [<paramref name="addr"/>, + <paramref name="size"/>) no block maps in
    /// <paramref name="space"/> become inaccessible. Called under the lock.</summary>
    private static void ProtectUnmapped(AddressSpace space, uint addr, uint size)
    {
        byte* table = MappedTable(space.Base);
        ulong p = addr / PageSize, end = ((ulong)addr + size + PageSize - 1) / PageSize;
        while (p < end)
        {
            if (table[p] != 0)
            {
                p++;
                continue;
            }

            ulong run = p + 1;
            while (run < end && table[run] == 0)
            {
                run++;
            }

            HostVirtualMemory.ProtectCommitted(space.Base + p * PageSize, (nuint)((run - p) * PageSize), accessible: false);
            p = run;
        }
    }
    /// <summary>Decommits [<paramref name="host"/>, + <paramref name="size"/>) of a space, piece by piece of its host
    /// reservation (a decommit cannot span two of them).</summary>
    private static void DecommitPrivate(AddressSpace space, byte* host, nuint size)
    {
        ulong start = (ulong)host, end = start + size;
        foreach ((nint address, nuint length, bool view) in space._parts)
        {
            ulong partStart = Math.Max(start, (ulong)address), partEnd = Math.Min(end, (ulong)address + length);
            if (!view && partEnd > partStart)
            {
                HostVirtualMemory.Decommit((byte*)partStart, (nuint)(partEnd - partStart));
            }
        }
    }

    /// <summary>
    /// The pages of a shared block become accessible again (it is being mapped) or, freed, inaccessible in every space
    /// that keeps unmapped pages inaccessible (<see cref="ArmHostFaults"/>); only whole pages no block maps any more are
    /// made inaccessible. Called under the lock.
    /// </summary>
    private void ProtectShared(uint addr, uint size, bool accessible)
    {
        foreach (AddressSpace space in _spaces)
        {
            if (!space._hostFaults || !space.HasSharedViews)
            {
                continue;
            }

            byte* table = MappedTable(space.Base);
            ulong p = addr / PageSize, end = ((ulong)addr + size + PageSize - 1) / PageSize;
            while (p < end)
            {
                if (!accessible && table[p] != 0)
                {
                    p++;
                    continue;
                }

                ulong run = p + 1;
                while (run < end && (accessible || table[run] == 0))
                {
                    run++;
                }

                HostVirtualMemory.ProtectCommitted(space.Base + p * PageSize, (nuint)((run - p) * PageSize), accessible);
                p = run;
            }
        }
    }

    /// <summary>The mapping table of the space whose guest base is <paramref name="spaceBase"/>.</summary>
    internal static byte* MappedTable(byte* spaceBase) => spaceBase - MappedTableOffset;

    /// <summary>
    /// Sets the mapping-table bytes of the pages of [<paramref name="addr"/>, + <paramref name="size"/>) to
    /// <paramref name="value"/> in <paramref name="space"/>, or in every space for a shared region (null), like the
    /// bitmaps of <see cref="SetMapped"/>.
    /// </summary>
    private void MarkPages(AddressSpace? space, uint addr, uint size, byte value)
    {
        if (size == 0)
        {
            return;
        }

        ulong first = addr / PageSize, end = ((ulong)addr + size + PageSize - 1) / PageSize;
        if (space != null)
        {
            new Span<byte>(MappedTable(space.Base) + first, (int)(end - first)).Fill(value);
            return;
        }

        foreach (AddressSpace each in _spaces)
        {
            new Span<byte>(MappedTable(each.Base) + first, (int)(end - first)).Fill(value);
        }
    }

    /// <summary>A new space gets the shared regions' mapping (they are the same memory in every space).</summary>
    private void CopySharedMapping(AddressSpace space)
    {
        byte* table = MappedTable(space.Base);
        for (ulong p = 0; p < DirtyPages.Pages; p++)
        {
            if ((_sharedMapped[p >> 6] & (1UL << (int)(p & 63))) != 0)
            {
                table[p] = PageMapped;
            }
        }
    }

    /// <summary>
    /// A data abort on <paramref name="addr"/> that no handler took: its page is let through in the space whose guest
    /// base is <paramref name="spaceBase"/>, so the access runs again as it does with no handler registered (the page
    /// reads zeros) until a block maps or frees it.
    /// </summary>
    internal static void TolerateFault(byte* spaceBase, uint addr)
    {
        byte* entry = MappedTable(spaceBase) + (addr >> 12);
        if (*entry == 0)
        {
            *entry = PageTolerated;
        }

        bool low = addr < LowAliasBytes && TopWraps;
        if (!OperatingSystem.IsWindows() || ((InSharedRegion(addr) || low) && Instance is { SeparateSpaces: true }))
        {
            // a view kept inaccessible (host fault data aborts): the page is let through in this space
            HostVirtualMemory.ProtectCommitted(spaceBase + (addr & ~(PageSize - 1)), PageSize, accessible: true);
            if (low)
            {
                HostVirtualMemory.ProtectCommitted(spaceBase + 0x1_0000_0000 + (addr & ~(PageSize - 1)), PageSize, accessible: true);
            }
        }
    }

    /// <summary>The shared memory holding <paramref name="addr"/> (CDRAM or kernel) and the offset in it.</summary>
    private nint SharedMemoryAt(uint addr, out ulong offset)
    {
        if (addr - CdramStart < CdramEnd - CdramStart)
        {
            offset = addr - CdramStart;
            return _cdramMemory;
        }

        offset = addr - KernelStart;
        return _kernelMemory;
    }

    /// <summary>Clears the pages of [<paramref name="addr"/>, + <paramref name="size"/>) that a block ever used or that are
    /// in host memory; the others still read zero.</summary>
    private void ClearUsedSharedPages(byte* spaceBase, uint addr, uint size)
    {
        for (ulong p = addr / PageSize, end = ((ulong)addr + size + PageSize - 1) / PageSize; p < end; p++)
        {
            byte* page = spaceBase + p * PageSize;
            if ((_sharedUsed[p >> 6] & (1UL << (int)(p & 63))) != 0 || HostVirtualMemory.IsResident(page))
            {
                System.Runtime.InteropServices.NativeMemory.Clear(page, PageSize);
            }
        }
    }

    private static bool InSharedRegion(uint addr) => addr - KernelStart < KernelEnd - KernelStart || addr - CdramStart < CdramEnd - CdramStart
        || addr - MirrorStart < MirrorEnd - MirrorStart;

    /// <summary>True for CDRAM and kernel addresses: the same memory in every address space.</summary>
    public static bool IsSharedAddress(uint addr) => InSharedRegion(addr);

    /// <summary>True when <paramref name="addr"/> lies in an allocated block (module segment, memblock, stack, ...) of the
    /// calling thread's space.</summary>
    public static bool IsMapped(uint addr)
    {
        GuestMemory? guestMemory = Instance;
        if (guestMemory == null)
        {
            return false;
        }

        ulong[] bits = InSharedRegion(addr) ? guestMemory._sharedMapped : CurrentOf(guestMemory)._mappedPages;
        return (Volatile.Read(ref bits[addr >> 18]) & (1UL << (int)((addr >> 12) & 63))) != 0;
    }

    /// <summary>Copies guest memory of the calling thread's space; false when a page of it is not mapped. The pages cannot be
    /// freed meanwhile, so a reader needs no guest thread to stand still.</summary>
    public static bool TryReadMapped(uint addr, Span<byte> destination)
    {
        if (destination.IsEmpty)
        {
            return true;
        }

        if (Instance is not { } memory)
        {
            return false;
        }

        lock (memory._lock)
        {
            ulong end = (ulong)addr + (uint)destination.Length;
            for (ulong page = addr & ~(ulong)(PageSize - 1); page < end; page += PageSize)
            {
                if (page > uint.MaxValue || !IsMapped((uint)page))
                {
                    return false;
                }
            }

            new ReadOnlySpan<byte>(Base + addr, destination.Length).CopyTo(destination);
            return true;
        }
    }

    public static uint AlignUp(uint v, uint a) => (v + a - 1) & ~(a - 1);

    public void Dispose()
    {
        if (s_primaryBase == null)
        {
            return;
        }

        lock (_lock)
        {
            UnmapAllMirrors();
            foreach (AddressSpace addressSpace in _spaces)
            {
                HostVirtualMemory.ReleaseWithViews(addressSpace._parts);
                HostVirtualMemory.ReleaseSharedMemory(addressSpace._lowMemory);
            }

            _spaces.Clear();
            _spaceSnapshot = [];
            _idle.Clear();
        }
        HostVirtualMemory.ReleaseSharedMemory(_kernelMemory);
        HostVirtualMemory.ReleaseSharedMemory(_cdramMemory);
        HostVirtualMemory.ReleaseSharedMemory(_aliasBacking);
        s_primaryBase = null;
        ThreadSpaces.End();
        t_base = null;
        if (ReferenceEquals(Instance, this))
        {
            Instance = null;
        }
    }
}
