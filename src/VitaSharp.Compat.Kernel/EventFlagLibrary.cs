namespace VitaSharp.Core.Compat.Kernel;

/// <summary>An event flag: 32 bits threads wait for.</summary>
internal sealed class CompatEventFlag(string name, uint attributes, uint initialPattern) : CompatWaitObject(name, attributes)
{
    // how a thread waits: any of the bits (else all), and what it clears once it has them
    public const uint ModeAny = 0x01;
    public const uint ModeClearAll = 0x10;
    public const uint ModeClearBits = 0x20;

    public override string TypeName => "event flag";

    public uint InitialPattern { get; } = initialPattern;

    public uint Pattern { get; set; } = initialPattern;

    public override void Transfer(CompatStateStream stream)
    {
        base.Transfer(stream);
        Pattern = stream.Value(Pattern);
    }

    /// <summary>With the bits a thread wants there: it gets the pattern, then its mode clears it.</summary>
    public override bool TryGive(CompatKernel kernel, CompatThread thread)
    {
        uint bits = thread.Wait.Value;
        uint mode = thread.Wait.Mode;
        uint there = Pattern & bits;
        if ((mode & ModeAny) != 0 ? there == 0 : there != bits)
        {
            return false;
        }

        kernel.Memory.TryWrite32(thread.Wait.ResultAddress, Pattern);
        uint left = (mode & ModeClearBits) != 0 ? Pattern & ~bits : Pattern;
        Pattern = (mode & ModeClearAll) != 0 ? 0 : left;
        return true;
    }

    /// <summary>The pattern comes out however the wait ended.</summary>
    public override void GaveUp(CompatKernel kernel, CompatThread thread)
    {
        kernel.Memory.TryWrite32(thread.Wait.ResultAddress, Pattern);
    }
}

/// <summary>ThreadManForUser's event flags. Contracts from the open PSPSDK's headers and PPSSPP's measured notes (studied
/// for behaviour only).</summary>
internal static class EventFlagLibrary
{
    private const string Name = "ThreadManForUser";

    /// <summary>More than one thread may wait for the flag.</summary>
    private const uint AttributeMultiple = 0x200;
    private const uint AttributesKnown = 0x2FF;

    private const uint ModesKnown = CompatEventFlag.ModeAny | ModeClears;
    private const uint ModeClears = CompatEventFlag.ModeClearAll | CompatEventFlag.ModeClearBits;

    public static void Register(CompatLinker linker)
    {
        linker.AddHandler(Name, "sceKernelCreateEventFlag", Create);
        linker.AddHandler(Name, "sceKernelDeleteEventFlag", Delete);
        linker.AddHandler(Name, "sceKernelSetEventFlag", Set);
        linker.AddHandler(Name, "sceKernelClearEventFlag", Clear);
        linker.AddHandler(Name, "sceKernelWaitEventFlag", kernel => Wait(kernel, callbacks: false));
        linker.AddHandler(Name, "sceKernelWaitEventFlagCB", kernel => Wait(kernel, callbacks: true));
        linker.AddHandler(Name, "sceKernelPollEventFlag", Poll);
        linker.AddHandler(Name, "sceKernelCancelEventFlag", Cancel);
        linker.AddHandler(Name, "sceKernelReferEventFlagStatus", GetStatus);
    }

    /// <summary>(name, attributes, bits, option)</summary>
    private static uint Create(CompatKernel kernel)
    {
        string? name = kernel.Memory.ReadName(kernel.Argument(0));
        if (name == null)
        {
            return CompatKernelError.Error;
        }

        return (kernel.Argument(1) & ~AttributesKnown) != 0
            ? CompatKernelError.IllegalAttributes
            : kernel.AddObject(new CompatEventFlag(name, kernel.Argument(1), kernel.Argument(2)));
    }

    /// <summary>(flag)</summary>
    private static uint Delete(CompatKernel kernel)
    {
        CompatEventFlag? flag = kernel.FindObject<CompatEventFlag>(kernel.Argument(0));
        return flag == null ? CompatKernelError.UnknownEventFlagId : kernel.DeleteObject(flag);
    }

    /// <summary>(flag, bits)</summary>
    private static uint Set(CompatKernel kernel)
    {
        CompatEventFlag? flag = kernel.FindObject<CompatEventFlag>(kernel.Argument(0));
        if (flag == null)
        {
            return CompatKernelError.UnknownEventFlagId;
        }

        flag.Pattern |= kernel.Argument(1);
        kernel.Serve(flag);
        return CompatKernelError.Ok;
    }

    /// <summary>(flag, the bits that stay)</summary>
    private static uint Clear(CompatKernel kernel)
    {
        CompatEventFlag? flag = kernel.FindObject<CompatEventFlag>(kernel.Argument(0));
        if (flag == null)
        {
            return CompatKernelError.UnknownEventFlagId;
        }

        flag.Pattern &= kernel.Argument(1);
        return CompatKernelError.Ok;
    }

    /// <summary>(flag, bits, mode, result, timeout)</summary>
    private static uint Wait(CompatKernel kernel, bool callbacks)
    {
        uint problem = Check(kernel, bothClears: true, out CompatEventFlag? flag);
        if (flag == null)
        {
            return problem;
        }

        if (kernel.TryTake(flag, kernel.Argument(1), kernel.Argument(3), kernel.Argument(2), callbacks: callbacks))
        {
            return CompatKernelError.Ok;
        }

        if (IsTaken(kernel, flag))
        {
            return CompatKernelError.EventFlagMultipleWait;
        }

        kernel.WaitFor(CompatWaitKind.Object, flag.Uid, kernel.Argument(4), callbacks);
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

        if (kernel.TryTake(flag, kernel.Argument(1), kernel.Argument(3), kernel.Argument(2)))
        {
            return CompatKernelError.Ok;
        }

        kernel.Memory.TryWrite32(kernel.Argument(3), flag.Pattern);
        return IsTaken(kernel, flag) ? CompatKernelError.EventFlagMultipleWait : CompatKernelError.EventFlagCondition;
    }

    /// <summary>(flag, new bits, number of waiting threads)</summary>
    private static uint Cancel(CompatKernel kernel)
    {
        CompatEventFlag? flag = kernel.FindObject<CompatEventFlag>(kernel.Argument(0));
        if (flag == null)
        {
            return CompatKernelError.UnknownEventFlagId;
        }

        flag.Pattern = kernel.Argument(1);
        return kernel.CancelWaits(flag, kernel.Argument(2));
    }

    /// <summary>(flag, status)</summary>
    private static uint GetStatus(CompatKernel kernel)
    {
        CompatEventFlag? flag = kernel.FindObject<CompatEventFlag>(kernel.Argument(0));
        return flag == null
            ? CompatKernelError.UnknownEventFlagId
            : kernel.Memory.WriteStatus(kernel.Argument(1), flag.Name, [flag.Attributes, flag.InitialPattern, flag.Pattern, kernel.WaiterCount(flag)]);
    }

    /// <summary>The arguments a wait and a poll share; without a flag, the error.</summary>
    private static uint Check(CompatKernel kernel, bool bothClears, out CompatEventFlag? flag)
    {
        flag = null;
        uint mode = kernel.Argument(2);
        if ((mode & ~ModesKnown) != 0 || (!bothClears && (mode & ModeClears) == ModeClears))
        {
            return CompatKernelError.IllegalMode;
        }

        if (kernel.Argument(1) == 0)
        {
            return CompatKernelError.EventFlagIllegalPattern;
        }

        flag = kernel.FindObject<CompatEventFlag>(kernel.Argument(0));
        return CompatKernelError.UnknownEventFlagId;
    }

    private static bool IsTaken(CompatKernel kernel, CompatEventFlag flag)
    {
        return (flag.Attributes & AttributeMultiple) == 0 && kernel.WaiterCount(flag) != 0;
    }
}
