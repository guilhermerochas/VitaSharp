using System.Globalization;

namespace VitaSharp.Core.Compat.Kernel;

/// <summary>What a thread that runs a module's start or stop function does for the thread that asked.</summary>
internal enum CompatModuleCallKind
{
    Start,
    Stop,

    /// <summary>The module stops itself: after it, the module is gone and so is the thread that asked.</summary>
    StopAndUnload,
}

/// <summary>A start or stop function that runs, on its own thread, for <paramref name="Caller"/>.</summary>
/// <param name="StatusAddress">Where its result goes; 0: nowhere.</param>
/// <param name="ExitStatus">What the caller ends with (<see cref="CompatModuleCallKind.StopAndUnload"/>).</param>
internal sealed record CompatModuleCall(CompatModuleCallKind Kind, CompatModule Module, CompatThread Caller, uint StatusAddress, uint ExitStatus)
{
    public static CompatModuleCall? Transfer(CompatStateStream stream, CompatModuleCall? call)
    {
        return stream.Object(
            call,
            kept => new CompatModuleCall(
                stream.Value(kept?.Kind ?? default),
                CompatModule.Transfer(stream, kept?.Module)!,
                CompatThread.Transfer(stream, kept?.Caller)!,
                stream.Value(kept?.StatusAddress ?? 0),
                stream.Value(kept?.ExitStatus ?? 0)));
    }
}

/// <summary>The compat kernel's modules: load, start, stop and unload. A module's start and stop functions run on a thread
/// of their own while the caller waits; their result decides what becomes of the module.</summary>
public sealed partial class CompatKernel
{
    private CompatModule[] _modules = [];

    /// <summary>The loaded modules, oldest first.</summary>
    public IReadOnlyList<CompatModule> Modules => _modules;

    /// <summary>The variables the modules use that no loaded module exports.</summary>
    public IReadOnlyList<CompatVariableImport> UnlinkedVariables => _linker.UnlinkedVariables();

    /// <summary>Loads an unencrypted program file (EBOOT.PBP, PRX or ELF): the module's id, or the console's error. A
    /// relocatable module goes to the low or the high end of the free memory.</summary>
    public uint LoadModule(ReadOnlySpan<byte> file, bool high = false)
    {
        Boot();
        int uid = NewUid();
        uint result = _loader.Load(file, uid, high, out CompatModule? module);
        if (module == null)
        {
            return result;
        }

        _modules = [.. _modules, module];
        return (uint)uid;
    }

    /// <summary>Starts the title's program on its own thread, with <paramref name="arguments"/> (the console gives the
    /// module's path) on its stack; the thread's id, or the error.</summary>
    public uint StartModule(uint uid, ReadOnlySpan<byte> arguments)
    {
        uint thread = StartRootThread(uid, arguments);
        Dispatch();
        return thread;
    }

    private uint StartRootThread(uint uid, ReadOnlySpan<byte> arguments)
    {
        if (State is CompatKernelState.Exited or CompatKernelState.Failed)
        {
            // the title is over: the next one gets its own kernel
            return CompatKernelError.Error;
        }

        CompatModule? module = FindModule((int)uid);
        if (module == null)
        {
            return CompatKernelError.UnknownModule;
        }

        uint thread = CreateModuleThread("root", module.Entry, module.StartThread);
        if (CompatKernelError.IsError(thread))
        {
            return thread;
        }

        module.Status = CompatModuleStatus.Started;
        State = CompatKernelState.Running;
        Start(_threads[(int)thread], arguments);
        return thread;
    }

    /// <summary>The module of an id; null when there is none.</summary>
    internal CompatModule? FindModule(int uid)
    {
        return Array.Find(_modules, module => module.Uid == uid);
    }

    /// <summary>The module an address is in; null when it is in none.</summary>
    internal CompatModule? FindModuleAt(uint address)
    {
        return Array.Find(_modules, module => module.Contains(address));
    }

    /// <summary>The module that made the system call being answered: the one it returns to.</summary>
    internal CompatModule? CallingModule()
    {
        return FindModuleAt(_core.Gpr[31]);
    }

    /// <summary>Runs a module's start or stop function on a new thread; the calling thread waits for it. Returns what the
    /// call answers when the function cannot run.</summary>
    internal uint CallModule(CompatModuleCallKind kind, CompatModule module, CompatThreadParameters parameters, ReadOnlySpan<byte> arguments, uint statusAddress, uint exitStatus = 0)
    {
        uint uid = CreateModuleThread(module.Name, kind == CompatModuleCallKind.Start ? module.Entry : module.StopEntry, parameters);
        if (CompatKernelError.IsError(uid))
        {
            return uid;
        }

        CompatThread thread = _threads[(int)uid];
        thread.ModuleCall = new CompatModuleCall(kind, module, _current!, statusAddress, exitStatus);
        module.Status = kind == CompatModuleCallKind.Start ? CompatModuleStatus.Starting : CompatModuleStatus.Stopping;
        Start(thread, arguments);
        Wait(CompatWaitKind.Module, module.Uid, null);
        return CompatKernelError.Ok;
    }

    /// <summary>Forgets a module and gives its memory back.</summary>
    internal void UnloadModule(CompatModule module)
    {
        _linker.RemoveModule(module.Uid);
        _modules = Array.FindAll(_modules, loaded => loaded != module);
        UserPartition.Free(module.Address / CompatMemoryPartition.Granularity * CompatMemoryPartition.Granularity);
    }

    private uint CreateModuleThread(string name, uint entry, CompatThreadParameters parameters)
    {
        return CreateThread(
            name,
            entry,
            parameters.Priority != 0 ? parameters.Priority : RootThreadPriority,
            parameters.StackSize != 0 ? parameters.StackSize : RootThreadStackSize,
            parameters.Attributes);
    }

    /// <summary>A start or stop function ended with <paramref name="status"/>. A start that is not 0 takes the module
    /// away again (1, "no need to stay", is no error for the caller); a stop that is not 0 leaves it started.</summary>
    private void EndModuleCall(CompatModuleCall call, uint status)
    {
        CompatModule module = call.Module;
        uint result = CompatKernelError.Ok;
        bool unload = false;
        switch (call.Kind)
        {
            case CompatModuleCallKind.Start:
                module.Status = CompatModuleStatus.Started;
                unload = status != 0;
                result = status switch
                {
                    0 => (uint)module.Uid,
                    1 => CompatKernelError.Ok,
                    _ => status,
                };
                break;
            case CompatModuleCallKind.Stop when status == 0:
                module.Status = CompatModuleStatus.Stopped;
                break;
            case CompatModuleCallKind.StopAndUnload when status == 0:
                unload = true;
                break;
            default:
                module.Status = CompatModuleStatus.Started;
                uint refused = call.Kind == CompatModuleCallKind.Stop ? status : CompatKernelError.NotRemovable;
                result = status == 1 ? CompatKernelError.CannotStop : refused;
                break;
        }

        if (unload)
        {
            UnloadModule(module);
        }

        if (call.Caller.Status != CompatThreadStatus.Waiting || call.Caller.Wait.Kind != CompatWaitKind.Module || call.Caller.Wait.Uid != module.Uid)
        {
            return;
        }

        if (call.StatusAddress != 0)
        {
            Memory.Write32(call.StatusAddress, status);
        }

        if (call.Kind == CompatModuleCallKind.StopAndUnload && unload)
        {
            EndThread(call.Caller, call.ExitStatus);
            DeleteThread(call.Caller);
        }
        else
        {
            Wake(call.Caller, result);
        }
    }

    /// <summary>The F8's lines about the files the title's code came from, and what an idle title waits for.</summary>
    private void AddModuleLines(List<string> lines)
    {
        CultureInfo invariant = CultureInfo.InvariantCulture;
        foreach (CompatModule module in _modules)
        {
            lines.Add(string.Create(invariant, $"compat kernel: module {module.Name}: file {module.File}, {module.Status}, 0x{module.Size:X} bytes, relocations {module.RelocationCount}, start 0x{module.Entry:X8}, stop 0x{module.StopEntry:X8}"));
        }

        AddHostLines(lines);
        AddObjectLines(lines);
        AddInterruptLines(lines);
        AddGraphicsLines(lines);
        if (_idleThreads != null)
        {
            lines.Add("compat kernel: idle threads: " + _idleThreads);
        }

        if (_loader.LastRefused != null)
        {
            lines.Add("compat kernel: last file refused: " + _loader.LastRefused);
        }

        foreach (CompatVariableImport variable in UnlinkedVariables)
        {
            lines.Add(string.Create(invariant, $"compat kernel: no exporter: variable {variable.Library} NID 0x{variable.Nid:X8} (module {variable.Module}), places {variable.References.Count}"));
        }
    }
}
