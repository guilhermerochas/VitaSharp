namespace VitaSharp.Core.Compat.Kernel;

/// <summary>ThreadManForUser's callbacks. Contracts from the open PSPSDK's headers and PPSSPP's measured notes (studied
/// for behaviour only).</summary>
internal static class CallbackLibrary
{
    private const string Name = "ThreadManForUser";
    private const uint NotUserSpace = 0xF0000000;

    public static void Register(CompatLinker linker)
    {
        linker.AddHandler(Name, "sceKernelCreateCallback", Create);
        linker.AddHandler(Name, "sceKernelDeleteCallback", Delete);
        linker.AddHandler(Name, "sceKernelNotifyCallback", kernel => SetNotified(kernel, notified: true));
        linker.AddHandler(Name, "sceKernelCancelCallback", kernel => SetNotified(kernel, notified: false));
        linker.AddHandler(Name, "sceKernelGetCallbackCount", kernel => kernel.FindCallback(kernel.Argument(0))?.NotifyCount ?? CompatKernelError.UnknownCallbackId);
        linker.AddHandler(Name, "sceKernelCheckCallback", Check);
        linker.AddHandler(Name, "sceKernelReferCallbackStatus", GetStatus);
    }

    /// <summary>(name, function, argument)</summary>
    private static uint Create(CompatKernel kernel)
    {
        string? name = kernel.Memory.ReadName(kernel.Argument(0));
        if (name == null)
        {
            return CompatKernelError.Error;
        }

        return (kernel.Argument(1) & NotUserSpace) != 0
            ? CompatKernelError.IllegalAddress
            : kernel.CreateCallback(name, kernel.Argument(1), kernel.Argument(2));
    }

    /// <summary>(callback)</summary>
    private static uint Delete(CompatKernel kernel)
    {
        CompatCallback? callback = kernel.FindCallback(kernel.Argument(0));
        if (callback == null)
        {
            return CompatKernelError.UnknownCallbackId;
        }

        kernel.DeleteCallback(callback);
        return CompatKernelError.Ok;
    }

    /// <summary>(callback, argument): one more notification, or none any more.</summary>
    private static uint SetNotified(CompatKernel kernel, bool notified)
    {
        CompatCallback? callback = kernel.FindCallback(kernel.Argument(0));
        if (callback == null)
        {
            return CompatKernelError.UnknownCallbackId;
        }

        callback.NotifyCount = notified ? callback.NotifyCount + 1 : 0;
        callback.NotifyArgument = notified ? kernel.Argument(1) : 0;
        return CompatKernelError.Ok;
    }

    /// <summary>1 when callbacks ran, 0 when there were none; a callback may not ask.</summary>
    private static uint Check(CompatKernel kernel)
    {
        if (kernel.Current!.Frames.Count != 0)
        {
            return CompatKernelError.IllegalContext;
        }

        return kernel.RunCallbacks() ? 1u : 0u;
    }

    /// <summary>(callback, status)</summary>
    private static uint GetStatus(CompatKernel kernel)
    {
        CompatCallback? callback = kernel.FindCallback(kernel.Argument(0));
        return callback == null
            ? CompatKernelError.UnknownCallbackId
            : kernel.Memory.WriteStatus(
                kernel.Argument(1), callback.Name, [(uint)callback.Thread.Uid, callback.Entry, callback.Argument, callback.NotifyCount, callback.NotifyArgument]);
    }
}
