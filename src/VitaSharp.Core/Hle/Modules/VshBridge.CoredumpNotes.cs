using System.Buffers.Binary;
using System.Text;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Loader;
using VitaSharp.Core.Memory;
using VitaSharp.Core.SaveState;

namespace VitaSharp.Core.Hle.Modules;

// The firmware's notes of a .psp2dmp (os0:bootimage SceCoredump 3.74, read in the module, study only). Every note is
// built by the module's note header (0x81011774): namesz 0x10, descsz = the note's size - 0x1C, the type, the name in
// 16 bytes, and the descriptor, which starts with the note's version word. The notes written here, with the module's
// type, version and record layout:
//   SYSTEM_INFO 0x1001 v4: a 0x5C-byte record (0x810017bc): +4 and +0xC the system software version (0x03740011),
//     +0x14 16 bytes of console id (zero on a unit that is not a tool/QA unit), +0x24 the unit kind (0 retail, 1 tool,
//     2 development kit, 3 testing kit), +0x28 the DIP switches word, +0x2C flags, +0x30 whether QA flags are set.
//   PROCESS_INFO 0x1002 v1: VshBridge.CoredumpSystemNotes.cs, with the notes of the system's data.
//   THREAD_INFO 0x1003 v0x12: the thread count, then a 200-byte record per thread (0x8100205c): +0 its size, +4 the
//     thread uid, +8 its name, +0x28 attributes, +0x2C status, +0x30 entry, +0x34 stack, +0x38 stack size, +0x3C
//     initial and +0x40 current priority, +0x44 affinity, +0x74 the module's state code, +0x9C the pc. A thread whose
//     record the crash path handed in (NID_EF20949F) uses that record instead (0x810126a8).
//   THREAD_REG_INFO 0x1004 v0x11: the thread count, then a 0x178-byte record per thread (0x81002f40): +0 its size,
//     +4 the uid, +8 r0-r15, +0x48 cpsr, +0x4C fpscr, +0x54 d0-d31.
//   MODULE_INFO 0x1005 v1: the module count, then per module (0x81003860 / 0x8100ae2c) a 0x50-byte record (+4 uid,
//     +8 module nid, +0xC attributes, +0x12 version, +0x24 the name in 0x1A bytes, +0x4C the segment count), a
//     0x14-byte record per segment (+4 flags, +8 address, +0xC memory size, +0x10 file size) and 0x10 bytes of the
//     exception tables (exidx start/end, extab start/end).
//   LIBRARY_INFO 0x1006 v6: the library count, then per library (0x81003a10) a 0x24-byte record (+4 the library uid
//     or -1, +8 the library nid, +0xC the function count, +0x14 the variable count, +0x18 the TLS count, +0x20 the
//     owner module), an 8-byte entry per function (nid, address) and a word per variable.
//   META_DATA_INFO 0x1019 v2: the module count, then per module (0x8100af44) its uid, the size of its metadata segment
//     and the segment padded to 4; 0x400 zeros.
//   MEM_BLK_INFO 0x1007 v1: the block count, then a 0x48-byte record per block (0x81003c14): +4 its uid, +8 the name
//     in 32 bytes, +0x28 the memory type, +0x2C the address, +0x30 the size.
//   FILE_INFO 0x1009 v5: the file count, then per open file (0x81003e48) a 0x48-byte record (+4 the fd, +8 the
//     position, +0x10 the size), then the path and the mount path, each with its length and padded to 4.
//   KERNEL_INFO 0x3000 v8: 8 bytes (0, the text length), then the kernel's text.
// STACK_INFO and the notes of the synchronization objects are in VshBridge.CoredumpSyncNotes.cs.
public sealed partial class VshBridge
{
    internal const uint NoteSystemInfo = 0x1001, NoteProcessInfo = 0x1002, NoteThreadInfo = 0x1003,
        NoteThreadRegInfo = 0x1004, NoteModuleInfo = 0x1005, NoteLibraryInfo = 0x1006, NoteMemBlockInfo = 0x1007,
        NoteFileInfo = 0x1009, NoteMetaDataInfo = 0x1019, NoteKernelInfo = 0x3000;

    const int ThreadRecordSize = 200, ThreadRegRecordSize = 0x178, MemBlockRecordSize = 0x48, FileRecordSize = 0x48;
    const int CrashThreadSlots = 0xC0;

    /// <summary>The thread records the crash path handed in (NID_EF20949F): a ring of 0xC0 (pid, uid, record).</summary>
    [SnapshotIgnore]
    private readonly (int Pid, int Uid, byte[] Record)[] _crashThreads = new (int, int, byte[])[CrashThreadSlots];

    [SnapshotIgnore]
    private int _nextCrashThread;

    /// <summary>NID_EF20949F's work: keeps the 200-byte thread record of a crashed thread (the request's +4 thread uid,
    /// +8 pid, the rest its thread info) in the next of the 0xC0 slots (back to the first after the last).</summary>
    private void RememberCrashThread(uint request)
    {
        int uid = (int)GuestMemory.R32(request + 4);
        int pid = (int)GuestMemory.R32(request + 8);
        byte[] record = new byte[ThreadRecordSize];
        if (ThreadOf(pid, uid) is { } thread)
        {
            FillThreadRecord(record, thread);
        }
        else
        {
            record[0] = ThreadRecordSize;
            BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(4), uid);
        }

        lock (_crashThreads)
        {
            _crashThreads[_nextCrashThread] = (pid, uid, record);
            _nextCrashThread = (_nextCrashThread + 1) % CrashThreadSlots;
        }
    }

    private GuestThread? ThreadOf(int pid, int uid)
    {
        Emulator process = (pid == 0 ? null : Emu.Vita.ByPid(pid)) ?? Emu;
        foreach (GuestThread thread in process.Kernel.Threads)
        {
            if (thread.Uid == uid)
            {
                return thread;
            }
        }

        return null;
    }

    /// <summary>The note: the module's 0x20-byte header (namesz 0x10, descsz, type, name, version) and the body, padded
    /// to 4.</summary>
    internal static byte[] CoreNote(string name, uint type, uint version, ReadOnlySpan<byte> body)
    {
        int size = 0x20 + Align4(body.Length);
        byte[] note = new byte[size];
        Span<byte> span = note;
        BinaryPrimitives.WriteUInt32LittleEndian(span, 0x10);
        BinaryPrimitives.WriteUInt32LittleEndian(span[4..], (uint)(size - 0x1C));
        BinaryPrimitives.WriteUInt32LittleEndian(span[8..], type);
        Encoding.ASCII.GetBytes(name, span.Slice(0xC, Math.Min(name.Length, 15)));
        BinaryPrimitives.WriteUInt32LittleEndian(span[0x1C..], version);
        body.CopyTo(span[0x20..]);
        return note;
    }

    /// <summary>The firmware's notes of a process's dump, in the order of the module's table (0x81015044).</summary>
    internal List<byte[]> FirmwareNotes(Emulator process, IReadOnlyList<GuestMemory.Block> blocks, CoredumpRequest request, CoredumpMemory memory)
    {
        List<GuestThread> threads = process.Kernel.Threads.OrderBy(t => t.Uid).ToList();
        List<byte[]> notes =
        [
            CoreNote("COREFILE_INFO", NoteCoreFileInfo, 1, CoreFileInfo(process)),
            CoreNote("THREAD_INFO", NoteThreadInfo, 0x12, ThreadInfo(process, threads)),
        ];
        AddSyncNotes(notes, process);
        notes.Add(CoreNote("THREAD_REG_INFO", NoteThreadRegInfo, 0x11, ThreadRegInfo(threads)));
        notes.Add(CoreNote("PROCESS_INFO", NoteProcessInfo, 1, ProcessInfo(process)));
        notes.Add(CoreNote("SYSTEM_INFO", NoteSystemInfo, 4, SystemInfo()));
        AddConsoleNotes(notes, process, request);
        if (threads.Count > 0)
        {
            notes.Add(CoreNote("STACK_INFO", NoteStackInfo, 4, StackInfo(threads)));
        }

        notes.Add(CoreNote("MODULE_INFO", NoteModuleInfo, 1, ModuleInfo(process)));
        notes.Add(CoreNote("LIBRARY_INFO", NoteLibraryInfo, 6, LibraryInfo(process)));
        AddMetaDataNote(notes, process);
        notes.Add(CoreNote("MEM_BLK_INFO", NoteMemBlockInfo, 1, MemBlockInfo(blocks)));
        notes.Add(CoreNote("FILE_INFO", NoteFileInfo, 5, FileInfo(process)));
        AddFiberNote(notes, process);
        AddUltNotes(notes, process);
        AddSystemNotes(notes, process, request.RunHandler, memory);
        notes.Add(CoreNote("KERNEL_INFO", NoteKernelInfo, 8, KernelInfo(process, threads.Count)));
        return notes;
    }

    private byte[] SystemInfo()
    {
        byte[] body = new byte[0x5C];
        Span<byte> span = body;
        BinaryPrimitives.WriteUInt32LittleEndian(span[4..], SystemMisc.SystemSwVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(span[0xC..], SystemMisc.SystemSwVersion);
        // +0x24 the unit kind: 0, a retail unit (the emulated console is one)
        return body;
    }

    private byte[] ThreadInfo(Emulator process, List<GuestThread> threads)
    {
        byte[] body = new byte[4 + threads.Count * ThreadRecordSize];
        BinaryPrimitives.WriteInt32LittleEndian(body, threads.Count);
        for (int i = 0; i < threads.Count; i++)
        {
            Span<byte> record = body.AsSpan(4 + i * ThreadRecordSize, ThreadRecordSize);
            if (CrashRecord(process.Pid, threads[i].Uid) is { } crashed)
            {
                crashed.CopyTo(record);
            }
            else
            {
                FillThreadRecord(record, threads[i]);
            }
        }

        return body;
    }

    private byte[]? CrashRecord(int pid, int uid)
    {
        lock (_crashThreads)
        {
            foreach ((int Pid, int Uid, byte[] Record) slot in _crashThreads)
            {
                if (slot.Record != null && slot.Uid == uid && (slot.Pid == pid || slot.Pid == 0))
                {
                    return slot.Record;
                }
            }
        }

        return null;
    }

    /// <summary>The module's state code (+0x74) for a thread status (0x8100205c's switch).</summary>
    private static byte ThreadStateCode(ThreadStatus status) => status switch
    {
        ThreadStatus.Running => 0,
        ThreadStatus.Ready => 1,
        ThreadStatus.Standby => 1,
        ThreadStatus.Waiting => 3,
        ThreadStatus.Dormant => 4,
        ThreadStatus.Dead => 2,
        ThreadStatus.Suspended => 7,
        _ => 0,
    };

    private static unsafe void FillThreadRecord(Span<byte> record, GuestThread thread)
    {
        record.Clear();
        record[0] = ThreadRecordSize;
        BinaryPrimitives.WriteInt32LittleEndian(record[4..], thread.Uid);
        Encoding.ASCII.GetBytes(Truncate(thread.Name, 31), record.Slice(8, 0x20));
        BinaryPrimitives.WriteUInt32LittleEndian(record[0x28..], thread.Attr);
        BinaryPrimitives.WriteUInt32LittleEndian(record[0x2C..], (uint)thread.Status);
        BinaryPrimitives.WriteUInt32LittleEndian(record[0x30..], thread.Entry);
        BinaryPrimitives.WriteUInt32LittleEndian(record[0x34..], thread.StackAddr);
        BinaryPrimitives.WriteUInt32LittleEndian(record[0x38..], thread.StackSize);
        BinaryPrimitives.WriteInt32LittleEndian(record[0x3C..], thread.InitPriority);
        BinaryPrimitives.WriteInt32LittleEndian(record[0x40..], thread.Priority);
        BinaryPrimitives.WriteInt32LittleEndian(record[0x44..], thread.Affinity);
        record[0x74] = ThreadStateCode(thread.Status);
        BinaryPrimitives.WriteUInt32LittleEndian(record[0x9C..], thread.Core.State->R[15]);
    }

    private static unsafe byte[] ThreadRegInfo(List<GuestThread> threads)
    {
        byte[] body = new byte[4 + threads.Count * ThreadRegRecordSize];
        BinaryPrimitives.WriteInt32LittleEndian(body, threads.Count);
        for (int i = 0; i < threads.Count; i++)
        {
            Span<byte> record = body.AsSpan(4 + i * ThreadRegRecordSize, ThreadRegRecordSize);
            Cpu.CpuState* state = threads[i].Core.State;
            BinaryPrimitives.WriteUInt32LittleEndian(record, ThreadRegRecordSize);
            BinaryPrimitives.WriteInt32LittleEndian(record[4..], threads[i].Uid);
            for (int r = 0; r < 16; r++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(record[(8 + r * 4)..], state->R[r]);
            }

            BinaryPrimitives.WriteUInt32LittleEndian(record[0x48..], state->Cpsr);
            BinaryPrimitives.WriteUInt32LittleEndian(record[0x4C..], state->Fpscr);
            for (int d = 0; d < 32; d++)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(record[(0x54 + d * 8)..], state->D[d]);
            }
        }

        return body;
    }

    private static List<LoadedModule> UserModules(Emulator process) =>
        process.Kernel.Modules.Values.Where(m => !m.IsKernel).OrderBy(m => m.Uid).ToList();

    /// <summary>Adds META_DATA_INFO: every user module has an entry, one without metadata of size 0.</summary>
    private static void AddMetaDataNote(List<byte[]> notes, Emulator process)
    {
        const int Reserve = 0x400;
        ModulemgrKernel modulemgr = process.Hle.Modules.OfType<ModulemgrKernel>().First();
        using var body = new MemoryStream();
        using var writer = new BinaryWriter(body);
        int count = 0;
        writer.Write(0);
        uint words = process.Memory.Alloc(8, "kernel:coredump-metadata", MemoryRegion.Kernel);
        try
        {
            foreach (LoadedModule module in UserModules(process))
            {
                int result = modulemgr.ksceKernelGetMetaDataForDebuggerThroughEntry(process.Pid, module.Uid, words, words + 4);
                if (result is not (0 or SceError.MODULEMGR_NOENT))
                {
                    continue;
                }

                int size = (int)GuestMemory.R32(words + 4);
                writer.Write(module.Uid);
                writer.Write(size);
                writer.Write(size == 0 ? [] : GuestMemory.ReadSpan(GuestMemory.R32(words), size));
                writer.Write(new byte[Align4(size) - size]);
                count++;
            }
        }
        finally
        {
            process.Memory.Free(words);
        }

        if (count == 0)
        {
            return;
        }

        writer.Write(new byte[Reserve]);
        writer.Flush();
        byte[] data = body.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(data, count);
        notes.Add(CoreNote("META_DATA_INFO", NoteMetaDataInfo, 2, data));
    }

    private static byte[] ModuleInfo(Emulator process)
    {
        List<LoadedModule> modules = UserModules(process);
        using var body = new MemoryStream();
        using var writer = new BinaryWriter(body);
        writer.Write(modules.Count);
        foreach (LoadedModule module in modules)
        {
            List<int> segments = module.Segments.Keys.Order().ToList();
            byte[] record = new byte[0x50];
            Span<byte> span = record;
            BinaryPrimitives.WriteInt32LittleEndian(span[4..], module.Uid);
            BinaryPrimitives.WriteUInt32LittleEndian(span[8..], module.ModuleNid);
            BinaryPrimitives.WriteUInt16LittleEndian(span[0xC..], module.Attributes);
            BinaryPrimitives.WriteUInt16LittleEndian(span[0x12..], module.Version);
            Encoding.ASCII.GetBytes(Truncate(module.Name, 0x19), span.Slice(0x24, 0x1A));
            BinaryPrimitives.WriteInt32LittleEndian(span[0x4C..], segments.Count);
            writer.Write(record);
            foreach (int index in segments)
            {
                SegmentInfo segment = module.Segments[index];
                (uint Flags, uint MemSz, uint FileSz) flags = module.SegmentFlags.GetValueOrDefault(index, (0u, segment.Size, segment.Size));
                writer.Write(0u);
                writer.Write(flags.Flags);
                writer.Write(segment.Address);
                writer.Write(flags.MemSz);
                writer.Write(flags.FileSz);
            }

            writer.Write(module.ExidxTop);
            writer.Write(module.ExidxEnd);
            writer.Write(module.ExtabTop);
            writer.Write(module.ExtabEnd);
        }

        writer.Flush();
        return body.ToArray();
    }

    private static byte[] LibraryInfo(Emulator process)
    {
        List<(LoadedModule Module, ExportLibrary Library)> libraries = [];
        foreach (LoadedModule module in UserModules(process))
        {
            foreach (ExportLibrary library in module.ExportLibraries)
            {
                libraries.Add((module, library));
            }
        }

        using var body = new MemoryStream();
        using var writer = new BinaryWriter(body);
        writer.Write(libraries.Count);
        foreach ((LoadedModule module, ExportLibrary library) in libraries)
        {
            int functions = Math.Min(library.FuncCount, Math.Min(library.Nids.Length, library.Entries.Length));
            int variables = Math.Min(library.Nids.Length, library.Entries.Length) - functions;
            writer.Write(0u);
            writer.Write(-1);                // no library uid (the module's -1 without bit 0x40000000)
            writer.Write(library.LibNid);
            writer.Write(functions);
            writer.Write(0u);
            writer.Write(variables);
            writer.Write(0);                 // TLS entries
            writer.Write(0u);
            writer.Write(module.Uid);
            for (int i = 0; i < functions; i++)
            {
                writer.Write(library.Nids[i]);
                writer.Write(library.Entries[i]);
            }

            for (int i = functions; i < functions + variables; i++)
            {
                writer.Write(library.Entries[i]);
            }
        }

        writer.Flush();
        return body.ToArray();
    }

    private static byte[] MemBlockInfo(IReadOnlyList<GuestMemory.Block> blocks)
    {
        byte[] body = new byte[4 + blocks.Count * MemBlockRecordSize];
        BinaryPrimitives.WriteInt32LittleEndian(body, blocks.Count);
        for (int i = 0; i < blocks.Count; i++)
        {
            Span<byte> record = body.AsSpan(4 + i * MemBlockRecordSize, MemBlockRecordSize);
            GuestMemory.Block block = blocks[i];
            BinaryPrimitives.WriteInt32LittleEndian(record[4..], block.Owner);
            Encoding.ASCII.GetBytes(Truncate(block.Name, 31), record.Slice(8, 0x20));
            BinaryPrimitives.WriteUInt32LittleEndian(record[0x28..], (uint)block.Region);
            BinaryPrimitives.WriteUInt32LittleEndian(record[0x2C..], block.Address);
            BinaryPrimitives.WriteUInt32LittleEndian(record[0x30..], block.Size);
        }

        return body;
    }

    private static byte[] FileInfo(Emulator process)
    {
        List<(int Fd, string Path, long Position, long Size)> files = process.Hle.Modules.OfType<IoFileMgr>().FirstOrDefault()?.OpenFilesForDump() ?? [];
        using var body = new MemoryStream();
        using var writer = new BinaryWriter(body);
        writer.Write(files.Count);
        foreach ((int fd, string path, long position, long size) in files)
        {
            byte[] record = new byte[FileRecordSize];
            Span<byte> span = record;
            BinaryPrimitives.WriteInt32LittleEndian(span[4..], fd);
            BinaryPrimitives.WriteInt64LittleEndian(span[8..], position);
            BinaryPrimitives.WriteInt64LittleEndian(span[0x10..], size);
            writer.Write(record);
            int colon = path.IndexOf(':');
            WriteString(writer, path);
            WriteString(writer, colon > 0 ? path[..(colon + 1)] : "");
        }

        writer.Flush();
        return body.ToArray();
    }

    /// <summary>A string as the module writes it: its length with the terminator, the bytes, padded to 4.</summary>
    private static void WriteString(BinaryWriter writer, string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text + "\0");
        writer.Write(bytes.Length);
        writer.Write(bytes);
        writer.Write(new byte[Align4(bytes.Length) - bytes.Length]);
    }

    private static byte[] KernelInfo(Emulator process, int threadCount)
    {
        byte[] text = Encoding.UTF8.GetBytes($"VitaSharp kernel, system software 0x{SystemMisc.SystemSwVersion:X8}; dump of {process.Describe()}, {threadCount} threads\n");
        byte[] body = new byte[8 + text.Length];
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(4), text.Length);
        text.CopyTo(body, 8);
        return body;
    }

    private static string Truncate(string text, int length) => text.Length <= length ? text : text[..length];

    /// <summary>Reads the notes of a .psp2dmp's PT_NOTE back (name, type, descriptor with its version word).</summary>
    internal static List<(string Name, uint Type, byte[] Descriptor)> ReadCoreNotes(byte[] core)
    {
        List<(string, uint, byte[])> notes = [];
        uint phoff = BinaryPrimitives.ReadUInt32LittleEndian(core.AsSpan(0x1C));
        uint offset = BinaryPrimitives.ReadUInt32LittleEndian(core.AsSpan((int)phoff + 4));
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(core.AsSpan((int)phoff + 0x10));
        int position = (int)offset;
        int end = (int)(offset + size);
        while (position + 12 <= end)
        {
            int nameSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(core.AsSpan(position));
            int descriptorSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(core.AsSpan(position + 4));
            uint type = BinaryPrimitives.ReadUInt32LittleEndian(core.AsSpan(position + 8));
            string name = Encoding.ASCII.GetString(core, position + 12, nameSize).TrimEnd('\0');
            int descriptor = position + 12 + Align4(nameSize);
            notes.Add((name, type, core.AsSpan(descriptor, descriptorSize).ToArray()));
            position = descriptor + Align4(descriptorSize);
        }

        return notes;
    }
}
