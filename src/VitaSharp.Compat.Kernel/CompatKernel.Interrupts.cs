using System.Globalization;
using VitaSharp.Core.Compat.Psp;

namespace VitaSharp.Core.Compat.Kernel;

/// <summary>A function of the title's that runs as an interrupt: a sub-interrupt's, an alarm's or a timer's.</summary>
internal abstract class CompatInterruptHandler
{
    public abstract uint Entry { get; }

    /// <summary>What the F8 calls it.</summary>
    public abstract string Description { get; }

    /// <summary>Puts the arguments on the context the function starts with.</summary>
    public abstract void SetArguments(CompatKernel kernel, CompatThread context);

    /// <summary>The function returned.</summary>
    public virtual void Returned(CompatKernel kernel, uint result)
    {
    }
}

/// <summary>The handler a title gave one part of an interrupt.</summary>
internal sealed class CompatSubInterrupt(uint interrupt, uint number) : CompatInterruptHandler
{
    private uint _entry;
    private uint _argument;

    public uint Interrupt => interrupt;

    public uint Number => number;

    public bool Enabled { get; set; }

    public uint Calls { get; private set; }

    public override uint Entry => _entry;

    public override string Description => string.Create(CultureInfo.InvariantCulture, $"interrupt {interrupt}/{number}");

    public void SetHandler(uint entry, uint argument)
    {
        _entry = entry;
        _argument = argument;
    }

    public static CompatSubInterrupt? Transfer(CompatStateStream stream, CompatSubInterrupt? handler)
    {
        return stream.Object(
            handler,
            kept => new CompatSubInterrupt(stream.Value(kept?.Interrupt ?? 0), stream.Value(kept?.Number ?? 0)),
            kept =>
            {
                kept._entry = stream.Value(kept._entry);
                kept._argument = stream.Value(kept._argument);
                kept.Enabled = stream.Value(kept.Enabled);
                kept.Calls = stream.Value(kept.Calls);
            });
    }

    /// <summary>(sub-interrupt, argument)</summary>
    public override void SetArguments(CompatKernel kernel, CompatThread context)
    {
        Calls++;
        context.Gpr[4] = number;
        context.Gpr[5] = _argument;
    }
}

/// <summary>
/// The compat kernel's interrupts. The PSP-side hardware says when; the kernel takes them between two instructions and
/// runs the title's handlers one after the other, before any thread, on the interrupt stack. A handler is a context of
/// its own that no thread outranks and that cannot wait.
/// </summary>
public sealed partial class CompatKernel
{
    /// <summary>A handler returns into the system call here, next to the callbacks' one.</summary>
    private const uint InterruptReturnAddress = CallbackReturnAddress + 0x10;

    /// <summary>The interrupt stack goes down from the end of the usersystemlib's memory.</summary>
    private const uint InterruptStackTop = CompatKernelMemory.UserStart + UserSystemLibrarySize - 0x40;

    private const uint VblankBit = 1u << PspInterrupt.Vblank;

    private readonly PspHardware _hardware;
    private CompatThread _interruptContext = new(0, "interrupt", 0, 0, 0, 0, 0, 0);
    private readonly SortedDictionary<(uint Interrupt, uint Number), CompatSubInterrupt> _subInterrupts = [];
    private readonly List<CompatInterruptHandler> _pendingInterrupts = [];
    private CompatInterruptHandler? _runningInterrupt;
    private bool _interruptsSuspended;
    private long _lastVblankUs = -1;

    /// <summary>The thread that keeps the core from the others (sceKernelSuspendDispatchThread).</summary>
    private CompatThread? _dispatchSuspendedBy;

    /// <summary>The error of a wait the running context may not do: what its call answers.</summary>
    private uint _refusedWait;

    internal PspHardware Hardware => _hardware;

    /// <summary>The vertical blanks so far.</summary>
    internal long Vblanks => _hardware.Display!.Vblanks;

    internal bool InterruptsEnabled => !_interruptsSuspended;

    /// <summary>An interrupt handler runs.</summary>
    internal bool InInterrupt => _current == _interruptContext;

    /// <summary>Why the running context may not wait; 0: it may.</summary>
    internal uint WaitError
    {
        get
        {
            if (InInterrupt)
            {
                return CompatKernelError.IllegalContext;
            }

            return _interruptsSuspended || _dispatchSuspendedBy != null ? CompatKernelError.CannotWait : CompatKernelError.Ok;
        }
    }

    internal void SuspendInterrupts(bool suspended)
    {
        _interruptsSuspended = suspended;
    }

    /// <summary>The running thread keeps the core, or gives it away again; whether it was free for the others.</summary>
    internal bool SuspendDispatch(bool suspended)
    {
        bool wasFree = _dispatchSuspendedBy == null;
        _dispatchSuspendedBy = suspended ? _current : null;
        return wasFree;
    }

    /// <summary>The sub-interrupt of two numbers; null when nothing was ever done with it.</summary>
    internal CompatSubInterrupt? FindSubInterrupt(uint interrupt, uint number)
    {
        return _subInterrupts.GetValueOrDefault((interrupt, number));
    }

    internal CompatSubInterrupt GetSubInterrupt(uint interrupt, uint number)
    {
        CompatSubInterrupt? found = FindSubInterrupt(interrupt, number);
        if (found == null)
        {
            found = new CompatSubInterrupt(interrupt, number);
            lock (_tablesLock)
            {
                _subInterrupts[(interrupt, number)] = found;
            }
        }

        return found;
    }

    internal void ReleaseSubInterrupt(CompatSubInterrupt released)
    {
        Forget(released);
        lock (_tablesLock)
        {
            _subInterrupts.Remove((released.Interrupt, released.Number));
        }
    }

    internal void Queue(CompatInterruptHandler handler)
    {
        lock (_tablesLock)
        {
            _pendingInterrupts.Add(handler);
        }
    }

    /// <summary>A handler still to run does not run any more.</summary>
    internal void Forget(CompatInterruptHandler forgotten)
    {
        lock (_tablesLock)
        {
            _pendingInterrupts.RemoveAll(pending => pending == forgotten);
        }
    }

    /// <summary>The hardware, the timers and the waits catch up with the kernel's time.</summary>
    internal void CatchUp()
    {
        _hardware.Advance(TimeUs * 1000);
        PspInterruptController interrupts = _hardware.Interrupts;
        if ((interrupts.Pending & VblankBit) != 0)
        {
            interrupts.Write32(0, VblankBit);
            VblankStarted();
        }

        CheckPadCycle();
        CheckSoundClock();
        QueueDueTimers();
        WakeDueThreads();
        while (TakeHostEvents())
        {
        }
    }

    /// <summary>The running thread waits until <paramref name="vblanks"/> more vertical blanks started.</summary>
    internal uint WaitForVblank(uint vblanks, bool callbacks)
    {
        _current!.Wait.VblankTarget = Vblanks + vblanks;
        Wait(CompatWaitKind.Vblank, 0, null, callbacks);
        return CompatKernelError.Ok;
    }

    private static bool WantsVblank(CompatSubInterrupt handler)
    {
        return handler is { Interrupt: PspInterrupt.Vblank, Enabled: true } && handler.Entry != 0;
    }

    private static bool WaitsForTheHardware(CompatThread thread)
    {
        return thread.Wait.Kind is CompatWaitKind.Vblank or CompatWaitKind.Controller;
    }

    private static long MicrosecondsUp(long nanoseconds)
    {
        return (nanoseconds / 1000) + (nanoseconds % 1000 != 0 ? 1 : 0);
    }

    private static uint InterruptReturned(CompatKernel kernel)
    {
        if (!kernel.InInterrupt)
        {
            return CompatKernelError.IllegalContext;
        }

        CompatInterruptHandler returned = kernel._runningInterrupt!;
        kernel._interruptContext.Status = CompatThreadStatus.Dormant;
        kernel._runningInterrupt = null;

        // what was interrupted has its own interrupt state back, and it took this one
        kernel._interruptsSuspended = false;
        returned.Returned(kernel, kernel._core.Gpr[2]);
        return CompatKernelError.Ok;
    }

    private void VblankStarted()
    {
        _lastVblankUs = TimeUs;
        ApplyFrameBuffer();
        _padSampleDue |= PadCycleUs == 0;
        foreach (CompatSubInterrupt handler in _subInterrupts.Values)
        {
            if (WantsVblank(handler) && !_pendingInterrupts.Contains(handler))
            {
                Queue(handler);
            }
        }

        foreach (CompatThread thread in _threads.Values)
        {
            if (thread.Status == CompatThreadStatus.Waiting && thread.Wait.Kind == CompatWaitKind.Vblank && thread.Wait.VblankTarget <= Vblanks)
            {
                Wake(thread, CompatKernelError.Ok);
            }
        }
    }

    /// <summary>The next moment at which a title whose threads all wait can go on; null: never by itself.</summary>
    private long? NextWakeUs()
    {
        long next = Math.Min(Math.Min(NextToWake()?.Wait.WakeTimeUs ?? long.MaxValue, NextTimerUs()), Math.Min(_graphicsDueUs ?? long.MaxValue, NextSoundUs));
        if (next != long.MaxValue || PictureWaits || _threads.Values.Any(WaitsForTheHardware) || _subInterrupts.Values.Any(WantsVblank))
        {
            // no vertical blank or pad sample is jumped over
            next = Math.Min(Math.Min(next, _nextPadSampleUs), MicrosecondsUp(_hardware.Display!.NextEventNs));
        }

        if (HaltsWhenWaiting && _hostState == CompatHostState.Ready)
        {
            next = Math.Min(next, TimeUs + HandshakePollUs);
        }

        return next == long.MaxValue ? null : next;
    }

    /// <summary>The next handler gets the core before any thread, unless one runs or the title holds interrupts back. The
    /// pad is sampled after the last one.</summary>
    private void TakeInterrupt()
    {
        if (_runningInterrupt != null || _interruptsSuspended)
        {
            return;
        }

        TakeGraphicsStops();
        if (_pendingInterrupts.Count == 0)
        {
            SamplePad();
            return;
        }

        CompatInterruptHandler taken = _pendingInterrupts[0];
        lock (_tablesLock)
        {
            _pendingInterrupts.RemoveAt(0);
            _runningInterrupt = taken;
        }

        _interruptContext.ResetContext(InterruptStackTop, 0, InterruptReturnAddress);
        _interruptContext.Pc = taken.Entry;
        _interruptContext.Gpr[28] = FindModuleAt(taken.Entry)?.GlobalPointer ?? 0;
        taken.SetArguments(this, _interruptContext);
        _interruptContext.Status = CompatThreadStatus.Ready;
    }

    /// <summary>The F8's lines: the handlers, the ones that wait for their turn and the last vertical blank.</summary>
    private void AddInterruptLines(List<string> lines)
    {
        CultureInfo invariant = CultureInfo.InvariantCulture;
        lock (_tablesLock)
        {
            string pending = _pendingInterrupts.Count == 0 ? "none" : string.Join(", ", _pendingInterrupts.Select(handler => handler.Description));
            lines.Add(string.Create(invariant, $"compat kernel: interrupts {(_interruptsSuspended ? "suspended" : "enabled")}, running {_runningInterrupt?.Description ?? "none"}, pending {pending}"));
            lines.Add(_lastVblankUs < 0 ? "compat kernel: last vblank: none" : string.Create(invariant, $"compat kernel: last vblank: number {Vblanks}, at {_lastVblankUs} us of {TimeUs} us"));
            foreach (CompatSubInterrupt handler in _subInterrupts.Values)
            {
                lines.Add(string.Create(invariant, $"compat kernel: {handler.Description}: handler 0x{handler.Entry:X8}, {(handler.Enabled ? "enabled" : "disabled")}, calls {handler.Calls}"));
            }

            foreach (CompatTimer timer in _timers.Values)
            {
                lines.Add(string.Create(invariant, $"compat kernel: {timer.Description}: handler 0x{timer.Entry:X8}, due {(timer.DueUs is { } due ? due + " us" : "never")}"));
            }
        }
    }
}
