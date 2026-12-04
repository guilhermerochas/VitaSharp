namespace VitaSharp.Core.Compat.Kernel;

internal sealed class CompatSemaphore(string name, uint attributes, int initialCount, int maximumCount) : CompatWaitObject(name, attributes)
{
    public override string TypeName => "semaphore";

    public int InitialCount { get; } = initialCount;

    public int MaximumCount => maximumCount;

    public int Count { get; set; } = initialCount;

    public override void Transfer(CompatStateStream stream)
    {
        base.Transfer(stream);
        Count = stream.Value(Count);
    }

    public override bool TryGive(CompatKernel kernel, CompatThread thread)
    {
        int wanted = (int)thread.Wait.Value;
        if (wanted > Count)
        {
            return false;
        }

        Count -= wanted;
        return true;
    }

    /// <summary>The first in the queue gave up: the ones behind it may have what they want.</summary>
    public override void QueueMoved(CompatKernel kernel)
    {
        if ((Attributes & AttributeByPriority) == 0)
        {
            kernel.Serve(this, inOrder: true);
        }
    }
}

/// <summary>ThreadManForUser's semaphores. Contracts from the open PSPSDK's headers and PPSSPP's measured notes (studied
/// for behaviour only).</summary>
internal static class SemaphoreLibrary
{
    private const string Name = "ThreadManForUser";
    private const uint AttributeLimit = 0x200;

    public static void Register(CompatLinker linker)
    {
        linker.AddHandler(Name, "sceKernelCreateSema", Create);
        linker.AddHandler(Name, "sceKernelDeleteSema", Delete);
        linker.AddHandler(Name, "sceKernelSignalSema", Signal);
        linker.AddHandler(Name, "sceKernelWaitSema", kernel => Wait(kernel, callbacks: false));
        linker.AddHandler(Name, "sceKernelWaitSemaCB", kernel => Wait(kernel, callbacks: true));
        linker.AddHandler(Name, "sceKernelPollSema", Poll);
        linker.AddHandler(Name, "sceKernelCancelSema", Cancel);
        linker.AddHandler(Name, "sceKernelReferSemaStatus", GetStatus);
    }

    /// <summary>(name, attributes, count, maximum, option)</summary>
    private static uint Create(CompatKernel kernel)
    {
        string? name = kernel.Memory.ReadName(kernel.Argument(0));
        if (name == null)
        {
            return CompatKernelError.Error;
        }

        return kernel.Argument(1) >= AttributeLimit
            ? CompatKernelError.IllegalAttributes
            : kernel.AddObject(new CompatSemaphore(name, kernel.Argument(1), (int)kernel.Argument(2), (int)kernel.Argument(3)));
    }

    /// <summary>(semaphore)</summary>
    private static uint Delete(CompatKernel kernel)
    {
        CompatSemaphore? semaphore = kernel.FindObject<CompatSemaphore>(kernel.Argument(0));
        return semaphore == null ? CompatKernelError.UnknownSemaphoreId : kernel.DeleteObject(semaphore);
    }

    /// <summary>(semaphore, count)</summary>
    private static uint Signal(CompatKernel kernel)
    {
        CompatSemaphore? semaphore = kernel.FindObject<CompatSemaphore>(kernel.Argument(0));
        if (semaphore == null)
        {
            return CompatKernelError.UnknownSemaphoreId;
        }

        int signal = (int)kernel.Argument(1);
        if ((long)semaphore.Count + signal - kernel.WaiterCount(semaphore) > semaphore.MaximumCount)
        {
            return CompatKernelError.SemaphoreOverflow;
        }

        // one that wants more than there is does not hold the others back
        semaphore.Count += signal;
        kernel.Serve(semaphore);
        return CompatKernelError.Ok;
    }

    /// <summary>(semaphore, count, timeout)</summary>
    private static uint Wait(CompatKernel kernel, bool callbacks)
    {
        uint problem = Check(kernel, out CompatSemaphore? semaphore);
        if (semaphore == null)
        {
            return problem;
        }

        return (int)kernel.Argument(1) > semaphore.MaximumCount
            ? CompatKernelError.IllegalCount
            : kernel.TakeOrWait(semaphore, kernel.Argument(1), 0, kernel.Argument(2), callbacks, inOrder: true);
    }

    /// <summary>(semaphore, count)</summary>
    private static uint Poll(CompatKernel kernel)
    {
        uint problem = Check(kernel, out CompatSemaphore? semaphore);
        if (semaphore == null)
        {
            return problem;
        }

        return kernel.TryTake(semaphore, kernel.Argument(1), 0, inOrder: true) ? CompatKernelError.Ok : CompatKernelError.SemaphoreZero;
    }

    /// <summary>(semaphore, new count or -1, number of waiting threads)</summary>
    private static uint Cancel(CompatKernel kernel)
    {
        int count = (int)kernel.Argument(1);
        CompatSemaphore? semaphore = kernel.FindObject<CompatSemaphore>(kernel.Argument(0));
        if (semaphore == null)
        {
            return CompatKernelError.UnknownSemaphoreId;
        }

        if (count > semaphore.MaximumCount)
        {
            return CompatKernelError.IllegalCount;
        }

        semaphore.Count = count < 0 ? semaphore.InitialCount : count;
        return kernel.CancelWaits(semaphore, kernel.Argument(2));
    }

    /// <summary>(semaphore, status)</summary>
    private static uint GetStatus(CompatKernel kernel)
    {
        CompatSemaphore? semaphore = kernel.FindObject<CompatSemaphore>(kernel.Argument(0));
        return semaphore == null
            ? CompatKernelError.UnknownSemaphoreId
            : kernel.Memory.WriteStatus(
                kernel.Argument(1),
                semaphore.Name,
                [semaphore.Attributes, (uint)semaphore.InitialCount, (uint)semaphore.Count, (uint)semaphore.MaximumCount, kernel.WaiterCount(semaphore)]);
    }

    /// <summary>The arguments a wait and a poll share; without a semaphore, the error.</summary>
    private static uint Check(CompatKernel kernel, out CompatSemaphore? semaphore)
    {
        semaphore = null;
        if ((int)kernel.Argument(1) <= 0)
        {
            return CompatKernelError.IllegalCount;
        }

        semaphore = kernel.FindObject<CompatSemaphore>(kernel.Argument(0));
        return CompatKernelError.UnknownSemaphoreId;
    }
}
