using System.Globalization;

namespace VitaSharp.Core.Compat.Kernel;

/// <summary>A message pipe: bytes in the order they were sent, kept in a buffer of the user partition. Without a buffer
/// (size 0) they go straight from the sender to the receiver.</summary>
internal sealed class CompatMessagePipe(string name, uint attributes, uint address, uint size) : CompatWaitObject(name, attributes)
{
    /// <summary>The receiver of the best priority is served first, not the first come.</summary>
    public const uint AttributeReceiversByPriority = 0x1000;

    /// <summary>A wait's mode: what is there is enough, not all that was asked for.</summary>
    public const uint ModeAsSoonAsPossible = 1;

    /// <summary>A wait's mode: the thread receives.</summary>
    public const uint ModeReceives = 2;

    /// <summary>Where the oldest byte is in the buffer, which goes round.</summary>
    private uint _first;
    private uint _used;

    public override string TypeName => "message pipe";

    public override string Contents => string.Create(CultureInfo.InvariantCulture, $", holds {_used} of {size} bytes");

    public uint Address => address;

    public uint Size => size;

    public uint FreeBytes => size - _used;

    public override void Transfer(CompatStateStream stream)
    {
        base.Transfer(stream);
        _first = stream.Value(_first);
        _used = stream.Value(_used);
    }

    public override bool IsServedByPriority(CompatThread thread)
    {
        return (Attributes & (Receives(thread.Wait) ? AttributeReceiversByPriority : AttributeByPriority)) != 0;
    }

    public override string DescribeWaiter(CompatThread thread)
    {
        return string.Create(CultureInfo.InvariantCulture, $"{thread.Name} ({(Receives(thread.Wait) ? "receives" : "sends")} {thread.Wait.Value} more bytes)");
    }

    /// <summary>Moves what can be moved now; what is left stays in the thread's wait. True when the call is done.</summary>
    public override bool TryGive(CompatKernel kernel, CompatThread thread)
    {
        if (Receives(thread.Wait))
        {
            Receive(kernel, thread.Wait);
        }
        else
        {
            Send(kernel, thread);
        }

        return IsDone(thread.Wait);
    }

    /// <summary>The first sender in the queue gave up: the ones behind it may have room.</summary>
    public override void QueueMoved(CompatKernel kernel)
    {
        TakeFromSenders(kernel);
    }

    public uint CountWaiters(CompatKernel kernel, bool receivers)
    {
        return (uint)kernel.Waiters(this).Count(thread => Receives(thread.Wait) == receivers);
    }

    /// <summary>The bytes the waiting threads of the other side, and the buffer, have for a call that must not wait.</summary>
    public ulong BytesWithinReach(CompatKernel kernel, bool receives)
    {
        ulong reach = receives ? _used : 0;
        foreach (CompatThread thread in kernel.Waiters(this))
        {
            reach += Receives(thread.Wait) == receives ? 0 : thread.Wait.Value;
        }

        return reach;
    }

    public void Clear()
    {
        _first = 0;
        _used = 0;
    }

    private static bool Receives(CompatWait wait)
    {
        return (wait.Mode & ModeReceives) != 0;
    }

    private static bool IsDone(CompatWait wait)
    {
        return wait.Value == 0 || (wait.MovedBytes != 0 && (wait.Mode & ModeAsSoonAsPossible) != 0);
    }

    /// <summary>The waiting thread that is next on one side.</summary>
    private CompatThread? Next(CompatKernel kernel, bool receivers)
    {
        return kernel.Waiters(this).Find(thread => Receives(thread.Wait) == receivers && !IsDone(thread.Wait));
    }

    private void Send(CompatKernel kernel, CompatThread thread)
    {
        CompatWait wait = thread.Wait;
        if (size == 0)
        {
            while (wait.Value != 0 && Next(kernel, receivers: true) is { } receiver)
            {
                uint count = Math.Min(wait.Value, receiver.Wait.Value);
                kernel.Memory.Copy(wait.BufferAddress, receiver.Wait.BufferAddress, count);
                Advance(kernel, wait, count);
                Advance(kernel, receiver.Wait, count);
                WakeIfDone(kernel, receiver);
            }

            return;
        }

        // nobody goes past a sender that waits, even with room for the new bytes
        CompatThread? first = Next(kernel, receivers: false);
        if (first == null || first == thread)
        {
            Put(kernel, wait);
            GiveToReceivers(kernel);
        }
    }

    private void Receive(CompatKernel kernel, CompatWait wait)
    {
        if (size == 0)
        {
            while (wait.Value != 0 && Next(kernel, receivers: false) is { } sender)
            {
                uint count = Math.Min(wait.Value, sender.Wait.Value);
                kernel.Memory.Copy(sender.Wait.BufferAddress, wait.BufferAddress, count);
                Advance(kernel, sender.Wait, count);
                Advance(kernel, wait, count);
                WakeIfDone(kernel, sender);
            }

            return;
        }

        while (wait.Value != 0 && _used != 0)
        {
            Take(kernel, wait);
            TakeFromSenders(kernel);
        }
    }

    /// <summary>The waiting receivers share what is in the buffer; one that wants more keeps its part and waits on.</summary>
    private void GiveToReceivers(CompatKernel kernel)
    {
        while (_used != 0 && Next(kernel, receivers: true) is { } receiver)
        {
            Take(kernel, receiver.Wait);
            WakeIfDone(kernel, receiver);
        }
    }

    /// <summary>The waiting senders fill the buffer, up to the first that has no room.</summary>
    private void TakeFromSenders(CompatKernel kernel)
    {
        while (FreeBytes != 0 && Next(kernel, receivers: false) is { } sender)
        {
            Put(kernel, sender.Wait);
            if (!IsDone(sender.Wait))
            {
                break;
            }

            kernel.Wake(sender, CompatKernelError.Ok);
        }
    }

    /// <summary>All the bytes go into the buffer, or what fits of them when that is enough for the sender.</summary>
    private void Put(CompatKernel kernel, CompatWait wait)
    {
        uint count = wait.Value;
        if (count > FreeBytes)
        {
            count = (wait.Mode & ModeAsSoonAsPossible) != 0 ? FreeBytes : 0;
        }

        uint place = (_first + _used) % size;
        uint toEnd = Math.Min(count, size - place);
        kernel.Memory.Copy(wait.BufferAddress, address + place, toEnd);
        kernel.Memory.Copy(wait.BufferAddress + toEnd, address, count - toEnd);
        _used += count;
        Advance(kernel, wait, count);
    }

    private void Take(CompatKernel kernel, CompatWait wait)
    {
        uint count = Math.Min(wait.Value, _used);
        uint toEnd = Math.Min(count, size - _first);
        kernel.Memory.Copy(address + _first, wait.BufferAddress, toEnd);
        kernel.Memory.Copy(address, wait.BufferAddress + toEnd, count - toEnd);
        _first = (_first + count) % size;
        _used -= count;
        Advance(kernel, wait, count);
    }

    private static void Advance(CompatKernel kernel, CompatWait wait, uint count)
    {
        if (count != 0)
        {
            wait.BufferAddress += count;
            wait.Value -= count;
            wait.MovedBytes += count;
            kernel.Memory.TryWrite32(wait.ResultAddress, wait.MovedBytes);
        }
    }

    private static void WakeIfDone(CompatKernel kernel, CompatThread thread)
    {
        if (IsDone(thread.Wait))
        {
            kernel.Wake(thread, CompatKernelError.Ok);
        }
    }
}

/// <summary>ThreadManForUser's message pipes. Contracts from the open PSPSDK's headers and what pspautotests'
/// threads/msgpipe recorded on a PSP.</summary>
internal static class MessagePipeLibrary
{
    private const string Name = "ThreadManForUser";
    private const uint AttributeHigh = 0x4000;
    private const uint AttributesKnown = 0xFF | CompatWaitObject.AttributeByPriority | CompatMessagePipe.AttributeReceiversByPriority | AttributeHigh;
    private const uint TooLarge = 0x80000000;

    public static void Register(CompatLinker linker)
    {
        linker.AddHandler(Name, "sceKernelCreateMsgPipe", Create);
        linker.AddHandler(Name, "sceKernelDeleteMsgPipe", Delete);
        linker.AddHandler(Name, "sceKernelSendMsgPipe", kernel => Move(kernel, 0, callbacks: false));
        linker.AddHandler(Name, "sceKernelSendMsgPipeCB", kernel => Move(kernel, 0, callbacks: true));
        linker.AddHandler(Name, "sceKernelTrySendMsgPipe", kernel => TryMove(kernel, 0, CompatKernelError.MessagePipeFull));
        linker.AddHandler(Name, "sceKernelReceiveMsgPipe", kernel => Move(kernel, CompatMessagePipe.ModeReceives, callbacks: false));
        linker.AddHandler(Name, "sceKernelReceiveMsgPipeCB", kernel => Move(kernel, CompatMessagePipe.ModeReceives, callbacks: true));
        linker.AddHandler(Name, "sceKernelTryReceiveMsgPipe", kernel => TryMove(kernel, CompatMessagePipe.ModeReceives, CompatKernelError.MessagePipeEmpty));
        linker.AddHandler(Name, "sceKernelCancelMsgPipe", Cancel);
        linker.AddHandler(Name, "sceKernelReferMsgPipeStatus", GetStatus);
    }

    /// <summary>(name, partition, attributes, buffer size, option)</summary>
    private static uint Create(CompatKernel kernel)
    {
        string? name = kernel.Memory.ReadName(kernel.Argument(0));
        if (name == null)
        {
            return CompatKernelError.NoMemory;
        }

        uint problem = MemoryLibrary.CheckPoolPartition(kernel.Argument(1));
        if (problem != CompatKernelError.Ok)
        {
            return problem;
        }

        uint attributes = kernel.Argument(2);
        if ((attributes & ~AttributesKnown) != 0)
        {
            return CompatKernelError.IllegalAttributes;
        }

        uint size = kernel.Argument(3);
        uint address = 0;
        bool allocated = size == 0
            || (size < TooLarge && kernel.UserPartition.TryAllocate(size, (attributes & AttributeHigh) != 0, CompatMemoryPartition.Granularity, out address));
        return allocated ? kernel.AddObject(new CompatMessagePipe(name, attributes, address, size)) : CompatKernelError.NoMemory;
    }

    /// <summary>(pipe)</summary>
    private static uint Delete(CompatKernel kernel)
    {
        CompatMessagePipe? pipe = kernel.FindObject<CompatMessagePipe>(kernel.Argument(0));
        if (pipe == null)
        {
            return CompatKernelError.UnknownMessagePipeId;
        }

        if (pipe.Size != 0)
        {
            kernel.UserPartition.Free(pipe.Address);
        }

        return kernel.DeleteObject(pipe);
    }

    /// <summary>(pipe, bytes, size, mode, where the number of moved bytes goes, timeout)</summary>
    private static uint Move(CompatKernel kernel, uint direction, bool callbacks)
    {
        uint problem = Check(kernel, waits: true, out CompatMessagePipe? pipe);
        if (pipe == null || problem != CompatKernelError.Ok)
        {
            return problem;
        }

        Prepare(kernel);
        kernel.Memory.TryWrite32(kernel.Argument(4), 0);
        return kernel.TakeOrWait(pipe, kernel.Argument(2), kernel.Argument(4), kernel.Argument(5), callbacks, mode: kernel.Argument(3) | direction);
    }

    /// <summary>(pipe, bytes, size, mode, where the number of moved bytes goes)</summary>
    private static uint TryMove(CompatKernel kernel, uint direction, uint failure)
    {
        uint problem = Check(kernel, waits: false, out CompatMessagePipe? pipe);
        if (pipe == null || problem != CompatKernelError.Ok)
        {
            return problem;
        }

        uint mode = kernel.Argument(3);
        bool needsAll = mode != CompatMessagePipe.ModeAsSoonAsPossible;
        bool receives = direction != 0;
        if (needsAll && (receives || pipe.Size == 0) && pipe.BytesWithinReach(kernel, receives) < kernel.Argument(2))
        {
            // a call that fails leaves the other side's bytes where they are
            return failure;
        }

        Prepare(kernel);
        bool done = kernel.TryTake(pipe, kernel.Argument(2), kernel.Argument(4), mode | direction);
        if (done || (pipe.Size == 0 && !needsAll))
        {
            kernel.Memory.TryWrite32(kernel.Argument(4), kernel.Current!.Wait.MovedBytes);
        }

        return done ? CompatKernelError.Ok : failure;
    }

    /// <summary>(pipe, number of waiting senders, number of waiting receivers): the pipe is empty after it.</summary>
    private static uint Cancel(CompatKernel kernel)
    {
        CompatMessagePipe? pipe = kernel.FindObject<CompatMessagePipe>(kernel.Argument(0));
        if (pipe == null)
        {
            return CompatKernelError.UnknownMessagePipeId;
        }

        kernel.Memory.TryWrite32(kernel.Argument(1), pipe.CountWaiters(kernel, receivers: false));
        kernel.Memory.TryWrite32(kernel.Argument(2), pipe.CountWaiters(kernel, receivers: true));
        pipe.Clear();
        return kernel.CancelWaits(pipe, 0);
    }

    /// <summary>(pipe, status)</summary>
    private static uint GetStatus(CompatKernel kernel)
    {
        CompatMessagePipe? pipe = kernel.FindObject<CompatMessagePipe>(kernel.Argument(0));
        return pipe == null
            ? CompatKernelError.UnknownMessagePipeId
            : kernel.Memory.WriteStatus(
                kernel.Argument(1),
                pipe.Name,
                [pipe.Attributes, pipe.Size, pipe.FreeBytes, pipe.CountWaiters(kernel, receivers: false), pipe.CountWaiters(kernel, receivers: true)]);
    }

    /// <summary>The arguments come before the pipe's id, as on the console.</summary>
    private static uint Check(CompatKernel kernel, bool waits, out CompatMessagePipe? pipe)
    {
        pipe = null;
        uint bytes = kernel.Argument(1);
        uint size = kernel.Argument(2);
        if (size >= TooLarge || (size != 0 && !CompatKernelMemory.IsUser(bytes, 1)))
        {
            return CompatKernelError.IllegalAddress;
        }

        if (kernel.Argument(3) > CompatMessagePipe.ModeAsSoonAsPossible)
        {
            return CompatKernelError.IllegalMode;
        }

        if (waits && kernel.WaitError != CompatKernelError.Ok)
        {
            return kernel.WaitError;
        }

        pipe = kernel.FindObject<CompatMessagePipe>(kernel.Argument(0));
        if (pipe == null)
        {
            return CompatKernelError.UnknownMessagePipeId;
        }

        if (pipe.Size != 0 && size > pipe.Size)
        {
            return CompatKernelError.IllegalSize;
        }

        return size == 0 || CompatKernelMemory.IsUser(bytes, size) ? CompatKernelError.Ok : CompatKernelError.IllegalAddress;
    }

    private static void Prepare(CompatKernel kernel)
    {
        CompatWait wait = kernel.Current!.Wait;
        wait.BufferAddress = kernel.Argument(1);
        wait.MovedBytes = 0;
    }
}
