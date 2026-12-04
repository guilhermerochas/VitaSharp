using System.Globalization;

namespace VitaSharp.Core.Compat.Kernel;

/// <summary>A kernel object threads wait for: the waiting threads are the ones whose wait names it.</summary>
internal abstract class CompatWaitObject(string name, uint attributes)
{
    /// <summary>The waiting thread of the best priority is served first, not the first come.</summary>
    public const uint AttributeByPriority = 0x100;

    public string Name => name;

    public uint Attributes => attributes;

    public int Uid { get; set; }

    /// <summary>The save state has what the object holds besides what it is made with.</summary>
    public virtual void Transfer(CompatStateStream stream)
    {
        Uid = stream.Value(Uid);
    }

    /// <summary>What the F8 calls it.</summary>
    public abstract string TypeName { get; }

    /// <summary>What it holds, for the F8.</summary>
    public virtual string Contents => string.Empty;

    /// <summary>The thread the object belongs to while it does; 0: none.</summary>
    public virtual int Owner => 0;

    /// <summary>Its place in the queue goes by its priority, not by when it came.</summary>
    public virtual bool IsServedByPriority(CompatThread thread)
    {
        return (Attributes & AttributeByPriority) != 0;
    }

    /// <summary>A waiting thread, for the F8.</summary>
    public virtual string DescribeWaiter(CompatThread thread)
    {
        return thread.Name;
    }

    /// <summary>Gives the thread what its wait asks for; false when it is not there.</summary>
    public abstract bool TryGive(CompatKernel kernel, CompatThread thread);

    /// <summary>A wait ended without it: its time came, or the object was cancelled or deleted.</summary>
    public virtual void GaveUp(CompatKernel kernel, CompatThread thread)
    {
    }

    /// <summary>A thread left the queue as its time came.</summary>
    public virtual void QueueMoved(CompatKernel kernel)
    {
    }

    /// <summary>A thread ended: what it had of the object goes back.</summary>
    public virtual void ThreadEnded(CompatKernel kernel, CompatThread thread)
    {
    }
}

/// <summary>The compat kernel's objects threads wait for: one way to wait, to be served, to time out, to cancel and to
/// delete for all of them.</summary>
public sealed partial class CompatKernel
{
    private readonly OrderedDictionary<int, CompatWaitObject> _objects = [];

    /// <summary>The core's thread changes the tables of threads and objects under it; the F8 reads them under it.</summary>
    private readonly object _tablesLock = new();

    /// <summary>Gives an object its id.</summary>
    internal uint AddObject(CompatWaitObject added)
    {
        added.Uid = NewUid();
        lock (_tablesLock)
        {
            _objects[added.Uid] = added;
        }

        return (uint)added.Uid;
    }

    /// <summary>The object of an id; null when there is none of this type.</summary>
    internal T? FindObject<T>(uint uid)
        where T : CompatWaitObject
    {
        return _objects.GetValueOrDefault((int)uid) as T;
    }

    /// <summary>Forgets an object; whoever waits for it goes on with "deleted".</summary>
    internal uint DeleteObject(CompatWaitObject deleted)
    {
        lock (_tablesLock)
        {
            _objects.Remove(deleted.Uid);
        }

        EndWaits(deleted, CompatKernelError.WaitDeleted);
        return CompatKernelError.Ok;
    }

    /// <summary>Ends the waits for an object with "cancelled"; their number goes to <paramref name="countAddress"/>.</summary>
    internal uint CancelWaits(CompatWaitObject cancelled, uint countAddress)
    {
        Memory.TryWrite32(countAddress, WaiterCount(cancelled));
        EndWaits(cancelled, CompatKernelError.WaitCancelled);
        return CompatKernelError.Ok;
    }

    internal uint WaiterCount(CompatWaitObject waited)
    {
        return (uint)_threads.Values.Count(thread => IsWaitingFor(thread, waited));
    }

    /// <summary>Gives the waiting threads what is there for them; with <paramref name="inOrder"/> nobody goes past one
    /// that has to wait on.</summary>
    internal void Serve(CompatWaitObject served, bool inOrder = false)
    {
        foreach (CompatThread thread in Waiters(served))
        {
            if (served.TryGive(this, thread))
            {
                Wake(thread, CompatKernelError.Ok);
            }
            else if (inOrder)
            {
                break;
            }
        }
    }

    /// <summary>The running thread takes what it wants of an object if it is there. With <paramref name="inOrder"/> nobody
    /// goes past the ones that wait; with <paramref name="callbacks"/> the notified ones run first, in a wait.</summary>
    internal bool TryTake(CompatWaitObject wanted, uint value, uint resultAddress, uint mode = 0, bool inOrder = false, bool callbacks = false)
    {
        CompatWait wait = _current!.Wait;
        wait.Value = value;
        wait.ResultAddress = resultAddress;
        wait.Mode = mode;
        bool hasToWait = (callbacks && _current.NotifiedCallback != null) || (inOrder && WaiterCount(wanted) != 0);
        return !hasToWait && wanted.TryGive(this, _current);
    }

    /// <summary>The same, and it waits for what is not there.</summary>
    internal uint TakeOrWait(CompatWaitObject wanted, uint value, uint resultAddress, uint timeoutAddress, bool callbacks, bool inOrder = false, uint mode = 0)
    {
        if (WaitError != CompatKernelError.Ok)
        {
            // not even when what it wants is there
            return WaitError;
        }

        if (!TryTake(wanted, value, resultAddress, mode, inOrder, callbacks: callbacks))
        {
            WaitFor(CompatWaitKind.Object, wanted.Uid, timeoutAddress, callbacks);
        }

        return CompatKernelError.Ok;
    }

    /// <summary>The running thread waits, at most for the microseconds at <paramref name="timeoutAddress"/> (an address
    /// that is none: for ever).</summary>
    internal void WaitFor(CompatWaitKind kind, int uid, uint timeoutAddress, bool callbacks)
    {
        bool timed = (timeoutAddress & 3) == 0 && CompatKernelMemory.IsUser(timeoutAddress, 4);
        Wait(kind, uid, timed ? Memory.Read32(timeoutAddress) : null, callbacks, timed ? timeoutAddress : 0);
    }

    private static bool IsWaitingFor(CompatThread thread, CompatWaitObject waited)
    {
        return thread.Status == CompatThreadStatus.Waiting && thread.Wait.Kind == CompatWaitKind.Object && thread.Wait.Uid == waited.Uid;
    }

    /// <summary>The threads that wait for an object, in the order they are served.</summary>
    internal List<CompatThread> Waiters(CompatWaitObject waited)
    {
        return
        [
            .. _threads.Values.Where(thread => IsWaitingFor(thread, waited))
                .OrderBy(thread => waited.IsServedByPriority(thread) ? thread.Priority : 0).ThenBy(thread => thread.Wait.Order),
        ];
    }

    private void EndWaits(CompatWaitObject waited, uint result)
    {
        foreach (CompatThread thread in Waiters(waited))
        {
            waited.GaveUp(this, thread);
            Wake(thread, result);
        }
    }

    /// <summary>The F8's lines about the objects and the callbacks; another thread may ask while the core runs.</summary>
    private void AddObjectLines(List<string> lines)
    {
        CultureInfo invariant = CultureInfo.InvariantCulture;
        lock (_tablesLock)
        {
            foreach (CompatWaitObject described in _objects.Values)
            {
                string owner = _threads.TryGetValue(described.Owner, out CompatThread? thread) ? thread.Name : "none";
                string waiting = string.Join(", ", _threads.Values.Where(waiter => IsWaitingFor(waiter, described)).Select(described.DescribeWaiter));
                lines.Add(string.Create(invariant, $"compat kernel: object {described.Uid} {described.TypeName} {described.Name}: owner {owner}{described.Contents}, waiting {(waiting.Length == 0 ? "none" : waiting)}"));
            }

            foreach (CompatCallback callback in _threads.Values.SelectMany(thread => thread.Callbacks).Where(callback => callback.NotifyCount != 0))
            {
                lines.Add(string.Create(invariant, $"compat kernel: pending callback {callback.Uid} {callback.Name}: thread {callback.Thread.Name}, notified {callback.NotifyCount}, argument 0x{callback.NotifyArgument:X}"));
            }
        }
    }
}
