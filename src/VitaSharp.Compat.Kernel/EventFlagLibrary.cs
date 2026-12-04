namespace VitaSharp.Core.Compat.Kernel;

/// <summary>ThreadManForUser's event flags. Contracts from the open PSPSDK's headers and PPSSPP's measured notes (studied
/// for behaviour only).</summary>
internal static class EventFlagLibrary
{
    private const string Name = "ThreadManForUser";

    /// <summary>More than one thread may wait for the flag.</summary>
    private const uint AttributeMultiple = 0x200;
    private const uint AttributesKnown = 0x2FF;

    // how a thread waits: any of the bits (else all), and what it clears once it has them
    private const uint ModeAny = 0x01;
    private const uint ModeClearAll = 0x10;
    private const uint ModeClearBits = 0x20;

    private const int NameLength = 32;

    public static void Register(CompatLinker linker)
    {
        linker.AddHandler(Name, "sceKernelCreateEventFlag", Create);
        linker.AddHandler(Name, "sceKernelDeleteEventFlag", Delete);
        linker.AddHandler(Name, "sceKernelSetEventFlag", Set);
        linker.AddHandler(Name, "sceKernelClearEventFlag", Clear);
        linker.AddHandler(Name, "sceKernelWaitEventFlag", Wait);
        linker.AddHandler(Name, "sceKernelWaitEventFlagCB", Wait);
        linker.AddHandler(Name, "sceKernelPollEventFlag", Poll);
        linker.AddHandler(Name, "sceKernelCancelEventFlag", Cancel);
        linker.AddHandler(Name, "sceKernelReferEventFlagStatus", GetStatus);
    }

    /// <summary>The flag's bits as a wait ended, where the waiting call asked for them.</summary>
    public static void WritePattern(CompatKernel kernel, uint address, uint pattern)
    {
        kernel.Memory.TryWrite32(address, pattern);
    }

    /// <summary>(name, attributes, bits, option)</summary>
    private static uint Create(CompatKernel kernel)
    {
        string? name = kernel.Memory.ReadText(kernel.Argument(0), NameLength - 1);
        if (name == null)
        {
            return CompatKernelError.Error;
        }

        if ((kernel.Argument(1) & ~AttributesKnown) != 0)
        {
            return CompatKernelError.IllegalAttributes;
        }

        int uid = kernel.NewUid();
        kernel.EventFlags[uid] = new CompatEventFlag(name, kernel.Argument(1), kernel.Argument(2));
        return (uint)uid;
    }

    /// <summary>(flag)</summary>
    private static uint Delete(CompatKernel kernel)
    {
        int uid = (int)kernel.Argument(0);
        if (!kernel.EventFlags.Remove(uid, out CompatEventFlag? flag))
        {
            return CompatKernelError.UnknownEventFlagId;
        }

        WakeAll(kernel, uid, flag, CompatKernelError.WaitDeleted);
        return CompatKernelError.Ok;
    }

    /// <summary>(flag, bits)</summary>
    private static uint Set(CompatKernel kernel)
    {
        int uid = (int)kernel.Argument(0);
        if (!kernel.EventFlags.TryGetValue(uid, out CompatEventFlag? flag))
        {
            return CompatKernelError.UnknownEventFlagId;
        }

        flag.Pattern |= kernel.Argument(1);
        foreach (CompatThread thread in kernel.Waiters(CompatWaitKind.EventFlag, uid))
        {
            if (TryTake(kernel, flag, thread.WaitValue, thread.WaitMode, thread.WaitResultAddress))
            {
                kernel.Wake(thread, CompatKernelError.Ok);
            }
        }

        return CompatKernelError.Ok;
    }

    /// <summary>(flag, the bits that stay)</summary>
    private static uint Clear(CompatKernel kernel)
    {
        if (!kernel.EventFlags.TryGetValue((int)kernel.Argument(0), out CompatEventFlag? flag))
        {
            return CompatKernelError.UnknownEventFlagId;
        }

        flag.Pattern &= kernel.Argument(1);
        return CompatKernelError.Ok;
    }

    /// <summary>(flag, bits, mode, result, timeout)</summary>
    private static uint Wait(CompatKernel kernel)
    {
        int uid = (int)kernel.Argument(0);
        uint problem = Check(kernel, bothClears: true, out CompatEventFlag? flag);
        if (flag == null)
        {
            return problem;
        }

        if (TryTake(kernel, flag, kernel.Argument(1), kernel.Argument(2), kernel.Argument(3)))
        {
            return CompatKernelError.Ok;
        }

        if (IsTaken(kernel, uid, flag))
        {
            return CompatKernelError.EventFlagMultipleWait;
        }

        CompatThread thread = kernel.Current!;
        thread.WaitValue = kernel.Argument(1);
        thread.WaitMode = kernel.Argument(2);
        thread.WaitResultAddress = kernel.Argument(3);
        kernel.WaitFor(CompatWaitKind.EventFlag, uid, kernel.Argument(4));
        return CompatKernelError.Ok;
    }

    /// <summary>(flag, bits, mode, result)</summary>
    private static uint Poll(CompatKernel kernel)
    {
        uint problem = Check(kernel, bothClears: false, out CompatEventFlag? flag);
        if (flag == null)
        {
            return problem;
        }

        if (TryTake(kernel, flag, kernel.Argument(1), kernel.Argument(2), kernel.Argument(3)))
        {
            return CompatKernelError.Ok;
        }

        WritePattern(kernel, kernel.Argument(3), flag.Pattern);
        return IsTaken(kernel, (int)kernel.Argument(0), flag) ? CompatKernelError.EventFlagMultipleWait : CompatKernelError.EventFlagCondition;
    }

    /// <summary>(flag, new bits, number of waiting threads)</summary>
    private static uint Cancel(CompatKernel kernel)
    {
        int uid = (int)kernel.Argument(0);
        if (!kernel.EventFlags.TryGetValue(uid, out CompatEventFlag? flag))
        {
            return CompatKernelError.UnknownEventFlagId;
        }

        kernel.Memory.TryWrite32(kernel.Argument(2), (uint)kernel.Waiters(CompatWaitKind.EventFlag, uid).Count);
        flag.Pattern = kernel.Argument(1);
        WakeAll(kernel, uid, flag, CompatKernelError.WaitCancelled);
        return CompatKernelError.Ok;
    }

    /// <summary>(flag, status)</summary>
    private static uint GetStatus(CompatKernel kernel)
    {
        int uid = (int)kernel.Argument(0);
        return kernel.EventFlags.TryGetValue(uid, out CompatEventFlag? flag)
            ? kernel.Memory.WriteStatus(
                kernel.Argument(1), flag.Name, [flag.Attributes, flag.InitialPattern, flag.Pattern, (uint)kernel.Waiters(CompatWaitKind.EventFlag, uid).Count])
            : CompatKernelError.UnknownEventFlagId;
    }

    /// <summary>The arguments a wait and a poll share; without a flag, the error.</summary>
    private static uint Check(CompatKernel kernel, bool bothClears, out CompatEventFlag? flag)
    {
        flag = null;
        uint mode = kernel.Argument(2);
        if ((mode & ~(ModeAny | ModeClearAll | ModeClearBits)) != 0 || (!bothClears && (mode & (ModeClearAll | ModeClearBits)) == (ModeClearAll | ModeClearBits)))
        {
            return CompatKernelError.IllegalMode;
        }

        if (kernel.Argument(1) == 0)
        {
            return CompatKernelError.EventFlagIllegalPattern;
        }

        return kernel.EventFlags.TryGetValue((int)kernel.Argument(0), out flag) ? CompatKernelError.Ok : CompatKernelError.UnknownEventFlagId;
    }

    private static bool IsTaken(CompatKernel kernel, int uid, CompatEventFlag flag)
    {
        return (flag.Attributes & AttributeMultiple) == 0 && kernel.Waiters(CompatWaitKind.EventFlag, uid).Count != 0;
    }

    private static void WakeAll(CompatKernel kernel, int uid, CompatEventFlag flag, uint result)
    {
        foreach (CompatThread thread in kernel.Waiters(CompatWaitKind.EventFlag, uid))
        {
            WritePattern(kernel, thread.WaitResultAddress, flag.Pattern);
            kernel.Wake(thread, result);
        }
    }

    /// <summary>With the bits a thread wants there: it gets the pattern, then its mode clears it.</summary>
    private static bool TryTake(CompatKernel kernel, CompatEventFlag flag, uint bits, uint mode, uint resultAddress)
    {
        uint there = flag.Pattern & bits;
        if ((mode & ModeAny) != 0 ? there == 0 : there != bits)
        {
            return false;
        }

        WritePattern(kernel, resultAddress, flag.Pattern);
        uint left = (mode & ModeClearBits) != 0 ? flag.Pattern & ~bits : flag.Pattern;
        flag.Pattern = (mode & ModeClearAll) != 0 ? 0 : left;
        return true;
    }
}
