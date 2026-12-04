using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace VitaSharp.Core.Compat.Kernel;

/// <summary>A system call's C# handler: reads its arguments from the kernel (<see cref="CompatKernel.Argument"/>) and
/// returns the caller's result register.</summary>
public delegate uint CompatSyscallHandler(CompatKernel kernel);

/// <summary>One function of the kernel's libraries as the modules call it: by library and NID. Without a handler the
/// call is answered with the console's "not yet linked" error.</summary>
public sealed class CompatFunction(string library, uint nid, string? name, CompatSyscallHandler? handler)
{
    private long _calls;

    public string Library => library;

    public uint Nid => nid;

    /// <summary>The function's name when the kernel has it.</summary>
    public string? Name => name;

    public CompatSyscallHandler? Handler => handler;

    /// <summary>The module that first imported it.</summary>
    public string? Importer { get; set; }

    /// <summary>The calls so far.</summary>
    public long Calls => Interlocked.Read(ref _calls);

    /// <summary>The save state's place of the function in the table; its handler is this build's.</summary>
    internal static CompatFunction Transfer(CompatStateStream stream, CompatFunction? function, Func<string, uint, CompatFunction?> find)
    {
        string library = stream.Name(function?.Library);
        uint nid = stream.Value(function?.Nid ?? 0);
        string? name = stream.Text(function?.Name);
        CompatFunction? known = find(library, nid);
        return new CompatFunction(library, nid, known?.Name ?? name, known?.Handler)
        {
            Importer = stream.Text(function?.Importer),
            _calls = stream.Value(function?.Calls ?? 0),
        };
    }

    /// <summary>Counts a call; the number of this one.</summary>
    public long CountCall()
    {
        return Interlocked.Increment(ref _calls);
    }
}

/// <summary>
/// Joins the modules' import stubs to what answers them, by library and NID. A stub is two instructions the module
/// leaves for the kernel: a function another module exports gets a jump to it, everything else <c>jr $ra; syscall
/// code</c>, where the code is the function's place in this table. A stub whose library only comes with a later module
/// is patched when that module loads, and waits again when it unloads. Variables go from module to module the same way: their
/// addresses are put in the user's code and data. The table only grows; the F8 reads it from another thread.
/// </summary>
public sealed class CompatLinker(CompatKernelMemory memory)
{
    /// <summary>The syscall code of the table's first function.</summary>
    public const uint FirstSyscallCode = 0x2000;

    private const uint InstructionJrRa = 0x03E00008;
    private const uint InstructionSyscall = 0x0000000C;
    private const uint InstructionJump = 0x08000000;

    private readonly object _lock = new();
    private readonly List<CompatFunction> _functions = [];
    private readonly Dictionary<(string Library, uint Nid), uint> _codes = [];
    private readonly Dictionary<(string Library, uint Nid), Symbol> _exports = [];
    private readonly Dictionary<(string Library, uint Nid), Symbol> _exportedVariables = [];
    private readonly Dictionary<(string Library, uint Nid), List<Symbol>> _stubs = [];
    private readonly List<CompatVariableImport> _variables = [];

    /// <summary>An address of a module: an export or a stub.</summary>
    private readonly record struct Symbol(int ModuleUid, uint Address);

    /// <summary>The NID of a function name: the first four bytes of its SHA-1.</summary>
    public static uint NidOf(string name)
    {
        return BinaryPrimitives.ReadUInt32LittleEndian(SHA1.HashData(Encoding.ASCII.GetBytes(name)));
    }

    /// <summary>The <c>syscall</c> instruction of a code.</summary>
    public static uint SyscallInstruction(uint code)
    {
        return (code << 6) | InstructionSyscall;
    }

    /// <summary>Adds one of the kernel's own functions; returns its syscall code.</summary>
    public uint AddHandler(string library, string name, CompatSyscallHandler handler)
    {
        return AddHandler(library, NidOf(name), name, handler);
    }

    /// <summary>Adds a function whose NID is not its name's.</summary>
    public uint AddHandler(string library, uint nid, string name, CompatSyscallHandler handler)
    {
        return Add(new CompatFunction(library, nid, name, handler));
    }

    /// <summary>The function of a syscall code; null when no stub was given that code.</summary>
    public CompatFunction? Find(uint code)
    {
        lock (_lock)
        {
            uint index = code - FirstSyscallCode;
            return index < _functions.Count ? _functions[(int)index] : null;
        }
    }

    /// <summary>The functions the modules import that nothing answers, in import order.</summary>
    public IReadOnlyList<CompatFunction> Unhandled()
    {
        lock (_lock)
        {
            return _functions.FindAll(function => function.Handler == null && !_exports.ContainsKey((function.Library, function.Nid)));
        }
    }

    /// <summary>The variables the modules use that no loaded module exports.</summary>
    public IReadOnlyList<CompatVariableImport> UnlinkedVariables()
    {
        lock (_lock)
        {
            return _variables.FindAll(variable => !_exportedVariables.ContainsKey((variable.Library, variable.Nid)));
        }
    }

    /// <summary>How many functions have a handler.</summary>
    public int HandlerCount
    {
        get
        {
            lock (_lock)
            {
                return _functions.Count(function => function.Handler != null);
            }
        }
    }

    /// <summary>Links an import stub of a module.</summary>
    public void LinkImport(int moduleUid, string module, string library, uint nid, uint stub)
    {
        (string, uint) key = (library, nid);
        if (!_codes.TryGetValue(key, out uint code))
        {
            code = Add(new CompatFunction(library, nid, null, null));
        }

        // the kernel's own functions cannot be replaced by a module's
        CompatFunction function = Find(code)!;
        function.Importer ??= module;
        if (function.Handler == null)
        {
            if (!_stubs.TryGetValue(key, out List<Symbol>? stubs))
            {
                stubs = [];
                _stubs[key] = stubs;
            }

            stubs.Add(new Symbol(moduleUid, stub));
            if (_exports.TryGetValue(key, out Symbol target))
            {
                WriteJump(stub, target.Address);
                return;
            }
        }

        WriteStub(stub, InstructionJrRa, SyscallInstruction(code));
    }

    /// <summary>A module exports a function: the stubs that waited for it now jump there. The first module to export a
    /// function keeps it.</summary>
    public void AddExport(int moduleUid, string library, uint nid, uint address)
    {
        (string, uint) key = (library, nid);
        lock (_lock)
        {
            if (!_exports.TryAdd(key, new Symbol(moduleUid, address)))
            {
                return;
            }
        }

        foreach (Symbol stub in _stubs.GetValueOrDefault(key) ?? [])
        {
            WriteJump(stub.Address, address);
        }
    }

    /// <summary>A module uses another's variable: linked now, or when a module exports it.</summary>
    public void LinkVariable(CompatVariableImport variable)
    {
        bool exported;
        Symbol target;
        lock (_lock)
        {
            _variables.Add(variable);
            exported = _exportedVariables.TryGetValue((variable.Library, variable.Nid), out target);
        }

        if (exported)
        {
            variable.Link(memory, target.Address);
        }
    }

    /// <summary>A module exports a variable: the modules that use it get its address.</summary>
    public void AddVariableExport(int moduleUid, string library, uint nid, uint address)
    {
        lock (_lock)
        {
            if (!_exportedVariables.TryAdd((library, nid), new Symbol(moduleUid, address)))
            {
                return;
            }
        }

        foreach (CompatVariableImport variable in _variables)
        {
            if (variable.Library == library && variable.Nid == nid)
            {
                variable.Link(memory, address);
            }
        }
    }

    /// <summary>A module goes away: nothing of it is linked any more, and who used its exports waits for another.</summary>
    public void RemoveModule(int moduleUid)
    {
        List<(string Library, uint Nid)> functions = [.. _exports.Where(export => export.Value.ModuleUid == moduleUid).Select(export => export.Key)];
        List<(string Library, uint Nid)> variables = [.. _exportedVariables.Where(export => export.Value.ModuleUid == moduleUid).Select(export => export.Key)];
        lock (_lock)
        {
            functions.ForEach(key => _exports.Remove(key));
            variables.ForEach(key => _exportedVariables.Remove(key));
            _variables.RemoveAll(variable => variable.ModuleUid == moduleUid);
        }

        foreach (List<Symbol> stubs in _stubs.Values)
        {
            stubs.RemoveAll(stub => stub.ModuleUid == moduleUid);
        }

        foreach ((string, uint) key in functions)
        {
            foreach (Symbol stub in _stubs.GetValueOrDefault(key) ?? [])
            {
                WriteStub(stub.Address, InstructionJrRa, SyscallInstruction(_codes[key]));
            }
        }

        foreach (CompatVariableImport variable in _variables)
        {
            if (variables.Contains((variable.Library, variable.Nid)))
            {
                variable.Unlink(memory);
            }
        }
    }

    /// <summary>The syscall code of one of the kernel's own functions.</summary>
    internal uint CodeOf(string library, string name)
    {
        lock (_lock)
        {
            return _codes[(library, NidOf(name))];
        }
    }

    /// <summary>The modules' stubs have the codes of the build that saved: its table stays, with this build's handlers, and
    /// the functions only this build has come after it.</summary>
    internal void Transfer(CompatStateStream stream)
    {
        lock (_lock)
        {
            Dictionary<(string, uint), CompatFunction> handlers = [];
            foreach (CompatFunction function in _functions.Where(function => function.Handler != null))
            {
                handlers[(function.Library, function.Nid)] = function;
            }

            List<CompatFunction> functions = stream.Items(_functions, function => CompatFunction.Transfer(stream, function, (library, nid) => handlers.GetValueOrDefault((library, nid))));
            if (stream.IsLoading)
            {
                _functions.Clear();
                _codes.Clear();
                functions.ForEach(function => Add(function));
                foreach (CompatFunction function in handlers.Values.Where(function => !_codes.ContainsKey((function.Library, function.Nid))))
                {
                    Add(function);
                }
            }

            TransferSymbols(stream, _exports);
            TransferSymbols(stream, _exportedVariables);
            List<KeyValuePair<(string Library, uint Nid), List<Symbol>>> stubs = stream.Items(_stubs, stub => new(TransferKey(stream, stub.Key), stream.Items(stub.Value ?? [], stream.Value)));
            stream.Refill(_stubs, stubs);
            stream.Refill(_variables, stream.Items(_variables, variable => CompatVariableImport.Transfer(stream, variable)));
        }
    }

    private static (string Library, uint Nid) TransferKey(CompatStateStream stream, (string Library, uint Nid) key)
    {
        return (stream.Name(key.Library), stream.Value(key.Nid));
    }

    private static void TransferSymbols(CompatStateStream stream, Dictionary<(string Library, uint Nid), Symbol> symbols)
    {
        List<KeyValuePair<(string Library, uint Nid), Symbol>> kept = stream.Items(symbols, symbol => new(TransferKey(stream, symbol.Key), stream.Value(symbol.Value)));
        stream.Refill(symbols, kept);
    }

    private uint Add(CompatFunction function)
    {
        lock (_lock)
        {
            uint code = FirstSyscallCode + (uint)_functions.Count;
            _functions.Add(function);
            _codes[(function.Library, function.Nid)] = code;
            return code;
        }
    }

    private void WriteJump(uint stub, uint target)
    {
        WriteStub(stub, InstructionJump | ((target >> 2) & 0x03FFFFFF), 0);
    }

    private void WriteStub(uint stub, uint first, uint second)
    {
        memory.Write32(stub, first);
        memory.Write32(stub + 4, second);
        memory.CodeWritten(stub, 8);
    }
}
