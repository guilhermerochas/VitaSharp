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
/// is patched when that module loads. The table only grows; the F8 reads it from another thread.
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
    private readonly Dictionary<(string Library, uint Nid), uint> _exports = [];
    private readonly Dictionary<(string Library, uint Nid), List<uint>> _unlinkedStubs = [];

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
        return Add(new CompatFunction(library, NidOf(name), name, handler));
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

    /// <summary>Links an import stub of <paramref name="module"/>.</summary>
    public void LinkImport(string module, string library, uint nid, uint stub)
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
            if (_exports.TryGetValue(key, out uint target))
            {
                WriteJump(stub, target);
                return;
            }

            if (!_unlinkedStubs.TryGetValue(key, out List<uint>? stubs))
            {
                stubs = [];
                _unlinkedStubs[key] = stubs;
            }

            stubs.Add(stub);
        }

        WriteStub(stub, InstructionJrRa, SyscallInstruction(code));
    }

    /// <summary>A module exports a function: the stubs that waited for it now jump there.</summary>
    public void AddExport(string library, uint nid, uint address)
    {
        (string, uint) key = (library, nid);
        lock (_lock)
        {
            _exports[key] = address;
        }

        if (_unlinkedStubs.Remove(key, out List<uint>? stubs))
        {
            foreach (uint stub in stubs)
            {
                WriteJump(stub, address);
            }
        }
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
