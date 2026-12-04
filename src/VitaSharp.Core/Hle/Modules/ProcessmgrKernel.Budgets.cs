using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;

namespace VitaSharp.Core.Hle.Modules;

// The budgets processmgr 3.74 makes when it starts (0x810080a8, decompiled, study only): the physical memory partitions of
// the applications and the shell, and the three budget objects over them, with the firmware's UIDs. VitaSharp makes them
// on first use. A budget object has the firmware's 0x74 bytes: +0x14 its type, +0x18, +0x1C, +0x20 and +0x24 its main,
// common dialog, contiguous and CDRAM partitions (0: none).
public sealed partial class ProcessmgrKernel
{
    internal const int KernelBudget = 0x10059, ShellBudget = 0x1005B, GameBudget = 0x1005D;

    const uint KernelBudgetType = 0x5000000, GameBudgetType = 0x1000000, ShellBudgetType = 0x4000000, OwnBudgetType = 0x2000000;
    const uint BudgetObjectSize = 0x74, BudgetTypeWord = 0x14, BudgetPartitionWords = 0x18, BudgetInfoSize = 0x480;
    const uint BudgetInfoPartitions = 0x2C, BudgetInfoPartitionSize = 0xD0, PartitionInfoSize = 0xB0, PartitionInUseWord = 0x88;

    /// <summary>The partitions' physical ranges (a retail handheld's). The kernel's own partition is VitaSharp's whole
    /// kernel region, so the ones the firmware puts after it end where the game's starts.</summary>
    private static readonly (string Name, uint Flags, uint Address, uint Size)[] s_bootPartitions =
    [
        ("ScePhyMemPartPhyCont", 0x10005, 0x4A300000, 0x1A00000),
        ("ScePhyMemPartShared", 0x10002, 0x4BD00000, 0x800000),
        ("ScePhyMemPartGameCDialog", 0x10064, 0x4C500000, 0x900000),
        ("ScePhyMemPartShell", 0x10002, 0x4CE00000, 0x3200000),
        ("ScePhyMemPartGame", 0x10004, 0x50000000, 0x10000000),
        ("ScePhyMemPartShellCdram", 0x30002, 0x27000000, 0x1000000),
        ("ScePhyMemPartGameCdram", 0x30004, 0x20000000, 0x7000000),
    ];

    private SysmemKernel KernelSysmem => Emu.KernelHost.Hle.Modules.OfType<SysmemKernel>().First();

    /// <summary>The partition processmgr made under that name at its start.</summary>
    private uint BootPartition(string name)
    {
        (string Name, uint Flags, uint Address, uint Size) partition = Array.Find(s_bootPartitions, p => p.Name == name);
        return KernelSysmem.BootPhyMemPart(partition.Name, partition.Flags, partition.Address, partition.Size);
    }

    /// <summary>Makes the three budgets the firmware always has.</summary>
    private void MakeBootBudgets()
    {
        lock (K.Objects)
        {
            if (K.Objects.Get<KernelData>(KernelBudget) != null)
            {
                return;
            }

            MakeBudget(KernelBudget, "SceProcessmgrKernelBudget", KernelBudgetType, KernelSysmem.NID_0164D817ThroughEntry(), 0, 0, 0);
            MakeBudget(GameBudget, "SceProcessmgrFullGameBudget", GameBudgetType, BootPartition("ScePhyMemPartGame"),
                BootPartition("ScePhyMemPartGameCDialog"), BootPartition("ScePhyMemPartPhyCont"), BootPartition("ScePhyMemPartGameCdram"));
            MakeBudget(ShellBudget, "SceProcessmgrShellBudget", ShellBudgetType, BootPartition("ScePhyMemPartShell"), 0, 0,
                BootPartition("ScePhyMemPartShellCdram"));
        }
    }

    private void MakeBudget(int uid, string name, uint type, params ReadOnlySpan<uint> partitions)
    {
        K.Objects.Put(new KernelData
        {
            Uid = uid, OwnerPid = KernelSpace.KernelPid, Name = name, Kind = BudgetKind, Address = BudgetObject(type, partitions), Size = BudgetObjectSize,
        });
    }

    private uint BudgetObject(uint type, ReadOnlySpan<uint> partitions)
    {
        uint record = KernelAlloc(BudgetObjectSize, "kernel:SceUIDProcBudget");
        GuestMemory.Fill(record, 0, BudgetObjectSize);
        GuestMemory.W32(record + BudgetTypeWord, type);
        for (int i = 0; i < partitions.Length; i++)
        {
            GuestMemory.W32(record + BudgetPartitionWords + (uint)i * 4, partitions[i]);
        }

        return record;
    }

    /// <summary>The partitions of a budget an application asks for: +8 its main memory, +0xC common dialog, +0x10 contiguous
    /// and +0x14 CDRAM sizes, or with bit 0 of +4 the CDRAM partition of the budget in +0x14.</summary>
    private uint[] OwnPartitions(string name, uint info)
    {
        SysmemKernel sysmem = KernelSysmem;
        uint cdram = GuestMemory.R32(info + 0x14);
        uint shared = (GuestMemory.R32(info + 4) & 1) != 0 ? BudgetOf((int)cdram) : 0;
        return
        [
            sysmem.NewPhyMemPart("ddrmain: " + name, 0x10000, GuestMemory.R32(info + 8)),
            sysmem.NewPhyMemPart("ddrcdlg: " + name, 0x10000, GuestMemory.R32(info + 0xC)),
            sysmem.NewPhyMemPart("ddrpcnt: " + name, 0x10001, GuestMemory.R32(info + 0x10)),
            shared != 0 ? GuestMemory.R32(shared + BudgetPartitionWords + 12) : sysmem.NewPhyMemPart("cdram: " + name, 0x30000, cdram),
        ];
    }

    /// <summary>The budget object behind a UID; 0 without one.</summary>
    private uint BudgetOf(int uid)
    {
        MakeBootBudgets();
        return K.Objects.Get<KernelData>(uid) is { Kind: BudgetKind, Size: BudgetObjectSize } budget ? budget.Address : 0;
    }

    /// <summary>The budget a process takes its memory from.</summary>
    private static int BudgetOfProcess(Emulator? process) => process switch
    {
        null or { IsKernelProcess: true } => KernelBudget,
        { Access.IsSystemProgram: true } => ShellBudget,
        _ => GameBudget,
    };

    /// <summary>Writes into the partitions the bytes the running processes of the budget hold.</summary>
    private void UpdateBudgetUse(int uid, uint record)
    {
        uint main = GuestMemory.R32(record + BudgetPartitionWords);
        uint dialog = GuestMemory.R32(record + BudgetPartitionWords + 4);
        uint contiguous = GuestMemory.R32(record + BudgetPartitionWords + 8);
        uint cdram = GuestMemory.R32(record + BudgetPartitionWords + 12);
        if (uid is not (GameBudget or ShellBudget))
        {
            return;
        }

        SysMem.MemoryUse use = default;
        foreach (Emulator process in Emu.Vita.Processes)
        {
            if (BudgetOfProcess(process) == uid)
            {
                use += SysMem.MemoryInUse(process);
            }
        }

        // the shell's budget has only a main and a CDRAM partition
        GuestMemory.W32(main + PartitionInUseWord, (uint)(use.Main + (dialog == 0 ? use.Dialog + use.Contiguous : 0)));
        GuestMemory.W32(cdram + PartitionInUseWord, (uint)use.Cdram);
        if (dialog != 0)
        {
            GuestMemory.W32(dialog + PartitionInUseWord, (uint)use.Dialog);
            GuestMemory.W32(contiguous + PartitionInUseWord, (uint)use.Contiguous);
        }
    }

    /// <summary>The UIDs of the budgets, in order.</summary>
    internal List<int> BudgetUids()
    {
        MakeBootBudgets();
        return K.Objects.All<KernelData>().Where(d => d is { Kind: BudgetKind, Size: BudgetObjectSize }).Select(d => d.Uid).Order().ToList();
    }

    /// <summary>A budget's 0x480-byte information (a core dump's); null without one.</summary>
    internal byte[]? BudgetInfo(int uid)
    {
        uint info = KernelAlloc(BudgetInfoSize, "kernel:coredump-budget");
        try
        {
            GuestMemory.W32(info, BudgetInfoSize);
            return NID_CF9EC344ThroughEntry(uid, 5, info) == 0 ? GuestMemory.ReadSpan(info, (int)BudgetInfoSize).ToArray() : null;
        }
        finally
        {
            Mem.Free(info);
        }
    }

    /// <summary>NID_CF9EC344(uid, level, info): a budget's info of 0x480 bytes: +4 the UID, +8 the name, +0x28 the count of
    /// its partitions, then per partition (0xD0 bytes from +0x2C) its name and the 0xB0 bytes of NID_73E03A38, in the order
    /// main, development kit (the kernel's budget), common dialog, contiguous, CDRAM; +0x43C the process count and +0x440
    /// their 16 pids.</summary>
    [Hle(Nid = 0xCF9EC344, Library = "SceProcessmgrForKernel")]
    int NID_CF9EC344(int uid, uint level, uint info)
    {
        if (info == 0)
        {
            return SceError.INVALID_ARGUMENT;
        }

        if (GuestMemory.R32(info) != BudgetInfoSize)
        {
            return IllegalOptionSize;
        }

        uint record = BudgetOf(uid);
        if (record == 0)
        {
            return UnknownBudget;
        }

        UpdateBudgetUse(uid, record);
        GuestMemory.Fill(info + 4, 0, BudgetInfoSize - 4);
        GuestMemory.W32(info + 4, (uint)uid);
        GuestMemory.WriteCString(info + 8, K.Objects.Get<KernelData>(uid)!.Name, 0x20);
        SysmemKernel sysmem = KernelSysmem;
        uint type = GuestMemory.R32(record + BudgetTypeWord);
        ReadOnlySpan<uint> partitions =
        [
            GuestMemory.R32(record + BudgetPartitionWords),
            type == KernelBudgetType ? sysmem.NID_0B1B4ACAThroughEntry() : 0,
            GuestMemory.R32(record + BudgetPartitionWords + 4),
            GuestMemory.R32(record + BudgetPartitionWords + 8),
            GuestMemory.R32(record + BudgetPartitionWords + 12),
        ];
        uint count = 0;
        foreach (uint partition in partitions)
        {
            if (partition == 0)
            {
                continue;
            }

            uint entry = info + BudgetInfoPartitions + count * BudgetInfoPartitionSize;
            GuestMemory.W32(entry + 0x20, PartitionInfoSize);
            int result = sysmem.NID_73E03A38ThroughEntry(partition, entry + 0x20);
            if (result < 0)
            {
                return result;
            }

            GuestMemory.WriteCString(entry, GuestMemory.ReadCString(GuestMemory.R32(entry + 0x28), 0x20), 0x20);
            count++;
        }

        GuestMemory.W32(info + 0x28, count);
        uint processes = 0;
        foreach (Emulator process in Emu.Vita.Processes)
        {
            if (BudgetOfProcess(process) == uid && processes < 0x10)
            {
                GuestMemory.W32(info + 0x440 + processes * 4, (uint)process.Pid);
                processes++;
            }
        }

        GuestMemory.W32(info + 0x43C, processes);
        return 0;
    }

    /// <summary>NID_23EF9D8E(level, buf, size, int *count): the infos of every budget object (0x480 each).</summary>
    [Hle(Nid = 0x23EF9D8E, Library = "SceProcessmgrForKernel")]
    int NID_23EF9D8E(uint level, uint buffer, uint size, uint count)
    {
        if (count == 0)
        {
            return SceError.INVALID_ARGUMENT;
        }

        GuestMemory.W32(count, 0);
        List<int> budgets = BudgetUids();
        uint fits = Math.Min((uint)budgets.Count, size / BudgetInfoSize);
        for (uint i = 0; i < fits; i++)
        {
            GuestMemory.W32(buffer + i * BudgetInfoSize, BudgetInfoSize);
            int result = NID_CF9EC344ThroughEntry(budgets[(int)i], level, buffer + i * BudgetInfoSize);
            if (result < 0)
            {
                return result;
            }
        }

        GuestMemory.W32(count, fits);
        return (int)fits;
    }
}
