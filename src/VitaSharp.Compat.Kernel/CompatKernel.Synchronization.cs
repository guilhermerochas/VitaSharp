namespace VitaSharp.Core.Compat.Kernel;

/// <summary>A semaphore: its waiting threads are the ones whose wait names it.</summary>
internal sealed class CompatSemaphore(string name, uint attributes, int initialCount, int maximumCount)
{
    public string Name => name;

    public uint Attributes => attributes;

    public int InitialCount { get; } = initialCount;

    public int MaximumCount => maximumCount;

    public int Count { get; set; } = initialCount;
}

/// <summary>An event flag: 32 bits threads wait for.</summary>
internal sealed class CompatEventFlag(string name, uint attributes, uint initialPattern)
{
    public string Name => name;

    public uint Attributes => attributes;

    public uint InitialPattern { get; } = initialPattern;

    public uint Pattern { get; set; } = initialPattern;
}

/// <summary>The compat kernel's objects threads wait for.</summary>
public sealed partial class CompatKernel
{
    internal Dictionary<int, CompatSemaphore> Semaphores { get; } = [];

    internal Dictionary<int, CompatEventFlag> EventFlags { get; } = [];

    /// <summary>The threads that wait for an object, first come first, or best priority first.</summary>
    internal List<CompatThread> Waiters(CompatWaitKind kind, int uid, bool byPriority = false)
    {
        return
        [
            .. _threads.Values.Where(thread => thread.Status == CompatThreadStatus.Waiting && thread.WaitKind == kind && thread.WaitUid == uid)
                .OrderBy(thread => byPriority ? thread.Priority : 0).ThenBy(thread => thread.WaitOrder),
        ];
    }

    /// <summary>The running thread waits for an object, at most for the microseconds at <paramref name="timeoutAddress"/>
    /// (an address that is none: for ever).</summary>
    internal void WaitFor(CompatWaitKind kind, int uid, uint timeoutAddress)
    {
        bool timed = (timeoutAddress & 3) == 0 && CompatKernelMemory.IsUser(timeoutAddress, 4);
        Wait(kind, uid, timed ? Memory.Read32(timeoutAddress) : null, timed ? timeoutAddress : 0);
    }

    /// <summary>A wait ended by its time: what that means to the object.</summary>
    private void WaitTimedOut(CompatThread thread, CompatWaitKind kind)
    {
        if (kind == CompatWaitKind.Semaphore)
        {
            SemaphoreLibrary.WaitTimedOut(this, thread.WaitUid);
        }
        else if (kind == CompatWaitKind.EventFlag)
        {
            EventFlagLibrary.WritePattern(this, thread.WaitResultAddress, EventFlags[thread.WaitUid].Pattern);
        }
    }
}
