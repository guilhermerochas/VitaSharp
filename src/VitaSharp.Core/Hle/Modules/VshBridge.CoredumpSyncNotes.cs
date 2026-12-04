using System.Buffers.Binary;
using System.Runtime.InteropServices;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using Mutex = VitaSharp.Core.Kernel.Mutex;

namespace VitaSharp.Core.Hle.Modules;

// The thread manager's notes of a .psp2dmp (os0:bootimage SceCoredump 3.74, read in the module, study only): STACK_INFO
// and one note per class of synchronization object the process holds. A class without objects has no note. Each note is
// the object count, then per object a record whose fields come from the class's info structure (the same the debugger's
// lists give, ThreadmgrKernel.Lists.cs), then its waiting threads (pid and user thread UID, at most 0x140; a lightweight
// mutex only the UID), then the record's last words. Notes of version 0x10 and above start the record with its whole
// size. The module reserves 0x28 bytes more than it writes for every class but the callbacks (zeros).
public sealed partial class VshBridge
{
    internal const uint NoteStackInfo = 0x101B, NoteSemaphoreInfo = 0x100A, NoteEventFlagInfo = 0x100B, NoteMutexInfo = 0x100C,
        NoteLwMutexInfo = 0x100D, NoteMsgPipeInfo = 0x1010, NoteCallbackInfo = 0x1011, NoteTimerInfo = 0x1013,
        NoteRwLockInfo = 0x1014, NoteCondVarInfo = 0x1015, NoteLwCondVarInfo = 0x1016, NoteSimpleEventInfo = 0x1030;

    const int StackRecordSize = 0x10, MaxDumpedWaiters = 0x140, SyncNoteReserve = 0x28;

    /// <summary>The thread attribute that leaves the stack unfilled: its peak use is not measured.</summary>
    const uint ThreadAttrNoFillStack = 0x10000000;

    /// <summary>What VitaSharp fills a new stack with (0xFF on the console).</summary>
    const uint StackFillWord = 0xCCCCCCCC;

    /// <summary>A run of bytes of the info structure (<paramref name="From"/>) and where the record has it.</summary>
    private readonly record struct NoteField(int From, int To, int Size = 4);

    /// <summary>
    /// The record of one object class: <paramref name="HeadSize"/> bytes before the waiting threads and the rest of
    /// <paramref name="RecordSize"/> after them; <paramref name="ThreadAt"/> is a field with a thread (0: none), which the
    /// record has as its user UID, and <paramref name="WaitersAt"/> the info's words that count the waiting threads.
    /// </summary>
    private sealed record SyncNote(string Name, uint Type, uint Version, ThreadmgrKernel.DumpedClass Class, int HeadSize,
        int RecordSize, int ThreadAt, int[] WaitersAt, NoteField[] Fields)
    {
        /// <summary>Where the process ID goes (the lightweight objects' records have none).</summary>
        public int PidAt { get; init; } = 8;

        public int WaiterSize { get; init; } = 8;

        public int Reserve { get; init; } = SyncNoteReserve;
    }

    /// <summary>The notes in the order of the module's table (0x81015044).</summary>
    private static readonly SyncNote[] SyncNotes =
    [
        new("SEMAPHORE_INFO", NoteSemaphoreInfo, 1, ThreadmgrKernel.DumpedClass.Semaphore, 0x44, 0x44, 0, [0x38],
            [new(0x08, 0x0C, 0x20), new(0x28, 0x2C), new(0x2C, 0x34, 0x10)]),
        new("EVENTFLAG_INFO", NoteEventFlagInfo, 1, ThreadmgrKernel.DumpedClass.EventFlag, 0x40, 0x40, 0, [0x34],
            [new(0x08, 0x0C, 0x20), new(0x28, 0x2C), new(0x2C, 0x34, 0xC)]),
        new("MUTEX_INFO", NoteMutexInfo, 9, ThreadmgrKernel.DumpedClass.Mutex, 0x44, 0x48, 0x3C, [0x38],
            [new(0x08, 0x0C, 0x20), new(0x28, 0x2C), new(0x2C, 0x34, 0x14)]),
        new("LWMUTEX_INFO", NoteLwMutexInfo, 1, ThreadmgrKernel.DumpedClass.LwMutex, 0x40, 0x40, 0x38, [0x3C],
            [new(0x08, 0x08, 0x38)]) { PidAt = 0, WaiterSize = 4 },
        new("MESG_PIPE_INFO", NoteMsgPipeInfo, 0x11, ThreadmgrKernel.DumpedClass.MsgPipe, 0x44, 0x50, 0, [0x34, 0x38],
            [new(0x08, 0x0C, 0x20), new(0x28, 0x2C), new(0x2C, 0x34, 0x10)]),
        new("CALLBACK_INFO", NoteCallbackInfo, 1, ThreadmgrKernel.DumpedClass.Callback, 0x48, 0x48, 0x0C, [],
            [new(0x2C, 0x0C), new(0x08, 0x10, 0x20), new(0x28, 0x30), new(0x30, 0x38), new(0x40, 0x3C), new(0x38, 0x40, 8)]) { Reserve = 0 },
        new("TIMER_INFO", NoteTimerInfo, 0x11, ThreadmgrKernel.DumpedClass.Timer, 0x64, 0x70, 0, [0x58],
            [new(0x08, 0x0C, 0x20), new(0x28, 0x2C), new(0x2C, 0x34), new(0x30, 0x38, 0x2C)]),
        new("RWLOCK_INFO", NoteRwLockInfo, 0x12, ThreadmgrKernel.DumpedClass.RwLock, 0x3C, 0x44, 0x3C, [0x34, 0x38],
            [new(0x08, 0x0C, 0x20), new(0x28, 0x2C), new(0x34, 0x34, 8), new(0x30, 0x3C), new(0x2C, 0x40)]),
        new("CONDVAR_INFO", NoteCondVarInfo, 1, ThreadmgrKernel.DumpedClass.Cond, 0x3C, 0x3C, 0, [0x30],
            [new(0x08, 0x0C, 0x20), new(0x28, 0x2C), new(0x2C, 0x34, 8)]),
        new("LWCONDVAR_INFO", NoteLwCondVarInfo, 6, ThreadmgrKernel.DumpedClass.LwCond, 0x38, 0x40, 0, [0x34],
            [new(0x08, 0x08, 0x24), new(0x34, 0x34), new(0x2C, 0x38, 8)]) { PidAt = 0 },
        new("SMPL_EVENT_INFO", NoteSimpleEventInfo, 0x11, ThreadmgrKernel.DumpedClass.SimpleEvent, 0x40, 0x40, 0, [0x38],
            [new(0x08, 0x0C, 0x20), new(0x28, 0x2C, 0x14)]),
    ];

    /// <summary>The notes of the synchronization objects <paramref name="process"/> holds. Runs in its address space: the
    /// state of a lightweight object is in its work area.</summary>
    private void AddSyncNotes(List<byte[]> notes, Emulator process)
    {
        ThreadmgrKernel threadmgr = Emu.Hle.Modules.OfType<ThreadmgrKernel>().First();
        using (AddressSpace.Use(process.Space))
        {
            foreach (SyncNote note in SyncNotes)
            {
                List<(KernelObject Object, byte[] Info)> objects = threadmgr.DumpObjects(note.Class, process);
                if (objects.Count > 0)
                {
                    notes.Add(CoreNote(note.Name, note.Type, note.Version, SyncNoteBody(threadmgr, note, process, objects)));
                }
            }
        }
    }

    private static byte[] SyncNoteBody(ThreadmgrKernel threadmgr, SyncNote note, Emulator process, List<(KernelObject Object, byte[] Info)> objects)
    {
        using var body = new MemoryStream();
        using var writer = new BinaryWriter(body);
        writer.Write(objects.Count);
        foreach ((KernelObject item, byte[] info) in objects)
        {
            int waiters = 0;
            foreach (int offset in note.WaitersAt)
            {
                waiters += BinaryPrimitives.ReadInt32LittleEndian(info.AsSpan(offset));
            }

            byte[] record = SyncRecord(threadmgr, note, process, item, info, waiters);
            writer.Write(record, 0, note.HeadSize);
            WriteWaiters(writer, threadmgr.WaitingThreads(item), Math.Min(waiters, MaxDumpedWaiters), note.WaiterSize);
            writer.Write(record, note.HeadSize, note.RecordSize - note.HeadSize);
        }

        writer.Write(new byte[note.Reserve]);
        writer.Flush();
        return body.ToArray();
    }

    private static byte[] SyncRecord(ThreadmgrKernel threadmgr, SyncNote note, Emulator process, KernelObject item, byte[] info, int waiters)
    {
        byte[] record = new byte[note.RecordSize];
        if (note.Version >= 0x10)
        {
            BinaryPrimitives.WriteInt32LittleEndian(record, note.RecordSize + waiters * note.WaiterSize);
        }

        foreach (NoteField field in note.Fields)
        {
            info.AsSpan(field.From, field.Size).CopyTo(record.AsSpan(field.To));
        }

        BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(4), item.Uid);
        if (note.PidAt != 0)
        {
            BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(note.PidAt), process.Pid);
        }

        if (note.ThreadAt != 0)
        {
            int thread = BinaryPrimitives.ReadInt32LittleEndian(record.AsSpan(note.ThreadAt));
            BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(note.ThreadAt), threadmgr.UserThreadIdOrZero(thread));
        }

        if (item is MsgPipe or TimerObject)
        {
            // the event part every object of the event class has: the pattern and the user data
            threadmgr.DumpEventInfo(item.Uid).AsSpan(0x2C, 0xC).CopyTo(record.AsSpan(note.HeadSize));
        }
        else if (note.Class == ThreadmgrKernel.DumpedClass.LwCond)
        {
            // the UID in the work area of its lightweight mutex, as the process's memory has it
            uint mutexWork = BinaryPrimitives.ReadUInt32LittleEndian(info.AsSpan(0x30));
            uint word = mutexWork + Mutex.LwUidOffset;
            BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(0x30), GuestMemory.IsMapped(word) ? GuestMemory.R32(word) : 0);
        }

        return record;
    }

    /// <summary>Writes <paramref name="count"/> entries: the threads of the wait list, then zeros.</summary>
    private static void WriteWaiters(BinaryWriter writer, List<GuestThread> waiting, int count, int size)
    {
        for (int i = 0; i < count; i++)
        {
            GuestThread? thread = i < waiting.Count ? waiting[i] : null;
            if (size == 8)
            {
                writer.Write(thread?.Pid ?? 0);
            }

            writer.Write(thread == null ? 0 : ThreadmgrKernel.UserThreadId(thread));
        }
    }

    /// <summary>STACK_INFO: the thread count, then 0x10 bytes per thread (0x8100229c): +4 the UID, +8 the most its user
    /// stack was ever used, +0xC what it uses now. A kernel thread has no user stack (0).</summary>
    private static byte[] StackInfo(Emulator process, List<GuestThread> threads)
    {
        byte[] body = new byte[4 + threads.Count * StackRecordSize];
        BinaryPrimitives.WriteInt32LittleEndian(body, threads.Count);
        using (AddressSpace.Use(process.Space))
        {
            for (int i = 0; i < threads.Count; i++)
            {
                Span<byte> record = body.AsSpan(4 + i * StackRecordSize, StackRecordSize);
                BinaryPrimitives.WriteInt32LittleEndian(record[4..], threads[i].Uid);
                BinaryPrimitives.WriteUInt32LittleEndian(record[8..], StackPeak(threads[i]));
                BinaryPrimitives.WriteUInt32LittleEndian(record[0xC..], StackInUse(threads[i]));
            }
        }

        return body;
    }

    /// <summary>The stack above the lowest word that no longer has the fill (the lowest word of all is not looked at).</summary>
    private static uint StackPeak(GuestThread thread)
    {
        if (thread.KernelMode || (thread.Attr & ThreadAttrNoFillStack) != 0 || !GuestMemory.IsMapped(thread.StackAddr))
        {
            return 0;
        }

        int size = (int)thread.StackSize - 4;
        ReadOnlySpan<uint> words = MemoryMarshal.Cast<byte, uint>(GuestMemory.ReadSpan(thread.StackAddr + 4, size));
        int untouched = words.IndexOfAnyExcept(StackFillWord);
        return untouched < 0 ? 0 : (uint)(size - untouched * 4);
    }

    private static unsafe uint StackInUse(GuestThread thread)
    {
        uint top = thread.StackAddr + thread.StackSize;
        uint sp = thread.Core.State->R[13];
        return thread.KernelMode || sp > top || sp <= thread.StackAddr ? 0 : top - sp;
    }
}
