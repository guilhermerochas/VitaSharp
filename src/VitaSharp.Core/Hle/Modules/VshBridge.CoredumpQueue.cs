using System.Text;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using VitaSharp.Core.SaveState;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Hle.Modules;

// The dump queue of SceCoredump (os0:bootimage SceCoredump 3.74, read in the module, study only). A checked request
// (CoredumpRequestError) takes one of the module's two request slots (FUN_81006f10: both taken, 0x8001000C), gets the
// next dump id (from 1, back to 1 at 0x7FFFFFFF), and goes to the dump thread, which writes the process's core file
// "ux0:data/psp2core-<id>-0x<pid>-<title>.psp2dmp" (the module's format psp2core-%010u-0x%010x-%s; the dump id
// and the process id here) (written as .tmp, renamed when done) and frees the slot. A retail
// unit keeps no core file without the QA flag; the emulator keeps them only when asked: VITASHARP_COREDUMP_DIR names
// a host folder (never the user's data folder unless they name it) where the files go. Without it every checked
// request is refused as on a retail unit (0x80020008).
//
// The process is suspended while it is dumped, as the module's crash path does (ksceKernelSuspendProcess(pid, 0x11)
// before the request is queued, ksceKernelResumeProcess when the dump is written): its threads stop at their next safe
// point, so the registers and memory are those of a stopped process; a process that was already suspended stays so.
//
// The file is an ELF core (ET_CORE, EM_ARM): a PT_LOAD per piece of memory the request's mask asks for (its contents at the
// time of the dump: VshBridge.CoredumpMemory.cs) and a PT_NOTE with the firmware's notes (SYSTEM_INFO, PROCESS_INFO, THREAD_INFO, THREAD_REG_INFO,
// MODULE_INFO, LIBRARY_INFO, MEM_BLK_INFO, FILE_INFO, KERNEL_INFO: VshBridge.CoredumpNotes.cs; STACK_INFO and the
// synchronization objects: VshBridge.CoredumpSyncNotes.cs; the system: VshBridge.CoredumpSystemNotes.cs;
// libult's threads: VshBridge.CoredumpUltNotes.cs; the dump, the console and the fibers: VshBridge.CoredumpFileNotes.cs), then one "VITASHARP"
// note (type 1, text: the process and its threads with their registers) to read without tools.
public sealed partial class VshBridge
{
    /// <summary>SceCoredump: both request slots are taken (0x8001000C).</summary>
    const int COREDUMP_ERR_BUSY = unchecked((int)0x8001000C);

    const int CoredumpSlots = 2;

    /// <summary>The host folder the core files go to (<see cref="EnvVars.CoredumpDir"/>); null = none kept.</summary>
    [SnapshotIgnore]
    internal string? CoredumpDirectory = Environment.GetEnvironmentVariable(EnvVars.CoredumpDir) is { Length: > 0 } dir ? dir : null;

    /// <summary>Requests in the two slots (the dump thread frees them).</summary>
    [SnapshotIgnore]
    private int _coredumpSlotsTaken;

    [SnapshotIgnore]
    private int _nextDumpId = 1;

    /// <summary>The dumps queued and not written yet (tests wait on it).</summary>
    [SnapshotIgnore]
    private readonly List<Task> _coredumpWrites = new();

    /// <summary>Tests: holds the dump thread before it writes (the slots stay taken).</summary>
    [SnapshotIgnore]
    internal ManualResetEventSlim? CoredumpGate;

    /// <summary>A checked request: refused without a core folder, else queued in a free slot (or 0x8001000C).</summary>
    private int QueueCoredump(int pid, uint request)
    {
        if (CoredumpDirectory is not { } directory)
        {
            return SceError.ILLEGAL_PERMISSION;
        }

        int id;
        lock (_coredumpWrites)
        {
            if (_coredumpSlotsTaken >= CoredumpSlots)
            {
                return COREDUMP_ERR_BUSY;
            }

            _coredumpSlotsTaken++;
            id = _nextDumpId;
            _nextDumpId = _nextDumpId + 1 == 0x7FFFFFFF ? 1 : _nextDumpId + 1;
        }

        Emulator process = (pid == 0 ? null : Emu.Vita.ByPid(pid)) ?? Emu;
        CoredumpRequest details = CoredumpRequest.Read(request, DefaultDumpMask());
        ManualResetEventSlim? gate = CoredumpGate;
        bool suspendedHere = SuspendForDump(process);
        Task write = Task.Run(() =>
        {
            try
            {
                try
                {
                    gate?.Wait();
                    WriteCoreFile(directory, id, process, details);
                }
                finally
                {
                    if (suspendedHere)
                    {
                        process.Resume();
                        process.SuspendedForDump = false;
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"[coredump] dump {id} of {process.Describe()} not written: {e.Message}");
            }
            finally
            {
                lock (_coredumpWrites)
                {
                    _coredumpSlotsTaken--;
                }
            }
        });
        lock (_coredumpWrites)
        {
            _coredumpWrites.RemoveAll(t => t.IsCompleted);
            _coredumpWrites.Add(write);
        }

        return 0;
    }

    /// <summary>Suspends the process for its dump (the kernel's process is never suspended); true when this dump
    /// suspended it, so it resumes it when the file is written.</summary>
    private static bool SuspendForDump(Emulator process)
    {
        if (process.IsKernelProcess || process.Suspended)
        {
            return false;
        }

        process.SuspendedForDump = true;
        process.Suspend();
        return true;
    }

    /// <summary>Tests: waits until the queued dumps are written.</summary>
    internal void WaitForCoredumps()
    {
        Task[] pending;
        lock (_coredumpWrites)
        {
            pending = _coredumpWrites.ToArray();
        }

        Task.WaitAll(pending);
    }

    /// <summary>The core file's name, as the module formats it (psp2core-%010u-0x%010x-%s.psp2dmp).</summary>
    internal static string CoreFileName(uint id, uint pid, string titleId) => $"psp2core-{id:D10}-0x{pid:x10}-{titleId}.psp2dmp";

    private List<GuestMemory.Block> UserBlocks(Emulator process) =>
        Emu.Memory.Blocks().FindAll(b => b.Region != MemoryRegion.Kernel && (b.Space == null || ReferenceEquals(b.Space, process.Space)));

    private void WriteCoreFile(string directory, int id, Emulator process, CoredumpRequest request)
    {
        Directory.CreateDirectory(directory);
        string name = CoreFileName((uint)id, (uint)process.Pid, process.TitleId.Length > 0 ? process.TitleId : "unknown");
        string path = Path.Combine(directory, name);
        string temporary = path + ".tmp";
        List<GuestMemory.Block> blocks = UserBlocks(process);
        CoredumpMemory memory = DumpedMemory(process, blocks, request.Mask);
        List<byte[]> notes = FirmwareNotes(process, blocks, request, memory);
        notes.Add(TextNote(CoreText(id, process)));
        using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write))
        {
            WriteCore(file, memory.Segments, notes, process.Space);
        }

        File.Move(temporary, path, overwrite: true);
        Log.Info($"[coredump] dump {id} of {process.Describe()} written (mask 0x{request.Mask:X}, {memory.Size} bytes of memory): {path}");
    }

    /// <summary>The text of the VITASHARP note: the dump, the process and its threads with their registers.</summary>
    private static unsafe byte[] CoreText(int id, Emulator process)
    {
        var text = new StringBuilder();
        text.AppendLine($"dump {id} of {process.Describe()} ({process.TitleId})");
        foreach (GuestThread thread in process.Kernel.Threads)
        {
            Cpu.CpuState* state = thread.Core.State;
            text.Append($"thread 0x{thread.Uid:X8} {thread.Name} status {thread.Status}:");
            for (int r = 0; r < 16; r++)
            {
                text.Append($" r{r}=0x{state->R[r]:X8}");
            }

            text.AppendLine();
        }

        return Encoding.UTF8.GetBytes(text.ToString());
    }

    /// <summary>The VITASHARP text note (type 1): its ELF note with the text padded to 4.</summary>
    private static byte[] TextNote(byte[] noteText)
    {
        byte[] nameBytes = Encoding.ASCII.GetBytes("VITASHARP\0");
        byte[] note = new byte[12 + Align4(nameBytes.Length) + Align4(noteText.Length)];
        BitConverter.TryWriteBytes(note.AsSpan(0), nameBytes.Length);
        BitConverter.TryWriteBytes(note.AsSpan(4), noteText.Length);
        BitConverter.TryWriteBytes(note.AsSpan(8), 1);
        nameBytes.CopyTo(note, 12);
        noteText.CopyTo(note, 12 + Align4(nameBytes.Length));
        return note;
    }

    /// <summary>An ELF32 core: header, program headers (PT_NOTE, then one PT_LOAD per segment), the notes, the segments; a page
    /// that is not mapped is zeros.</summary>
    internal static void WriteCore(Stream file, IReadOnlyList<(uint Address, uint Size)> segments, IReadOnlyList<byte[]> notes, AddressSpace? space)
    {
        const int HeaderSize = 0x34, ProgramHeaderSize = 0x20;
        int phnum = 1 + segments.Count;
        int noteSize = 0;
        foreach (byte[] note in notes)
        {
            noteSize += note.Length;
        }

        uint offset = (uint)(HeaderSize + phnum * ProgramHeaderSize);
        using var writer = new BinaryWriter(file, Encoding.ASCII, leaveOpen: true);
        writer.Write([0x7F, (byte)'E', (byte)'L', (byte)'F', 1, 1, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
        writer.Write((ushort)4);        // ET_CORE
        writer.Write((ushort)40);       // EM_ARM
        writer.Write(1u);
        writer.Write(0u);               // entry
        writer.Write((uint)HeaderSize); // phoff
        writer.Write(0u);               // shoff
        writer.Write(0x05000000u);      // EABI5
        writer.Write((ushort)HeaderSize);
        writer.Write((ushort)ProgramHeaderSize);
        writer.Write((ushort)phnum);
        writer.Write((ushort)0x28);
        writer.Write((ushort)0);
        writer.Write((ushort)0);

        void ProgramHeader(uint type, uint fileOffset, uint address, uint size, uint flags)
        {
            writer.Write(type);
            writer.Write(fileOffset);
            writer.Write(address);
            writer.Write(address);
            writer.Write(size);
            writer.Write(size);
            writer.Write(flags);
            writer.Write(type == 1 ? 0x1000u : 4u);
        }

        ProgramHeader(4, offset, 0, (uint)noteSize, 4); // PT_NOTE
        uint dataOffset = offset + (uint)noteSize;
        foreach ((uint address, uint size) in segments)
        {
            ProgramHeader(1, dataOffset, address, size, 6); // PT_LOAD, read and write
            dataOffset += size;
        }

        foreach (byte[] note in notes)
        {
            writer.Write(note);
        }

        using (AddressSpace.Use(space))
        {
            byte[] unmapped = new byte[DumpPage];
            foreach ((uint address, uint size) in segments)
            {
                uint length;
                for (uint done = 0; done < size; done += length)
                {
                    uint position = address + done;
                    length = Math.Min(DumpPage - (position & (DumpPage - 1)), size - done);
                    writer.Write(GuestMemory.IsMapped(position) ? GuestMemory.ReadSpan(position, (int)length) : unmapped.AsSpan(0, (int)length));
                }
            }
        }
    }

    private static int Align4(int value) => (value + 3) & ~3;
}
