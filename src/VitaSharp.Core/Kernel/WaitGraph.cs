using System.Text;

namespace VitaSharp.Core.Kernel;

/// <summary>
/// The wait graph of a process's guest threads, for thread dumps (watchdog, F8 capture, end of run): each waiting thread,
/// the object it waits on and the thread that holds or ends it (a mutex's owner, the thread a thread-end wait waits
/// for), followed along the chain to the first thread that is not waiting on another one, and a cycle when the chain
/// comes back (a deadlock). A thread that waits on an object without an owner (semaphore, event flag) shows the thread
/// that last signalled it.
/// </summary>
public static class WaitGraph
{
    /// <summary>One line per waiting thread: <c>wait 'main' 0x400100F5 -> end of 'pthread' 0x4001022F (Running in
    /// sceIoRead)</c>, <c>wait 'a' 0x.. -> mutex 'm' held by 'b' 0x.. (Waiting) -> ...</c>; then, once per object a
    /// thread waits on, its last operations (<see cref="SyncHistory"/>): <c>history of eventflag ev 0x..: last ops:
    /// -3.0 ms [cycle 81234] set 0x2 by 0x40010040 (0x0 -> 0x2, woke 0), ...</c>.</summary>
    public static List<string> Lines(IEnumerable<GuestThread> threads)
    {
        GuestThread[] all = threads.ToArray();
        var lines = new List<string>();
        var waited = new List<KernelObject>();
        foreach (GuestThread thread in all)
        {
            // read once: a wait that ends while the dump runs still gets the history of the object its line names
            object? sync = thread.CurrentWaitSync;
            if (thread.Status != ThreadStatus.Waiting || sync == null)
            {
                continue;
            }

            lines.Add("wait " + Chain(thread, all));
            if (sync is KernelObject waitedObject && !waited.Contains(waitedObject))
            {
                waited.Add(waitedObject);
            }
        }

        long nowTicks = SyncHistory.Now();
        foreach (KernelObject waitedObject in waited)
        {
            string history = waitedObject.DescribeHistory(nowTicks);
            if (history.Length > 0)
            {
                lines.Add($"history of {waitedObject.WaitDescription} 0x{waitedObject.Uid:X}: {history}");
            }
        }

        return lines;
    }

    /// <summary>The chain that starts at <paramref name="start"/>, one hop per waited object.</summary>
    internal static string Chain(GuestThread start, IReadOnlyList<GuestThread> threads)
    {
        var sb = new StringBuilder();
        var seen = new HashSet<GuestThread>();
        GuestThread? current = start;
        sb.Append(Named(start));
        while (current != null && seen.Add(current))
        {
            object? sync = current.CurrentWaitSync;
            if (current.Status != ThreadStatus.Waiting || sync == null)
            {
                break;
            }

            (string what, GuestThread? holder) = Hop(sync, threads, current);
            sb.Append(" -> ").Append(what);
            if (holder == null)
            {
                break;
            }

            sb.Append(' ').Append(Holder(holder));
            if (seen.Contains(holder))
            {
                sb.Append(" (DEADLOCK: cycle)");
                break;
            }

            current = holder;
        }

        return sb.ToString();
    }

    /// <summary>The waited object and the thread the wait depends on (null: none known). A thread that waits on its own
    /// wait lock (<paramref name="waiter"/>) waits for a kernel service (sceKernelWaitException, a sleep, a delay), not
    /// for its own end: no thread can end it, so the wait depends on none and never forms a cycle with itself.</summary>
    internal static (string What, GuestThread? Holder) Hop(object sync, IReadOnlyList<GuestThread> threads, GuestThread? waiter = null)
    {
        switch (sync)
        {
            case Mutex mutex:
            {
                GuestThread? owner = mutex.Owner;
                string kind = mutex.IsLight ? "lwmutex" : "mutex";
                return owner == null
                    ? ($"{kind} '{mutex.Name}' (free)", null)
                    : ($"{kind} '{mutex.Name}' held by", owner);
            }
            case CondVar { WorkArea: not 0 } cond:
                return ($"{cond.WaitDescription}{cond.DescribeLwState()}{Signalled(cond)}", null);
            case Semaphore semaphore:
                return ($"sema '{semaphore.Name}' 0x{semaphore.Uid:X} count {semaphore.Count}{Signalled(semaphore)}", null);
            case KernelObject kernelObject:
                return ($"{kernelObject.WaitDescription}{Signalled(kernelObject)}", null);
        }

        foreach (GuestThread thread in threads)
        {
            if (ReferenceEquals(thread.WaitLock, sync))
            {
                if (ReferenceEquals(thread, waiter))
                {
                    string service = waiter.WaitingOn.Length > 0 ? waiter.WaitingOn : "its own wake-up";
                    return ($"{service} (a service wait, no other thread)", null);
                }

                return ("end of", thread);
            }
        }

        return (sync.GetType().Name, null);
    }

    private static string Signalled(KernelObject kernelObject)
        => kernelObject.Signaller is { } signaller ? $", last signalled by {Named(signaller)}" : ", never signalled by a thread";

    private static string Holder(GuestThread thread) => $"{Named(thread)} ({thread.ShortState()})";

    /// <summary>Name and UID: threads often share a name (a port's workers are all 'pthread').</summary>
    internal static string Named(GuestThread thread) => $"'{thread.Name}' 0x{thread.Uid:X}";
}
