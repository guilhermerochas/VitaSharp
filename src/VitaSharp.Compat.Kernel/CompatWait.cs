namespace VitaSharp.Core.Compat.Kernel;

/// <summary>What a waiting thread waits for.</summary>
public enum CompatWaitKind
{
    None,

    /// <summary>sceKernelDelayThread: its wake time.</summary>
    Delay,

    /// <summary>sceKernelSleepThread: sceKernelWakeupThread.</summary>
    Sleep,

    /// <summary>sceKernelWaitThreadEnd: the end of thread <see cref="CompatWait.Uid"/>.</summary>
    ThreadEnd,

    /// <summary>The start or stop function of module <see cref="CompatWait.Uid"/>.</summary>
    Module,

    /// <summary>What object <see cref="CompatWait.Uid"/> gives.</summary>
    Object,

    /// <summary>The vertical blank <see cref="CompatWait.VblankTarget"/>.</summary>
    Vblank,

    /// <summary>The next sample of the pad, which goes to <see cref="CompatWait.ResultAddress"/>.</summary>
    Controller,

    /// <summary>The end of display list <see cref="CompatWait.Uid"/>.</summary>
    DisplayList,

    /// <summary>The end of every display list.</summary>
    Drawing,

    /// <summary>The end of the buffer sound channel <see cref="CompatWait.Uid"/> plays.</summary>
    Sound,

    /// <summary>ScePspemu's answer to request <see cref="CompatWait.Uid"/>.</summary>
    Host,

    /// <summary>A file's next asynchronous operation (<see cref="CompatWait.Uid"/>): its thread's own wait.</summary>
    FileOperation,
}

/// <summary>One wait of a thread. A callback that runs meanwhile has its own; this one goes on after it.</summary>
public sealed class CompatWait
{
    public CompatWaitKind Kind { get; set; }

    /// <summary>The object waited for.</summary>
    public int Uid { get; set; }

    /// <summary>The order in which threads began to wait.</summary>
    public long Order { get; set; }

    /// <summary>The count, bits or bytes the thread wants; a sound's left volume.</summary>
    public uint Value { get; set; }

    /// <summary>The number of the vertical blank waited for.</summary>
    public long VblankTarget { get; set; }

    /// <summary>How it wants an event flag's bits or a message pipe's bytes; a sound's right volume.</summary>
    public uint Mode { get; set; }

    /// <summary>Where what it gets goes; 0: nowhere.</summary>
    public uint ResultAddress { get; set; }

    /// <summary>Where a message pipe's next byte comes from or goes to; a sound's next buffer.</summary>
    public uint BufferAddress { get; set; }

    /// <summary>The bytes a message pipe already moved for the call.</summary>
    public uint MovedBytes { get; set; }

    /// <summary>The kernel time at which the wait ends by itself; null: only by its event.</summary>
    public long? WakeTimeUs { get; set; }

    /// <summary>Where the time left of a wait with a timeout is written; 0: nowhere.</summary>
    public uint TimeoutAddress { get; set; }

    /// <summary>The thread's notified callbacks run while it waits (the "CB" calls).</summary>
    public bool RunsCallbacks { get; set; }

    internal static CompatWait Transfer(CompatStateStream stream, CompatWait wait)
    {
        return stream.Object(wait, static _ => new CompatWait(), kept => kept.Transfer(stream))!;
    }

    private void Transfer(CompatStateStream stream)
    {
        Kind = stream.Value(Kind);
        Uid = stream.Value(Uid);
        Order = stream.Value(Order);
        Value = stream.Value(Value);
        VblankTarget = stream.Value(VblankTarget);
        Mode = stream.Value(Mode);
        ResultAddress = stream.Value(ResultAddress);
        BufferAddress = stream.Value(BufferAddress);
        MovedBytes = stream.Value(MovedBytes);
        WakeTimeUs = stream.Optional(WakeTimeUs);
        TimeoutAddress = stream.Value(TimeoutAddress);
        RunsCallbacks = stream.Value(RunsCallbacks);
    }
}
