using System.Globalization;
using VitaSharp.Core.Compat.Allegrex;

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

    /// <summary>Status while a title runs: the FPU and the VFPU usable, no boot vectors.</summary>
    private const uint RunningStatus = 0x60000000;

    private const uint BreakInstruction = 0x0000000D;

    private readonly AllegrexCore _core;
    private readonly int _clockMhz;
    private readonly CompatLinker _linker;
    private readonly CompatModuleLoader _loader;
    private readonly uint _threadReturnCode;
    private readonly Dictionary<int, uint> _memoryBlocks = [];
    private CompatModule[] _modules = [];
    private int _lastUid;
    private long _skippedUs;
    private bool _booted;

    /// <param name="core">The Allegrex; the kernel takes its trap handler.</param>
    /// <param name="clockMhz">The core's clock.</param>
    public CompatKernel(AllegrexCore core, int clockMhz)
    {
        ArgumentNullException.ThrowIfNull(core);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(clockMhz);
        _core = core;
        _clockMhz = clockMhz;
        Memory = new CompatKernelMemory(core);
        UserPartition = new CompatMemoryPartition(CompatKernelMemory.UserStart, CompatKernelMemory.UserEnd - CompatKernelMemory.UserStart);
        UserPartition.TryAllocateAt(CompatKernelMemory.UserStart, UserSystemLibrarySize);
        _linker = new CompatLinker(Memory);
        _loader = new CompatModuleLoader(Memory, UserPartition, _linker);
        _threadReturnCode = _linker.AddHandler("", "threadReturn", ThreadReturned);
        ThreadLibrary.Register(_linker);
        MemoryLibrary.Register(_linker);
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

    /// <summary>The loaded modules, oldest first.</summary>
    public IReadOnlyList<CompatModule> Modules => _modules;

    /// <summary>The kernel's time in microseconds.</summary>
    public long TimeUs => (_core.ExecutedInstructions / _clockMhz) + _skippedUs;

    /// <summary>The functions the modules import that nothing answers.</summary>
    public IReadOnlyList<CompatFunction> UnhandledFunctions => _linker.Unhandled();

    /// <summary>Loads an unencrypted module (ELF or PRX): its id, or the console's error.</summary>
    public uint LoadModule(ReadOnlySpan<byte> file)
    {
        Boot();
        int uid = NewUid();
        uint result = _loader.Load(file, uid, out CompatModule? module);
        if (module == null)
        {
            return result;
        }

        _modules = [.. _modules, module];
        return (uint)uid;
    }

    /// <summary>Starts a loaded module on its own thread, with <paramref name="arguments"/> (the console gives the
    /// module's path) on its stack; the thread's id, or the error.</summary>
    public uint StartModule(uint uid, ReadOnlySpan<byte> arguments)
    {
        if (State is CompatKernelState.Exited or CompatKernelState.Failed)
        {
            // the title is over: the next one gets its own kernel
            return CompatKernelError.Error;
        }

        CompatModule? module = Array.Find(_modules, candidate => candidate.Uid == (int)uid);
        if (module == null)
        {
            return CompatKernelError.UnknownModule;
        }

        uint thread = CreateThread("root", module.Entry, RootThreadPriority, RootThreadStackSize, 0);
        if (CompatKernelError.IsError(thread))
        {
            return thread;
        }

        State = CompatKernelState.Running;
        Start(_threads[(int)thread], arguments);
        Dispatch();
        return thread;
    }

    /// <summary>Runs the title's threads for up to <paramref name="cycles"/> cycles; fewer when nothing can run.</summary>
    public int Run(int cycles)
    {
        int done = 0;
        while (State == CompatKernelState.Running && done < cycles)
        {
            _core.Resume();
            int executed = _core.Run(Math.Min(cycles - done, CyclesToNextWake()));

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

            WakeDueThreads();
            Dispatch();
            if (executed == 0)
            {
                // the title's own halt: nothing wakes the core yet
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

        return lines;
    }

    /// <summary>The argument <paramref name="index"/> (0..7) of the system call being answered: $a0..$a3, $t0..$t3.</summary>
    internal uint Argument(int index)
    {
        return _core.Gpr[4 + index];
    }

    /// <summary>The title ended.</summary>
    internal void Exit()
    {
        StopWith(CompatKernelState.Exited);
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
        _core.Reset(ExceptionVector);
        _core.Status = RunningStatus;
        _core.EBase = ExceptionVector;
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
        core.Gpr[2] = function.Handler != null ? function.Handler(this) : Unhandled(function, instructionAddress);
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
            string? module = Array.Find(_modules, candidate => candidate.Contains(instructionAddress))?.Name ?? function.Importer;
            CompatLog.Warn(string.Create(CultureInfo.InvariantCulture, $"compat kernel: no handler: module {module} called {function.Library} NID 0x{function.Nid:X8}"));
        }

        return CompatKernelError.LibraryNotYetLinked;
    }
}
