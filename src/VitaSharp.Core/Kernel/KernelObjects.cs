using System.Collections.Concurrent;
using VitaSharp.Core.SaveState;

namespace VitaSharp.Core.Kernel;

/// <summary>A <see cref="KernelObject"/> type that is never registered in an object table (a stand-in the HLE code
/// compares against): save states need no record for it.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class NeverInObjectTableAttribute : Attribute;

public abstract class KernelObject
{
    public int Uid { get; internal set; }
    /// <summary>The object's name (ksceGUIDSetName renames a kernel object).</summary>
    public string Name { get; set; } = "";
    /// <summary>Process that created the object (<see cref="ProcessScope.CurrentPid"/> at registration; 0 = the system).</summary>
    public int OwnerPid { get; internal set; }

    private string? _waitDescription;
    /// <summary>"kind name" shown in thread states; built once so blocking waits do not allocate a string each time.</summary>
    public string WaitDescription => _waitDescription ??= $"{GetType().Name.ToLowerInvariant()} {Name}";

    /// <summary>Class reported by sceKernelGetThreadmgrUIDClass (Vita3K numbering: thread 1, semaphore 2, event flag 3,
    /// mutex 4, cond 5, timer 6, msg pipe 7, callback 8, thread event 9, lw mutex 10, lw cond 11, rw lock 12,
    /// simple event 13); 0 for objects that are not threadmgr objects.</summary>
    public virtual int UidClass => 0;

    /// <summary>Handles handed out by sceKernelOpen* and not yet closed (the Open returns the creator's UID).</summary>
    public int OpenCount;

    /// <summary>Deleted (by its creator, or with its creator's process) while handles opened by name were still open: the
    /// object stays, reference counted as on the Vita, until the last of those handles is closed, and can no longer be
    /// opened. libipmi servers close the semaphores and event flags of a client that already deleted them.</summary>
    public volatile bool Orphaned;

    /// <summary>The guest thread whose call last signalled this object (woke its waiters or made it ready; null: a host
    /// thread, a timer), and the guest cycles it had run at that moment (<see cref="GuestThread.OwnCycles"/>, the
    /// call's own cost included). A thread that wakes on this object, or finds it ready without waiting, takes them as
    /// its waker (<see cref="GuestThread.WaitForWaker"/>).</summary>
    internal GuestThread? Signaller { get; private set; }
    internal long SignallerProgress { get; private set; }

    /// <summary>The signaller's <see cref="GuestThread.CoreReleases"/> at the signal.</summary>
    internal int SignallerCoreReleases { get; private set; }

    /// <summary>The guest time of the last signal (<see cref="Util.GuestClock.Ticks"/>): a timed wait it ends writes back the
    /// time that was left at the signal, as the kernel's timer stops there, not when the woken host thread runs.</summary>
    internal long SignalTicks { get; private set; } = long.MinValue;

    /// <summary>The host timestamp of the last signal (<see cref="Util.GuestClock.HostNow"/>): how long a thread it made
    /// ready has been waiting for its host thread (<see cref="WorkClock"/>).</summary>
    internal long SignalHostTicks { get; private set; }

    /// <summary>Records the calling thread as the one that last signalled this object (the caller holds its lock).</summary>
    protected void RecordSignal()
    {
        GuestThread? current = GuestThread.Current;
        Signaller = current;
        SignallerProgress = current?.OwnCycles ?? 0;
        SignallerCoreReleases = current?.CoreReleases ?? 0;
        SignalTicks = Util.GuestClock.Ticks;
        SignalHostTicks = Util.GuestClock.HostNow();
    }

    /// <summary>Wakes the threads waiting on this object (the caller holds its lock) and records who woke them.</summary>
    protected void WakeWaiters()
    {
        GuestThread.Current?.ChargeSchedulerWork(); // a signal that wakes a waiter goes through the scheduler
        RecordSignal();
        Monitor.PulseAll(this);
    }

    /// <summary>The calling thread took this object's state without waiting (a wait that was already satisfied, a
    /// poll): the thread that signalled it is its waker, as for a wake-up. Waiting there on the Vita would not have
    /// changed the order: the signaller's next calls still come right after its signal.</summary>
    protected void ObserveSignal() => GuestThread.Current?.WokenBy(this);

    /// <summary>The object's last <paramref name="last"/> operations for the thread dumps (<see cref="SyncHistory"/>),
    /// times relative to <paramref name="nowTicks"/> (<see cref="SyncHistory.Now"/>); empty for objects without a
    /// history.</summary>
    internal virtual string DescribeHistory(long nowTicks, int last = SyncHistory.Length) => "";
}

/// <summary>Helpers shared by the sceKernelGet*Info functions.</summary>
public static class KernelInfo
{
    /// <summary>
    /// Copies the start of <paramref name="full"/> to the guest struct at <paramref name="info"/>: its first field (size)
    /// sets how many bytes are copied, and is written back. NULL → ILLEGAL_ADDR, size larger than the struct → NO_MEMORY.
    /// </summary>
    public static int Write(uint info, ReadOnlySpan<byte> full, int nullError = SceError.ILLEGAL_ADDR)
    {
        if (info == 0)
        {
            return nullError;
        }

        uint size = Memory.GuestMemory.R32(info);
        if (size > (uint)full.Length)
        {
            return SceError.NO_MEMORY;
        }

        full[..(int)size].CopyTo(Memory.GuestMemory.Span(info, (int)size));
        if (size >= 4)
        {
            Memory.GuestMemory.W32(info, size);
        }

        return SceError.OK;
    }

    /// <summary>Writes the common header of the Info structs: +0 size, +4 uid, +8 name[32], +0x28 attr.</summary>
    public static void Header(Span<byte> full, int uid, string name, uint attr)
    {
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(full, full.Length);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(full[4..], uid);
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(name);
        bytes.AsSpan(0, Math.Min(bytes.Length, 31)).CopyTo(full[8..]);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(full[0x28..], attr);
    }

    public static void Put(Span<byte> full, int offset, uint v) => System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(full[offset..], v);
    public static void Put(Span<byte> full, int offset, int v) => System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(full[offset..], v);
    public static void Put64(Span<byte> full, int offset, ulong v) => System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(full[offset..], v);

    /// <summary>
    /// sceKernelOpen*: finds the object by name (optionally filtered), counts the handle and returns its UID (the
    /// hardware returns a new UID referencing the same object; the creator's UID behaves the same here).
    /// NULL name → ILLEGAL_ADDR, longer than 31 bytes → UID_NAME_TOO_LONG, not found → UID_CANNOT_FIND_BY_NAME.
    /// </summary>
    public static int OpenByName<T>(ObjectTable objects, uint namePtr, Func<T, bool>? filter = null) where T : KernelObject
    {
        if (namePtr == 0)
        {
            return SceError.ILLEGAL_ADDR;
        }

        string name = Memory.GuestMemory.ReadCString(namePtr, 256);
        if (System.Text.Encoding.UTF8.GetByteCount(name) > 31)
        {
            return SceError.UID_NAME_TOO_LONG;
        }

        T? o = objects.All<T>().FirstOrDefault(x => x.Name == name && !x.Orphaned && (filter == null || filter(x)));
        if (o == null)
        {
            return SceError.UID_CANNOT_FIND_BY_NAME;
        }

        Interlocked.Increment(ref o.OpenCount);
        if (o is MsgPipe pipe)
        {
            pipe.Signal(MsgPipe.EventOpen);
        }

        return o.Uid;
    }

    /// <summary>sceKernelClose*: releases a handle; never deletes the object.</summary>
    public static int CloseHandle<T>(ObjectTable objects, int uid, int unknownError, Func<T, bool>? filter = null) where T : KernelObject
    {
        T? o = objects.Get<T>(uid);
        if (o == null || (filter != null && !filter(o)))
        {
            return unknownError;
        }

        int c;
        while ((c = Volatile.Read(ref o.OpenCount)) > 0 && Interlocked.CompareExchange(ref o.OpenCount, c - 1, c) != c)
        {
        }
        if (o is MsgPipe closed)
        {
            closed.Signal(MsgPipe.EventClose);
        }
        // the last handle to a deleted pipe: the object goes away now
        if (o is MsgPipe { IsDeleted: true } && Volatile.Read(ref o.OpenCount) == 0)
        {
            objects.Remove(uid);
        }
        else if (o.Orphaned && Volatile.Read(ref o.OpenCount) == 0)
        {
            objects.Remove(uid);
        }

        return SceError.OK;
    }
}

/// <summary>Common SCE error codes.</summary>
public static class SceError
{
    public const int OK = 0;
    public const int ERROR = unchecked((int)0x80020001);
    public const int NOT_IMPLEMENTED = unchecked((int)0x80020002);
    public const int INVALID_ARGUMENT = unchecked((int)0x80020005);
    public const int ILLEGAL_ADDR = unchecked((int)0x80020006);
    public const int ILLEGAL_SIZE = unchecked((int)0x8002000B);
    public const int NO_MEMORY = unchecked((int)0x8002710B);
    public const int ILLEGAL_TYPE = unchecked((int)0x8002000C);
    public const int UNKNOWN_UID = unchecked((int)0x80028001);
    public const int ILLEGAL_THREAD_ID = unchecked((int)0x80028022);
    public const int UNKNOWN_THREAD_ID = unchecked((int)0x80028021);
    public const int ILLEGAL_PRIORITY = unchecked((int)0x80028023);
    public const int ILLEGAL_EXCPCODE = unchecked((int)0x80027001);
    public const int ILLEGAL_EXCPHANDLER = unchecked((int)0x80027002);
    public const int NOT_DORMANT = unchecked((int)0x80028028);
    public const int DORMANT = unchecked((int)0x80028027);
    public const int WAIT_TIMEOUT = unchecked((int)0x80028005);
    public const int WAIT_CANCEL = unchecked((int)0x80028007);
    public const int WAIT_DELETE = unchecked((int)0x80028006);
    public const int UNKNOWN_SEMA_ID = unchecked((int)0x80028101);
    public const int SEMA_ZERO = unchecked((int)0x80028102);
    public const int SEMA_OVF = unchecked((int)0x80028103);
    public const int UNKNOWN_EVF_ID = unchecked((int)0x800280E1);
    public const int EVF_COND = unchecked((int)0x800280E3);
    public const int EVF_MULTI = unchecked((int)0x800280E2);
    public const int UNKNOWN_MUTEX_ID = unchecked((int)0x80028141);
    public const int MUTEX_RECURSIVE = unchecked((int)0x80028142);
    public const int MUTEX_LOCK_OVF = unchecked((int)0x80028143);
    public const int MUTEX_UNLOCK_UDF = unchecked((int)0x80028144);
    public const int MUTEX_FAILED_TO_OWN = unchecked((int)0x80028145);
    public const int MUTEX_NOT_OWNED = unchecked((int)0x80028146);
    public const int LW_MUTEX_FAILED_TO_OWN = unchecked((int)0x80028185);
    public const int LW_MUTEX_NOT_OWNED = unchecked((int)0x80028186);
    public const int LW_MUTEX_RECURSIVE = unchecked((int)0x80028182);
    public const int LW_MUTEX_UNLOCK_UDF = unchecked((int)0x80028184);
    public const int UNKNOWN_COND_ID = unchecked((int)0x800281A1);
    /// <summary>A cond wait's mutex was deleted (or cancelled) while the woken waiter locked it again; the cond itself
    /// was deleted while it waited (threadmgr 3.74).</summary>
    public const int WAIT_DELETE_MUTEX = unchecked((int)0x800281A2);
    public const int WAIT_CANCEL_MUTEX = unchecked((int)0x800281A3);
    public const int WAIT_DELETE_COND = unchecked((int)0x800281A4);
    /// <summary>The same for a lightweight cond and its lightweight mutex.</summary>
    public const int WAIT_DELETE_LW_MUTEX = unchecked((int)0x800281C2);
    public const int WAIT_DELETE_LW_COND = unchecked((int)0x800281C3);
    public const int UNKNOWN_CALLBACK_ID = unchecked((int)0x800280A1);
    /// <summary>threadmgr's internal end of a CB wait that a callback notification interrupted: the waiter runs its
    /// callbacks and waits again; never returned to the guest.</summary>
    public const int NOTIFY_CALLBACK = unchecked((int)0x800280A2);
    /// <summary>sceKernelUnregisterCallbackFromEvent: the callback is not registered to the event.</summary>
    public const int CALLBACK_NOT_REGISTERED = unchecked((int)0x800280A3);
    public const int UNKNOWN_MSG_PIPE_ID = unchecked((int)0x80028221);
    public const int MPP_EMPTY = unchecked((int)0x80028223);
    /// <summary>The pipe was deleted (by its creator, or with its process) while this handle to it stayed open.</summary>
    public const int MPP_DELETED = unchecked((int)0x80028224);
    public const int MPP_FULL = unchecked((int)0x80028222);
    public const int UNKNOWN_RW_LOCK_ID = unchecked((int)0x800281E1);
    public const int UNKNOWN_TIMER_ID = unchecked((int)0x80028241);
    /// <summary>Lookup by name failed (sceKernelFind*/Open* by name); same value as UID_CANNOT_FIND_BY_NAME.</summary>
    public const int NOT_FOUND = unchecked((int)0x8002450A);
    public const int UID_CANNOT_FIND_BY_NAME = unchecked((int)0x8002450A);
    public const int NOSYS = unchecked((int)0x80020003);
    public const int ILLEGAL_PERMISSION = unchecked((int)0x80020008);
    public const int INVALID_FLAGS = unchecked((int)0x8002000A);
    public const int ILLEGAL_PATTERN = unchecked((int)0x8002000D);
    public const int ILLEGAL_ATTR = unchecked((int)0x8002000E);
    public const int ILLEGAL_COUNT = unchecked((int)0x8002000F);
    public const int ILLEGAL_MODE = unchecked((int)0x80020010);
    public const int UID_NAME_TOO_LONG = unchecked((int)0x80024002);
    public const int INVALID_UID = unchecked((int)0x80024501);
    public const int BLOCK_ERROR = unchecked((int)0x80024700);
    /// <summary>Vita3K only (not in the SDK header).</summary>
    public const int ILLEGAL_BLOCK_ID = unchecked((int)0x80024701);
    public const int ILLEGAL_MEMBLOCK_SIZE = unchecked((int)0x80024B05);
    public const int MEMBLOCK_RANGE_ERROR = unchecked((int)0x80024B09);
    public const int MEMBLOCK_OVERFLOW = unchecked((int)0x80024B0B);
    public const int DIFFERENT_UID_CLASS = unchecked((int)0x80028002);
    public const int CAN_NOT_WAIT = unchecked((int)0x80028004);
    public const int ILLEGAL_STACK_SIZE = unchecked((int)0x80028024);
    public const int ILLEGAL_CPU_AFFINITY_MASK = unchecked((int)0x80028025);
    public const int NOT_SUSPENDED = unchecked((int)0x8002802E);
    public const int UNKNOWN_THREAD_EVENT_ID = unchecked((int)0x80028061);
    public const int KERNEL_TLS_ERROR = unchecked((int)0x80028080);
    public const int ALREADY_SENT = unchecked((int)0x80028121);
    public const int UNKNOWN_LW_MUTEX_ID = unchecked((int)0x80028181);
    public const int LW_MUTEX_LOCK_OVF = unchecked((int)0x80028183);
    public const int UNKNOWN_LW_COND_ID = unchecked((int)0x800281C1);
    public const int RW_LOCK_RECURSIVE = unchecked((int)0x800281E2);
    public const int RW_LOCK_LOCK_OVF = unchecked((int)0x800281E3);
    public const int RW_LOCK_NOT_OWNED = unchecked((int)0x800281E4);
    public const int RW_LOCK_UNLOCK_UDF = unchecked((int)0x800281E5);
    public const int RW_LOCK_FAILED_TO_LOCK = unchecked((int)0x800281E6);
    public const int RW_LOCK_FAILED_TO_UNLOCK = unchecked((int)0x800281E7);
    public const int UNKNOWN_EVENT_ID = unchecked((int)0x80028201);
    public const int EVENT_COND = unchecked((int)0x80028202);
    public const int MODULEMGR_NO_MOD = unchecked((int)0x8002D011);
    public const int MODULEMGR_INVALID_PROCESS_UID = unchecked((int)0x8002D017);
    public const int ILLEGAL_ELF_HEADER = unchecked((int)0x80025001);
    public const int ILLEGAL_SELF_HEADER = unchecked((int)0x80025002);
    public const int INVALID_UID_CLASS = unchecked((int)0x80024508);
    /// <summary>The object's class chain does not contain the class asked (sysmem's subclass reference).</summary>
    public const int UID_NOT_OF_SUBCLASS = unchecked((int)0x80024509);
    public const int ILLEGAL_HEAP_ID = unchecked((int)0x80024901);
    public const int INVALID_PID = unchecked((int)0x80029001);
    public const int NO_PROCESS_DATA = unchecked((int)0x8002900B);
    public const int MODULEMGR_NOENT = unchecked((int)0x8002D01C);
    /// <summary>A module whose export table the module manager refuses (a syscall library outside the kernel, or
    /// one with variables).</summary>
    public const int MODULEMGR_ILLEGAL_EXPORT = unchecked((int)0x8002D01E);
    /// <summary>An export table whose entries are not all 0x20 bytes.</summary>
    public const int MODULEMGR_ILLEGAL_EXPORT_TABLE = unchecked((int)0x8002D009);
    /// <summary>An import table whose entries are not all 0x24 or all 0x34 bytes.</summary>
    public const int MODULEMGR_ILLEGAL_IMPORT_TABLE = unchecked((int)0x8002D00A);
    public const int LIBRARYDB_NO_MOD = unchecked((int)0x8002D082);
    public const int ERRNO_ENOSYS = unchecked((int)0x80010058);

    // IO
    public const int IO_ENOENT = unchecked((int)0x80010002);
    public const int IO_EBADF = unchecked((int)0x80010009);
    public const int IO_EEXIST = unchecked((int)0x80010011);
    public const int IO_ENODEV = unchecked((int)0x80010013);
    public const int IO_ENOTDIR = unchecked((int)0x80010014);
    public const int IO_EISDIR = unchecked((int)0x80010015);
    public const int IO_EINVAL = unchecked((int)0x80010016);
    public const int IO_EMFILE = unchecked((int)0x80010018);
    public const int IO_ENOSPC = unchecked((int)0x8001001C);
    public const int IO_EACCES = unchecked((int)0x8001000D);
    public const int IO_ENOTEMPTY = unchecked((int)0x8001005A);
}

/// <summary>UID table shared by every kernel object kind (and by every process: <see cref="VitaSystem.Objects"/>).</summary>
public sealed partial class ObjectTable : ISnapshotObjects
{
    private readonly ConcurrentDictionary<int, KernelObject> _objects = new();
    private int _next = 0x4001_0001;

    public int Register(KernelObject kernelObject)
    {
        int uid = Interlocked.Add(ref _next, 2);
        kernelObject.Uid = uid;
        if (kernelObject is GuestThread { Core: { } registeredCore })
        {
            registeredCore.Phases.ThreadUid = uid;
        }

        kernelObject.OwnerPid = kernelObject switch
        {
            ProcessObject => uid,
            GuestThread t => t.Pid,
            _ => ProcessScope.CurrentPid
        };
        _objects[uid] = kernelObject;
        return uid;
    }

    public T? Get<T>(int uid) where T : KernelObject => _objects.TryGetValue(uid, out KernelObject? kernelObject) ? kernelObject as T : null;

    T? ISnapshotObjects.Get<T>(int uid) where T : class => _objects.TryGetValue(uid, out KernelObject? kernelObject) ? kernelObject as T : null;

    public bool Remove(int uid) => _objects.TryRemove(uid, out _);

    /// <summary>Deletes a message pipe: its waiters wake with WAIT_DELETE. When handles opened by name are still open
    /// the object stays (unnamed for sceKernelOpenMsgPipe) until the last one is closed, and returns true.</summary>
    public bool Delete(MsgPipe pipe)
    {
        pipe.Delete();
        if (Volatile.Read(ref pipe.OpenCount) > 0)
        {
            return true;
        }

        _objects.TryRemove(pipe.Uid, out _);
        return false;
    }
    /// <summary>sceKernelDelete* of a semaphore, event flag or mutex: gone now, or orphaned while opened handles remain.</summary>
    public void Delete(KernelObject kernelObject)
    {
        if (Volatile.Read(ref kernelObject.OpenCount) > 0)
        {
            kernelObject.Orphaned = true;
            return;
        }
        _objects.TryRemove(kernelObject.Uid, out _);
    }
    public IEnumerable<T> All<T>() where T : KernelObject => _objects.Values.OfType<T>();
    /// <summary>The objects of one kind that process <paramref name="pid"/> created.</summary>
    public IEnumerable<T> Owned<T>(int pid) where T : KernelObject => _objects.Values.OfType<T>().Where(o => o.OwnerPid == pid);

    /// <summary>Drops every object process <paramref name="pid"/> owns (its exit or exec; the process and application records stay); returns how many.</summary>
    public int RemoveOwnedBy(int pid)
    {
        int n = 0;
        foreach ((int uid, KernelObject? kernelObject) in _objects)
        {
            if (kernelObject.OwnerPid != pid || kernelObject is ProcessObject or AppObject)
            {
                continue;
            }
            // a message pipe another process still holds a handle to stays until that handle is closed: its
            // operations fail with MPP_DELETED (a libipmi server sees its client gone)
            if (kernelObject is MsgPipe pipe)
            {
                if (!Delete(pipe))
                {
                    n++;
                }

                continue;
            }
            if (Volatile.Read(ref kernelObject.OpenCount) > 0)
            {
                kernelObject.Orphaned = true;
                continue;
            }
            if (_objects.TryRemove(uid, out _))
            {
                n++;
            }
        }
        return n;
    }

    public T? FindByName<T>(string name) where T : KernelObject => _objects.Values.OfType<T>().FirstOrDefault(o => o.Name == name);
}
