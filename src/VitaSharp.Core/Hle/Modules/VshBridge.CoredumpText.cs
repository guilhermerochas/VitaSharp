using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;

namespace VitaSharp.Core.Hle.Modules;

// The notes of a .psp2dmp as text, for the F8 capture (Capture/SessionCapture.cs): the same records the core file has
// (VshBridge.CoredumpNotes.cs and the files it names), read while the process runs. Nothing is suspended and no code of the
// game runs, so the notes are of slightly different moments. Left out: what holds the game's memory (the modules' metadata, the
// queued items of libult, the GPU's commands), the pictures (the capture has the frames), USER_INFO and TTY_INFO (a handler
// runs to write them), and the notes about the dump, the console and the other processes (context.txt has those). Only numbers and texts that go through the capture's
// privacy filter are written, never raw bytes.
public sealed partial class VshBridge
{
    /// <summary>The text of a note's field without the personal items; true: the field may hold only its beginning.</summary>
    internal delegate string NoteTextFilter(string text, bool cut);

    // a field: its name, its offset in the record (hexadecimal) and, for a text, "s" and its size
    const string ThreadFields = "uid@4 name@8s20 attributes@28 status@2C entry@30 stack@34 stack-size@38 initial-priority@3C priority@40 affinity@44 state@74 pc@9C";
    const string RegisterFields = "uid@4 r0@8 r1@C r2@10 r3@14 r4@18 r5@1C r6@20 r7@24 r8@28 r9@2C r10@30 r11@34 r12@38 sp@3C lr@40 pc@44 cpsr@48 fpscr@4C";
    const string StackFields = "uid@4 peak@8 used@C";
    const string ModuleFields = "uid@4 nid@8 name@24s1A segments@4C";
    const string SegmentFields = "flags@4 address@8 memory-size@C file-size@10";
    const string ExceptionTableFields = "exidx@0 exidx-end@4 extab@8 extab-end@C";
    const string LibraryFields = "nid@8 functions@C variables@14 module@20";
    const string BlockFields = "owner@4 name@8s20 type@28 address@2C size@30";
    const string FileFields = "fd@4 position@8 size@10";
    const string ProcessFields = "pid@4 flags@8 name@Cs20 module-nid@38 parent@3C";
    const string EventLogFields = "codes@14 pid@18 thread@1C time@30 value@38 data-size@3C";
    const string UltRuntimeFields = "address@4 name@8s20 threads@30";
    const string UltThreadFields = "address@4 name@8s20 state@28";

    const int ModuleRecordSize = 0x50, SegmentRecordSize = 0x14, ExceptionTableSize = 0x10, LibraryRecordSize = 0x24, FiberNameMax = 31;

    /// <summary>The notes of <paramref name="process"/> as it runs. A note that cannot be read says why, and the others
    /// follow.</summary>
    internal string LiveNotes(Emulator process, NoteTextFilter filter)
    {
        var text = new StringBuilder();
        List<GuestThread> threads = process.Kernel.Threads.OrderBy(t => t.Uid).ToList();
        void Note(string name, Action write)
        {
            text.Append('[').Append(name).AppendLine("]");
            try
            {
                write();
            }
            catch (Exception e)
            {
                text.AppendLine(CultureInfo.InvariantCulture, $"  not read: {e.GetType().Name}: {filter(e.Message, false)}");
            }
        }

        void Records(byte[] body, int size, string fields)
        {
            for (int at = 4; at + size <= body.Length; at += size)
            {
                AppendRecord(text, body.AsSpan(at, size), fields, filter);
            }
        }

        using (AddressSpace.Use(process.Space))
        {
            Note("PROCESS_INFO", () => AppendRecord(text, ProcessInfo(process), ProcessFields, filter));
            Note("THREAD_INFO", () => Records(ThreadInfo(process, threads), ThreadRecordSize, ThreadFields));
            Note("THREAD_REG_INFO", () => Records(ThreadRegInfo(threads), ThreadRegRecordSize, RegisterFields));
            Note("STACK_INFO", () => Records(StackInfo(threads), StackRecordSize, StackFields));
            foreach (SyncNote note in SyncNotes)
            {
                Note(note.Name, () => AppendSyncNote(text, note, process, filter));
            }

            Note("FIBER_INFO", () => AppendFibers(text, process, filter));
            Note("ULT_INFO", () => AppendUltRuntimes(text, process, filter));
            foreach (UltSyncNote note in UltSyncNotes)
            {
                Note(note.Name, () => AppendUltSyncNote(text, note, process, filter));
            }

            Note("MODULE_INFO", () => AppendModules(text, ModuleInfo(process), filter));
            Note("LIBRARY_INFO", () => AppendLibraries(text, LibraryInfo(process), filter));
            Note("MEM_BLK_INFO", () => Records(MemBlockInfo(UserBlocks(process)), MemBlockRecordSize, BlockFields));
            Note("FILE_INFO", () => AppendFiles(text, FileInfo(process), filter));
            Note("EVENT_LOG_INFO", () => AppendEventLog(text, EventLogInfo(), filter));
            Note("TTY_INFO2", () => AppendTty(text, TtyInfo2().AsSpan(8), filter));
        }

        return text.ToString();
    }

    private static void AppendRecord(StringBuilder text, ReadOnlySpan<byte> record, string fields, NoteTextFilter filter)
    {
        text.Append(' ');
        foreach (string field in fields.Split(' '))
        {
            int at = field.IndexOf('@');
            string place = field[(at + 1)..];
            int size = place.IndexOf('s');
            int offset = int.Parse(size < 0 ? place : place[..size], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            text.Append(' ').Append(field, 0, at).Append('=');
            if (size < 0)
            {
                text.Append(CultureInfo.InvariantCulture, $"0x{BinaryPrimitives.ReadUInt32LittleEndian(record[offset..]):X}");
            }
            else
            {
                int length = int.Parse(place.AsSpan(size + 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                text.Append('\'').Append(FieldText(record.Slice(offset, length), filter)).Append('\'');
            }
        }

        text.AppendLine();
    }

    /// <summary>A text field on one line; one that fills its space may be cut.</summary>
    private static string FieldText(ReadOnlySpan<byte> field, NoteTextFilter filter)
    {
        int end = field.IndexOf((byte)0);
        ReadOnlySpan<byte> bytes = end < 0 ? field : field[..end];
        return OneLine(filter(Encoding.UTF8.GetString(bytes), bytes.Length >= field.Length - 1));
    }

    private static string OneLine(string value) => string.Concat(value.Select(c => char.IsControl(c) ? '?' : c));

    private static void AppendWords(StringBuilder text, string name, ReadOnlySpan<byte> words)
    {
        if (words.Length < 4)
        {
            return;
        }

        text.Append("    ").Append(name).Append(':');
        for (int at = 0; at + 4 <= words.Length; at += 4)
        {
            text.Append(CultureInfo.InvariantCulture, $" 0x{BinaryPrimitives.ReadUInt32LittleEndian(words[at..]):X}");
        }

        text.AppendLine();
    }

    /// <summary>The fields of a synchronization object's record before its waiting threads.</summary>
    private static string SyncFields(ThreadmgrKernel.DumpedClass dumped) => dumped switch
    {
        ThreadmgrKernel.DumpedClass.Semaphore => "uid@4 name@Cs20 attributes@2C initial@34 count@38 max@3C waiting@40",
        ThreadmgrKernel.DumpedClass.EventFlag => "uid@4 name@Cs20 attributes@2C initial@34 pattern@38 waiting@3C",
        ThreadmgrKernel.DumpedClass.Mutex => "uid@4 name@Cs20 attributes@2C initial@34 count@38 owner@3C waiting@40",
        ThreadmgrKernel.DumpedClass.LwMutex => "uid@4 name@8s20 attributes@28 work@2C initial@30 count@34 owner@38 waiting@3C",
        ThreadmgrKernel.DumpedClass.MsgPipe => "uid@4 name@Cs20 attributes@2C size@34 free@38 senders@3C receivers@40",
        ThreadmgrKernel.DumpedClass.Callback => "uid@4 thread@C name@10s20 attributes@30 function@38 argument@3C notified@40 notify-argument@44",
        ThreadmgrKernel.DumpedClass.Timer => "uid@4 name@Cs20 attributes@2C active@34 base@38 current@40 waiting@60",
        ThreadmgrKernel.DumpedClass.RwLock => "uid@4 name@Cs20 attributes@2C readers-waiting@34 writers-waiting@38",
        ThreadmgrKernel.DumpedClass.Cond => "uid@4 name@Cs20 attributes@2C mutex@34 waiting@38",
        ThreadmgrKernel.DumpedClass.LwCond => "uid@4 name@8s20 attributes@28 mutex@30 waiting@34",
        _ => "uid@4 name@Cs20 attributes@2C pattern@30 waiting@3C",
    };

    private void AppendSyncNote(StringBuilder text, SyncNote note, Emulator process, NoteTextFilter filter)
    {
        ThreadmgrKernel threadmgr = Emu.Hle.Modules.OfType<ThreadmgrKernel>().First();
        List<int> records = [];
        byte[] body = SyncNoteBody(threadmgr, note, process, threadmgr.DumpObjects(note.Class, process), records);
        foreach ((int start, int end) in Ranges(records, body.Length - note.Reserve))
        {
            ReadOnlySpan<byte> record = body.AsSpan(start, end - start);
            int waiting = note.HeadSize;
            int tail = record.Length - (note.RecordSize - note.HeadSize);
            AppendRecord(text, record, SyncFields(note.Class), filter);
            AppendWords(text, note.WaiterSize == 8 ? "waiting (pid, thread)" : "waiting (thread)", record[waiting..tail]);
            AppendWords(text, "then", record[tail..]);
        }
    }

    private static IEnumerable<(int Start, int End)> Ranges(List<int> starts, int end)
    {
        for (int i = 0; i < starts.Count; i++)
        {
            yield return (starts[i], i + 1 < starts.Count ? starts[i + 1] : end);
        }
    }

    private static void AppendFibers(StringBuilder text, Emulator process, NoteTextFilter filter)
    {
        foreach ((string name, string state) in process.Hle.Modules.OfType<Fiber>().FirstOrDefault()?.FibersForCapture() ?? [])
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"  name='{OneLine(filter(name, name.Length >= FiberNameMax))}' {state}");
        }
    }

    private static void AppendUltRuntimes(StringBuilder text, Emulator process, NoteTextFilter filter)
    {
        DebugPerf objects = process.Hle.Modules.OfType<DebugPerf>().First();
        int count = objects.ksceUlobjMgr_BB11EB2FThroughEntry(process.Pid, 0, 0, 0, UlobjRuntimes);
        if (count <= 0)
        {
            return;
        }

        List<int> runtimes = [];
        byte[] body = UltInfo(objects, process, count, runtimes);
        foreach ((int start, int end) in Ranges(runtimes, body.Length))
        {
            AppendRecord(text, body.AsSpan(start, UltRuntimeRecordSize), UltRuntimeFields, filter);
            for (int at = start + UltRuntimeRecordSize; at < end; at += UltThreadRecordSize)
            {
                text.Append("  ");
                AppendRecord(text, body.AsSpan(at, UltThreadRecordSize), UltThreadFields, filter);
            }
        }
    }

    private static void AppendUltSyncNote(StringBuilder text, UltSyncNote note, Emulator process, NoteTextFilter filter)
    {
        DebugPerf objects = process.Hle.Modules.OfType<DebugPerf>().First();
        int count = objects.ksceUlobjMgr_BB11EB2FThroughEntry(process.Pid, 0, 0, 0, note.Kind);
        if (count <= 0)
        {
            return;
        }

        List<int> records = [];
        byte[] body = UltSyncInfo(objects, process, note, count, records);
        foreach ((int start, int end) in Ranges(records, body.Length - note.Reserve))
        {
            AppendRecord(text, body.AsSpan(start, note.RecordSize), "address@4 name@8s20", filter);
            AppendWords(text, "state", body.AsSpan(start + 0x28, note.RecordSize - 0x28));
            AppendWords(text, "threads", body.AsSpan(start + note.RecordSize, end - start - note.RecordSize));
        }
    }

    private static void AppendModules(StringBuilder text, byte[] body, NoteTextFilter filter)
    {
        int at = 4;
        while (at < body.Length)
        {
            AppendRecord(text, body.AsSpan(at, ModuleRecordSize), ModuleFields, filter);
            int segments = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(at + 0x4C));
            at += ModuleRecordSize;
            for (int i = 0; i < segments; i++)
            {
                text.Append("  ");
                AppendRecord(text, body.AsSpan(at, SegmentRecordSize), SegmentFields, filter);
                at += SegmentRecordSize;
            }

            text.Append("  ");
            AppendRecord(text, body.AsSpan(at, ExceptionTableSize), ExceptionTableFields, filter);
            at += ExceptionTableSize;
        }
    }

    private static void AppendLibraries(StringBuilder text, byte[] body, NoteTextFilter filter)
    {
        int at = 4;
        while (at < body.Length)
        {
            AppendRecord(text, body.AsSpan(at, LibraryRecordSize), LibraryFields, filter);
            int functions = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(at + 0xC));
            int variables = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(at + 0x14));
            at += LibraryRecordSize + functions * 8 + variables * 4;
        }
    }

    private static void AppendFiles(StringBuilder text, byte[] body, NoteTextFilter filter)
    {
        int at = 4;
        while (at < body.Length)
        {
            AppendRecord(text, body.AsSpan(at, FileRecordSize), FileFields, filter);
            at += FileRecordSize;
            for (int i = 0; i < 2; i++)
            {
                int length = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(at));
                string value = OneLine(filter(Encoding.UTF8.GetString(body, at + 4, length - 1), false));
                text.AppendLine(CultureInfo.InvariantCulture, $"    {(i == 0 ? "path" : "mount")}='{value}'");
                at += 4 + Align4(length);
            }
        }
    }

    /// <summary>The records' heads; their data is left out.</summary>
    private static void AppendEventLog(StringBuilder text, byte[] body, NoteTextFilter filter)
    {
        int count = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(4));
        int at = 8;
        for (int i = 0; i < count; i++)
        {
            AppendRecord(text, body.AsSpan(at), EventLogFields, filter);
            at += BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(at));
        }
    }

    /// <summary>The kernel's TTY ring, oldest text first; a full ring starts inside a line, which is left out.</summary>
    private static void AppendTty(StringBuilder text, ReadOnlySpan<byte> ring, NoteTextFilter filter)
    {
        bool full = ring[0] != 0;
        string tty = Encoding.UTF8.GetString(ring).Replace("\0", "", StringComparison.Ordinal);
        if (full)
        {
            int line = tty.IndexOf('\n');
            tty = line < 0 ? "" : tty[(line + 1)..];
        }

        if (tty.Length > 0)
        {
            text.AppendLine(filter(tty, false).TrimEnd());
        }
    }
}
