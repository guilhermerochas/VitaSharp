namespace VitaSharp.Core.Compat.Kernel;

/// <summary>ThreadManForUser: the titles' threads. Contracts from the open PSPSDK's headers and PPSSPP's measured notes
/// (studied for behaviour only).</summary>
internal static class ThreadLibrary
{
    private const string Name = "ThreadManForUser";

    // a short delay is never shorter than this, a longer one takes a little more than asked (measured on the console)
    private const uint ShortestDelayUs = 200;
    private const uint ShortDelayUs = 210;
    private const uint DelayOverheadUs = 10;

    public static void Register(CompatLinker linker)
    {
        linker.AddHandler(Name, "sceKernelCreateThread", CreateThread);
        linker.AddHandler(Name, "sceKernelStartThread", StartThread);
        linker.AddHandler(Name, "sceKernelExitThread", ExitThread);
        linker.AddHandler(Name, "sceKernelExitDeleteThread", ExitDeleteThread);
        linker.AddHandler(Name, "sceKernelDeleteThread", DeleteThread);
        linker.AddHandler(Name, "sceKernelDelayThread", kernel => DelayThread(kernel, callbacks: false));
        linker.AddHandler(Name, "sceKernelDelayThreadCB", kernel => DelayThread(kernel, callbacks: true));
        linker.AddHandler(Name, "sceKernelSleepThread", kernel => SleepThread(kernel, callbacks: false));
        linker.AddHandler(Name, "sceKernelSleepThreadCB", kernel => SleepThread(kernel, callbacks: true));
        linker.AddHandler(Name, "sceKernelWakeupThread", WakeupThread);
        linker.AddHandler(Name, "sceKernelWaitThreadEnd", kernel => WaitThreadEnd(kernel, callbacks: false));
        linker.AddHandler(Name, "sceKernelWaitThreadEndCB", kernel => WaitThreadEnd(kernel, callbacks: true));
        linker.AddHandler(Name, "sceKernelGetThreadId", GetThreadId);
    }

    /// <summary>(name, entry, priority, stackSize, attributes, options)</summary>
    private static uint CreateThread(CompatKernel kernel)
    {
        string? name = kernel.Memory.ReadText(kernel.Argument(0), 32);
        return name == null
            ? CompatKernelError.Error
            : kernel.CreateThread(name, kernel.Argument(1), (int)kernel.Argument(2), kernel.Argument(3), kernel.Argument(4));
    }

    /// <summary>(thread, argumentSize, arguments)</summary>
    private static uint StartThread(CompatKernel kernel)
    {
        if (kernel.Argument(0) == 0)
        {
            return CompatKernelError.IllegalThreadId;
        }

        CompatThread? thread = kernel.FindThread((int)kernel.Argument(0));
        if (thread == null)
        {
            return CompatKernelError.UnknownThreadId;
        }

        if (thread.Status != CompatThreadStatus.Dormant)
        {
            return CompatKernelError.NotDormant;
        }

        uint size = kernel.Argument(1);
        uint address = kernel.Argument(2);
        if (address == 0 || size == 0)
        {
            kernel.Start(thread, []);
            return CompatKernelError.Ok;
        }

        // the arguments go onto the new thread's own stack
        if (!CompatKernelMemory.IsUser(address, size) || size > thread.StackSize / 2)
        {
            return CompatKernelError.IllegalAddress;
        }

        byte[] arguments = new byte[size];
        kernel.Memory.Read(address, arguments);
        kernel.Start(thread, arguments);
        return CompatKernelError.Ok;
    }

    /// <summary>(status)</summary>
    private static uint ExitThread(CompatKernel kernel)
    {
        kernel.EndCurrentThread(kernel.Argument(0));
        return CompatKernelError.Ok;
    }

    /// <summary>(status)</summary>
    private static uint ExitDeleteThread(CompatKernel kernel)
    {
        kernel.EndCurrentThread(kernel.Argument(0));
        kernel.DeleteThread(kernel.Current!);
        return CompatKernelError.Ok;
    }

    /// <summary>(thread)</summary>
    private static uint DeleteThread(CompatKernel kernel)
    {
        CompatThread? thread = kernel.Argument(0) == 0 ? kernel.Current : kernel.FindThread((int)kernel.Argument(0));
        if (thread == null)
        {
            return CompatKernelError.UnknownThreadId;
        }

        if (thread.Status != CompatThreadStatus.Dormant)
        {
            return CompatKernelError.NotDormant;
        }

        kernel.DeleteThread(thread);
        return CompatKernelError.Ok;
    }

    /// <summary>(microseconds)</summary>
    private static uint DelayThread(CompatKernel kernel, bool callbacks)
    {
        uint microseconds = kernel.Argument(0);
        kernel.Wait(CompatWaitKind.Delay, 0, microseconds < ShortestDelayUs ? ShortDelayUs : (long)microseconds + DelayOverheadUs, callbacks);
        return CompatKernelError.Ok;
    }

    private static uint SleepThread(CompatKernel kernel, bool callbacks)
    {
        CompatThread thread = kernel.Current!;
        if (thread.WakeupCount > 0 && !(callbacks && thread.NotifiedCallback != null))
        {
            thread.WakeupCount--;
        }
        else
        {
            kernel.Wait(CompatWaitKind.Sleep, 0, null, callbacks);
        }

        return CompatKernelError.Ok;
    }

    /// <summary>(thread)</summary>
    private static uint WakeupThread(CompatKernel kernel)
    {
        CompatThread? thread = kernel.FindThread((int)kernel.Argument(0));
        if (thread == null)
        {
            return CompatKernelError.UnknownThreadId;
        }

        if (thread == kernel.Current)
        {
            return CompatKernelError.IllegalThreadId;
        }

        if (thread.Status == CompatThreadStatus.Waiting && thread.Wait.Kind == CompatWaitKind.Sleep)
        {
            kernel.Wake(thread, CompatKernelError.Ok);
        }
        else
        {
            thread.WakeupCount++;
        }

        return CompatKernelError.Ok;
    }

    /// <summary>(thread, timeout)</summary>
    private static uint WaitThreadEnd(CompatKernel kernel, bool callbacks)
    {
        CompatThread? thread = kernel.FindThread((int)kernel.Argument(0));
        if (kernel.Argument(0) == 0 || thread == kernel.Current)
        {
            return CompatKernelError.IllegalThreadId;
        }

        if (thread == null)
        {
            return CompatKernelError.UnknownThreadId;
        }

        if (thread.Status != CompatThreadStatus.Dormant || (callbacks && kernel.Current!.NotifiedCallback != null))
        {
            kernel.WaitFor(CompatWaitKind.ThreadEnd, thread.Uid, kernel.Argument(1), callbacks);
        }

        return thread.ExitStatus;
    }

    private static uint GetThreadId(CompatKernel kernel)
    {
        return (uint)kernel.Current!.Uid;
    }
}
