using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using VitaSharp.Core.SaveState;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Hle.Modules;

public sealed class MemBlock : KernelObject
{
    public uint Address, Size, Type;
    /// <summary>Allocated by sceKernelAllocMemBlockForVM.</summary>
    public bool IsVm;
    /// <summary>Allocated by sceKernelAllocUnmapMemBlock: holds its share of the process's memory budget but is never
    /// mapped in the process (no address).</summary>
    [SnapshotMissing(false)] // states of builds before it: every block was mapped
    public bool IsUnmapped;

    /// <summary>The block this one mirrors (ksceKernelAllocMemBlock with a mirror source: the same physical memory at
    /// its own address), 0 for none.</summary>
    [SnapshotMissing(0)] // states of builds before it: no mirrors
    public int MirrorOf;

    /// <summary>ksceKernelUnmapMemBlock took the block's mapping away (or its mirror source went): it stays allocated,
    /// its pages are not mapped.</summary>
    [SnapshotMissing(false)] // states of builds before it: no unmapped block
    public bool MappingRemoved;
}

/// <summary>SceSysmem: memory blocks.</summary>
public sealed partial class SysMem : HleModule
{
    public const uint TypeUserRw = 0x0C20D060, TypeUserRwUncache = 0x0C208060, TypeUserCdramRw = 0x09408060,
        TypeUserMainPhyContRw = 0x0C80D060, TypeUserMainPhyContNcRw = 0x0D808060, TypeUserMainCdialogRw = 0x0CA0D060,
        TypeUserMainCdialogNcRw = 0x0CA08060, TypeUserRx = 0x0C20D050;

    /// <summary>SceKernelAllocMemBlockOpt attr: the block may be opened by other processes (access flags at +0x14).</summary>
    const uint ShareAttr = 0x4000;
    const long UserBudget =365L * 1024 * 1024, CdramBudget = 112L * 1024 * 1024, PhyContBudget = 26L * 1024 * 1024;

    [Hle]
    int sceKernelAllocMemBlock(string name, uint type, uint size, uint opt)
    {
        if (size == 0) return SceError.ILLEGAL_SIZE;
        bool cdram = type == TypeUserCdramRw;
        uint align = cdram ? 0x40000u : (type == TypeUserMainPhyContRw || type == TypeUserMainPhyContNcRw) ? 0x100000u : 0x1000u;
        bool shareable = false;
        if (opt != 0)
        {
            uint optSize = GuestMemory.R32(opt), attr = GuestMemory.R32(opt + 4);
            if ((attr & 4) != 0 && optSize >= 12) align = Math.Max(align, GuestMemory.R32(opt + 8)); // ALIGNMENT attr
            // attr 0x4000 with the access other processes get at +0x14 (0x10 read, 0x30 read/write: what their
            // sceKernelOpenMemBlock asks for): a block meant to be opened by other processes, mapped in theirs too. The
            // shell's libpaf shares its common resources this way (ScePafCRSurfacePoolOffset, ScePafCRSoundDataStorage:
            // FW 3.74, opt 0x40 bytes, attr 0x4020); the libpaf of every other system program opens them.
            shareable = (attr & ShareAttr) != 0 && optSize >= 0x18 && GuestMemory.R32(opt + 0x14) != 0;
        }
        if ((size & (align - 1)) != 0 && !cdram && (size & 0xFFF) != 0) return SceError.ILLEGAL_SIZE;
        return AllocBlock(name, type, size, align, shareable);
    }

    /// <summary>A block of <paramref name="type"/> after the argument checks.</summary>

    internal int AllocBlock(string name, uint type, uint size, uint align, bool shareable = false)
    {
        bool cdram = type == TypeUserCdramRw;
        try
        {
            // a shareable block lives in memory every address space maps (as the CDRAM ones)
            uint addr = Mem.Alloc(size, $"memblock:{name}", cdram ? MemoryRegion.Cdram : shareable ? MemoryRegion.Kernel : MemoryRegion.User, align);
            var b = new MemBlock { Name = name, Address = addr, Size = GuestMemory.AlignUp(size, 0x1000), Type = type };
            return K.Objects.Register(b);
        }
        catch (OutOfMemoryException)
        {
            Log.Error(AllocFailureLine(name, type, size, CallerDescription()));
            return SceError.NO_MEMORY;
        }
    }

    /// <summary>The error line of a block the memory could not hold (log and F8 capture): the name, the type, the size
    /// asked for (hex and bytes; one of 2 GiB or more is a negative number or an error code the caller used as a size,
    /// as libpsm's PNG decoder does with its parser's error) and the caller (module+offset of the return address).</summary>
    internal static string AllocFailureLine(string name, uint type, uint size, string caller)
    {
        string suspicious = size >= 0x80000000u
            ? $" (2 GiB or more: as an int {(int)size}, a negative number or an error code used as a size by the caller)"
            : "";
        return $"sceKernelAllocMemBlock(\"{name}\", type 0x{type:X8}, size 0x{size:X} = {size} bytes{suspicious}) from {caller}: out of memory";
    }

    /// <summary>The granule of sceKernelAllocUnmapMemBlock's size (1 MiB).</summary>
    const uint UnmapBlockGranule = 0x100000;

    /// <summary>
    /// <c>SceUID sceKernelAllocUnmapMemBlock(const char *name, SceSize size)</c> (SceSysmem syscall, FW 3.74 sysmem): a
    /// block of type USER_RX (0x0C20D050) that takes <paramref name="size"/> of the process's memory budget and is left
    /// unmapped (the kernel marks the object 0x600 and only opens a uid for the process, no mapping): the PSM runtime
    /// allocates "ScePsmDummyMemBlock" (40 MiB) so the PSM application gets only what is left. Errors as the syscall:
    /// no name 0x80020006, a size that is not a multiple of 1 MiB 0x80024B05.
    /// </summary>
    [Hle]
    int sceKernelAllocUnmapMemBlock(uint namePtr, uint size)
    {
        if (namePtr == 0)
        {
            return SceError.ILLEGAL_ADDR;
        }

        // the kernel copies at most 31 characters of the name
        string name = GuestMemory.ReadCString(namePtr, 31);
        if ((size & (UnmapBlockGranule - 1)) != 0)
        {
            return SceError.ILLEGAL_MEMBLOCK_SIZE;
        }

        if (size == 0)
        {
            return SceError.ILLEGAL_SIZE;
        }

        long used = K.Objects.Owned<MemBlock>(Emu.Pid).Where(b => b.Type != TypeUserCdramRw).Sum(b => (long)b.Size);
        if (used + size > UserBudget)
        {
            return SceError.NO_MEMORY;
        }

        MemBlock block = new() { Name = name, Address = 0, Size = size, Type = TypeUserRx, IsUnmapped = true };
        return K.Objects.Register(block);
    }

    const uint VmBlockGranule = 0x100000, VmBudget = 0x1000000;
    bool _vmDomainOpen;

    /// <summary>Whether sceKernelOpenVMDomain opened the VM domain (the DACR's domain 2 in manager mode).</summary>
    internal bool VmDomainOpen => _vmDomainOpen;

    /// <summary>Executable blocks for JITs (Mono/PSM): size a multiple of 1 MiB, at most 16 MiB in all (Vita3K).</summary>
    [Hle]
    internal int sceKernelAllocMemBlockForVM(string name, uint size)
    {
        if (size == 0 || (size & (VmBlockGranule - 1)) != 0) return SceError.ILLEGAL_MEMBLOCK_SIZE;
        long used = K.Objects.Owned<MemBlock>(Emu.Pid).Where(b => b.IsVm).Sum(b => (long)b.Size);
        if (used + size > VmBudget) return SceError.MEMBLOCK_OVERFLOW;
        int uid = sceKernelAllocMemBlock(name, TypeUserRx, size, 0);
        if (uid > 0 && K.Objects.Get<MemBlock>(uid) is { } blk) blk.IsVm = true;
        return uid;
    }

    [Hle]
    internal int sceKernelFreeMemBlockForVM(int uid)
    {
        var b = K.Objects.Get<MemBlock>(uid);
        if (b == null || !b.IsVm) return SceError.INVALID_ARGUMENT;
        return sceKernelFreeMemBlockThroughEntry(uid);
    }

    /// <summary>Makes the VM blocks writable (open) or executable again (close); nested calls fail with ENOSYS.</summary>
    [Hle]
    internal int sceKernelOpenVMDomain()
    {
        lock (this) { if (_vmDomainOpen) return SceError.ERRNO_ENOSYS; _vmDomainOpen = true; }
        return 0;
    }

    [Hle]
    internal int sceKernelCloseVMDomain()
    {
        lock (this) { if (!_vmDomainOpen) return SceError.ERRNO_ENOSYS; _vmDomainOpen = false; }
        return 0;
    }

    /// <summary>Instruction cache flush after writing JIT code: drops translated blocks of the range.</summary>
    [Hle]
    internal int sceKernelSyncVMDomain(int uid, uint data, uint size)
    {
        var b = K.Objects.Get<MemBlock>(uid);
        if (b == null) return SceError.ILLEGAL_BLOCK_ID;
        if (data < b.Address || (ulong)data + size > (ulong)b.Address + b.Size) return SceError.MEMBLOCK_RANGE_ERROR;
        Emu.Code.Invalidate(data, size);
        return 0;
    }

    [Hle]
    internal int sceKernelFreeMemBlock(int uid)
    {
        var b = K.Objects.Get<MemBlock>(uid);
        if (b == null) return SceError.INVALID_UID;
        if (!b.IsUnmapped)
        {
            Mem.Free(b.Address);
        }

        K.Objects.Remove(uid);
        return 0;
    }

    [Hle]
    internal int sceKernelGetMemBlockBase(int uid, Ptr<uint> basePtr)
    {
        var b = K.Objects.Get<MemBlock>(uid);
        if (b == null) return SceError.INVALID_UID;
        basePtr.TrySet(b.Address);
        return 0;
    }

    [Hle]
    int sceKernelFindMemBlockByAddr(uint addr, uint size)
    {
        foreach (var b in K.Objects.Owned<MemBlock>(Emu.Pid))
        {
            if (!b.IsUnmapped && addr >= b.Address && addr < b.Address + b.Size)
            {
                return b.Uid;
            }
        }
        return SceError.BLOCK_ERROR;
    }

    [Hle]
    int sceKernelGetMemBlockInfoByAddr(uint addr, uint info)
    {
        foreach (var b in K.Objects.Owned<MemBlock>(Emu.Pid))
        {
            if (b.IsUnmapped || addr < b.Address || addr >= b.Address + b.Size)
            {
                continue;
            }

            GuestMemory.W32(info + 4, b.Address);
            GuestMemory.W32(info + 8, b.Size);
            GuestMemory.W32(info + 12, b.Type == TypeUserCdramRw ? 0x40u : 0x20u);
            GuestMemory.W32(info + 16, 6);
            GuestMemory.W32(info + 20, b.Type);
            return 0;
        }
        return SceError.BLOCK_ERROR;
    }

    [Hle("sceKernelGetMemBlockInfoByRange")]
    int sceKernelGetMemBlockInfoByRange(uint addr, uint size, uint info) => sceKernelGetMemBlockInfoByAddrThroughEntry(addr, info);

    /// <summary>The bytes a process's memory blocks hold, by the physical memory they come from.</summary>
    internal readonly record struct MemoryUse(long Main, long Dialog, long Contiguous, long Cdram)
    {
        public static MemoryUse operator +(MemoryUse left, MemoryUse right) =>
            new(left.Main + right.Main, left.Dialog + right.Dialog, left.Contiguous + right.Contiguous, left.Cdram + right.Cdram);
    }

    internal static MemoryUse MemoryInUse(Emulator process)
    {
        MemoryUse use = default;
        foreach (MemBlock block in process.Kernel.Objects.Owned<MemBlock>(process.Pid))
        {
            long size = block.MirrorOf == 0 ? block.Size : 0; // a mirror is another block's memory
            use += block.Type switch
            {
                TypeUserCdramRw => new MemoryUse(0, 0, 0, size),
                TypeUserMainPhyContRw or TypeUserMainPhyContNcRw => new MemoryUse(0, 0, size, 0),
                TypeUserMainCdialogRw or TypeUserMainCdialogNcRw => new MemoryUse(0, size, 0, 0),
                _ => new MemoryUse(size, 0, 0, 0),
            };
        }

        return use;
    }

    [Hle]
    int sceKernelGetFreeMemorySize(uint info)
    {
        long used = K.Objects.Owned<MemBlock>(Emu.Pid).Where(b => b.Type != TypeUserCdramRw).Sum(b => (long)b.Size);
        long usedCdram = K.Objects.Owned<MemBlock>(Emu.Pid).Where(b => b.Type == TypeUserCdramRw).Sum(b => (long)b.Size);
        GuestMemory.W32(info + 4, (uint)Math.Max(0, UserBudget - used));
        GuestMemory.W32(info + 8, (uint)Math.Max(0, CdramBudget - usedCdram));
        GuestMemory.W32(info + 12, (uint)PhyContBudget);
        return 0;
    }

    [Hle] int sceKernelGetModel() => 0x10000;          // PS Vita (not PS TV)
    [Hle] int sceKernelGetModelForCDialog() => 0x10000;
    [Hle] int sceKernelIsPSVitaTV() => 0;

    /// <summary>
    /// SceCpu: the core the calling thread runs on (the firmware reads MPIDR). Threads are not pinned to emulated
    /// cores here, so a thread whose affinity names exactly one core reports that core, a system-software thread core
    /// 3, and any other thread a stable core from its uid (games index per-core data with it, so it must stay in 0-2).
    /// </summary>
    [Hle]
    internal int sceKernelGetCpuId()
    {
        if (GuestThread.Current is not { } t) return 0;
        if (t.OnSystemCore) return 3;
        int cores = (t.Affinity >> 16) & 7;
        if (cores != 0 && (cores & (cores - 1)) == 0) return System.Numerics.BitOperations.TrailingZeroCount(cores);
        return (int)((uint)t.Uid % 3);
    }
    /// <summary>SceKernelSubbudgetInfo (0xC): +0 size, +4 total_size, +8 free_size. MAIN (0) follows
    /// sceKernelGetFreeMemorySize; CDLG (1, common dialog memory) size is a confirmar (reported as 0).</summary>
    [Hle]
    int sceKernelGetSubbudgetInfo(int id, uint info)
    {
        if (id is not (0 or 1)) return SceError.INVALID_ARGUMENT;
        Span<byte> f = stackalloc byte[0xC];
        f.Clear();
        KernelInfo.Put(f, 0, 0xC);
        if (id == 0)
        {
            long used = K.Objects.Owned<MemBlock>(Emu.Pid).Where(b => b.Type != TypeUserCdramRw).Sum(b => (long)b.Size);
            KernelInfo.Put(f, 4, (uint)UserBudget);
            KernelInfo.Put(f, 8, (uint)Math.Max(0, UserBudget - used));
        }
        return KernelInfo.Write(info, f);
    }

    [Hle]
    int sceKernelOpenMemBlock(string name, int flags)
    {
        if (K.Objects.FindByName<MemBlock>(name) is not { } b) return SceError.UID_CANNOT_FIND_BY_NAME;
        // CDRAM is in every address space; another process's user memory is not mapped in this one
        if (!GuestMemory.IsSharedAddress(b.Address) && Emu.Vita.ByPid(b.OwnerPid) is { } owner && !ReferenceEquals(owner.Space, Emu.Space))
            Log.WarnOnce($"openmemblock-{name}", $"sceKernelOpenMemBlock({name}): user memory of {owner.Describe()} is not mapped in {Emu.Describe()}'s address space");
        return b.Uid;
    }
    [Hle] int sceKernelCloseMemBlock(int uid) => KernelInfo.CloseHandle<MemBlock>(K.Objects, uid, SceError.INVALID_UID);
}
