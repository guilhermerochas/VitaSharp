using System.Text;
using VitaSharp.Core.Capture;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using Xunit;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The notes of libult's synchronization objects in a .psp2dmp (SceCoredump 3.74, builders 0x81009c58 to 0x8100a72c and
/// sizes 0x8100e8b8 to 0x8100f484): the test puts objects in the table as libult does, dumps the process and compares each
/// note's bytes with the module's record. Also the F8 capture's lines of the threads that wait on them.
/// </summary>
[Collection("guest")]
public sealed class CoredumpUltNotesTests(GuestMemoryFixture fixture) : IDisposable
{
    private const int Reserve = 0x14;

    private readonly HleHarness _harness = new(fixture, "coredumpult");

    private uint _table;

    public void Dispose() => _harness.Dispose();

    private static uint Word(byte[] data, int offset) => BitConverter.ToUInt32(data, offset);

    private static uint[] Words(byte[] data, int offset, int count) => Enumerable.Range(0, count).Select(i => Word(data, offset + i * 4)).ToArray();

    private List<(string Name, uint Type, byte[] Descriptor)> Notes()
    {
        VshBridge bridge = _harness.Module<VshBridge>();
        string folder = Path.Combine(_harness.Root, "cores-ult");
        bridge.CoredumpDirectory = folder;
        uint request = _harness.Alloc(0x40);
        GuestMemory.W32(request, 0x34);
        Assert.Equal(0, Call(bridge, "ksceCoredump_A7D214A7", 0, 0u, _harness.Alloc(0x10), request));
        bridge.WaitForCoredumps();
        return VshBridge.ReadCoreNotes(File.ReadAllBytes(Assert.Single(Directory.GetFiles(folder, "psp2core-*.psp2dmp"))));
    }

    /// <summary>The note's bytes after its version word: the count first.</summary>
    private static byte[] Body(List<(string Name, uint Type, byte[] Descriptor)> notes, string name, uint type, uint version, uint count)
    {
        (string Name, uint Type, byte[] Descriptor) note = Assert.Single(notes, n => n.Type == type);
        Assert.Equal((name, version, count), (note.Name, Word(note.Descriptor, 0), Word(note.Descriptor, 4)));
        return note.Descriptor[4..];
    }

    /// <summary>A libult object (name, +0x20 its size, +0x22 its kind) in the process's table.</summary>
    private uint Object(uint size, byte kind, string name)
    {
        uint address = _harness.Alloc(size);
        GuestMemory.WriteCString(address, name);
        GuestMemory.Write(address + 0x20, (ushort)size);
        GuestMemory.Write(address + 0x22, kind);
        if (_table == 0)
        {
            uint result = _harness.Alloc(4);
            Assert.Equal(0, Call(_harness.Module<DebugPerf>(), "_sceUlobjMgrStartSupportingUserlevelObject", 0x10u, 0x3600011u, result));
            _table = GuestMemory.R32(result) + 0x10;
        }

        GuestMemory.W32(_table, address | 4 | 2);
        _table += 4;
        return address;
    }

    /// <summary>A waiting chain: the head, then a node per (flags of the node before it, thread id), each on
    /// <paramref name="on"/>.</summary>
    private uint Chain(uint on, params (uint Flags, uint Id)[] waiters)
    {
        uint head = _harness.Alloc(0x10);
        uint previous = head;
        foreach ((uint flags, uint id) in waiters)
        {
            uint waiter = _harness.Alloc(0x10);
            GuestMemory.W32(waiter, id << 1 | 1);
            GuestMemory.W32(waiter + 8, on);
            uint node = _harness.Alloc(0x10);
            GuestMemory.W32(node + 8, waiter);
            GuestMemory.W32(previous, flags);
            GuestMemory.W32(previous + 4, node);
            previous = node;
        }

        return head;
    }

    private uint WaitingPool()
    {
        uint pool = Object(0x50, 6, "waiting");
        GuestMemory.W32(pool + 0x24, 8); // its threads
        GuestMemory.W32(pool + 0x28, 4); // its slots
        return pool;
    }

    private uint Mutex(uint pool, uint owner, params (uint Flags, uint Id)[] waiters)
    {
        uint mutex = Object(0x64, 1, "mutex");
        GuestMemory.W32(mutex + 0x24, 1);
        GuestMemory.W32(mutex + 0x28, owner << 1 | 1);
        GuestMemory.W32(mutex + 0x2C, 2);
        GuestMemory.W32(mutex + 0x30, 1);
        GuestMemory.W32(mutex + 0x34, Chain(mutex, waiters));
        GuestMemory.W32(mutex + 0x60, pool);
        return mutex;
    }

    private static void AssertObject(byte[] body, int at, uint address, string name)
    {
        Assert.Equal(address, Word(body, at + 4));
        Assert.Equal(name, Encoding.ASCII.GetString(body, at + 8, 0x1C).TrimEnd('\0'));
    }

    [Fact]
    public void MutexConditionAndSemaphore()
    {
        uint pool = WaitingPool();
        uint mutex = Mutex(pool, 7, (0, 5), (0, 9));
        uint condition = Object(0x44, 2, "cond");
        GuestMemory.W32(condition + 0x2C, Chain(condition, (0, 3)));
        GuestMemory.W32(condition + 0x40, mutex);
        uint semaphore = Object(0x6C, 3, "sema");
        GuestMemory.W32(semaphore + 0x28, 4);
        GuestMemory.W32(semaphore + 0x2C, Chain(semaphore, (0, 11)));
        GuestMemory.W32(semaphore + 0x68, pool);

        List<(string Name, uint Type, byte[] Descriptor)> notes = Notes();
        byte[] body = Body(notes, "ULT_MUTEX_INFO", 0x1024, 7, 1);
        Assert.Equal(4 + 0x40 + 2 * 4 + Reserve, body.Length);
        Assert.Equal(0u, Word(body, 4));
        AssertObject(body, 4, mutex, "mutex");
        Assert.Equal([1u, pool, 1u, 2u, 7u, 2u, 5u, 9u, 0u], Words(body, 4 + 0x28, 9));

        body = Body(notes, "ULT_COND_INFO", 0x1029, 7, 1);
        Assert.Equal(4 + 0x34 + 4 + Reserve, body.Length);
        AssertObject(body, 4, condition, "cond");
        Assert.Equal([0u, mutex, 1u, 3u, 0u], Words(body, 4 + 0x28, 5));

        body = Body(notes, "ULT_SEMA_INFO", 0x1023, 7, 1);
        Assert.Equal(4 + 0x38 + 4 + Reserve, body.Length);
        AssertObject(body, 4, semaphore, "sema");
        Assert.Equal([0u, pool, 4u, 1u, 11u, 0u], Words(body, 4 + 0x28, 6));
    }

    /// <summary>The whole record's size first; the readers, the writers, then the writer that holds the lock.</summary>
    [Fact]
    public void ReaderWriterLock()
    {
        uint pool = WaitingPool();
        uint rwlock = Object(0x6C, 4, "rwlock");
        GuestMemory.W32(rwlock + 0x24, 21u << 1 | 1);
        GuestMemory.W32(rwlock + 0x28, 1); // write-locked, no reader
        GuestMemory.W32(rwlock + 0x2C, Chain(rwlock, (2, 5), (1, 6), (1, 7)));
        GuestMemory.W32(rwlock + 0x68, pool);
        byte[] body = Body(Notes(), "ULT_RWLOCK_INFO", 0x1028, 0x11, 1);
        Assert.Equal(4 + 0x40 + 4 * 4 + 0x18, body.Length);
        Assert.Equal(0x50u, Word(body, 4));
        AssertObject(body, 4, rwlock, "rwlock");
        Assert.Equal([0u, pool, 1u, 0u, 2u, 1u, 6u, 7u, 5u, 21u, 0u], Words(body, 4 + 0x28, 11));
    }

    /// <summary>The queue with who waits to send and to receive and its items' bytes; its two pools have their notes.</summary>
    [Fact]
    public void QueueAndItsPools()
    {
        uint pool = WaitingPool();
        uint queue = Object(0x94, 5, "queue");
        uint data = Object(0xAC, 7, "data");
        GuestMemory.W32(data + 0x24, 8);
        GuestMemory.W32(data + 0x28, 4);
        GuestMemory.W32(data + 0x84, Chain(queue, (0, 5)));
        GuestMemory.W32(data + 0xA8, pool);
        GuestMemory.W32(queue + 0x2C, Chain(queue, (0, 6)));
        GuestMemory.W32(queue + 0x88, data);
        GuestMemory.W32(queue + 0x8C, pool);
        GuestMemory.W32(queue + 0x90, 3); // the item size
        uint second = _harness.Alloc(0x10);
        GuestMemory.W32(second + 8, _harness.Str("DEF"));
        uint first = _harness.Alloc(0x10);
        GuestMemory.W32(first + 4, second);
        GuestMemory.W32(first + 8, _harness.Str("ABC"));
        uint head = _harness.Alloc(0x10);
        GuestMemory.W32(head + 4, first);
        GuestMemory.W32(queue + 0x4C, head);

        List<(string Name, uint Type, byte[] Descriptor)> notes = Notes();
        byte[] body = Body(notes, "ULT_QUEUE_INFO", 0x1027, 7, 1);
        Assert.Equal(4 + 0x44 + 2 * 4 + 8 + Reserve, body.Length);
        AssertObject(body, 4, queue, "queue");
        Assert.Equal([pool, data, 3u, 1u, 1u, 2u, 5u, 6u], Words(body, 4 + 0x2C, 8));
        Assert.Equal("ABCDEF\0\0", Encoding.ASCII.GetString(body, 4 + 0x44 + 8, 8));

        body = Body(notes, "ULT_Q_POOL_INFO", 0x1025, 7, 1);
        Assert.Equal(4 + 0x40 + Reserve, body.Length);
        AssertObject(body, 4, data, "data");
        Assert.Equal((8u, 4u), (Word(body, 4 + 0x2C), Word(body, 4 + 0x38)));
        body = Body(notes, "ULT_WQPOOL_INFO", 0x1026, 7, 1);
        Assert.Equal(4 + 0x38 + Reserve, body.Length);
        AssertObject(body, 4, pool, "waiting");
        Assert.Equal((8u, 4u), (Word(body, 4 + 0x28), Word(body, 4 + 0x30)));
    }

    /// <summary>Every class in the order of the module's table, between EXTNL_PROC_INFO and TTY_INFO; an object the query
    /// refuses keeps its place (a zero record and the 0x400 words the query did not lower).</summary>
    [Fact]
    public void TheOrderAndAnObjectThatCannotBeRead()
    {
        uint pool = WaitingPool();
        Object(0x6C, 3, "broken"); // no waiting pool
        Mutex(pool, 1);
        Object(0x44, 2, "cond");
        Object(0x6C, 4, "rwlock");
        Object(0x94, 5, "queue");
        Object(0xAC, 7, "data");
        List<(string Name, uint Type, byte[] Descriptor)> notes = Notes();
        int at = notes.FindIndex(n => n.Type == 0x1023);
        Assert.True(at > 0);
        Assert.Equal([0x101Eu, 0x1023u, 0x1024u, 0x1029u, 0x1028u, 0x1027u, 0x1025u, 0x1026u, 0x102Au], notes.Skip(at - 1).Take(9).Select(n => n.Type));
        byte[] body = Body(notes, "ULT_SEMA_INFO", 0x1023, 7, 1);
        Assert.Equal(new byte[0x38 + 0x1000 + Reserve], body[4..]);
        body = Body(notes, "ULT_RWLOCK_INFO", 0x1028, 0x11, 1);
        Assert.Equal(0x44u, Word(body, 4));
        Assert.Equal(new byte[0x40 + 0x18], body[8..]);
    }

    [Fact]
    public void AProcessWithoutLibultObjectsHasNoNote()
    {
        Assert.DoesNotContain(Notes(), n => n.Type is >= 0x1023 and <= 0x1029);
    }

    /// <summary>context.txt says which libult object each stopped thread waits on and who holds it; a chain that points back
    /// to itself (read while the game changes it) ends.</summary>
    [Fact]
    public void TheCaptureNamesWhoWaitsOnWhat()
    {
        Assert.Empty(DebugPerf.UltWaitLines(_harness.Emu));
        uint pool = WaitingPool();
        uint idle = Mutex(pool, 1);
        GuestMemory.WriteCString(idle, "idle");
        _harness.OnGuest(thread =>
        {
            uint mutex = Mutex(pool, 0x77, (0, (uint)thread.Uid));
            uint queue = Object(0x94, 5, "jobs");
            uint data = Object(0xAC, 7, "data");
            // the data pool's chain has the senders of all its queues: one of another queue, then one of this
            uint senders = Chain(_harness.Alloc(8), (0, 0x44));
            GuestMemory.W32(GuestMemory.R32(senders + 4) + 4, GuestMemory.R32(Chain(queue, (0, 0x55)) + 4));
            GuestMemory.W32(data + 0x84, senders);
            GuestMemory.W32(queue + 0x88, data);
            string[] expected =
            [
                $"ult: mutex 'mutex' 0x{mutex:X8}: held by ulthread 0x77, waited by '{thread.Name}' 0x{thread.Uid:X}",
                $"ult: queue (full) 'jobs' 0x{queue:X8}: waited by ulthread 0x55",
            ];
            Assert.Equal(expected, DebugPerf.UltWaitLines(_harness.Emu));
            string context = CaptureContext.Describe(_harness.Emu, "stop");
            Assert.All(expected, line => Assert.Contains(line, context));

            GuestMemory.W32(data + 0x84, 0);
            uint loop = GuestMemory.R32(mutex + 0x34);
            GuestMemory.W32(GuestMemory.R32(loop + 4) + 4, loop);
            Assert.Contains("more", Assert.Single(DebugPerf.UltWaitLines(_harness.Emu)));
        });
    }
}
