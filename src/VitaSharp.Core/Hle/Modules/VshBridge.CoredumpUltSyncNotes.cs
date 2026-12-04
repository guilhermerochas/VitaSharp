using System.Buffers.Binary;
using VitaSharp.Core.Memory;

namespace VitaSharp.Core.Hle.Modules;

// The notes of libult's synchronization objects in a .psp2dmp (os0:bootimage SceCoredump 3.74, read in the module, study
// only): ULT_SEMA_INFO 0x1023, ULT_MUTEX_INFO 0x1024, ULT_COND_INFO 0x1029, ULT_RWLOCK_INFO 0x1028, ULT_QUEUE_INFO
// 0x1027, ULT_Q_POOL_INFO 0x1025 (data pools) and ULT_WQPOOL_INFO 0x1026 (waiting-thread pools), between USER_INFO and
// TTY_INFO. Each is the object count, then per object its SceUlobjMgrForDriver information (word 0 cleared, or the whole
// record's size in the reader/writer locks') and what waits on it, then the module's reserve (zeros):
//   semaphore, mutex, condition variable: the waiting threads' ids (at most 0x400). An object that cannot be read has a
//     zero record and 0x400 words: the count the query did not lower.
//   reader/writer lock: the waiting readers, the waiting writers, then the writer that holds it.
//   queue: the threads waiting to send and to receive, then the queued items' bytes, padded to 4.
// A class without objects has no note.
public sealed partial class VshBridge
{
    internal const uint NoteUltSemaInfo = 0x1023, NoteUltMutexInfo = 0x1024, NoteUltDataPoolInfo = 0x1025, NoteUltWaitingPoolInfo = 0x1026,
        NoteUltQueueInfo = 0x1027, NoteUltRwLockInfo = 0x1028, NoteUltCondInfo = 0x1029;

    // SceUlobjMgrForDriver's kinds of object
    const uint UlobjKindMutex = 0x11, UlobjKindCond = 0x12, UlobjKindSema = 0x13, UlobjKindRwLock = 0x14, UlobjKindQueue = 0x15,
        UlobjKindWaitingPool = 0x16, UlobjKindDataPool = 0x17;

    // the scratch block of a query: the information, the counts and the owner, then the list
    const uint UltCountsAt = 0x48, UltOwnerAt = 0x54, UltListAt = 0x60, UltListWords = 0x400, UltQueueListWords = 0x800;

    /// <summary>The most bytes of queued items a queue's record takes (the item size is the game's word).</summary>
    const ulong UltMaxQueuedBytes = 64 << 20;

    private readonly record struct UltSyncNote(string Name, uint Type, uint Version, uint Kind, int RecordSize, int Reserve);

    /// <summary>The notes in the order of the module's table (0x81015044).</summary>
    private static readonly UltSyncNote[] UltSyncNotes =
    [
        new("ULT_SEMA_INFO", NoteUltSemaInfo, 7, UlobjKindSema, 0x38, 0x14),
        new("ULT_MUTEX_INFO", NoteUltMutexInfo, 7, UlobjKindMutex, 0x40, 0x14),
        new("ULT_COND_INFO", NoteUltCondInfo, 7, UlobjKindCond, 0x34, 0x14),
        new("ULT_RWLOCK_INFO", NoteUltRwLockInfo, 0x11, UlobjKindRwLock, 0x40, 0x18),
        new("ULT_QUEUE_INFO", NoteUltQueueInfo, 7, UlobjKindQueue, 0x44, 0x14),
        new("ULT_Q_POOL_INFO", NoteUltDataPoolInfo, 7, UlobjKindDataPool, 0x40, 0x14),
        new("ULT_WQPOOL_INFO", NoteUltWaitingPoolInfo, 7, UlobjKindWaitingPool, 0x38, 0x14),
    ];

    private static void AddUltSyncNotes(List<byte[]> notes, Emulator process)
    {
        DebugPerf objects = process.Hle.Modules.OfType<DebugPerf>().First();
        foreach (UltSyncNote note in UltSyncNotes)
        {
            int count = objects.ksceUlobjMgr_BB11EB2FThroughEntry(process.Pid, 0, 0, 0, note.Kind);
            if (count > 0)
            {
                notes.Add(CoreNote(note.Name, note.Type, note.Version, UltSyncInfo(objects, process, note, count)));
            }
        }
    }

    /// <summary>The note's bytes after its version word. With <paramref name="records"/>, which gets where each object's record
    /// starts, the queued items (the game's data) are left out.</summary>
    private static byte[] UltSyncInfo(DebugPerf objects, Emulator process, UltSyncNote note, int count, List<int>? records = null)
    {
        using var body = new MemoryStream();
        using var writer = new BinaryWriter(body);
        writer.Write(count);
        const uint ScratchSize = UltListAt + UltQueueListWords * 4;
        uint scratch = process.Memory.Alloc(ScratchSize, "kernel:coredump-ulobj", MemoryRegion.Kernel);
        try
        {
            foreach (uint address in UlobjList(process, count, (list, max) => objects.ksceUlobjMgr_BB11EB2FThroughEntry(process.Pid, list, max, 0, note.Kind)))
            {
                GuestMemory.Fill(scratch, 0, ScratchSize);
                byte[] record = new byte[note.RecordSize];
                if (QueryUltObject(objects, process.Pid, note.Kind, address, scratch) == 0)
                {
                    GuestMemory.ReadSpan(scratch + 4, note.RecordSize - 4).CopyTo(record.AsSpan(4));
                }

                writer.Flush();
                records?.Add((int)body.Position);
                WriteUltObject(writer, process, note.Kind, record, scratch, withItems: records == null);
            }
        }
        finally
        {
            process.Memory.Free(scratch);
        }

        writer.Write(new byte[note.Reserve]);
        writer.Flush();
        return body.ToArray();
    }

    /// <summary>SceUlobjMgrForDriver's query of an object of <paramref name="kind"/> into the scratch block.</summary>
    private static int QueryUltObject(DebugPerf objects, int pid, uint kind, uint address, uint scratch)
    {
        uint counts = scratch + UltCountsAt;
        uint list = scratch + UltListAt;
        if (kind is UlobjKindMutex or UlobjKindCond or UlobjKindSema)
        {
            GuestMemory.W32(counts, UltListWords);
        }

        return kind switch
        {
            UlobjKindMutex => objects.ksceUlobjMgr_6D2C8928ThroughEntry(pid, address, scratch, list, counts),
            UlobjKindCond => objects.ksceUlobjMgr_362C9488ThroughEntry(pid, address, scratch, list, counts),
            UlobjKindSema => objects.ksceUlobjMgr_74B9199CThroughEntry(pid, address, scratch, list, counts),
            UlobjKindRwLock => objects.ksceUlobjMgr_0C29AFECThroughEntry(pid, address, scratch, scratch + UltOwnerAt, UltListWords, list, counts, counts + 4),
            UlobjKindQueue => objects.ksceUlobjMgr_5D7A7925ThroughEntry(pid, address, scratch, UltQueueListWords, list, counts, counts + 4, counts + 8),
            UlobjKindWaitingPool => objects.ksceUlobjMgr_6BCB4568ThroughEntry(pid, address, scratch),
            _ => objects.ksceUlobjMgr_ADAAA961ThroughEntry(pid, address, scratch),
        };
    }

    /// <summary>Writes an object's record and what follows it: the ids the query left in the scratch block's list, a lock's
    /// owner, a queue's items.</summary>
    private static void WriteUltObject(BinaryWriter writer, Emulator process, uint kind, byte[] record, uint scratch, bool withItems)
    {
        // a query with one count leaves the second one zero, a pool's query both
        uint threads = GuestMemory.R32(scratch + UltCountsAt) + GuestMemory.R32(scratch + UltCountsAt + 4);
        if (kind == UlobjKindRwLock)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(record, (uint)record.Length + (threads + 1) * 4);
        }

        writer.Write(record);
        writer.Write(GuestMemory.ReadSpan(scratch + UltListAt, (int)threads * 4));
        if (kind == UlobjKindRwLock)
        {
            writer.Write(GuestMemory.R32(scratch + UltOwnerAt));
        }
        else if (kind == UlobjKindQueue && withItems)
        {
            uint items = GuestMemory.R32(scratch + UltCountsAt + 8);
            WriteUltItems(writer, process, scratch + UltListAt + threads * 4, items, BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(0x34)));
        }
    }

    /// <summary>The bytes of a queue's items (zeros for one that cannot be read), padded to 4 together.</summary>
    private static void WriteUltItems(BinaryWriter writer, Emulator process, uint addresses, uint count, uint itemSize)
    {
        ulong total = (ulong)count * itemSize;
        if (total is 0 or > UltMaxQueuedBytes)
        {
            return;
        }

        byte[] data = new byte[Align4((int)total)];
        for (uint i = 0; i < count; i++)
        {
            Span<byte> item = data.AsSpan((int)(i * itemSize), (int)itemSize);
            _ = DebugPerf.UlobjRead(process, GuestMemory.R32(addresses + i * 4), item);
        }

        writer.Write(data);
    }
}
