using System.Globalization;

namespace VitaSharp.Core.Compat.Kernel;

/// <summary>
/// The compat kernel's threads: one core, the ready thread of the best (lowest) priority runs until it waits, ends or a
/// better one becomes ready; threads of one priority take turns only when they give the core away (no time slices).
/// </summary>
public sealed partial class CompatKernel
{
    /// <summary>The priorities a title may give its threads.</summary>
    private const int BestUserPriority = 0x08;
    private const int WorstUserPriority = 0x77;

    private const int RootThreadPriority = 0x20;
    private const uint RootThreadStackSize = 0x40000;
    private const uint SmallestStack = 0x200;

    /// <summary>The kernel's area at the top of a stack ($k0), and what it leaves under the arguments.</summary>
    private const uint StackKernelArea = 0x100;
    private const uint StackReturnArea = 0x40;

    private const uint InstructionBranchToSelf = 0x1000FFFF;


    /// <summary>By age: an event wakes the oldest first, after a loaded save state too.</summary>
    private readonly OrderedDictionary<int, CompatThread> _threads = [];
    private CompatThread? _current;
    private long _lastReadyOrder;
    private long _firstReadyOrder;
    private long _lastWaitOrder;

    /// <summary>What each thread waited for when the kernel had none left to run (the F8 reads it from another thread).</summary>
    private string? _idleThreads;

    /// <summary>The thread on the core.</summary>
    internal CompatThread? Current => _current;

    /// <summary>The thread of an id; null when there is none.</summary>
    internal CompatThread? FindThread(int uid)
    {
        return _threads.GetValueOrDefault(uid);
    }

    /// <summary>Creates a dormant thread; its id, or the error.</summary>
    internal uint CreateThread(string name, uint entry, int priority, uint stackSize, uint attributes)
    {
        if (stackSize < SmallestStack)
        {
            return CompatKernelError.IllegalStackSize;
        }

        if (priority is < BestUserPriority or > WorstUserPriority)
        {
            return CompatKernelError.IllegalPriority;
        }

        if (!CompatKernelMemory.IsUser(entry, 4))
        {
            return CompatKernelError.IllegalAddress;
        }

        if (!UserPartition.TryAllocate(stackSize, high: true, CompatMemoryPartition.Granularity, out uint stack))
        {
            return CompatKernelError.NoMemory;
        }

        uint wholeStack = (stackSize + CompatMemoryPartition.Granularity - 1) / CompatMemoryPartition.Granularity * CompatMemoryPartition.Granularity;
        int uid = NewUid();

        // $gp is the one of the module the thread starts in
        uint globalPointer = FindModuleAt(entry)?.GlobalPointer ?? _core.Gpr[28];
        CompatThread thread = new(uid, name, entry, priority, stack, wholeStack, attributes, globalPointer);
        lock (_tablesLock)
        {
            _threads[uid] = thread;
        }

        // a thread that is made ends this (pspautotests threads/scheduling/dispatch)
        _dispatchSuspendedBy = null;
        return (uint)uid;
    }

    /// <summary>Makes a dormant thread ready at its entry point, the arguments copied onto its stack ($a0 their size,
    /// $a1 where they are).</summary>
    internal void Start(CompatThread thread, ReadOnlySpan<byte> arguments)
    {
        if ((thread.Attributes & CompatThread.AttributeNoFillStack) == 0)
        {
            Memory.Fill(thread.StackAddress, 0xFF, thread.StackSize);
        }

        uint kernelArea = thread.StackAddress + thread.StackSize - StackKernelArea;
        Memory.Fill(kernelArea, 0, StackKernelArea);
        Memory.Write32(kernelArea + 0xC0, (uint)thread.Uid);
        Memory.Write32(kernelArea + 0xC8, thread.StackAddress);
        Memory.Write32(kernelArea + 0xF8, 0xFFFFFFFF);
        Memory.Write32(kernelArea + 0xFC, 0xFFFFFFFF);
        Memory.Write32(thread.StackAddress, (uint)thread.Uid);

        uint argumentAddress = kernelArea - (((uint)arguments.Length + 15) & ~15u);
        Memory.Write(argumentAddress, arguments);

        // the thread's function returns into this system call, as on the console
        uint stackPointer = argumentAddress - StackReturnArea;
        Memory.Write32(stackPointer, CompatLinker.SyscallInstruction(_threadReturnCode));
        Memory.Write32(stackPointer + 4, InstructionBranchToSelf);
        Memory.Write32(stackPointer + 8, 0);
        Memory.CodeWritten(thread.StackAddress, thread.StackSize);

        thread.ResetContext(stackPointer, kernelArea, stackPointer);
        if (arguments.Length != 0)
        {
            thread.Gpr[4] = (uint)arguments.Length;
            thread.Gpr[5] = argumentAddress;
        }

        thread.ExitStatus = CompatKernelError.NotDormant;
        thread.WakeupCount = 0;
        MakeReady(thread);

        // one that starts too, unless it would take the core at once (PPSSPP's notes on sceKernelStartThread)
        if (_current?.Priority <= thread.Priority)
        {
            _dispatchSuspendedBy = null;
        }
    }

    /// <summary>The running thread waits; the core goes to another once its system call's result is set. With a timeout
    /// the wait ends by itself; the time left goes to <paramref name="timeoutAddress"/> (when not 0) as it ends. With
    /// <paramref name="callbacks"/> its notified callbacks run meanwhile.</summary>
    internal void Wait(CompatWaitKind kind, int uid, long? microseconds, bool callbacks = false, uint timeoutAddress = 0)
    {
        CompatThread thread = _current!;
        _refusedWait = WaitError;
        if (_refusedWait != CompatKernelError.Ok)
        {
            return;
        }

        thread.Status = CompatThreadStatus.Waiting;
        thread.Wait.Kind = kind;
        thread.Wait.Uid = uid;
        thread.Wait.Order = ++_lastWaitOrder;
        thread.Wait.WakeTimeUs = TimeUs + microseconds;
        thread.Wait.TimeoutAddress = timeoutAddress;
        thread.Wait.RunsCallbacks = callbacks;
        if (microseconds != null)
        {
            // the core's run was cut for the wake-ups known before this one
            _core.Stop();
        }
    }

    /// <summary>Ends a wait, with <paramref name="result"/> as what the waiting call returned.</summary>
    internal void Wake(CompatThread thread, uint result)
    {
        thread.Gpr[2] = result;
        if (thread.Wait.TimeoutAddress != 0)
        {
            Memory.Write32(thread.Wait.TimeoutAddress, (uint)Math.Max(0, (thread.Wait.WakeTimeUs ?? 0) - TimeUs));
            thread.Wait.TimeoutAddress = 0;
        }

        MakeReady(thread);
    }

    /// <summary>The running thread ends with a status (a negative one counts as the console's "illegal argument"):
    /// dormant, and whoever waits for its end goes on.</summary>
    internal void EndCurrentThread(uint status)
    {
        if (InInterrupt)
        {
            _refusedWait = CompatKernelError.IllegalContext;
            return;
        }

        EndThread(_current!, status);
    }

    /// <summary>Ends a thread; one that ran a module's start or stop function goes away, and its module with it or not.</summary>
    private void EndThread(CompatThread ended, uint status)
    {
        uint exitStatus = CompatKernelError.IsError(status) ? CompatKernelError.IllegalArgument : status;
        ended.Status = CompatThreadStatus.Dormant;
        ended.Wait = new CompatWait();
        ended.Frames.Clear();
        ended.ExitStatus = exitStatus;
        foreach (CompatWaitObject kernelObject in _objects.Values)
        {
            kernelObject.ThreadEnded(this, ended);
        }

        foreach (CompatThread thread in _threads.Values)
        {
            if (thread.Status == CompatThreadStatus.Waiting && thread.Wait.Kind == CompatWaitKind.ThreadEnd && thread.Wait.Uid == ended.Uid)
            {
                Wake(thread, exitStatus);
            }
        }

        if (ended.ModuleCall is { } call)
        {
            ended.ModuleCall = null;
            DeleteThread(ended);
            EndModuleCall(call, exitStatus);
        }
    }

    /// <summary>Forgets a dormant thread and gives its stack back.</summary>
    internal void DeleteThread(CompatThread thread)
    {
        bool known;
        lock (_tablesLock)
        {
            known = _threads.Remove(thread.Uid);
        }

        if (known)
        {
            Array.ForEach(thread.Callbacks, DeleteCallback);
            UserPartition.Free(thread.StackAddress);
        }
    }

    /// <summary>The function of a thread returned: its result is the exit status.</summary>
    private static uint ThreadReturned(CompatKernel kernel)
    {
        kernel.EndCurrentThread(kernel._core.Gpr[2]);
        return 0;
    }

    /// <summary>The most a start or stop function's arguments take of its stack.</summary>
    internal static uint LargestModuleArguments(CompatThreadParameters parameters)
    {
        return (parameters.StackSize != 0 ? parameters.StackSize : RootThreadStackSize) / 2;
    }

    private void MakeReady(CompatThread thread)
    {
        thread.Status = CompatThreadStatus.Ready;
        thread.Wait.Kind = CompatWaitKind.None;
        thread.Wait.WakeTimeUs = null;
        thread.ReadyOrder = ++_lastReadyOrder;
    }

    private string DescribeWait(CompatThread thread)
    {
        if (thread.Status != CompatThreadStatus.Waiting)
        {
            return $"{thread.Name} {thread.Status}";
        }

        string waited = _objects.TryGetValue(thread.Wait.Uid, out CompatWaitObject? named) ? named.TypeName : thread.Wait.Kind.ToString();
        return string.Create(CultureInfo.InvariantCulture, $"{thread.Name} {waited} {thread.Wait.Uid}");
    }

    /// <summary>The thread that should run next; one whose callback interrupts its wait is behind the ready ones of its
    /// priority.</summary>
    private CompatThread? BestReadyThread()
    {
        if (_interruptContext.Status == CompatThreadStatus.Ready)
        {
            return _interruptContext;
        }

        if (_dispatchSuspendedBy is { Status: CompatThreadStatus.Ready })
        {
            return _dispatchSuspendedBy;
        }

        CompatThread? best = null;
        foreach (CompatThread thread in _threads.Values)
        {
            if ((thread.Status == CompatThreadStatus.Ready || CanRunCallback(thread))
                && (best == null || (thread.Priority, (int)thread.Status, thread.ReadyOrder).CompareTo((best.Priority, (int)best.Status, best.ReadyOrder)) < 0))
            {
                best = thread;
            }
        }

        return best;
    }

    private CompatThread? NextToWake()
    {
        CompatThread? next = null;
        foreach (CompatThread thread in _threads.Values)
        {
            if (thread.Wait.WakeTimeUs is { } time && (next == null || (time, thread.Uid).CompareTo((next.Wait.WakeTimeUs!.Value, next.Uid)) < 0))
            {
                next = thread;
            }
        }

        return next;
    }

    /// <summary>The cycles the core may run before a wait, a timer or the hardware needs the kernel.</summary>
    private int CyclesToNextEvent()
    {
        long next = Math.Min(NextToWake()?.Wait.WakeTimeUs ?? long.MaxValue, NextTimerUs());
        next = Math.Min(Math.Min(next, _nextPadSampleUs), Math.Min(NextSoundUs, MicrosecondsUp(_hardware.NextEventNs)));
        if (!_interruptsSuspended && _runningInterrupt == null)
        {
            next = Math.Min(next, _graphicsDueUs ?? long.MaxValue);
        }

        long cycles = ((next - _skippedUs) * _clockMhz) - _core.ExecutedInstructions;
        return (int)Math.Clamp(cycles, 1, int.MaxValue);
    }

    /// <summary>Ends the waits whose time came, in time order.</summary>
    private void WakeDueThreads()
    {
        long now = TimeUs;
        while (NextToWake() is { } thread && thread.Wait.WakeTimeUs <= now)
        {
            CompatWaitObject? waited = thread.Wait.Kind == CompatWaitKind.Object ? _objects[thread.Wait.Uid] : null;
            Wake(thread, thread.Wait.Kind == CompatWaitKind.Delay ? CompatKernelError.Ok : CompatKernelError.WaitTimeout);
            waited?.GaveUp(this, thread);
            waited?.QueueMoved(this);
        }
    }

    /// <summary>Gives the core to the interrupt handler or thread that should have it. With every thread waiting, time
    /// jumps to the next event that can end a wait, or the core halts until it; without one the kernel is idle.</summary>
    private void Dispatch()
    {
        if (State != CompatKernelState.Running)
        {
            return;
        }

        CompatThread? running = _current;
        if (running is { Status: not CompatThreadStatus.Running } && running != _interruptContext)
        {
            // a thread that ended while it held the others back does so no more
            _interruptsSuspended = false;
            _dispatchSuspendedBy = null;
        }

        TakeInterrupt();
        CompatThread? next = BestReadyThread();
        if (running is { Status: CompatThreadStatus.Running })
        {
            bool heldBack = _interruptsSuspended || (_dispatchSuspendedBy == running && next != _interruptContext);
            if (next == null || next.Priority >= running.Priority || heldBack)
            {
                return;
            }

            // taken off the core by a better one: first of its priority when the core is free again
            running.SaveContext(_core);
            running.Status = CompatThreadStatus.Ready;
            running.ReadyOrder = --_firstReadyOrder;
        }
        else
        {
            running?.SaveContext(_core);
            if (running != null && next != _interruptContext && CanRunCallback(running))
            {
                next = running;
            }
        }

        _current = null;
        while (next == null)
        {
            if (TakeHostEvents())
            {
                if (State != CompatKernelState.Running)
                {
                    return;
                }

                TakeInterrupt();
                next = BestReadyThread();
                continue;
            }

            long? wake = NextWakeUs();
            if (wake == null && (_hostCalls.Count != 0 || _hostState == CompatHostState.Ready || HostPlaysSound))
            {
                // the answer's doorbell goes on from here
                _core.Stop();
                return;
            }

            if (wake == null)
            {
                _idleThreads = string.Join(", ", _threads.Values.Select(DescribeWait));
                StopWith(CompatKernelState.Idle);
                return;
            }

            if (HaltsWhenWaiting && wake > TimeUs)
            {
                _core.Stop();
                return;
            }

            SkipTo(wake.Value);
            TakeInterrupt();
            next = BestReadyThread();
        }

        if (next.Status == CompatThreadStatus.Waiting)
        {
            StartCallback(next);
        }

        next.Status = CompatThreadStatus.Running;
        next.LoadContext(_core);
        _current = next;
        WakeCore();
    }
}
