using System.Buffers.Binary;
using System.Text;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Loader;
using VitaSharp.Core.Memory;

namespace VitaSharp.Core.Hle.Modules;

// The notes of a .psp2dmp with the system's data (os0:bootimage SceCoredump 3.74, read in the module, study only):
//   PROCESS_INFO 0x1002 v1: the process's 0x58-byte record (0x81001aa4), then its main module's path padded to 4, the
//     module's 16-byte fingerprint and an 8-byte budget word.
//   EXTNL_PROC_INFO 0x101E v6: the process count, then per process (0x8100fed0) a 0x5C-byte record (the same with one
//     more word at +8), the path and the fingerprint; 0x114 zeros. The kernel's process is in it only when the dumped
//     process is a system program.
//   USER_INFO 0x1022 v6: 0, the bytes written, then the 0x4000 bytes the process's core dump handler wrote
//     (sceCoredumpWriteUserData), only of a process that registered one. It is the program's own diagnostic data: the
//     module adds nothing of the console's account.
//   TTY_INFO 0x102A v8: 0, 0x1000, then the process's TTY text (zeros on a retail unit: SysmemKernel.ProcessTty).
//   SCREENSHOT_INFO 0x102B v8: 0, the framebuffer's memory block, width, height, pixel format, then 4 bytes per pixel
//     without the pitch's rest. A picture larger than 960x544 is left out.
//   EVENT_LOG_INFO 0x102C v9: 0, the record count (16 bits), 0, then 0x800 bytes of the event log.
//   GPU_ACT_INFO 0x2001 v8: the GPU's lockup count, the size, then up to 0x1000 bytes of its last commands.
//   TTY_INFO2 0x1031 v0x13: 0, 0x1000, then the kernel's TTY ring.
//   SUMMARY_INFO 0x102E v0x11: 0, the 50 entries of the module's table, then per entry its type, the size of its note
//     and the bytes written so far (0 for a note the dump does not have, and for the summary itself).
public sealed partial class VshBridge
{
    internal const uint NoteUserInfo = 0x1022, NoteTtyInfo = 0x102A, NoteExternalProcessInfo = 0x101E, NoteScreenshotInfo = 0x102B, NoteEventLogInfo = 0x102C,
        NoteGpuActivityInfo = 0x2001, NoteTtyInfo2 = 0x1031, NoteSummaryInfo = 0x102E;

    const int ProcessRecordSize = 0x58, ExternalProcessReserve = 0x114, EventLogDumpSize = 0x800, UserDataSize = 0x4000, TtyDumpSize = 0x1000,
        GpuActivityMaxSize = 0x1000, ScreenshotMaxWidth = 960, ScreenshotMaxHeight = 544;

    /// <summary>The module's table of notes (0x81015044): the types in the order of the file.</summary>
    private static readonly uint[] NoteTable =
    [
        0x1000, 0x1003, 0x100A, 0x100B, 0x100C, 0x100D, 0x1010, 0x1011, 0x1013, 0x1014, 0x1015, 0x1016, 0x1030, 0x1004,
        0x1002, 0x1001, 0x101C, 0x101A, 0x101D, 0x101B, 0x1005, 0x1006, 0x1019, 0x4002, 0x4003, 0x1007, 0x1009, 0x1017,
        0x1018, 0x101E, 0x101F, 0x1020, 0x1021, 0x102F, 0x1022, 0x1023, 0x1024, 0x1029, 0x1028, 0x1027, 0x1025, 0x1026,
        0x102A, 0x102B, 0x102C, 0x102D, 0x2000, 0x2001, 0x1031, 0x102E,
    ];

    private ProcessmgrKernel Processmgr => Emu.Hle.Modules.OfType<ProcessmgrKernel>().First();

    /// <summary>The notes of the system's data, in the order of the module's table.</summary>
    private void AddSystemNotes(List<byte[]> notes, Emulator process, bool runHandler, CoredumpMemory memory)
    {
        notes.Add(CoreNote("EXTNL_PROC_INFO", NoteExternalProcessInfo, 6, ExternalProcessInfo(process)));
        AddSystemProgramNotes(notes, process);
        if (runHandler && UserInfo(process) is { } user)
        {
            notes.Add(CoreNote("USER_INFO", NoteUserInfo, 6, user));
        }

        AddUltSyncNotes(notes, process);
        notes.Add(CoreNote("TTY_INFO", NoteTtyInfo, 8, TtyInfo(process)));
        if (ScreenshotInfo(process) is { } screenshot)
        {
            notes.Add(CoreNote("SCREENSHOT_INFO", NoteScreenshotInfo, 8, screenshot));
        }

        notes.Add(CoreNote("EVENT_LOG_INFO", NoteEventLogInfo, 9, EventLogInfo()));
        notes.Add(CoreNote("GPU_ACT_INFO", NoteGpuActivityInfo, 8, GpuActivityInfo()));
        notes.Add(CoreNote("TTY_INFO2", NoteTtyInfo2, 0x13, TtyInfo2()));
        notes.Add(CoreNote("SUMMARY_INFO", NoteSummaryInfo, 0x11, SummaryInfo(notes, memory)));
    }

    /// <summary>What the process's core dump handler writes while it runs; null without a handler.</summary>
    private static byte[]? UserInfo(Emulator process)
    {
        // the process's own modules: its process object is the one its registration wrote
        ProcessmgrKernel processmgr = process.Hle.Modules.OfType<ProcessmgrKernel>().First();
        if (processmgr.NID_A1CF74FAThroughEntry(process.Pid) != 1)
        {
            return null;
        }

        SystemSoftware software = process.Hle.Modules.OfType<SystemSoftware>().First();
        software.BeginCoredumpUserData(UserDataSize);
        processmgr.RunCoredumpHandler(process);
        byte[] data = software.EndCoredumpUserData(out int written);
        byte[] body = new byte[8 + UserDataSize];
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(4), written);
        data.CopyTo(body, 8);
        return body;
    }

    private byte[] TtyInfo(Emulator process)
    {
        byte[] body = new byte[8 + TtyDumpSize];
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(4), TtyDumpSize);
        SysmemKernel sysmem = (Emu.Vita.KernelProcess ?? Emu).Hle.Modules.OfType<SysmemKernel>().First();
        sysmem.ProcessTty(process.Pid, TtyDumpSize).CopyTo(body, 8);
        return body;
    }

    private byte[] ProcessInfo(Emulator process)
    {
        using var body = new MemoryStream();
        using var writer = new BinaryWriter(body);
        WriteProcess(writer, process.Pid, process, process, external: false);
        writer.Write(0xFFul); // the budget word without one
        writer.Flush();
        return body.ToArray();
    }

    private byte[] ExternalProcessInfo(Emulator dumped)
    {
        List<Emulator?> processes = Emu.Vita.Processes.Where(p => !p.IsKernelProcess).OrderBy(p => p.Pid).ToList<Emulator?>();
        if (Processmgr.ksceSblACMgrIsSystemProgramThroughEntry(dumped.Pid) != 0)
        {
            processes.Insert(0, null);
        }

        using var body = new MemoryStream();
        using var writer = new BinaryWriter(body);
        writer.Write(processes.Count);
        foreach (Emulator? process in processes)
        {
            WriteProcess(writer, process?.Pid ?? KernelSpace.KernelPid, process, dumped, external: true);
        }

        writer.Write(new byte[ExternalProcessReserve]);
        writer.Flush();
        return body.ToArray();
    }

    /// <summary>A process's record, its main module's path and fingerprint. Null is the kernel's process.</summary>
    private void WriteProcess(BinaryWriter writer, int pid, Emulator? process, Emulator dumped, bool external)
    {
        byte[] record = new byte[ProcessRecordSize];
        byte[] info = Processmgr.DumpInfo(pid) ?? new byte[0xE8];
        uint InfoWord(int offset) => BinaryPrimitives.ReadUInt32LittleEndian(info.AsSpan(offset));
        void Put(int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(offset), value);

        uint state = InfoWord(0x10) & 0xFF;
        Put(4, InfoWord(4));
        Put(8, ProcessFlags(pid, state));
        info.AsSpan(0x30, 0x20).CopyTo(record.AsSpan(0xC));
        Put(0x30, InfoWord(0x1C));
        Put(0x34, InfoWord(0x28));
        Put(0x38, process?.MainModule?.ModuleNid ?? 0);
        Put(0x3C, InfoWord(0x14) == KernelSpace.KernelPid ? 0xFFFFFFFF : InfoWord(0x14));
        if (!ReferenceEquals(process, dumped))
        {
            (record[0x44], record[0x46]) = StateCodes(state);
        }

        writer.Write(record, 0, 8);
        if (external)
        {
            // one more word, which only a system program's dump has
            writer.Write(Processmgr.ksceSblACMgrIsSystemProgramThroughEntry(dumped.Pid) != 0 ? InfoWord(0x18) : 0);
        }

        writer.Write(record, 8, ProcessRecordSize - 8);
        LoadedModule? main = process?.MainModule;
        byte[] path = main == null ? [] : Encoding.UTF8.GetBytes(Truncate(main.Path, 0xFE) + "\0");
        writer.Write(path);
        writer.Write(new byte[Align4(path.Length) - path.Length]);
        writer.Write(main?.ImageHash ?? 0ul);
        writer.Write(0ul);
    }

    /// <summary>The record's flags: bit 0 always, bit 1 state 2, bit 2 a system program, bit 3 state 3 and bit 16 a process
    /// that may be dumped.</summary>
    private uint ProcessFlags(int pid, uint state)
    {
        uint flags = 1;
        flags |= state == 2 ? 2u : 0;
        flags |= Processmgr.ksceSblACMgrIsSystemProgramThroughEntry(pid) != 0 ? 4u : 0;
        flags |= state == 3 ? 8u : 0;
        flags |= Emu.Hle.Modules.OfType<SystemServicesVsh>().First().SblAcMgrIsCoredumpAllowedThroughEntry(pid) != 0 ? 0x10000u : 0;
        return flags;
    }

    /// <summary>The module's codes of a process's state (0x810059f8's switch); the dumped process has its crash there.</summary>
    private static (byte First, byte Second) StateCodes(uint state) => state switch
    {
        1 or 2 or 3 => (3, 1),
        0x11 => (1, 1),
        0x12 => (4, 2),
        0x13 => (3, 3),
        0x14 => (4, 3),
        0x15 => (2, 3),
        0x16 => (1, 2),
        _ => (0, 0),
    };

    /// <summary>The picture the process shows; null when it shows none, or one larger than the panel.</summary>
    private static byte[]? ScreenshotInfo(Emulator process)
    {
        if (process.Hle.Modules.OfType<Display>().FirstOrDefault()?.Current is not { } frame
            || frame.Width > ScreenshotMaxWidth || frame.Height > ScreenshotMaxHeight)
        {
            return null;
        }

        int row = (int)frame.Width * 4;
        byte[] body = new byte[0x14 + row * (int)frame.Height];
        // +4 the framebuffer's memory block: VitaSharp's display keeps none
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(8), frame.Width);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(0xC), frame.Height);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(0x10), (uint)frame.Format);
        using (AddressSpace.Use(process.Space))
        {
            for (int y = 0; y < (int)frame.Height; y++)
            {
                uint source = frame.Address + (uint)y * frame.Pitch * 4;
                if (!GuestMemory.IsMapped(source) || !GuestMemory.IsMapped(source + (uint)row - 1))
                {
                    return null;
                }

                GuestMemory.ReadSpan(source, row).CopyTo(body.AsSpan(0x14 + y * row));
            }
        }

        return body;
    }

    private byte[] EventLogInfo()
    {
        byte[] body = new byte[8 + EventLogDumpSize];
        Emu.Hle.Modules.OfType<SystemServicesVsh>().First().CopyEventLog(body.AsSpan(8), out int records);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(4), (ushort)records);
        return body;
    }

    private byte[] GpuActivityInfo()
    {
        (int lockups, byte[] commands) = Emu.Hle.Modules.OfType<GpuEs4>().First().CoreDumpActivity();
        int size = Math.Min(commands.Length, GpuActivityMaxSize);
        byte[] body = new byte[8 + size];
        BinaryPrimitives.WriteInt32LittleEndian(body, lockups);
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(4), commands.Length);
        commands.AsSpan(0, size).CopyTo(body.AsSpan(8));
        return body;
    }

    private byte[] TtyInfo2()
    {
        byte[] body = new byte[8 + TtyDumpSize];
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(4), TtyDumpSize);
        Emu.Hle.Modules.OfType<SysmemKernel>().First().CopyTty(body.AsSpan(8));
        return body;
    }

    private static byte[] SummaryInfo(List<byte[]> notes, CoredumpMemory memory)
    {
        byte[] body = new byte[8 + NoteTable.Length * 12];
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(4), NoteTable.Length);
        for (int i = 0; i < NoteTable.Length; i++)
        {
            uint type = NoteTable[i];
            Span<byte> record = body.AsSpan(8 + i * 12, 12);
            int size = notes.Find(n => BinaryPrimitives.ReadUInt32LittleEndian(n.AsSpan(8)) == type)?.Length ?? 0;
            size = type == memory.Type ? (int)memory.Size : size;
            BinaryPrimitives.WriteUInt32LittleEndian(record, type);
            BinaryPrimitives.WriteInt32LittleEndian(record[4..], type == NoteSummaryInfo ? 0x20 + body.Length : size);
            BinaryPrimitives.WriteInt32LittleEndian(record[8..], size);
        }

        return body;
    }
}
