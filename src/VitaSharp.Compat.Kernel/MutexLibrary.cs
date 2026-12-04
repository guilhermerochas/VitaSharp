namespace VitaSharp.Core.Compat.Kernel;

/// <summary>A mutex: the thread that has it locked, and how many times.</summary>
internal class CompatMutex(string name, uint attributes, int initialCount) : CompatWaitObject(name, attributes)
{
    /// <summary>Its thread may lock it again.</summary>
    public const uint AttributeRecursive = 0x200;

    public override string TypeName => "mutex";

    public override int Owner => LockThread;

    public int InitialCount => initialCount;

    public bool Recursive => (Attributes & AttributeRecursive) != 0;

    public virtual int LockThread { get; set; }

    public virtual int LockCount { get; set; }

    /// <summary>The light mutex's errors are the mutex's, this much further.</summary>
    public virtual uint ErrorOffset => 0;

    public override void Transfer(CompatStateStream stream)
    {
        base.Transfer(stream);
        LockThread = stream.Value(LockThread);
        LockCount = stream.Value(LockCount);
    }

    public override bool TryGive(CompatKernel kernel, CompatThread thread)
    {
        if (LockCount != 0 && LockThread != thread.Uid)
        {
            return false;
        }

        LockCount += (int)thread.Wait.Value;
        LockThread = thread.Uid;
        return true;
    }

    /// <summary>Nobody has it any more: the next one that waits gets it.</summary>
    public void Release(CompatKernel kernel)
    {
        LockCount = 0;
        LockThread = 0;
        kernel.Serve(this);
    }

    public override void ThreadEnded(CompatKernel kernel, CompatThread thread)
    {
        if (LockThread == thread.Uid)
        {
            Release(kernel);
        }
    }
}

/// <summary>A light mutex keeps its state in the title's memory, where the title's code may look.</summary>
internal sealed class CompatLightMutex(string name, uint attributes, int initialCount, CompatKernelMemory memory, uint workArea)
    : CompatMutex(name, attributes, initialCount)
{
    public const uint WorkAreaSize = 32;

    private const uint ThreadOffset = 4;
    private const uint AttributesOffset = 8;
    private const uint UidOffset = 16;

    public override string TypeName => "light mutex";

    public override uint ErrorOffset => CompatKernelError.UnknownLightMutexId - CompatKernelError.UnknownMutexId;

    public uint WorkArea => workArea;

    public override int LockThread
    {
        get => (int)memory.Read32(workArea + ThreadOffset);
        set => memory.Write32(workArea + ThreadOffset, (uint)value);
    }

    public override int LockCount
    {
        get => (int)memory.Read32(workArea);
        set => memory.Write32(workArea, (uint)value);
    }

    /// <summary>The lock itself is in the title's memory.</summary>
    public override void Transfer(CompatStateStream stream)
    {
        Uid = stream.Value(Uid);
    }

    /// <summary>The id in a work area.</summary>
    public static uint UidAt(CompatKernelMemory memory, uint workArea)
    {
        return memory.Read32(workArea + UidOffset);
    }

    public void WriteWorkArea()
    {
        memory.Fill(workArea, 0, WorkAreaSize);
        memory.Write32(workArea + AttributesOffset, Attributes);
        memory.Write32(workArea + UidOffset, (uint)Uid);
    }

    public void ClearWorkArea()
    {
        memory.Fill(workArea, 0, UidOffset);
        memory.Write32(workArea + ThreadOffset, uint.MaxValue);
        memory.Write32(workArea + UidOffset, uint.MaxValue);
    }

    /// <summary>The kernel does not know whose it is.</summary>
    public override void ThreadEnded(CompatKernel kernel, CompatThread thread)
    {
    }
}

/// <summary>ThreadManForUser's mutexes and Kernel_Library's light ones. Contracts from the open PSPSDK's headers and
/// PPSSPP's measured notes (studied for behaviour only).</summary>
internal static class MutexLibrary
{
    private const string Name = "ThreadManForUser";
    private const string LightName = "Kernel_Library";
    private const uint AttributesKnown = 0xBFF;
    private const uint LightAttributeLimit = 0x400;

    public static void Register(CompatLinker linker)
    {
        linker.AddHandler(Name, "sceKernelCreateMutex", Create);
        linker.AddHandler(Name, "sceKernelDeleteMutex", kernel => Delete(kernel, Find(kernel), CompatKernelError.UnknownMutexId));
        linker.AddHandler(Name, "sceKernelLockMutex", kernel => Lock(kernel, Find(kernel), CompatKernelError.UnknownMutexId, callbacks: false));
        linker.AddHandler(Name, "sceKernelLockMutexCB", kernel => Lock(kernel, Find(kernel), CompatKernelError.UnknownMutexId, callbacks: true));
        linker.AddHandler(Name, "sceKernelTryLockMutex", kernel => TryLock(kernel, Find(kernel), CompatKernelError.UnknownMutexId));
        linker.AddHandler(Name, "sceKernelUnlockMutex", kernel => Unlock(kernel, Find(kernel), CompatKernelError.UnknownMutexId));
        linker.AddHandler(Name, "sceKernelCancelMutex", Cancel);
        linker.AddHandler(Name, "sceKernelReferMutexStatus", GetStatus);
        linker.AddHandler(Name, "sceKernelCreateLwMutex", CreateLight);
        linker.AddHandler(Name, "sceKernelDeleteLwMutex", kernel => WithLight(kernel, mutex => Delete(kernel, mutex, CompatKernelError.UnknownLightMutexId)));
        linker.AddHandler(LightName, "sceKernelLockLwMutex", kernel => WithLight(kernel, mutex => Lock(kernel, mutex, CompatKernelError.UnknownLightMutexId, callbacks: false)));
        linker.AddHandler(LightName, "sceKernelLockLwMutexCB", kernel => WithLight(kernel, mutex => Lock(kernel, mutex, CompatKernelError.UnknownLightMutexId, callbacks: true)));
        linker.AddHandler(LightName, "sceKernelTryLockLwMutex", kernel => WithLight(kernel, mutex => TryLock(kernel, mutex, CompatKernelError.UnknownLightMutexId) == CompatKernelError.Ok ? CompatKernelError.Ok : CompatKernelError.MutexLocked));
        linker.AddHandler(LightName, "sceKernelTryLockLwMutex_600", kernel => WithLight(kernel, mutex => TryLock(kernel, mutex, CompatKernelError.UnknownLightMutexId)));
        linker.AddHandler(LightName, "sceKernelUnlockLwMutex", kernel => WithLight(kernel, mutex => Unlock(kernel, mutex, CompatKernelError.UnknownLightMutexId)));
        linker.AddHandler(LightName, "sceKernelReferLwMutexStatus", kernel => WithLight(kernel, mutex => GetLightStatus(kernel, mutex)));
        linker.AddHandler(Name, "sceKernelReferLwMutexStatusByID", kernel => GetLightStatus(kernel, kernel.FindObject<CompatLightMutex>(kernel.Argument(0))));
    }

    /// <summary>The mutex a call names; a light one has no calls by id.</summary>
    private static CompatMutex? Find(CompatKernel kernel)
    {
        CompatMutex? mutex = kernel.FindObject<CompatMutex>(kernel.Argument(0));
        return mutex is CompatLightMutex ? null : mutex;
    }

    /// <summary>The light mutex a call names by its work area.</summary>
    private static uint WithLight(CompatKernel kernel, Func<CompatLightMutex?, uint> call)
    {
        uint workArea = kernel.Argument(0);
        return (workArea & 3) != 0 || !CompatKernelMemory.IsUser(workArea, CompatLightMutex.WorkAreaSize)
            ? CompatKernelError.AccessError
            : call(kernel.FindObject<CompatLightMutex>(CompatLightMutex.UidAt(kernel.Memory, workArea)));
    }

    /// <summary>(name, attributes, initial count, option)</summary>
    private static uint Create(CompatKernel kernel)
    {
        string? name = kernel.Memory.ReadName(kernel.Argument(0));
        uint attributes = kernel.Argument(1);
        int count = (int)kernel.Argument(2);
        uint problem = CheckNew(name, (attributes & ~AttributesKnown) == 0, attributes, count);
        if (name == null || problem != CompatKernelError.Ok)
        {
            return problem;
        }

        CompatMutex mutex = new(name, attributes, count);
        LockFirst(kernel, mutex, count);
        return kernel.AddObject(mutex);
    }

    /// <summary>(work area, name, attributes, initial count, option)</summary>
    private static uint CreateLight(CompatKernel kernel)
    {
        uint workArea = kernel.Argument(0);
        string? name = kernel.Memory.ReadName(kernel.Argument(1));
        uint attributes = kernel.Argument(2);
        int count = (int)kernel.Argument(3);
        uint problem = CheckNew(name, attributes < LightAttributeLimit, attributes, count);
        if (name == null || problem != CompatKernelError.Ok)
        {
            return problem;
        }

        if ((workArea & 3) != 0 || !CompatKernelMemory.IsUser(workArea, CompatLightMutex.WorkAreaSize))
        {
            return CompatKernelError.IllegalAddress;
        }

        CompatLightMutex mutex = new(name, attributes, count, kernel.Memory, workArea);
        kernel.AddObject(mutex);
        mutex.WriteWorkArea();
        LockFirst(kernel, mutex, count);
        return CompatKernelError.Ok;
    }

    private static uint CheckNew(string? name, bool attributesKnown, uint attributes, int count)
    {
        if (name == null)
        {
            return CompatKernelError.Error;
        }

        if (!attributesKnown)
        {
            return CompatKernelError.IllegalAttributes;
        }

        bool countFits = count is 0 or 1 || (count > 1 && (attributes & CompatMutex.AttributeRecursive) != 0);
        return countFits ? CompatKernelError.Ok : CompatKernelError.IllegalCount;
    }

    private static void LockFirst(CompatKernel kernel, CompatMutex mutex, int count)
    {
        if (count > 0)
        {
            mutex.LockCount = count;
            mutex.LockThread = kernel.Current!.Uid;
        }
    }

    private static uint Delete(CompatKernel kernel, CompatMutex? mutex, uint unknown)
    {
        if (mutex == null)
        {
            return unknown;
        }

        kernel.DeleteObject(mutex);
        (mutex as CompatLightMutex)?.ClearWorkArea();
        return CompatKernelError.Ok;
    }

    /// <summary>(mutex, count, timeout)</summary>
    private static uint Lock(CompatKernel kernel, CompatMutex? mutex, uint unknown, bool callbacks)
    {
        uint problem = CheckLock(kernel, mutex, unknown);
        return mutex == null || problem != CompatKernelError.Ok
            ? problem
            : kernel.TakeOrWait(mutex, kernel.Argument(1), 0, kernel.Argument(2), callbacks);
    }

    /// <summary>(mutex, count)</summary>
    private static uint TryLock(CompatKernel kernel, CompatMutex? mutex, uint unknown)
    {
        uint problem = CheckLock(kernel, mutex, unknown);
        if (mutex == null || problem != CompatKernelError.Ok)
        {
            return problem;
        }

        return kernel.TryTake(mutex, kernel.Argument(1), 0) ? CompatKernelError.Ok : CompatKernelError.MutexLocked + mutex.ErrorOffset;
    }

    /// <summary>(mutex, count)</summary>
    private static uint Unlock(CompatKernel kernel, CompatMutex? mutex, uint unknown)
    {
        if (mutex == null)
        {
            return unknown;
        }

        int count = (int)kernel.Argument(1);
        if (!CountFits(mutex, count))
        {
            return CompatKernelError.IllegalCount;
        }

        if (mutex.LockCount == 0 || mutex.LockThread != kernel.Current!.Uid)
        {
            return CompatKernelError.MutexNotLocked + mutex.ErrorOffset;
        }

        if (mutex.LockCount < count)
        {
            return CompatKernelError.MutexUnlockUnderflow + mutex.ErrorOffset;
        }

        mutex.LockCount -= count;
        if (mutex.LockCount == 0)
        {
            mutex.Release(kernel);
        }

        return CompatKernelError.Ok;
    }

    /// <summary>(mutex, new count, number of waiting threads)</summary>
    private static uint Cancel(CompatKernel kernel)
    {
        CompatMutex? mutex = Find(kernel);
        if (mutex == null)
        {
            return CompatKernelError.UnknownMutexId;
        }

        int count = (int)kernel.Argument(1);
        if (count > 0 && !CountFits(mutex, count))
        {
            return CompatKernelError.IllegalCount;
        }

        kernel.CancelWaits(mutex, kernel.Argument(2));
        mutex.Release(kernel);
        LockFirst(kernel, mutex, count);
        return CompatKernelError.Ok;
    }

    /// <summary>(mutex, status)</summary>
    private static uint GetStatus(CompatKernel kernel)
    {
        CompatMutex? mutex = Find(kernel);
        return mutex == null
            ? CompatKernelError.UnknownMutexId
            : kernel.Memory.WriteStatus(
                kernel.Argument(1), mutex.Name, [mutex.Attributes, (uint)mutex.InitialCount, (uint)mutex.LockCount, ThreadOrNone(mutex), kernel.WaiterCount(mutex)]);
    }

    /// <summary>(light mutex, status)</summary>
    private static uint GetLightStatus(CompatKernel kernel, CompatLightMutex? mutex)
    {
        return mutex == null
            ? CompatKernelError.UnknownLightMutexId
            : kernel.Memory.WriteStatus(
                kernel.Argument(1),
                mutex.Name,
                [mutex.Attributes, (uint)mutex.Uid, mutex.WorkArea, (uint)mutex.InitialCount, (uint)mutex.LockCount, ThreadOrNone(mutex), kernel.WaiterCount(mutex)]);
    }

    private static uint ThreadOrNone(CompatMutex mutex)
    {
        return mutex.LockThread == 0 ? uint.MaxValue : (uint)mutex.LockThread;
    }

    private static bool CountFits(CompatMutex mutex, int count)
    {
        return count == 1 || (count > 1 && mutex.Recursive);
    }

    /// <summary>What a lock answers before it takes or waits.</summary>
    private static uint CheckLock(CompatKernel kernel, CompatMutex? mutex, uint unknown)
    {
        if (mutex == null)
        {
            return unknown;
        }

        int count = (int)kernel.Argument(1);
        if (!CountFits(mutex, count))
        {
            return CompatKernelError.IllegalCount;
        }

        if ((long)mutex.LockCount + count > int.MaxValue)
        {
            return CompatKernelError.MutexLockOverflow + mutex.ErrorOffset;
        }

        return mutex.LockThread == kernel.Current!.Uid && !mutex.Recursive ? CompatKernelError.MutexAlreadyLocked + mutex.ErrorOffset : CompatKernelError.Ok;
    }
}
