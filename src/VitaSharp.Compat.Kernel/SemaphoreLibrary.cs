namespace VitaSharp.Core.Compat.Kernel;

/// <summary>ThreadManForUser's semaphores. Contracts from the open PSPSDK's headers and PPSSPP's measured notes (studied
/// for behaviour only).</summary>
internal static class SemaphoreLibrary
{
    private const string Name = "ThreadManForUser";

    /// <summary>The best priority gets the semaphore first, not the first come.</summary>
    private const uint AttributeByPriority = 0x100;
    private const uint AttributeLimit = 0x200;

    private const int NameLength = 32;

    public static void Register(CompatLinker linker)
    {
        linker.AddHandler(Name, "sceKernelCreateSema", Create);
        linker.AddHandler(Name, "sceKernelDeleteSema", Delete);
        linker.AddHandler(Name, "sceKernelSignalSema", Signal);
        linker.AddHandler(Name, "sceKernelWaitSema", Wait);
        linker.AddHandler(Name, "sceKernelWaitSemaCB", Wait);
        linker.AddHandler(Name, "sceKernelPollSema", Poll);
        linker.AddHandler(Name, "sceKernelCancelSema", Cancel);
        linker.AddHandler(Name, "sceKernelReferSemaStatus", GetStatus);
    }

    /// <summary>The first in the queue gave up: the ones behind it may have what they want.</summary>
    public static void WaitTimedOut(CompatKernel kernel, int uid)
    {
        CompatSemaphore semaphore = kernel.Semaphores[uid];
        if ((semaphore.Attributes & AttributeByPriority) != 0)
        {
            return;
        }

        foreach (CompatThread thread in kernel.Waiters(CompatWaitKind.Semaphore, uid))
        {
            if (!TryGive(kernel, semaphore, thread))
            {
                break;
            }
        }
    }

    /// <summary>(name, attributes, count, maximum, option)</summary>
    private static uint Create(CompatKernel kernel)
    {
        string? name = kernel.Memory.ReadText(kernel.Argument(0), NameLength - 1);
        if (name == null)
        {
            return CompatKernelError.Error;
        }

        if (kernel.Argument(1) >= AttributeLimit)
        {
            return CompatKernelError.IllegalAttributes;
        }

        int uid = kernel.NewUid();
        kernel.Semaphores[uid] = new CompatSemaphore(name, kernel.Argument(1), (int)kernel.Argument(2), (int)kernel.Argument(3));
        return (uint)uid;
    }

    /// <summary>(semaphore)</summary>
    private static uint Delete(CompatKernel kernel)
    {
        int uid = (int)kernel.Argument(0);
        if (!kernel.Semaphores.Remove(uid))
        {
            return CompatKernelError.UnknownSemaphoreId;
        }

        kernel.Waiters(CompatWaitKind.Semaphore, uid).ForEach(thread => kernel.Wake(thread, CompatKernelError.WaitDeleted));
        return CompatKernelError.Ok;
    }

    /// <summary>(semaphore, count)</summary>
    private static uint Signal(CompatKernel kernel)
    {
        int uid = (int)kernel.Argument(0);
        if (!kernel.Semaphores.TryGetValue(uid, out CompatSemaphore? semaphore))
        {
            return CompatKernelError.UnknownSemaphoreId;
        }

        List<CompatThread> waiters = kernel.Waiters(CompatWaitKind.Semaphore, uid, (semaphore.Attributes & AttributeByPriority) != 0);
        int signal = (int)kernel.Argument(1);
        if ((long)semaphore.Count + signal - waiters.Count > semaphore.MaximumCount)
        {
            return CompatKernelError.SemaphoreOverflow;
        }

        // one that wants more than there is does not hold the others back
        semaphore.Count += signal;
        waiters.ForEach(thread => TryGive(kernel, semaphore, thread));
        return CompatKernelError.Ok;
    }

    /// <summary>(semaphore, count, timeout)</summary>
    private static uint Wait(CompatKernel kernel)
    {
        uint result = Poll(kernel);
        if (result != CompatKernelError.SemaphoreZero)
        {
            return result;
        }

        if ((int)kernel.Argument(1) > kernel.Semaphores[(int)kernel.Argument(0)].MaximumCount)
        {
            return CompatKernelError.IllegalCount;
        }

        kernel.Current!.WaitValue = kernel.Argument(1);
        kernel.WaitFor(CompatWaitKind.Semaphore, (int)kernel.Argument(0), kernel.Argument(2));
        return CompatKernelError.Ok;
    }

    /// <summary>(semaphore, count)</summary>
    private static uint Poll(CompatKernel kernel)
    {
        int uid = (int)kernel.Argument(0);
        int wanted = (int)kernel.Argument(1);
        if (wanted <= 0)
        {
            return CompatKernelError.IllegalCount;
        }

        if (!kernel.Semaphores.TryGetValue(uid, out CompatSemaphore? semaphore))
        {
            return CompatKernelError.UnknownSemaphoreId;
        }

        // nobody goes past the ones that wait
        if (semaphore.Count < wanted || kernel.Waiters(CompatWaitKind.Semaphore, uid).Count != 0)
        {
            return CompatKernelError.SemaphoreZero;
        }

        semaphore.Count -= wanted;
        return CompatKernelError.Ok;
    }

    /// <summary>(semaphore, new count or -1, number of waiting threads)</summary>
    private static uint Cancel(CompatKernel kernel)
    {
        int uid = (int)kernel.Argument(0);
        int count = (int)kernel.Argument(1);
        if (!kernel.Semaphores.TryGetValue(uid, out CompatSemaphore? semaphore))
        {
            return CompatKernelError.UnknownSemaphoreId;
        }

        if (count > semaphore.MaximumCount)
        {
            return CompatKernelError.IllegalCount;
        }

        List<CompatThread> waiters = kernel.Waiters(CompatWaitKind.Semaphore, uid);
        kernel.Memory.TryWrite32(kernel.Argument(2), (uint)waiters.Count);
        semaphore.Count = count < 0 ? semaphore.InitialCount : count;
        waiters.ForEach(thread => kernel.Wake(thread, CompatKernelError.WaitCancelled));
        return CompatKernelError.Ok;
    }

    /// <summary>(semaphore, status)</summary>
    private static uint GetStatus(CompatKernel kernel)
    {
        int uid = (int)kernel.Argument(0);
        uint status = kernel.Argument(1);
        if (!kernel.Semaphores.TryGetValue(uid, out CompatSemaphore? semaphore))
        {
            return CompatKernelError.UnknownSemaphoreId;
        }

        return kernel.Memory.WriteStatus(
            status,
            semaphore.Name,
            [semaphore.Attributes, (uint)semaphore.InitialCount, (uint)semaphore.Count, (uint)semaphore.MaximumCount, (uint)kernel.Waiters(CompatWaitKind.Semaphore, uid).Count]);
    }

    private static bool TryGive(CompatKernel kernel, CompatSemaphore semaphore, CompatThread thread)
    {
        if ((int)thread.WaitValue > semaphore.Count)
        {
            return false;
        }

        semaphore.Count -= (int)thread.WaitValue;
        kernel.Wake(thread, CompatKernelError.Ok);
        return true;
    }
}
