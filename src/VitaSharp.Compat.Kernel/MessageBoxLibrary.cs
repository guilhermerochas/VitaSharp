namespace VitaSharp.Core.Compat.Kernel;

/// <summary>A message box: the messages are the title's own memory, linked in a ring through their first word.</summary>
internal sealed class CompatMessageBox(string name, uint attributes) : CompatWaitObject(name, attributes)
{
    /// <summary>The best (lowest) priority message is the first, not the oldest.</summary>
    public const uint AttributeByMessagePriority = 0x400;

    private const uint PriorityOffset = 4;

    public override string TypeName => "message box";

    public int Count { get; private set; }

    public uint First { get; private set; }

    public override void Transfer(CompatStateStream stream)
    {
        base.Transfer(stream);
        Count = stream.Value(Count);
        First = stream.Value(First);
    }

    /// <summary>The messages in order; the error of a ring the title broke.</summary>
    public uint ReadMessages(CompatKernelMemory memory, out List<uint> messages)
    {
        messages = [];
        uint message = First;
        for (int i = 0; i < Count; i++)
        {
            if ((message & 3) != 0 || !CompatKernelMemory.IsUser(message, 4))
            {
                return CompatKernelError.IllegalAddress;
            }

            if (messages.Contains(message))
            {
                return CompatKernelError.DuplicateMessage;
            }

            messages.Add(message);
            message = memory.Read32(message);
        }

        return CompatKernelError.Ok;
    }

    public uint Add(CompatKernelMemory memory, uint message)
    {
        uint problem = ReadMessages(memory, out List<uint> messages);
        if (problem != CompatKernelError.Ok)
        {
            return problem;
        }

        if (messages.Contains(message))
        {
            return CompatKernelError.DuplicateMessage;
        }

        int place = messages.Count;
        if ((Attributes & AttributeByMessagePriority) != 0)
        {
            byte priority = memory.Read8(message + PriorityOffset);
            int worse = messages.FindIndex(other => memory.Read8(other + PriorityOffset) > priority);
            place = worse < 0 ? place : worse;
        }

        messages.Insert(place, message);
        Link(memory, messages);
        return CompatKernelError.Ok;
    }

    /// <summary>The first message's address goes where the thread wants it.</summary>
    public override bool TryGive(CompatKernel kernel, CompatThread thread)
    {
        if (Count == 0 || ReadMessages(kernel.Memory, out List<uint> messages) != CompatKernelError.Ok)
        {
            return false;
        }

        kernel.Memory.TryWrite32(thread.Wait.ResultAddress, messages[0]);
        messages.RemoveAt(0);
        Link(kernel.Memory, messages);
        return true;
    }

    private void Link(CompatKernelMemory memory, List<uint> messages)
    {
        Count = messages.Count;
        First = Count == 0 ? 0 : messages[0];
        for (int i = 0; i < Count; i++)
        {
            memory.Write32(messages[i], messages[(i + 1) % Count]);
        }
    }
}

/// <summary>ThreadManForUser's message boxes. Contracts from the open PSPSDK's headers and PPSSPP's measured notes
/// (studied for behaviour only).</summary>
internal static class MessageBoxLibrary
{
    private const string Name = "ThreadManForUser";
    private const uint AttributesKnown = 0xFF | CompatWaitObject.AttributeByPriority | CompatMessageBox.AttributeByMessagePriority;
    private const uint MessageHeaderSize = 8;

    public static void Register(CompatLinker linker)
    {
        linker.AddHandler(Name, "sceKernelCreateMbx", Create);
        linker.AddHandler(Name, "sceKernelDeleteMbx", Delete);
        linker.AddHandler(Name, "sceKernelSendMbx", Send);
        linker.AddHandler(Name, "sceKernelReceiveMbx", kernel => Receive(kernel, callbacks: false));
        linker.AddHandler(Name, "sceKernelReceiveMbxCB", kernel => Receive(kernel, callbacks: true));
        linker.AddHandler(Name, "sceKernelPollMbx", Poll);
        linker.AddHandler(Name, "sceKernelCancelReceiveMbx", Cancel);
        linker.AddHandler(Name, "sceKernelReferMbxStatus", GetStatus);
    }

    /// <summary>(name, attributes, option)</summary>
    private static uint Create(CompatKernel kernel)
    {
        string? name = kernel.Memory.ReadName(kernel.Argument(0));
        if (name == null)
        {
            return CompatKernelError.Error;
        }

        return (kernel.Argument(1) & ~AttributesKnown) != 0
            ? CompatKernelError.IllegalAttributes
            : kernel.AddObject(new CompatMessageBox(name, kernel.Argument(1)));
    }

    /// <summary>(box)</summary>
    private static uint Delete(CompatKernel kernel)
    {
        CompatMessageBox? box = kernel.FindObject<CompatMessageBox>(kernel.Argument(0));
        return box == null ? CompatKernelError.UnknownMessageBoxId : kernel.DeleteObject(box);
    }

    /// <summary>(box, message)</summary>
    private static uint Send(CompatKernel kernel)
    {
        CompatMessageBox? box = kernel.FindObject<CompatMessageBox>(kernel.Argument(0));
        if (box == null)
        {
            return CompatKernelError.UnknownMessageBoxId;
        }

        uint message = kernel.Argument(1);
        if ((message & 3) != 0 || !CompatKernelMemory.IsUser(message, MessageHeaderSize))
        {
            return CompatKernelError.IllegalAddress;
        }

        uint problem = box.Add(kernel.Memory, message);
        if (problem == CompatKernelError.Ok)
        {
            kernel.Serve(box);
        }

        return problem;
    }

    /// <summary>(box, where the message's address goes, timeout)</summary>
    private static uint Receive(CompatKernel kernel, bool callbacks)
    {
        uint problem = Check(kernel, out CompatMessageBox? box);
        return box == null || problem != CompatKernelError.Ok
            ? problem
            : kernel.TakeOrWait(box, 0, kernel.Argument(1), kernel.Argument(2), callbacks);
    }

    /// <summary>(box, where the message's address goes)</summary>
    private static uint Poll(CompatKernel kernel)
    {
        uint problem = Check(kernel, out CompatMessageBox? box);
        if (box == null || problem != CompatKernelError.Ok)
        {
            return problem;
        }

        return kernel.TryTake(box, 0, kernel.Argument(1)) ? CompatKernelError.Ok : CompatKernelError.NoMessage;
    }

    /// <summary>(box, number of waiting threads)</summary>
    private static uint Cancel(CompatKernel kernel)
    {
        CompatMessageBox? box = kernel.FindObject<CompatMessageBox>(kernel.Argument(0));
        return box == null ? CompatKernelError.UnknownMessageBoxId : kernel.CancelWaits(box, kernel.Argument(1));
    }

    /// <summary>(box, status)</summary>
    private static uint GetStatus(CompatKernel kernel)
    {
        CompatMessageBox? box = kernel.FindObject<CompatMessageBox>(kernel.Argument(0));
        return box == null
            ? CompatKernelError.UnknownMessageBoxId
            : kernel.Memory.WriteStatus(kernel.Argument(1), box.Name, [box.Attributes, kernel.WaiterCount(box), (uint)box.Count, box.First]);
    }

    private static uint Check(CompatKernel kernel, out CompatMessageBox? box)
    {
        box = kernel.FindObject<CompatMessageBox>(kernel.Argument(0));
        return box == null ? CompatKernelError.UnknownMessageBoxId : box.ReadMessages(kernel.Memory, out _);
    }
}
