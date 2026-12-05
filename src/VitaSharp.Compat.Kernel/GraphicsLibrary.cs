using VitaSharp.Core.Compat.Ge;
using VitaSharp.Core.Compat.Psp;

namespace VitaSharp.Core.Compat.Kernel;

/// <summary>sceGe_user: display lists, the functions for their signals and ends, and the GE's state. Contracts from the open
/// PSPSDK's headers and pspautotests' gpu/ge, recorded on a PSP (studied for behaviour only).</summary>
internal static class GraphicsLibrary
{
    /// <summary>The two functions of a set.</summary>
    public const uint SignalFunction = 0;
    public const uint FinishFunction = 1;

    private const string Name = "sceGe_user";
    private const uint CallbackCount = 16;
    private const uint LargestStack = 256;

    /// <summary>The size of the list's optional arguments with a stack.</summary>
    private const uint ArgumentsWithStack = 16;

    private const uint VideoStart = 0x04000000;
    private const uint VideoSize = 0x00200000;
    private const uint SpaceMask = 0x1FFFFFFF;
    private const uint UserSpaceMask = 0x80000000;

    private const uint Completed = 0;
    private const uint QueuedList = 1;
    private const uint Drawing = 2;
    private const uint Stalling = 3;
    private const uint Paused = 4;

    /// <summary>-1: what a title of an old kit gets.</summary>
    private const uint OldError = 0xFFFFFFFF;

    /// <summary>The numbers the sets' functions have as interrupt 25's.</summary>
    public static uint SubInterrupt(int callbacks, uint which)
    {
        return ((uint)callbacks * 2) + which;
    }

    public static void Register(CompatLinker linker)
    {
        linker.AddHandler(Name, "sceGeEdramGetAddr", _ => VideoStart);
        linker.AddHandler(Name, "sceGeEdramGetSize", _ => VideoSize);
        linker.AddHandler(Name, "sceGeEdramSetAddrTranslation", SetAddressTranslation);
        linker.AddHandler(Name, "sceGeListEnQueue", kernel => EnQueue(kernel, head: false));
        linker.AddHandler(Name, "sceGeListEnQueueHead", kernel => EnQueue(kernel, head: true));
        linker.AddHandler(Name, "sceGeListDeQueue", DeQueue);
        linker.AddHandler(Name, "sceGeListUpdateStallAddr", UpdateStall);
        linker.AddHandler(Name, "sceGeListSync", SyncList);
        linker.AddHandler(Name, "sceGeDrawSync", SyncDrawing);
        linker.AddHandler(Name, "sceGeBreak", Break);
        linker.AddHandler(Name, "sceGeContinue", Continue);
        linker.AddHandler(Name, "sceGeSetCallback", SetCallback);
        linker.AddHandler(Name, "sceGeUnsetCallback", UnsetCallback);
        linker.AddHandler(Name, "sceGeSaveContext", SaveContext);
        linker.AddHandler(Name, "sceGeRestoreContext", RestoreContext);
        linker.AddHandler(Name, "sceGeGetCmd", GetCommand);
        linker.AddHandler(Name, "sceGeGetMtx", GetMatrix);
        linker.AddHandler(Name, "sceGeGetStack", GetStack);
    }

    /// <summary>(width, 0 or a power of two from 512 to 4096): answers the one before.</summary>
    private static uint SetAddressTranslation(CompatKernel kernel)
    {
        uint width = kernel.Argument(0);
        if (width != 0 && (width is < 0x200 or > 0x1000 || !System.Numerics.BitOperations.IsPow2(width)))
        {
            return CompatKernelError.InvalidValue;
        }

        uint before = kernel.EdramTranslation;
        kernel.EdramTranslation = width;
        return before;
    }

    /// <summary>(list, stall address, functions, arguments: size, context, stack depth, stack)</summary>
    private static uint EnQueue(CompatKernel kernel, bool head)
    {
        uint start = kernel.Argument(0);
        uint stall = kernel.Argument(1);
        uint arguments = kernel.Argument(3);
        uint context = 0;
        uint stack = 0;
        if (arguments != 0)
        {
            if (!CompatKernelMemory.IsUser(arguments, ArgumentsWithStack))
            {
                return CompatKernelError.InvalidPointer;
            }

            context = kernel.Memory.Read32(arguments + 4);
            if (kernel.Memory.Read32(arguments) >= ArgumentsWithStack)
            {
                stack = kernel.Memory.Read32(arguments + 12);
                if (kernel.Memory.Read32(arguments + 8) >= LargestStack)
                {
                    return CompatKernelError.InvalidSize;
                }
            }
        }

        if (((start | stall | context | stack) & 3) != 0 || !IsGraphicsMemory(start) || (context != 0 && !CompatKernelMemory.IsUser(context, CompatGraphicsContext.Size)))
        {
            return CompatKernelError.InvalidPointer;
        }

        return kernel.AddDisplayList(start, stall, (int)kernel.Argument(2), context, stack, head);
    }

    /// <summary>(list): one the GE was not on yet.</summary>
    private static uint DeQueue(CompatKernel kernel)
    {
        CompatDisplayList? list = kernel.FindDisplayList(kernel.Argument(0));
        if (list == null)
        {
            return CompatKernelError.InvalidId;
        }

        if (list.Started || list.State == CompatDisplayListState.Completed)
        {
            return CompatKernelError.Busy;
        }

        kernel.RemoveDisplayList(list);
        return CompatKernelError.Ok;
    }

    /// <summary>(list, stall address)</summary>
    private static uint UpdateStall(CompatKernel kernel)
    {
        CompatDisplayList? list = kernel.FindDisplayList(kernel.Argument(0));
        if (list == null)
        {
            return CompatKernelError.InvalidId;
        }

        if (list.State == CompatDisplayListState.Completed)
        {
            return CompatKernelError.Already;
        }

        kernel.MoveStall(list, kernel.Argument(1));
        return CompatKernelError.Ok;
    }

    /// <summary>(list, 0 to wait for its end or 1 to ask)</summary>
    private static uint SyncList(CompatKernel kernel)
    {
        uint id = kernel.Argument(0);
        if (!CompatKernel.IsDisplayListId(id))
        {
            return CompatKernelError.InvalidId;
        }

        CompatDisplayList? list = kernel.FindDisplayList(id);
        if (kernel.Argument(1) > 1)
        {
            return CompatKernelError.InvalidMode;
        }

        if (kernel.Argument(1) == 0)
        {
            if (kernel.WaitError == CompatKernelError.Ok && list != null && kernel.DisplayQueue.Contains(list))
            {
                kernel.Wait(CompatWaitKind.DisplayList, list.Id, null);
            }

            return kernel.WaitError;
        }

        return list?.State switch
        {
            CompatDisplayListState.Queued => list.Started ? Paused : QueuedList,
            CompatDisplayListState.Running => kernel.GraphicsStalled ? Stalling : Drawing,
            CompatDisplayListState.Completed => Completed,
            CompatDisplayListState.Paused => Paused,
            _ => CompatKernelError.InvalidId,
        };
    }

    /// <summary>(0 to wait for every list's end or 1 to ask): after a wait the ids of the lists that ended are free.</summary>
    private static uint SyncDrawing(CompatKernel kernel)
    {
        if (kernel.Argument(0) > 1)
        {
            return CompatKernelError.InvalidMode;
        }

        if (kernel.Argument(0) == 1)
        {
            CompatDisplayList? next = kernel.ListBeingDrawn;
            if (next == null)
            {
                return Completed;
            }

            return next.State == CompatDisplayListState.Running && kernel.GraphicsStalled ? Stalling : Drawing;
        }

        if (kernel.WaitError != CompatKernelError.Ok)
        {
            return kernel.WaitError;
        }

        if (kernel.DisplayQueue.Count != 0)
        {
            kernel.Wait(CompatWaitKind.Drawing, 0, null);
        }
        else
        {
            kernel.ForgetCompletedLists();
        }

        return CompatKernelError.Ok;
    }

    /// <summary>(0 to stop the GE's list or 1 to forget them all, 16 bytes for the kernel's own use)</summary>
    private static uint Break(CompatKernel kernel)
    {
        uint mode = kernel.Argument(0);
        uint place = kernel.Argument(1);
        if (mode > 1)
        {
            return CompatKernelError.InvalidMode;
        }

        if (((place | (place + 16)) & UserSpaceMask) != 0)
        {
            return CompatKernelError.PrivilegeRequired;
        }

        if (kernel.DisplayQueue.Count == 0)
        {
            return CompatKernelError.Already;
        }

        if (mode == 1)
        {
            kernel.ClearDisplayLists();
            return CompatKernelError.Ok;
        }

        CompatDisplayList list = kernel.DisplayQueue[0];
        switch (list.State)
        {
            case CompatDisplayListState.Completed:
                return kernel.CompiledSdkVersion > CompatKernel.OldQueueSdk ? CompatKernelError.BadArgument : OldError;
            case CompatDisplayListState.Paused:
                return kernel.CompiledSdkVersion > CompatKernel.OldSignalSdk && list.Mark != CompatDisplayListMark.Pausing ? CompatKernelError.Already : CompatKernelError.Busy;
            default:
                kernel.PauseDisplayList(list);
                return (uint)list.Id;
        }
    }

    /// <summary>The paused list at the head of the queue goes on.</summary>
    private static uint Continue(CompatKernel kernel)
    {
        if (kernel.DisplayQueue.Count == 0)
        {
            return CompatKernelError.Ok;
        }

        CompatDisplayList list = kernel.DisplayQueue[0];
        if (list.State != CompatDisplayListState.Paused)
        {
            uint error = list.State == CompatDisplayListState.Running ? CompatKernelError.Already : CompatKernelError.BadArgument;
            return kernel.CompiledSdkVersion > CompatKernel.OldQueueSdk ? error : OldError;
        }

        if (list.Mark != CompatDisplayListMark.None)
        {
            return CompatKernelError.Busy;
        }

        kernel.ContinueDisplayList(list);
        return CompatKernelError.Ok;
    }

    /// <summary>(signal function, its argument, finish function, its argument): the id of the set.</summary>
    private static uint SetCallback(CompatKernel kernel)
    {
        uint functions = kernel.Argument(0);
        if (!CompatKernelMemory.IsUser(functions, 16))
        {
            return CompatKernelError.InvalidPointer;
        }

        int id = kernel.TakeGraphicsCallbacks();
        if (id < 0)
        {
            return CompatKernelError.OutOfMemory;
        }

        foreach (uint which in (ReadOnlySpan<uint>)[SignalFunction, FinishFunction])
        {
            uint entry = kernel.Memory.Read32(functions + (which * 8));
            if (entry != 0)
            {
                CompatSubInterrupt function = kernel.GetSubInterrupt(PspInterrupt.Ge, SubInterrupt(id, which));
                function.SetHandler(entry, kernel.Memory.Read32(functions + (which * 8) + 4));
                function.Enabled = true;
            }
        }

        return (uint)id;
    }

    /// <summary>(the id of the set): also one nobody has.</summary>
    private static uint UnsetCallback(CompatKernel kernel)
    {
        uint id = kernel.Argument(0);
        if (id >= CallbackCount)
        {
            return CompatKernelError.InvalidId;
        }

        if (kernel.GiveGraphicsCallbacksBack((int)id))
        {
            foreach (uint which in (ReadOnlySpan<uint>)[SignalFunction, FinishFunction])
            {
                if (kernel.FindSubInterrupt(PspInterrupt.Ge, SubInterrupt((int)id, which)) is { } function)
                {
                    kernel.ReleaseSubInterrupt(function);
                }
            }
        }

        return CompatKernelError.Ok;
    }

    /// <summary>(512 words): not while the GE is on a list.</summary>
    private static uint SaveContext(CompatKernel kernel)
    {
        if (kernel.Hardware.Ge!.Running)
        {
            return OldError;
        }

        if (!CompatKernelMemory.IsUser(kernel.Argument(0), CompatGraphicsContext.Size))
        {
            return CompatKernelError.InvalidPointer;
        }

        CompatGraphicsContext.Save(kernel.Hardware.Ge!, kernel.Memory, kernel.Argument(0));
        return CompatKernelError.Ok;
    }

    /// <summary>(512 words): not while the GE is on a list.</summary>
    private static uint RestoreContext(CompatKernel kernel)
    {
        if (kernel.Hardware.Ge!.Running)
        {
            return CompatKernelError.Busy;
        }

        if (!CompatKernelMemory.IsUser(kernel.Argument(0), CompatGraphicsContext.Size))
        {
            return CompatKernelError.InvalidPointer;
        }

        CompatGraphicsContext.Restore(kernel.Hardware.Ge!, kernel.Memory, kernel.Argument(0));
        return CompatKernelError.Ok;
    }

    /// <summary>(command): its last word; a matrix's data cannot be read there.</summary>
    private static uint GetCommand(CompatKernel kernel)
    {
        uint command = kernel.Argument(0);
        if (command > 0xFF)
        {
            return CompatKernelError.InvalidIndex;
        }

        uint word = kernel.Hardware.Ge!.Command((int)command);
        return (int)command switch
        {
            GeCommand.BoneMatrixData or GeCommand.WorldMatrixData or GeCommand.ViewMatrixData or GeCommand.ProjectionMatrixData or GeCommand.TexGenMatrixData => word & 0xFF000000,
            GeCommand.BoneMatrixNumber => word & 0xFF00007F,
            GeCommand.WorldMatrixNumber or GeCommand.ViewMatrixNumber or GeCommand.ProjectionMatrixNumber or GeCommand.TexGenMatrixNumber => word & 0xFF00000F,
            _ => word,
        };
    }

    /// <summary>(matrix: eight bones, world, view, projection, texture; where it goes)</summary>
    private static uint GetMatrix(CompatKernel kernel)
    {
        (uint register, uint count) = kernel.Argument(0) switch
        {
            < 8 => (0xC00 + (kernel.Argument(0) * 48), 12u),
            8 => (0xD80u, 12u),
            9 => (0xDB0u, 12u),
            10 => (0xDE0u, 16u),
            11 => (0xE20u, 12u),
            _ => (0u, 0u),
        };
        if (count == 0)
        {
            return CompatKernelError.InvalidIndex;
        }

        uint place = kernel.Argument(1);
        if ((place & 3) != 0 || !CompatKernelMemory.IsUser(place, count * 4))
        {
            return CompatKernelError.InvalidPointer;
        }

        for (uint i = 0; i < count; i++)
        {
            kernel.Memory.Write32(place + (i * 4), kernel.Hardware.Ge!.Read32(GeEngine.PhysicalBase + register + (i * 4)));
        }

        return CompatKernelError.Ok;
    }

    /// <summary>(call, its 8 words): how many software calls the list is in.</summary>
    private static uint GetStack(CompatKernel kernel)
    {
        if (kernel.DisplayQueue.Count == 0)
        {
            return 0;
        }

        Stack<CompatDisplayListCall> calls = kernel.DisplayQueue[0].Calls;
        int index = (int)kernel.Argument(0);
        if (index >= calls.Count)
        {
            return CompatKernelError.InvalidIndex;
        }

        if (index >= 0)
        {
            CompatDisplayListCall call = calls.ElementAt(calls.Count - 1 - index);
            uint place = kernel.Argument(1);
            if (place != 0)
            {
                CompatGraphicsRegisters registers = call.Registers;
                uint[] words = [registers.Exec, call.Address, registers.Origin, registers.Origin1, registers.Origin2, registers.Return1, registers.Return2, registers.Base];
                for (int i = 0; i < words.Length; i++)
                {
                    kernel.Memory.TryWrite32(place + (uint)(i * 4), words[i]);
                }
            }
        }

        return (uint)calls.Count;
    }

    /// <summary>The title's memory or the GE's.</summary>
    public static bool IsGraphicsMemory(uint address)
    {
        return CompatKernelMemory.IsUser(address, 4) || (address & SpaceMask) is >= VideoStart and < VideoStart + VideoSize;
    }
}
