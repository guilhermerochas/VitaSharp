using System.Globalization;
using VitaSharp.Core.Compat.Allegrex;
using VitaSharp.Core.Compat.Psp;

namespace VitaSharp.Core.Compat.Kernel;

/// <summary>What the compat kernel is doing.</summary>
public enum CompatKernelState
{
    /// <summary>No module runs.</summary>
    Stopped,
    Running,

    /// <summary>No thread can run again by itself: all ended, or all wait for an event nothing will send.</summary>
    Idle,

    /// <summary>The title asked to exit.</summary>
    Exited,

    /// <summary>The title's code raised an exception (<see cref="CompatKernel.Failure"/>).</summary>
    Failed,
}

/// <summary>
/// The compat core's kernel in C# (docs/notes/psp-compat.md "Reimplemented kernel"): the titles' modules run on the
/// Allegrex and every system call comes here through the core's trap handler, to the handler of its library and NID.
/// No kernel code runs on the Allegrex and no firmware is used. Time is the core's: executed instructions at the core's
/// clock plus the time skipped while every thread waited, so a run never depends on the host's clock.
/// Not thread-safe: the core's thread runs it; only <see cref="DiagnosticLines"/> may be called from another.
/// </summary>
public sealed partial class CompatKernel
{
    /// <summary>The kernel's own memory (PSP 0x88000000): where an exception of the title's code arrives.</summary>
    private const uint ExceptionVector = 0x88000000;

    /// <summary>The bottom of the user partition is the console's usersystemlib.</summary>
    private const uint UserSystemLibrarySize = 0x4000;

    /// <summary>Status while a title runs: the FPU and the VFPU usable, no boot vectors; the interrupt line ends a halt
    /// without an exception (the kernel takes the interrupts itself).</summary>
    private const uint RunningStatus = 0x60000400;

    private const uint BreakInstruction = 0x0000000D;

    private const string ThreadReturnName = "threadReturn";
    private const string CallbackReturnName = "callbackReturn";
    private const string InterruptReturnName = "interruptReturn";
    private const string FileThreadName = "fileThread";

    private readonly AllegrexCore _core;
    private readonly int _clockMhz;
    private readonly CompatLinker _linker;
    private readonly CompatModuleLoader _loader;
    private uint _threadReturnCode;
    private uint _callbackReturnCode;
    private uint _interruptReturnCode;
    private uint _fileThreadCode;
    private readonly Dictionary<int, uint> _memoryBlocks = [];
    private int _lastUid;
    private long _skippedUs;
    private bool _booted;

    /// <summary>A halt of the title's code ends with the core's next run.</summary>
    private bool _wakingCore;

    /// <param name="core">The Allegrex; the kernel takes its trap handler.</param>
    /// <param name="clockMhz">The core's clock.</param>
    /// <param name="hardware">The PSP-side hardware (the standard set); null: the kernel has its own.</param>
    public CompatKernel(AllegrexCore core, int clockMhz, PspHardware? hardware = null)
    {
        ArgumentNullException.ThrowIfNull(core);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(clockMhz);
        _core = core;
        _clockMhz = clockMhz;
        _hardware = hardware ?? PspHardware.CreateStandard(core.Bus);
        Memory = new CompatKernelMemory(core);
        UserPartition = new CompatMemoryPartition(CompatKernelMemory.UserStart, CompatKernelMemory.UserEnd - CompatKernelMemory.UserStart);
        UserPartition.TryAllocateAt(CompatKernelMemory.UserStart, UserSystemLibrarySize);
        _linker = new CompatLinker(Memory);
        _loader = new CompatModuleLoader(Memory, UserPartition, _linker);
        _threadReturnCode = _linker.AddHandler("", ThreadReturnName, ThreadReturned);
        _callbackReturnCode = _linker.AddHandler("", CallbackReturnName, CallbackReturned);
        _interruptReturnCode = _linker.AddHandler("", InterruptReturnName, InterruptReturned);
        _fileThreadCode = _linker.AddHandler("", FileThreadName, RunFileThread);
        ThreadLibrary.Register(_linker);
        MemoryLibrary.Register(_linker);
        ModuleLibrary.Register(_linker);
        SemaphoreLibrary.Register(_linker);
        EventFlagLibrary.Register(_linker);
        MutexLibrary.Register(_linker);
        MessageBoxLibrary.Register(_linker);
        MessagePipeLibrary.Register(_linker);
        FixedPoolLibrary.Register(_linker);
        VariablePoolLibrary.Register(_linker);
        CallbackLibrary.Register(_linker);
        InterruptLibrary.Register(_linker);
        TimeLibrary.Register(_linker);
        DisplayLibrary.Register(_linker);
        ControllerLibrary.Register(_linker);
        AudioLibrary.Register(_linker);
        if (_hardware.Ge != null)
        {
            GraphicsLibrary.Register(_linker);
        }

        FileLibrary.Register(_linker);
        AsyncFileLibrary.Register(_linker);
        DeviceControlLibrary.Register(_linker);
        SystemLibrary.Register(_linker);
        core.TrapHandler = OnTrap;
    }

    public CompatKernelMemory Memory { get; }

    public CompatMemoryPartition UserPartition { get; }

    public CompatKernelState State { get; private set; }

    /// <summary>The exception that stopped the title; null when none did.</summary>
    public string? Failure { get; private set; }

    /// <summary>Where the title's standard output and error go.</summary>
    public Stream StandardOutput { get; set; } = Stream.Null;

    /// <summary>The kernel's time in microseconds.</summary>
    public long TimeUs => (_core.ExecutedInstructions / _clockMhz) + _skippedUs;

    /// <summary>The functions the modules import that nothing answers.</summary>
    public IReadOnlyList<CompatFunction> UnhandledFunctions => _linker.Unhandled();

    /// <summary>With every thread waiting the core halts and <see cref="Run"/> returns, instead of skipping the time:
    /// the PSP-side hardware's clock says how long.</summary>
    internal bool HaltsWhenWaiting { get; set; }

    /// <summary>Nothing runs until the next event.</summary>
    internal bool Halted => State != CompatKernelState.Running || _current == null || (_core.Halted && !_wakingCore);

    /// <summary>When a halted kernel goes on, in the hardware's time; <see cref="long.MaxValue"/>: not by itself.</summary>
    internal long WakeNs => State == CompatKernelState.Running && _current == null && NextWakeUs() is { } wake ? wake * 1000 : long.MaxValue;

    /// <summary>Runs the title's threads for up to <paramref name="cycles"/> cycles; fewer when nothing can run.</summary>
    public int Run(int cycles)
    {
        if ((HaltsWhenWaiting || _current == null) && State == CompatKernelState.Running)
        {
            GoOnAfterHalt();
        }

        int done = 0;
        while (State == CompatKernelState.Running && _current != null && done < cycles)
        {
            _core.Resume();
            int executed = _core.Run(Math.Min(cycles - done, CyclesToNextEvent()));
            _core.ClearInterrupt(AllegrexCore.InterruptControllerLine);
            _wakingCore = false;

            // a thread's registers can only be taken on an instruction boundary that is not inside a branch
            while (_core.BranchPending && State == CompatKernelState.Running)
            {
                executed += _core.Run(1);
            }

            done += executed;
            if (State != CompatKernelState.Running)
            {
                break;
            }

            bool halted = executed == 0 && _core.Halted;
            if (halted && !HaltsWhenWaiting)
            {
                // the title's own halt: until the next interrupt
                SkipTo(Math.Min(NextWakeUs() ?? long.MaxValue, MicrosecondsUp(_hardware.NextEventNs)));
                WakeCore();
            }

            CatchUp();
            Dispatch();
            if (halted && Halted)
            {
                break;
            }
        }

        return done;
    }

    /// <summary>The F8's lines (compat_core.txt): the kernel in use, its modules and the calls nothing answers.</summary>
    public IReadOnlyList<string> DiagnosticLines()
    {
        CultureInfo invariant = CultureInfo.InvariantCulture;
        IReadOnlyList<CompatFunction> unhandled = UnhandledFunctions;
        CompatModule[] modules = _modules;
        string names = modules.Length == 0 ? "none" : string.Join(", ", modules.Select(module => string.Create(invariant, $"{module.Name} at 0x{module.Address:X8}")));
        List<string> lines =
        [
            string.Create(invariant, $"compat kernel: reimplemented (C#), state {State}, modules {names}, functions with a handler {_linker.HandlerCount}, without {unhandled.Count}{(Failure == null ? "" : ", failure: " + Failure)}"),
        ];
        foreach (CompatFunction function in unhandled)
        {
            lines.Add(string.Create(invariant, $"compat kernel: no handler: {function.Library} NID 0x{function.Nid:X8} (module {function.Importer}), calls {function.Calls}"));
        }

        AddPictureLine(lines);
        AddPadLine(lines);
        AddSoundLines(lines);
        AddModuleLines(lines);
        return lines;
    }

    /// <summary>The argument <paramref name="index"/> (0..7) of the system call being answered: $a0..$a3, $t0..$t3.</summary>
    internal uint Argument(int index)
    {
        return _core.Gpr[4 + index];
    }

    /// <summary>A 64-bit argument: its low half is the argument <paramref name="index"/>.</summary>
    internal ulong WideArgument(int index)
    {
        return Argument(index) | ((ulong)Argument(index + 1) << 32);
    }

    /// <summary>A floating point result goes to $f0; $v0 stays.</summary>
    internal uint FloatResult(float result)
    {
        _core.Fpr[0] = BitConverter.SingleToUInt32Bits(result);
        return _core.Gpr[2];
    }

    /// <summary>A 64-bit result: the high half goes to $v1, the low one is the call's answer.</summary>
    internal uint WideResult(long result)
    {
        _core.Gpr[3] = (uint)(result >> 32);
        return (uint)result;
    }

    /// <summary>The title ended.</summary>
    internal void Exit()
    {
        StopWith(CompatKernelState.Exited);
    }

    /// <summary>Nothing of the title runs any more.</summary>
    internal void Stop()
    {
        if (State == CompatKernelState.Running)
        {
            StopWith(CompatKernelState.Stopped);
        }
    }

    /// <summary>A new kernel object id.</summary>
    internal int NewUid()
    {
        return ++_lastUid;
    }

    /// <summary>Gives a block of the user partition an id.</summary>
    internal int AddMemoryBlock(uint address)
    {
        int uid = NewUid();
        _memoryBlocks[uid] = address;
        return uid;
    }

    /// <summary>The address of a block; null for an id that is not one.</summary>
    internal uint? MemoryBlockAddress(int uid)
    {
        return _memoryBlocks.TryGetValue(uid, out uint address) ? address : null;
    }

    /// <summary>Gives a block's memory back; false for an id that is not one.</summary>
    internal bool RemoveMemoryBlock(int uid)
    {
        return _memoryBlocks.Remove(uid, out uint address) && UserPartition.Free(address);
    }

    private void Boot()
    {
        if (_booted)
        {
            return;
        }

        _booted = true;
        Memory.Write32(ExceptionVector, BreakInstruction);
        Memory.CodeWritten(ExceptionVector, 4);
        Memory.Write32(CallbackReturnAddress, CompatLinker.SyscallInstruction(_callbackReturnCode));
        Memory.Write32(CallbackReturnAddress + 4, InstructionBranchToSelf);
        Memory.Write32(CallbackReturnAddress + 8, 0);
        Memory.Write32(InterruptReturnAddress, CompatLinker.SyscallInstruction(_interruptReturnCode));
        Memory.Write32(InterruptReturnAddress + 4, InstructionBranchToSelf);
        Memory.Write32(InterruptReturnAddress + 8, 0);
        Memory.Write32(FileThreadAddress, CompatLinker.SyscallInstruction(_fileThreadCode));
        Memory.Write32(FileThreadAddress + 4, InstructionBranchBack);
        Memory.Write32(FileThreadAddress + 8, 0);
        Memory.CodeWritten(CallbackReturnAddress, FileThreadAddress + 12 - CallbackReturnAddress);
        _core.Reset(ExceptionVector);
        _core.Status = RunningStatus;
        _core.EBase = ExceptionVector;
    }

    /// <summary>Time passes without the core; what happens meanwhile happens.</summary>
    private void SkipTo(long timeUs)
    {
        _skippedUs += Math.Max(0, timeUs - TimeUs);
        CatchUp();
    }

    /// <summary>The time the core was halted comes from the hardware's clock.</summary>
    private void GoOnAfterHalt()
    {
        long now = _hardware.Clock.Nanoseconds / 1000;
        if (now > TimeUs || TakeHostEvents())
        {
            SkipTo(now);
            WakeCore();
        }

        Dispatch();
    }

    /// <summary>Ends a halt of the title's code, as any interrupt does.</summary>
    private void WakeCore()
    {
        if (_core.Halted)
        {
            _core.RaiseInterrupt(AllegrexCore.InterruptControllerLine);
            _wakingCore = true;
        }
    }

    private void StopWith(CompatKernelState state)
    {
        State = state;
        _core.Stop();
    }

    private bool OnTrap(AllegrexCore core, AllegrexTrapKind kind, uint code, uint instructionAddress)
    {
        if (kind == AllegrexTrapKind.Break)
        {
            if (instructionAddress != ExceptionVector)
            {
                return false;
            }

            uint exception = (core.Cause & AllegrexCore.CauseExceptionCodeMask) >> 2;
            Failure = string.Create(CultureInfo.InvariantCulture, $"{(AllegrexExceptionCode)exception} at 0x{core.Epc:X8} in thread {_current?.Name}");
            CompatLog.Warn("compat kernel: " + Failure);
            StopWith(CompatKernelState.Failed);
            return true;
        }

        CompatFunction? function = _linker.Find(code);
        if (function == null)
        {
            return false;
        }

        // the result goes to the calling thread before another one may take the core
        _refusedWait = CompatKernelError.Ok;
        uint result = function.Handler != null ? function.Handler(this) : Unhandled(function, instructionAddress);
        core.Gpr[2] = _refusedWait != CompatKernelError.Ok ? _refusedWait : result;
        if (State == CompatKernelState.Running)
        {
            Dispatch();
        }

        return true;
    }

    /// <summary>A call nothing answers: the console's error for a library that is not there, and one log line.</summary>
    private uint Unhandled(CompatFunction function, uint instructionAddress)
    {
        if (function.CountCall() == 1)
        {
            string? module = FindModuleAt(instructionAddress)?.Name ?? function.Importer;
            CompatLog.Warn(string.Create(CultureInfo.InvariantCulture, $"compat kernel: no handler: module {module} called {function.Library} NID 0x{function.Nid:X8}"));
        }

        return CompatKernelError.LibraryNotYetLinked;
    }
}
