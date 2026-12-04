using VitaSharp.Core.Compat.Psp;

namespace VitaSharp.Core.Compat.Kernel;

/// <summary>InterruptManager and the calls that hold interrupts and other threads back. Contracts from the open PSPSDK's
/// headers and PPSSPP's measured notes (studied for behaviour only).</summary>
internal static class InterruptLibrary
{
    private const string Name = "InterruptManager";
    private const string CpuName = "Kernel_Library";
    private const string ThreadName = "ThreadManForUser";
    private const uint InterruptCount = 67;
    private const uint SubInterruptCount = 32;

    /// <summary>The vertical blank's sub-interrupts from here on are the console's own.</summary>
    private const uint UserVblankCount = 16;

    public static void Register(CompatLinker linker)
    {
        linker.AddHandler(Name, "sceKernelRegisterSubIntrHandler", RegisterHandler);
        linker.AddHandler(Name, "sceKernelReleaseSubIntrHandler", ReleaseHandler);
        linker.AddHandler(Name, "sceKernelEnableSubIntr", kernel => SetEnabled(kernel, enabled: true));
        linker.AddHandler(Name, "sceKernelDisableSubIntr", kernel => SetEnabled(kernel, enabled: false));
        linker.AddHandler(CpuName, "sceKernelCpuSuspendIntr", Suspend);
        linker.AddHandler(CpuName, "sceKernelCpuResumeIntr", Resume);
        linker.AddHandler(CpuName, "sceKernelCpuResumeIntrWithSync", Resume);
        linker.AddHandler(CpuName, "sceKernelIsCpuIntrSuspended", kernel => kernel.Argument(0) == 0 ? 1u : 0u);
        linker.AddHandler(CpuName, "sceKernelIsCpuIntrEnable", kernel => kernel.InterruptsEnabled ? 1u : 0u);
        linker.AddHandler(ThreadName, "sceKernelSuspendDispatchThread", SuspendDispatch);
        linker.AddHandler(ThreadName, "sceKernelResumeDispatchThread", ResumeDispatch);
    }

    /// <summary>(interrupt, sub-interrupt, function, argument)</summary>
    private static uint RegisterHandler(CompatKernel kernel)
    {
        uint error = Check(kernel);
        if (error != CompatKernelError.Ok)
        {
            return error;
        }

        CompatSubInterrupt handler = kernel.GetSubInterrupt(kernel.Argument(0), kernel.Argument(1));
        if (handler.Entry != 0)
        {
            return CompatKernelError.FoundHandler;
        }

        handler.SetHandler(kernel.Argument(2), kernel.Argument(3));
        return CompatKernelError.Ok;
    }

    /// <summary>(interrupt, sub-interrupt)</summary>
    private static uint ReleaseHandler(CompatKernel kernel)
    {
        uint error = Check(kernel);
        if (error != CompatKernelError.Ok)
        {
            return error;
        }

        CompatSubInterrupt? handler = kernel.FindSubInterrupt(kernel.Argument(0), kernel.Argument(1));
        if (handler == null || handler.Entry == 0)
        {
            return CompatKernelError.HandlerNotFound;
        }

        kernel.ReleaseSubInterrupt(handler);
        return CompatKernelError.Ok;
    }

    /// <summary>(interrupt, sub-interrupt): also before there is a handler.</summary>
    private static uint SetEnabled(CompatKernel kernel, bool enabled)
    {
        if (kernel.Argument(0) >= InterruptCount || kernel.Argument(1) >= SubInterruptCount)
        {
            return CompatKernelError.IllegalInterrupt;
        }

        CompatSubInterrupt handler = kernel.GetSubInterrupt(kernel.Argument(0), kernel.Argument(1));
        handler.Enabled = enabled;
        if (!enabled)
        {
            kernel.Forget(handler);
        }

        return CompatKernelError.Ok;
    }

    /// <summary>A title may have the GE's and the vertical blank's sub-interrupts.</summary>
    private static uint Check(CompatKernel kernel)
    {
        uint interrupt = kernel.Argument(0);
        uint number = kernel.Argument(1);
        if (interrupt >= InterruptCount || number >= SubInterruptCount)
        {
            return CompatKernelError.IllegalInterrupt;
        }

        return interrupt switch
        {
            PspInterrupt.Ge => CompatKernelError.Ok,
            PspInterrupt.Vblank => number < UserVblankCount ? CompatKernelError.Ok : CompatKernelError.IllegalInterrupt,
            _ => CompatKernelError.HandlerNotFound,
        };
    }

    /// <summary>1 when they were enabled: what resuming takes.</summary>
    private static uint Suspend(CompatKernel kernel)
    {
        uint state = kernel.InterruptsEnabled ? 1u : 0u;
        kernel.SuspendInterrupts(suspended: true);
        return state;
    }

    /// <summary>(what suspending answered)</summary>
    private static uint Resume(CompatKernel kernel)
    {
        kernel.SuspendInterrupts((kernel.Argument(0) & 1) == 0);
        return CompatKernelError.Ok;
    }

    /// <summary>1 when the other threads could run: what resuming takes.</summary>
    private static uint SuspendDispatch(CompatKernel kernel)
    {
        uint error = DispatchError(kernel);
        if (error != CompatKernelError.Ok)
        {
            return error;
        }

        return kernel.SuspendDispatch(suspended: true) ? 1u : 0u;
    }

    /// <summary>(what suspending answered)</summary>
    private static uint ResumeDispatch(CompatKernel kernel)
    {
        uint error = DispatchError(kernel);
        if (error == CompatKernelError.Ok)
        {
            kernel.SuspendDispatch(kernel.Argument(0) == 0);
        }

        return error;
    }

    private static uint DispatchError(CompatKernel kernel)
    {
        if (kernel.InInterrupt)
        {
            return CompatKernelError.IllegalContext;
        }

        return kernel.InterruptsEnabled ? CompatKernelError.Ok : CompatKernelError.InterruptsDisabled;
    }
}
