using System.Text;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using Xunit;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// STACK_INFO and the notes of the synchronization objects in a .psp2dmp (SceCoredump 3.74, builders 0x81007e8c and
/// 0x81008258..0x8100ab10): a process holds one object of the class (and a thread waits on it), the dump is asked for,
/// and the note's bytes are the module's record. Before, the core file had none of them.
/// </summary>
[Collection("guest")]
public sealed class CoredumpSyncNotesTests(GuestMemoryFixture fixture) : IDisposable
{
    private const uint Work = 0x11111111;

    private readonly HleHarness _harness = new(fixture, "coredumpsync");

    public void Dispose() => _harness.Dispose();

    private ThreadMgr User => _harness.Module<ThreadMgr>();

    private static Ptr<uint> NoTimeout => new(0);

    private sealed record Dump(List<(string Name, uint Type, byte[] Descriptor)> Notes, int Uid, GuestThread Owner, GuestThread? Waiter);

    /// <summary>A guest thread makes the object and stays alive, another one waits on it, the process is dumped, and the
    /// object's deletion lets the waiting thread go.</summary>
    private Dump DumpWith(Func<int> create, Action<int>? wait = null, Action<int>? delete = null)
    {
        int gate = Call(User, "sceKernelCreateSema", "gate", 0u, 0, 1, 0u); // the test's own: not an object of the process
        int uid = 0;
        GuestRun owner = _harness.Start(_ =>
        {
            uid = create();
            Call(User, "sceKernelWaitSema", gate, 1, NoTimeout);
        }, "owner");
        Until(() => IsWaiting(owner.Thread, gate), "the owner waits");
        Assert.True(uid > 0, $"create: 0x{uid:X8}");
        GuestRun? waiter = null;
        if (wait != null)
        {
            waiter = _harness.Start(_ => wait(uid), "waiter");
            Until(() => IsWaiting(waiter.Thread, uid), "the waiter waits");
        }

        List<(string, uint, byte[])> notes = VshBridge.ReadCoreNotes(DumpOnce());
        delete?.Invoke(uid);
        if (waiter != null)
        {
            _harness.Join(waiter);
        }

        Call(User, "sceKernelSignalSema", gate, 1);
        _harness.Join(owner);
        return new Dump(notes, uid, owner.Thread, waiter?.Thread);
    }

    private static bool IsWaiting(GuestThread thread, int uid) =>
        thread.Status == ThreadStatus.Waiting && thread.CurrentWaitSync is KernelObject sync && sync.Uid == uid;

    private byte[] DumpOnce()
    {
        VshBridge bridge = _harness.Module<VshBridge>();
        string folder = Path.Combine(_harness.Root, "cores-sync");
        bridge.CoredumpDirectory = folder;
        uint request = _harness.Alloc(0x40);
        GuestMemory.W32(request, 4);
        Assert.Equal(0, Call(bridge, "ksceCoredump_A7D214A7", 0, 0u, _harness.Alloc(0x10), request));
        bridge.WaitForCoredumps();
        return File.ReadAllBytes(Assert.Single(Directory.GetFiles(folder, "psp2core-*.psp2dmp")));
    }

    private static uint Word(byte[] data, int offset) => BitConverter.ToUInt32(data, offset);

    /// <summary>The note's one object, its record checked word by word (the size of the note too): the waiting thread's
    /// entry is (pid, UID), or only the UID in LWMUTEX_INFO.</summary>
    private static byte[] Note(Dump dump, string name, uint type, uint version, int size)
    {
        (string Name, uint Type, byte[] Descriptor) note = Assert.Single(dump.Notes, n => n.Type == type);
        Assert.Equal(name, note.Name);
        Assert.Equal(version, Word(note.Descriptor, 0));
        Assert.Equal(1u, Word(note.Descriptor, 4));
        Assert.Equal(8 + size, note.Descriptor.Length);
        byte[] record = note.Descriptor[8..];
        Assert.Equal((uint)dump.Uid, Word(record, 4));
        return record;
    }

    private static string Name(byte[] record, int offset) => Encoding.ASCII.GetString(record, offset, 0x20).TrimEnd('\0');

    private static void AssertWords(byte[] record, int offset, params uint[] expected)
    {
        uint[] actual = Enumerable.Range(0, expected.Length).Select(i => Word(record, offset + i * 4)).ToArray();
        Assert.Equal(expected, actual);
    }

    private void AssertWaiter(Dump dump, byte[] record, int offset) =>
        AssertWords(record, offset, (uint)_harness.Emu.Pid, (uint)dump.Waiter!.Uid);

    /// <summary>The zeros the module reserves at the end of a note.</summary>
    private const int Reserve = 0x28;

    [Fact]
    public void SemaphoreInfo()
    {
        Dump dump = DumpWith(() => Call(User, "sceKernelCreateSema", "sema", 0u, 2, 5, 0u),
            uid => Call(User, "sceKernelWaitSema", uid, 3, NoTimeout), uid => Call(User, "sceKernelDeleteSema", uid));
        byte[] record = Note(dump, "SEMAPHORE_INFO", 0x100A, 1, 0x44 + 8 + Reserve);
        AssertWords(record, 0, 0u, (uint)dump.Uid, (uint)_harness.Emu.Pid);
        Assert.Equal("sema", Name(record, 0xC));
        AssertWords(record, 0x2C, 0, 0, 2, 2, 5, 1);
        AssertWaiter(dump, record, 0x44);
        Assert.All(record[^Reserve..], b => Assert.Equal(0, b));
    }

    [Fact]
    public void EventFlagInfo()
    {
        Dump dump = DumpWith(() => Call(User, "sceKernelCreateEventFlag", "flag", 0x1000u, 0x6u, 0u),
            uid => Call(User, "sceKernelWaitEventFlag", uid, 0x8u, 0u, NoTimeout, NoTimeout), uid => Call(User, "sceKernelDeleteEventFlag", uid));
        byte[] record = Note(dump, "EVENTFLAG_INFO", 0x100B, 1, 0x40 + 8 + Reserve);
        Assert.Equal("flag", Name(record, 0xC));
        AssertWords(record, 0x2C, 0x1000, 0, 6, 6, 1);
        AssertWaiter(dump, record, 0x40);
    }

    [Fact]
    public void MutexInfo()
    {
        Dump dump = DumpWith(() => Call(User, "sceKernelCreateMutex", "mutex", 2u, 3, 0u),
            uid => Call(User, "sceKernelLockMutex", uid, 1, NoTimeout), uid => Call(User, "sceKernelDeleteMutex", uid));
        byte[] record = Note(dump, "MUTEX_INFO", 0x100C, 9, 0x48 + 8 + Reserve);
        Assert.Equal("mutex", Name(record, 0xC));
        AssertWords(record, 0x2C, 2, 0, 3, 3, (uint)dump.Owner.Uid, 1);
        AssertWaiter(dump, record, 0x44);
        AssertWords(record, 0x4C, 0); // the ceiling priority, after the waiting threads
    }

    [Fact]
    public void LwMutexInfo()
    {
        uint work = _harness.Alloc(0x20);
        Dump dump = DumpWith(
            () =>
            {
                Assert.Equal(0, Call(User, "sceKernelCreateLwMutex", work, "lwmutex", 2u, 1, 0u));
                return (int)GuestMemory.R32(work + 16);
            },
            _ => Call(User, "sceKernelLockLwMutex", work, 1, NoTimeout), _ => Call(User, "sceKernelDeleteLwMutex", work));
        byte[] record = Note(dump, "LWMUTEX_INFO", 0x100D, 1, 0x40 + 4 + Reserve);
        Assert.Equal("lwmutex", Name(record, 8));
        AssertWords(record, 0x28, 2, work, 1, 1, (uint)dump.Owner.Uid, 1, (uint)dump.Waiter!.Uid);
    }

    [Fact]
    public void MsgPipeInfo()
    {
        uint buffer = _harness.Alloc(0x10);
        Dump dump = DumpWith(
            () =>
            {
                int uid = Call(User, "sceKernelCreateMsgPipe", "pipe", 0x40u, 0u, 0x1000u, 0u);
                Call(User, "sceKernelSetEventWithNotifyCallback", uid, 0x05000000u, 0x1122334455667788ul, 0);
                return uid;
            },
            uid => Call(User, "sceKernelReceiveMsgPipe", uid, buffer, 4u, 1u, NoTimeout, NoTimeout), uid => Call(User, "sceKernelDeleteMsgPipe", uid));
        byte[] record = Note(dump, "MESG_PIPE_INFO", 0x1010, 0x11, 0x50 + 8 + Reserve);
        Assert.Equal(0x58u, Word(record, 0)); // the record's whole size
        Assert.Equal("pipe", Name(record, 0xC));
        Assert.Equal(Word(record, 0x34), Word(record, 0x38)); // empty: the free size is the buffer's
        AssertWords(record, 0x3C, 0, 1); // one thread receives
        AssertWaiter(dump, record, 0x44);
        AssertWords(record, 0x4C, 0x05000000, 0x55667788, 0x11223344); // the event's pattern and user data
    }

    [Fact]
    public void CallbackInfo()
    {
        int notified = 0;
        Dump dump = DumpWith(() =>
        {
            int uid = Call(User, "sceKernelCreateCallback", "callback", 0u, 0x81000101u, Work);
            notified = Call(User, "sceKernelNotifyCallback", uid, 0x77);
            return uid;
        });
        Assert.Equal(0, notified);
        byte[] record = Note(dump, "CALLBACK_INFO", 0x1011, 1, 0x48);
        AssertWords(record, 8, (uint)_harness.Emu.Pid, (uint)dump.Owner.Uid);
        Assert.Equal("callback", Name(record, 0x10));
        AssertWords(record, 0x30, 0, 0, 0x81000101, Work, 1, 0x77);
    }

    [Fact]
    public void TimerInfo()
    {
        uint time = _harness.Alloc(8);
        GuestMemory.W32(time, 0x1234);
        Dump dump = DumpWith(() =>
        {
            int uid = Call(User, "sceKernelCreateTimer", "timer", 0u, 0u);
            Call(User, "sceKernelSetTimerTime", uid, new Ptr<ulong>(time));
            Call(User, "sceKernelSetEventWithNotifyCallback", uid, 0x05000000u, 0x1122334455667788ul, 0);
            return uid;
        });
        byte[] record = Note(dump, "TIMER_INFO", 0x1013, 0x11, 0x70 + Reserve);
        Assert.Equal(0x70u, Word(record, 0));
        Assert.Equal("timer", Name(record, 0xC));
        AssertWords(record, 0x34, 0, 0x1234, 0, 0x1234, 0); // stopped: the base and the current time
        AssertWords(record, 0x60, 0, 0x05000000, 0x55667788, 0x11223344); // no thread waits; the event's pattern and user data
    }

    [Fact]
    public void RwLockInfo()
    {
        Dump dump = DumpWith(
            () =>
            {
                int uid = Call(User, "sceKernelCreateRWLock", "rwlock", 0u, 0u);
                Call(User, "sceKernelLockWriteRWLock", uid, NoTimeout);
                return uid;
            },
            uid => Call(User, "sceKernelLockReadRWLock", uid, NoTimeout), uid => Call(User, "sceKernelDeleteRWLock", uid));
        byte[] record = Note(dump, "RWLOCK_INFO", 0x1014, 0x12, 0x44 + 8 + Reserve);
        Assert.Equal(0x4Cu, Word(record, 0));
        Assert.Equal("rwlock", Name(record, 0xC));
        AssertWords(record, 0x34, 1, 0); // one reader waits, no writer
        AssertWaiter(dump, record, 0x3C);
        Assert.Equal((uint)dump.Owner.Uid, Word(record, 0x44)); // the writer, after the waiting threads
    }

    [Fact]
    public void CondVarInfo()
    {
        int mutex = 0;
        Dump dump = DumpWith(
            () =>
            {
                mutex = Call(User, "sceKernelCreateMutex", "condmutex", 0u, 0, 0u);
                return Call(User, "sceKernelCreateCond", "cond", 0u, mutex, 0u);
            },
            uid =>
            {
                Call(User, "sceKernelLockMutex", mutex, 1, NoTimeout);
                Call(User, "sceKernelWaitCond", uid, NoTimeout);
            },
            uid => Call(User, "sceKernelDeleteCond", uid));
        byte[] record = Note(dump, "CONDVAR_INFO", 0x1015, 1, 0x3C + 8 + Reserve);
        Assert.Equal("cond", Name(record, 0xC));
        AssertWords(record, 0x2C, 0, 0, (uint)mutex, 1);
        AssertWaiter(dump, record, 0x3C);
    }

    [Fact]
    public void LwCondVarInfo()
    {
        uint mutexWork = _harness.Alloc(0x20);
        uint work = _harness.Alloc(0x20);
        Dump dump = DumpWith(
            () =>
            {
                Call(User, "sceKernelCreateLwMutex", mutexWork, "lwcondmutex", 0u, 0, 0u);
                Call(User, "sceKernelCreateLwCond", work, "lwcond", 0u, mutexWork, 0u);
                return (int)GuestMemory.R32(work);
            },
            _ =>
            {
                Call(User, "sceKernelLockLwMutex", mutexWork, 1, NoTimeout);
                Call(User, "sceKernelWaitLwCond", work, NoTimeout);
            },
            _ => Call(User, "sceKernelDeleteLwCond", work));
        byte[] record = Note(dump, "LWCONDVAR_INFO", 0x1016, 6, 0x40 + 8 + Reserve);
        Assert.Equal("lwcond", Name(record, 8));
        AssertWords(record, 0x28, 0, 0, GuestMemory.R32(mutexWork + 16), 1);
        AssertWaiter(dump, record, 0x38);
        AssertWords(record, 0x40, work, mutexWork); // after the waiting threads
    }

    [Fact]
    public void SimpleEventInfo()
    {
        uint name = _harness.Str("event");
        Dump dump = DumpWith(() => Call(User, "sceKernelCreateSimpleEvent", name, 0u, 0x10000000u, 0u),
            uid => Call(User, "sceKernelWaitEvent", uid, 0x20000000u, NoTimeout, new Ptr<ulong>(0), NoTimeout), uid => Call(User, "sceKernelDeleteSimpleEvent", uid));
        byte[] record = Note(dump, "SMPL_EVENT_INFO", 0x1030, 0x11, 0x40 + 8 + Reserve);
        Assert.Equal(0x48u, Word(record, 0));
        Assert.Equal("event", Name(record, 0xC));
        Assert.Equal(0x10000000u, Word(record, 0x30) & 0xFF000000);
        AssertWords(record, 0x3C, 1);
        AssertWaiter(dump, record, 0x40);
    }

    /// <summary>The most a thread's stack was ever used (the lowest word it changed) and what it uses now.</summary>
    [Fact]
    public unsafe void StackInfo()
    {
        GuestThread thread = _harness.Emu.Kernel.CreateThread("stack", 0x81000000, 0x10000100, 0x4000, 0, 0);
        uint top = thread.StackAddr + thread.StackSize;
        GuestMemory.W32(top - 0x1000, 0x12345678);
        thread.Core.State->R[13] = top - 0x80;
        GuestThread outside = _harness.Emu.Kernel.CreateThread("nostack", 0x81000000, 0x10000100, 0x4000, 0, 0);
        outside.Core.State->R[13] = 0x1000;

        byte[] stacks = Assert.Single(VshBridge.ReadCoreNotes(DumpOnce()), n => n.Type == 0x101B && n.Name == "STACK_INFO").Descriptor;
        Assert.Equal(4u, Word(stacks, 0));
        int count = (int)Word(stacks, 4);
        Assert.Equal(8 + count * 0x10, stacks.Length);
        int RecordOf(GuestThread t) => 8 + 0x10 * Enumerable.Range(0, count).Single(i => Word(stacks, 8 + i * 0x10 + 4) == (uint)t.Uid);
        AssertWords(stacks, RecordOf(thread), 0, (uint)thread.Uid, 0x1000, 0x80);
        Assert.Equal(0u, Word(stacks, RecordOf(outside) + 0xC)); // a stack pointer outside the stack
    }

    /// <summary>A class without objects has no note, and the notes come in the order of the module's table.</summary>
    [Fact]
    public void AnEmptyClassHasNoNoteAndTheOrderIsTheModules()
    {
        Dump dump = DumpWith(() =>
        {
            Call(User, "sceKernelCreateRWLock", "order", 0u, 0u);
            Call(User, "sceKernelCreateTimer", "order", 0u, 0u);
            return Call(User, "sceKernelCreateSema", "order", 0u, 0, 1, 0u);
        });
        uint[] types = dump.Notes.Select(n => n.Type).ToArray();
        Assert.Equal([0x1000, 0x1003, 0x100A, 0x1013, 0x1014, 0x1004, 0x1002, 0x1001, 0x101C, 0x101B, 0x1005, 0x1006, 0x1007, 0x1009, 0x101E, 0x102A, 0x102C, 0x102D, 0x2001, 0x1031, 0x102E, 0x3000, 1], types);
    }
}
