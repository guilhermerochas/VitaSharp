using System.Buffers.Binary;

namespace VitaSharp.Core.Hle.Modules;

// The notes only a system program's dump has (os0:bootimage SceCoredump 3.74, read in the module, study only):
//   BUDGET_INFO 0x101F v6 (0x81010058): the budget count, then per budget a 0x2C-byte record (0x81005dc8: +4 its UID, +8 the
//     name, +0x28 the partition count) and 0x210 bytes per partition (+4 its UID, +8 the name, +0x28 its flags, +0x2C the
//     chunk count, at most 8, then 0x3C bytes per chunk from +0x30: +4 the physical address, +8 the size, +0xC the bytes the
//     partition holds, +0x10 those in use and +0x14 the free-page count); 0x420 zeros.
//   APP_LIST_INFO 0x1020 v6 (0x81010194): the application count, then per application a 0x4C-byte record (0x81006268: the
//     application manager's information two words further, +0x48 the length of the path) and the path padded to 4; 0xE4
//     zeros.
//   DEVICE_INFO 0x1021 v6 (0x8100999c): a 0x3C-byte record (0x81006314: who has each device), then the two lists of
//     processes of the touch panels, each with its count; 0x78 zeros.
public sealed partial class VshBridge
{
    internal const uint NoteBudgetInfo = 0x101F, NoteAppListInfo = 0x1020, NoteDeviceInfo = 0x1021;

    const int BudgetReserve = 0x420, AppListReserve = 0xE4, DeviceReserve = 0x78, DumpedChunks = 8;

    private void AddSystemProgramNotes(List<byte[]> notes, Emulator process)
    {
        if (Processmgr.ksceSblACMgrIsSystemProgramThroughEntry(process.Pid) == 0)
        {
            return;
        }

        notes.Add(CoreNote("BUDGET_INFO", NoteBudgetInfo, 6, BudgetInfo()));
        SysmemKernel sysmem = (Emu.Vita.KernelProcess ?? Emu).Hle.Modules.OfType<SysmemKernel>().First();
        byte[] state = sysmem.SystemState();
        if (AppListInfo(sysmem, state) is { } applications)
        {
            notes.Add(CoreNote("APP_LIST_INFO", NoteAppListInfo, 6, applications));
        }

        notes.Add(CoreNote("DEVICE_INFO", NoteDeviceInfo, 6, DeviceInfo(state)));
        notes.Add(CoreNote("SYS_DEVICE_INFO", NoteSystemDeviceInfo, 0x11, SystemDeviceInfo()));
    }

    private byte[] BudgetInfo()
    {
        List<int> budgets = Processmgr.BudgetUids();
        using var body = new MemoryStream();
        using var writer = new BinaryWriter(body);
        writer.Write(budgets.Count);
        foreach (int uid in budgets)
        {
            byte[] info = Processmgr.BudgetInfo(uid) ?? new byte[0x480];
            int partitions = BinaryPrimitives.ReadInt32LittleEndian(info.AsSpan(0x28));
            writer.Write(0);
            writer.Write(info, 4, 0x24);
            writer.Write(partitions);
            for (int i = 0; i < partitions; i++)
            {
                writer.Write(BudgetPartition(info.AsSpan(0x2C + i * 0xD0, 0xD0)));
            }
        }

        writer.Write(new byte[BudgetReserve]);
        writer.Flush();
        return body.ToArray();
    }

    /// <summary>A partition's record: the name is the first 0x20 bytes of <paramref name="partition"/>, sysmem's information
    /// of it follows.</summary>
    private static byte[] BudgetPartition(ReadOnlySpan<byte> partition)
    {
        ReadOnlySpan<byte> info = partition[0x20..];
        byte[] record = new byte[0x210];
        info.Slice(4, 4).CopyTo(record.AsSpan(4));
        partition[..0x20].CopyTo(record.AsSpan(8));
        info.Slice(0xC, 4).CopyTo(record.AsSpan(0x28));
        int chunks = Math.Min(BinaryPrimitives.ReadInt32LittleEndian(info[0x20..]), DumpedChunks);
        BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(0x2C), chunks);
        for (int i = 0; i < chunks; i++)
        {
            Span<byte> chunk = record.AsSpan(0x30 + i * 0x3C, 0x3C);
            info.Slice(0x24 + i * 8, 8).CopyTo(chunk[4..]);
            info.Slice(0x10, 8).CopyTo(chunk[0xC..]);
            info.Slice(0x1C, 4).CopyTo(chunk[0x14..]);
        }

        return record;
    }

    /// <summary>Null without an application.</summary>
    private static byte[]? AppListInfo(SysmemKernel sysmem, byte[] state)
    {
        List<int> ids = Filled(state.AsSpan(0, AppMgrShell.SystemStateSlots * 4));
        if (ids.Count == 0)
        {
            return null;
        }

        using var body = new MemoryStream();
        using var writer = new BinaryWriter(body);
        writer.Write(ids.Count);
        foreach (int id in ids)
        {
            byte[] record = new byte[0x4C];
            byte[] info = sysmem.ApplicationInfo(id);
            info.AsSpan(0, 0x10).CopyTo(record.AsSpan(4));
            info.AsSpan(0x14, 0x20).CopyTo(record.AsSpan(0x14));
            info.AsSpan(0x10, 4).CopyTo(record.AsSpan(0x34));
            info.AsSpan(0x34, 0x10).CopyTo(record.AsSpan(0x38));
            ReadOnlySpan<byte> path = info.AsSpan(0x44, 0x100);
            int end = path.IndexOf((byte)0);
            path = end < 0 ? path : path[..end];
            BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(0x48), path.Length);
            writer.Write(record);
            writer.Write(path);
            writer.Write(new byte[Align4(path.Length) - path.Length]);
        }

        writer.Write(new byte[AppListReserve]);
        writer.Flush();
        return body.ToArray();
    }

    private static byte[] DeviceInfo(byte[] state)
    {
        using var body = new MemoryStream();
        using var writer = new BinaryWriter(body);
        writer.Write(0);
        writer.Write(state, 0x40, 0x28);
        writer.Write(state, 0xE8, 0x10);
        for (int list = 0; list < 2; list++)
        {
            List<int> pids = Filled(state.AsSpan(0x68 + list * 0x40, 0x40));
            writer.Write(pids.Count);
            pids.ForEach(writer.Write);
        }

        writer.Write(new byte[DeviceReserve]);
        writer.Flush();
        return body.ToArray();
    }

    /// <summary>The words up to the first -1.</summary>
    private static List<int> Filled(ReadOnlySpan<byte> words)
    {
        List<int> values = [];
        for (int offset = 0; offset < words.Length; offset += 4)
        {
            int value = BinaryPrimitives.ReadInt32LittleEndian(words[offset..]);
            if (value == -1)
            {
                break;
            }

            values.Add(value);
        }

        return values;
    }
}
