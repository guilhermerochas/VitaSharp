using System.Globalization;
using System.Runtime.InteropServices;

namespace VitaSharp.Core.Gxm.Shader;

/// <summary>One instruction of a module.</summary>
/// <param name="Position">its number in the module, from 0</param>
/// <param name="Type">the id of its result's type, 0 without one</param>
/// <param name="Result">the id it defines, 0 without one</param>
/// <param name="Words">every word after the first (the type and the result too)</param>
internal readonly record struct SpirvInstruction(int Position, SpirvOp Op, uint Type, uint Result, ReadOnlyMemory<uint> Words)
{
    /// <summary>The operands after the type and the result.</summary>
    public ReadOnlySpan<uint> Operands => Words.Span[((Type != 0 ? 1 : 0) + (Result != 0 ? 1 : 0))..];
}

/// <summary>
/// Reads a SPIR-V module for the tests: its instructions, the names of its variables (from their decorations, as the
/// modules have no <c>OpName</c>), where a value comes from, and which instruction runs before another. It decides nothing
/// and writes no shader.
/// <list type="bullet">
/// <item><c>in4</c>, <c>out0</c>: the input or output at a location; <c>set0.b1</c>: what is bound there;
/// <c>FragCoord</c>, <c>ClipDistance[1]</c>: built-ins; <c>rinfo[2]</c>: the push constants.</item>
/// <item><c>pa[0].x</c>, <c>sa</c>, <c>r</c>, <c>o</c>, <c>fi</c>: the register banks, <c>p[0]</c> the predicates,
/// <c>idx[0]</c> the index registers, <c>thread[0]</c> the thread buffer: only in the modules of
/// <see cref="SpirvEmitter"/>, whose first five private variables are the banks. Other variables are
/// <c>private0</c>, <c>local0</c>... in their order.</item>
/// </list>
/// </summary>
internal sealed class SpirvReader
{
    public const int DefaultDepth = 32;

    /// <summary>The most instructions written in one text: a value used twice by each of many instructions doubles every time.</summary>
    private const int TextBudget = 4096;

    private const uint Magic = 0x07230203;
    private const int PreambleWords = 5;

    // instructions the emitter never writes, which other compilers' modules have
    private const SpirvOp Name = (SpirvOp)5, MemberName = (SpirvOp)6, String = (SpirvOp)7, Line = (SpirvOp)8, TypeForwardPointer = (SpirvOp)39;
    private const SpirvOp FunctionCall = (SpirvOp)57, CopyMemory = (SpirvOp)63, CopyMemorySized = (SpirvOp)64, InBoundsAccessChain = (SpirvOp)66;
    private const SpirvOp DecorationGroup = (SpirvOp)73, GroupDecorate = (SpirvOp)74, GroupMemberDecorate = (SpirvOp)75;
    private const SpirvOp VectorShuffle = (SpirvOp)79, CompositeInsert = (SpirvOp)82, CopyObject = (SpirvOp)83, Phi = (SpirvOp)245;
    private const SpirvOp ReturnValue = (SpirvOp)254, TerminateInvocation = (SpirvOp)4416;

    private static readonly string[] s_banks = ["pa", "sa", "r", "o", "fi"];

    private readonly SpirvInstruction[] _instructions;
    private readonly Dictionary<uint, SpirvInstruction> _definitions = [];
    private readonly Dictionary<(uint Target, uint Decoration), uint> _decorations = []; // the decoration's first operand
    private readonly Dictionary<(uint Type, uint Member), uint> _memberBuiltIns = [];
    private readonly Dictionary<uint, string> _names = [];
    private readonly List<Block> _blocks = [];
    private readonly int[] _blockOf; // by position, -1 outside a block

    /// <summary>A block: its label and its last instruction.</summary>
    private sealed class Block(int start, bool entry)
    {
        public int Start { get; } = start;

        /// <summary>The first block of a function.</summary>
        public bool Entry { get; } = entry;

        public int End { get; set; } = -1;

        public List<int> Before { get; } = [];

        public List<int> After { get; } = [];

        /// <summary>The closest block every path to this one goes through; itself for an entry, -1 when no path reaches it.</summary>
        public int Dominator { get; set; } = -1;
    }

    private SpirvReader(ReadOnlySpan<byte> module)
    {
        if (module.Length % sizeof(uint) != 0 || module.Length < PreambleWords * sizeof(uint))
        {
            throw new InvalidDataException($"SPIR-V: {module.Length} bytes are not a whole number of words with a header");
        }

        uint[] words = MemoryMarshal.Cast<byte, uint>(module).ToArray();
        if (words[0] != Magic)
        {
            throw new InvalidDataException($"SPIR-V: word 0 is 0x{words[0]:X8}, not 0x{Magic:X8}");
        }

        Generator = words[2];
        Bound = words[3];
        _instructions = ReadInstructions(words);
        _blockOf = new int[_instructions.Length];
        CheckIds();
        ReadDecorations();
        NameVariables();
        ReadBlocks();
        FindDominators();
    }

    /// <summary>Reads a module; <see cref="InvalidDataException"/> says what is wrong with a malformed one.</summary>
    public static SpirvReader Read(ReadOnlySpan<byte> module) => new(module);

    /// <summary>The tool that wrote the module: 0 for <see cref="SpirvModuleBuilder"/>.</summary>
    public uint Generator { get; }

    /// <summary>Every id is less than this.</summary>
    public uint Bound { get; }

    public IReadOnlyList<SpirvInstruction> Instructions => _instructions;

    // ------------------------------------------------------------------ the module

    public IEnumerable<SpirvInstruction> Find(SpirvOp op) => _instructions.Where(instruction => instruction.Op == op);

    /// <summary>The instruction that defines <paramref name="id"/>.</summary>
    public SpirvInstruction Definition(uint id) =>
        _definitions.TryGetValue(id, out SpirvInstruction definition) ? definition : throw new InvalidDataException($"SPIR-V: id {id} has no definition");

    /// <summary>The first operand of a decoration of <paramref name="id"/> (0 when it has none), or null without it.</summary>
    public uint? Decoration(uint id, uint decoration) => _decorations.TryGetValue((id, decoration), out uint value) ? value : null;

    /// <summary>The bits of a 32-bit constant, or null when <paramref name="id"/> is not one.</summary>
    public uint? ConstantBits(uint id) => Definition(id) is { Op: SpirvOp.Constant } constant && constant.Operands.Length == 1 ? constant.Operands[0] : null;

    /// <summary>The name of a variable.</summary>
    public string NameOf(uint variable) =>
        _names.TryGetValue(variable, out string? name) ? name : throw new InvalidDataException($"SPIR-V: id {variable} is not a variable");

    /// <summary>float, int, uint, bool, float4, float4[8], struct...</summary>
    public string TypeName(uint type)
    {
        SpirvInstruction declaration = Definition(type);
        ReadOnlySpan<uint> operands = declaration.Operands;
        switch (declaration.Op)
        {
            case SpirvOp.TypeFloat:
                return operands[0] == 32 ? "float" : "float:" + Text(operands[0]);
            case SpirvOp.TypeInt:
                return (operands[1] != 0 ? "int" : "uint") + (operands[0] == 32 ? "" : ":" + Text(operands[0]));
            case SpirvOp.TypeVector:
                return TypeName(operands[0]) + Text(operands[1]);
            case SpirvOp.TypeArray:
                return $"{TypeName(operands[0])}[{Text(ConstantBits(operands[1]) ?? 0)}]";
            case SpirvOp.TypeRuntimeArray:
                return TypeName(operands[0]) + "[]";
            default:
                return NameOf(declaration.Op).Replace("Type", "", StringComparison.Ordinal).ToLowerInvariant();
        }
    }

    // ------------------------------------------------------------------ values

    /// <summary>The value <paramref name="id"/> as text, down to the variables it was loaded from:
    /// <c>FAdd(pa[0].x, 0.5)</c>. Past <paramref name="depth"/> instructions: <c>...</c>.</summary>
    public string Describe(uint id, int depth = DefaultDepth) => new Writer(this, throughMemory: false).Value(id, [], depth);

    /// <summary><see cref="Describe"/>, and on through the registers, locals and outputs to what was last stored in them:
    /// the inputs, buffers, textures and constants. A word no path stored keeps its name; one whose last store depends on
    /// the path taken or on a computed index is <c>merge(pa[0].x)</c>.</summary>
    public string Source(uint id, int depth = DefaultDepth) => new Writer(this, throughMemory: true).Value(id, [], depth);

    /// <summary>What an access chain or a variable names: <c>r[1].w</c>.</summary>
    public string Place(uint pointer, int depth = DefaultDepth) => new Writer(this, throughMemory: false).Place(PathOf(pointer), depth);

    /// <summary>The stores to a place or to a part of it (<c>out0</c>: to <c>out0.x</c> too), in their order.</summary>
    public IEnumerable<SpirvInstruction> StoresTo(string place) => Find(SpirvOp.Store).Where(store =>
    {
        string target = Place(store.Operands[0]);
        return target.StartsWith(place, StringComparison.Ordinal) && (target.Length == place.Length || target[place.Length] is '.' or '[');
    });

    /// <summary>The <see cref="Source"/> of the value the last store to <paramref name="place"/> writes; it must be stored.</summary>
    public string SourceOf(string place, int depth = DefaultDepth)
    {
        SpirvInstruction store = StoresTo(place).LastOrDefault();
        return store.Words.IsEmpty ? throw new InvalidOperationException($"nothing is stored to {place}") : Source(store.Operands[1], depth);
    }

    // ------------------------------------------------------------------ order

    /// <summary>Every path to <paramref name="later"/> runs <paramref name="earlier"/> first (both in one function).</summary>
    public bool RunsBefore(in SpirvInstruction earlier, in SpirvInstruction later)
    {
        int from = _blockOf[earlier.Position], to = _blockOf[later.Position];
        if (from < 0 || to < 0)
        {
            throw new ArgumentException("only an instruction of a block runs");
        }

        if (from == to)
        {
            return earlier.Position < later.Position;
        }

        while (_blocks[to].Dominator >= 0 && _blocks[to].Dominator != to)
        {
            to = _blocks[to].Dominator;
            if (to == from)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>On every path to <paramref name="instruction"/> the pixel interlock has begun and has not ended.</summary>
    public bool InsideInterlock(in SpirvInstruction instruction)
    {
        int first = _blockOf[instruction.Position];
        if (first < 0 || _blocks[first].Dominator < 0)
        {
            return false;
        }

        var seen = new HashSet<int>();
        var open = new Stack<(int Block, int From)>();
        open.Push((first, instruction.Position - 1));
        while (open.TryPop(out (int Block, int From) next))
        {
            Block block = _blocks[next.Block];
            int at = next.From;
            while (at > block.Start && _instructions[at].Op is not (SpirvOp.BeginInvocationInterlock or SpirvOp.EndInvocationInterlock))
            {
                at--;
            }

            if (at > block.Start && _instructions[at].Op == SpirvOp.BeginInvocationInterlock)
            {
                continue;
            }

            if (at > block.Start || block.Entry)
            {
                return false;
            }

            foreach (int before in block.Before.Where(seen.Add))
            {
                open.Push((before, _blocks[before].End));
            }
        }

        return true;
    }

    // ------------------------------------------------------------------ reading

    private SpirvInstruction[] ReadInstructions(uint[] words)
    {
        var found = new List<SpirvInstruction>();
        for (int at = PreambleWords; at < words.Length;)
        {
            int length = (int)(words[at] >> 16);
            var op = (SpirvOp)(words[at] & 0xFFFF);
            if (length == 0 || length > words.Length - at)
            {
                throw new InvalidDataException($"SPIR-V: {NameOf(op)} at word {at} has {length} words, {words.Length - at} are left");
            }

            ReadOnlyMemory<uint> operands = words.AsMemory(at + 1, length - 1);
            (bool typed, bool result) = Defines(op);
            int ids = (typed ? 1 : 0) + (result ? 1 : 0);
            if (operands.Length < ids + FewestOperands(op))
            {
                throw new InvalidDataException($"SPIR-V: {NameOf(op)} at word {at} has only {length} words");
            }

            uint type = typed ? operands.Span[0] : 0, id = result ? operands.Span[ids - 1] : 0;
            if ((typed && type == 0) || (result && (id == 0 || id >= Bound)))
            {
                throw new InvalidDataException($"SPIR-V: {NameOf(op)} at word {at} defines id {id} of type {type}; the bound is {Bound}");
            }

            var instruction = new SpirvInstruction(found.Count, op, type, id, operands);
            if (result && !_definitions.TryAdd(id, instruction))
            {
                throw new InvalidDataException($"SPIR-V: {NameOf(op)} at word {at} defines id {id} again");
            }

            found.Add(instruction);
            at += length;
        }

        return [.. found];
    }

    private static string NameOf(SpirvOp op) => Enum.IsDefined(op) ? op.ToString() : "Op" + Text((uint)op);

    private static string Text(uint number) => number.ToString(CultureInfo.InvariantCulture);

    /// <summary>Whether an instruction has a result type and a result.</summary>
    private static (bool Typed, bool Result) Defines(SpirvOp op)
    {
        switch ((uint)op)
        {
            case (uint)SpirvOp.ExtInst:
                return (true, true);
            case (uint)String or (uint)SpirvOp.ExtInstImport or (uint)DecorationGroup or (uint)SpirvOp.Label:
            case >= (uint)SpirvOp.TypeVoid and < (uint)TypeForwardPointer:
                return (false, true);
            case 0 or (>= 2 and <= (uint)SpirvOp.Capability) or (uint)TypeForwardPointer or (uint)SpirvOp.FunctionEnd:
            case (uint)SpirvOp.Store or (uint)CopyMemory or (uint)CopyMemorySized:
            case (uint)SpirvOp.Decorate or (uint)SpirvOp.MemberDecorate or (uint)GroupDecorate or (uint)GroupMemberDecorate:
            case (uint)SpirvOp.ImageWrite or (>= 218 and <= 221) or 224 or 225 or 228: // geometry streams, barriers, OpAtomicStore
            case (>= (uint)SpirvOp.LoopMerge and <= 257) or 317 or (>= 330 and <= 332): // ends of blocks, lifetimes, OpNoLine, processing
            case (uint)TerminateInvocation or 5380 or (uint)SpirvOp.BeginInvocationInterlock or (uint)SpirvOp.EndInvocationInterlock: // 5380: demote
                return (false, false);
            default:
                return (true, true);
        }
    }

    /// <summary>The operands the reader counts on, after the type and the result.</summary>
    private static int FewestOperands(SpirvOp op) => op switch
    {
        SpirvOp.TypeFloat or SpirvOp.TypeRuntimeArray or SpirvOp.Constant or SpirvOp.Variable or SpirvOp.Load or SpirvOp.AccessChain or InBoundsAccessChain => 1,
        SpirvOp.CompositeExtract or CopyObject or SpirvOp.Branch => 1,
        SpirvOp.TypeInt or SpirvOp.TypeVector or SpirvOp.TypeArray or SpirvOp.TypePointer or SpirvOp.Store or SpirvOp.Decorate or SpirvOp.ExtInst or SpirvOp.Switch => 2,
        SpirvOp.MemberDecorate or SpirvOp.BranchConditional => 3,
        _ => 0,
    };

    /// <summary>Which operands (after the type and the result) are ids; the others are numbers or text. Null: the reader does
    /// not know the instruction.</summary>
    private static Func<int, bool>? IdOperands(in SpirvInstruction instruction)
    {
        ReadOnlySpan<uint> operands = instruction.Operands;
        switch (instruction.Op)
        {
            case SpirvOp.TypeVector or SpirvOp.TypeImage or SpirvOp.ExecutionMode or Name or MemberName or Line:
            case SpirvOp.Decorate or SpirvOp.MemberDecorate or SpirvOp.Load or SpirvOp.ArrayLength or SpirvOp.CompositeExtract or SpirvOp.SelectionMerge:
                return index => index == 0;
            case SpirvOp.TypeArray or SpirvOp.TypeRuntimeArray or SpirvOp.TypeStruct or SpirvOp.TypeSampledImage or SpirvOp.TypeFunction:
            case SpirvOp.ConstantComposite or FunctionCall or SpirvOp.AccessChain or InBoundsAccessChain or CopyObject or Phi:
            case SpirvOp.CompositeConstruct or SpirvOp.Image or (>= SpirvOp.ImageQuerySizeLod and <= SpirvOp.ImageQueryLod):
            case >= SpirvOp.ConvertFToU and <= SpirvOp.DPdy:
            case SpirvOp.AtomicLoad or SpirvOp.AtomicIAdd or SpirvOp.AtomicUMin or SpirvOp.AtomicUMax or SpirvOp.AtomicAnd or SpirvOp.AtomicOr:
            case SpirvOp.Branch or ReturnValue:
                return _ => true;
            case SpirvOp.TypePointer or SpirvOp.Variable or SpirvOp.Function:
                return index => index == 1;
            case SpirvOp.Store or SpirvOp.LoopMerge or VectorShuffle or CompositeInsert:
                return index => index < 2;
            case SpirvOp.BranchConditional:
                return index => index < 3;
            case SpirvOp.ExtInst:
                return index => index != 1;
            case SpirvOp.Switch:
                return index => index < 2 || index % 2 != 0; // the selector, the default, then a number and a label each
            case SpirvOp.EntryPoint:
                int nameEnd = 2;
                while (nameEnd < operands.Length && operands[nameEnd] > 0xFFFFFF)
                {
                    nameEnd++; // the last word of the name has a zero in its highest byte
                }

                return index => index == 1 || index > nameEnd;
            case SpirvOp.ImageSampleImplicitLod or SpirvOp.ImageSampleExplicitLod or SpirvOp.ImageSampleProjImplicitLod or SpirvOp.ImageFetch or SpirvOp.ImageRead:
                return index => index != 2;
            case SpirvOp.ImageGather or SpirvOp.ImageWrite:
                return index => index != 3;
            case SpirvOp.Extension or SpirvOp.ExtInstImport or SpirvOp.MemoryModel or SpirvOp.Capability or SpirvOp.Constant:
            case SpirvOp.TypeVoid or SpirvOp.TypeBool or SpirvOp.TypeInt or SpirvOp.TypeFloat or SpirvOp.ConstantTrue or SpirvOp.ConstantFalse:
            case SpirvOp.FunctionEnd or SpirvOp.Label or SpirvOp.Kill or SpirvOp.Return or SpirvOp.Unreachable:
            case SpirvOp.BeginInvocationInterlock or SpirvOp.EndInvocationInterlock:
                return _ => false;
            default:
                return null;
        }
    }

    /// <summary>What these instructions use stands before them, so following a value always ends.</summary>
    private static bool UsesOnlyWhatIsBefore(SpirvOp op) =>
        op is (>= SpirvOp.TypeVoid and < TypeForwardPointer and not SpirvOp.TypeStruct) or (>= SpirvOp.ConstantTrue and <= SpirvOp.ConstantComposite)
            or (>= SpirvOp.Variable and < Phi and not (SpirvOp.Decorate or SpirvOp.MemberDecorate));

    private void CheckIds()
    {
        foreach (SpirvInstruction instruction in _instructions)
        {
            if (instruction.Type != 0)
            {
                CheckId(instruction, instruction.Type);
            }

            if (IdOperands(instruction) is not { } isId)
            {
                continue;
            }

            for (int i = 0; i < instruction.Operands.Length; i++)
            {
                if (isId(i))
                {
                    CheckId(instruction, instruction.Operands[i]);
                }
            }
        }
    }

    private void CheckId(in SpirvInstruction user, uint id)
    {
        if (!_definitions.TryGetValue(id, out SpirvInstruction definition))
        {
            throw new InvalidDataException($"SPIR-V: {NameOf(user.Op)} (instruction {user.Position}) uses id {id}, which has no definition");
        }

        if (UsesOnlyWhatIsBefore(user.Op) && definition.Position >= user.Position)
        {
            throw new InvalidDataException($"SPIR-V: {NameOf(user.Op)} (instruction {user.Position}) uses id {id} before its definition");
        }
    }

    private void ReadDecorations()
    {
        const uint BuiltIn = 11;
        foreach (SpirvInstruction instruction in _instructions)
        {
            ReadOnlySpan<uint> operands = instruction.Operands;
            if (instruction.Op == SpirvOp.Decorate)
            {
                _decorations[(operands[0], operands[1])] = operands.Length > 2 ? operands[2] : 0;
            }
            else if (instruction.Op == SpirvOp.MemberDecorate && operands[2] == BuiltIn && operands.Length > 3)
            {
                _memberBuiltIns[(operands[0], operands[1])] = operands[3];
            }
        }
    }

    private void NameVariables()
    {
        SpirvInstruction[] variables = [.. Find(SpirvOp.Variable)];
        uint[] privates = [.. variables.Where(variable => (SpirvStorage)variable.Operands[0] == SpirvStorage.Private).Select(variable => variable.Result)];
        bool hasBanks = Generator == 0 && privates.Length >= s_banks.Length && privates.Take(s_banks.Length).All(IsBank);
        uint privateCount = 0, localCount = 0, otherCount = 0;
        foreach (SpirvInstruction variable in variables)
        {
            uint id = variable.Result;
            _names[id] = (SpirvStorage)variable.Operands[0] switch
            {
                SpirvStorage.Private => (hasBanks ? EmitterName(id, Array.IndexOf(privates, id)) : null) ?? "private" + Text(privateCount++),
                SpirvStorage.Function => "local" + Text(localCount++),
                SpirvStorage.PushConstant => "rinfo",
                _ => NameByDecoration(variable) ?? "variable" + Text(otherCount++),
            };
        }
    }

    private bool IsBank(uint variable) => TypeName(Pointee(variable)).StartsWith("float4[", StringComparison.Ordinal);

    /// <summary>The emitter's private variables: the banks in the order the generator gives them, then the arrays it declares
    /// when a program needs them, each of a type of its own.</summary>
    private string? EmitterName(uint variable, int index)
    {
        if (index < s_banks.Length)
        {
            return s_banks[index];
        }

        string type = TypeName(Pointee(variable));
        return type switch
        {
            "bool[4]" => "p",
            "int[2]" => "idx",
            _ => type.StartsWith("float[", StringComparison.Ordinal) ? "thread" : null,
        };
    }

    private string? NameByDecoration(in SpirvInstruction variable)
    {
        const uint BuiltIn = 11, Location = 30, Binding = 33, DescriptorSet = 34;
        uint id = variable.Result;
        if (Decoration(id, BuiltIn) is { } builtIn)
        {
            return BuiltInName(builtIn);
        }

        if (Decoration(id, Location) is { } location)
        {
            return ((SpirvStorage)variable.Operands[0] == SpirvStorage.Input ? "in" : "out") + Text(location);
        }

        return Decoration(id, Binding) is { } binding ? $"set{Text(Decoration(id, DescriptorSet) ?? 0)}.b{Text(binding)}" : null;
    }

    private static string BuiltInName(uint builtIn)
    {
        const uint ClipDistance = 3;
        if (builtIn == ClipDistance)
        {
            return nameof(ClipDistance);
        }

        return Enum.IsDefined((ShaderBuiltIn)builtIn) ? ((ShaderBuiltIn)builtIn).ToString() : "BuiltIn" + Text(builtIn);
    }

    /// <summary>The type a variable or another pointer points to.</summary>
    private uint Pointee(uint pointer)
    {
        SpirvInstruction type = Definition(Definition(pointer).Type);
        return type.Op == SpirvOp.TypePointer ? type.Operands[1] : throw new InvalidDataException($"SPIR-V: id {pointer} is not a pointer");
    }

    // ------------------------------------------------------------------ blocks

    private void ReadBlocks()
    {
        var byLabel = new Dictionary<uint, int>();
        bool entry = false;
        int current = -1;
        foreach (SpirvInstruction instruction in _instructions)
        {
            switch (instruction.Op)
            {
                case SpirvOp.Function or SpirvOp.FunctionEnd or SpirvOp.Label when current >= 0:
                    throw new InvalidDataException($"SPIR-V: the block before instruction {instruction.Position} has no end");
                case SpirvOp.Function:
                    entry = true;
                    break;
                case SpirvOp.Label:
                    current = _blocks.Count;
                    _blocks.Add(new Block(instruction.Position, entry));
                    byLabel.Add(instruction.Result, current);
                    entry = false;
                    break;
            }

            _blockOf[instruction.Position] = current;
            if (current >= 0 && EndsBlock(instruction.Op))
            {
                _blocks[current].End = instruction.Position;
                current = -1;
            }
        }

        if (current >= 0)
        {
            throw new InvalidDataException("SPIR-V: the last block has no end");
        }

        for (int i = 0; i < _blocks.Count; i++)
        {
            foreach (uint label in Targets(_instructions[_blocks[i].End]).Distinct())
            {
                if (!byLabel.TryGetValue(label, out int target))
                {
                    throw new InvalidDataException($"SPIR-V: a branch goes to id {label}, which is not a label");
                }

                _blocks[i].After.Add(target);
                _blocks[target].Before.Add(i);
            }
        }
    }

    private static bool EndsBlock(SpirvOp op) =>
        op is SpirvOp.Branch or SpirvOp.BranchConditional or SpirvOp.Switch or SpirvOp.Kill or SpirvOp.Return or ReturnValue or SpirvOp.Unreachable or TerminateInvocation;

    private static uint[] Targets(in SpirvInstruction end)
    {
        ReadOnlySpan<uint> operands = end.Operands;
        switch (end.Op)
        {
            case SpirvOp.Branch:
                return [operands[0]];
            case SpirvOp.BranchConditional:
                return [operands[1], operands[2]];
            case SpirvOp.Switch:
                var labels = new List<uint> { operands[1] };
                for (int i = 3; i < operands.Length; i += 2)
                {
                    labels.Add(operands[i]);
                }

                return [.. labels];
            default:
                return [];
        }
    }

    /// <summary>The dominators, by Cooper, Harvey and Kennedy's iteration over the blocks in reverse postorder.</summary>
    private void FindDominators()
    {
        int[] order = new int[_blocks.Count]; // a block's number in postorder
        var postorder = new List<int>();
        for (int first = 0; first < _blocks.Count; first++)
        {
            if (_blocks[first].Entry)
            {
                _blocks[first].Dominator = first;
                Visit(first, order, postorder);
            }
        }

        bool changed = true;
        while (changed)
        {
            changed = false;
            foreach (int index in Enumerable.Reverse(postorder))
            {
                Block block = _blocks[index];
                if (block.Entry)
                {
                    continue;
                }

                int dominator = -1;
                foreach (int before in block.Before.Where(before => _blocks[before].Dominator >= 0))
                {
                    dominator = dominator < 0 ? before : CommonDominator(dominator, before, order);
                }

                changed |= block.Dominator != dominator;
                block.Dominator = dominator;
            }
        }
    }

    private void Visit(int first, int[] order, List<int> postorder)
    {
        var seen = new HashSet<int> { first };
        var open = new Stack<(int Block, int Next)>();
        open.Push((first, 0));
        while (open.TryPop(out (int Block, int Next) at))
        {
            List<int> after = _blocks[at.Block].After;
            if (at.Next == after.Count)
            {
                order[at.Block] = postorder.Count;
                postorder.Add(at.Block);
                continue;
            }

            open.Push((at.Block, at.Next + 1));
            if (seen.Add(after[at.Next]))
            {
                open.Push((after[at.Next], 0));
            }
        }
    }

    private int CommonDominator(int a, int b, int[] order)
    {
        while (a != b)
        {
            if (order[a] < order[b])
            {
                a = _blocks[a].Dominator;
            }
            else
            {
                b = _blocks[b].Dominator;
            }
        }

        return a;
    }

    // ------------------------------------------------------------------ memory

    /// <summary>A step into an array, a vector or a struct: a number, or the id of a computed one.</summary>
    private readonly record struct Step(uint Number, uint Id = 0)
    {
        public bool IsNumber => Id == 0;
    }

    /// <summary>A variable (or a pointer that is not one: a function's parameter) and the steps into it.</summary>
    private readonly record struct Path(uint Root, Step[] Steps);

    private Path PathOf(uint pointer)
    {
        SpirvInstruction definition = Definition(pointer);
        if (definition.Op == CopyObject)
        {
            return PathOf(definition.Operands[0]);
        }

        if (definition.Op is not (SpirvOp.AccessChain or InBoundsAccessChain))
        {
            return new Path(pointer, []);
        }

        Path start = PathOf(definition.Operands[0]);
        var steps = new List<Step>(start.Steps);
        foreach (uint index in definition.Operands[1..])
        {
            steps.Add(ConstantBits(index) is { } number ? new Step(number) : new Step(0, index));
        }

        return start with { Steps = [.. steps] };
    }

    private enum StoreKind
    {
        /// <summary>Nothing, or another place.</summary>
        None,

        /// <summary>The whole place, or more.</summary>
        Whole,

        /// <summary>A part of the place.</summary>
        Part,

        /// <summary>Perhaps the place: a computed index, a call, or a store on only some of the paths.</summary>
        Unknown,
    }

    /// <param name="Rest">the steps from the stored value to the place</param>
    private readonly record struct Stored(StoreKind Kind, uint Value = 0, uint[]? Rest = null);

    /// <summary>What an instruction stores to a place.</summary>
    private Stored StoreOf(in SpirvInstruction instruction, in Path place)
    {
        switch (instruction.Op)
        {
            case FunctionCall or CopyMemory or CopyMemorySized:
                return new Stored(StoreKind.Unknown);
            case SpirvOp.Store:
                break;
            default:
                return default;
        }

        Path target = PathOf(instruction.Operands[0]);
        if (target.Root != place.Root)
        {
            return Definition(target.Root).Op == SpirvOp.Variable ? default : new Stored(StoreKind.Unknown);
        }

        bool computed = false;
        for (int i = 0; i < Math.Min(target.Steps.Length, place.Steps.Length); i++)
        {
            if (!target.Steps[i].IsNumber || !place.Steps[i].IsNumber)
            {
                computed = true;
            }
            else if (target.Steps[i] != place.Steps[i])
            {
                return default;
            }
        }

        if (target.Steps.Length > place.Steps.Length)
        {
            return new Stored(computed ? StoreKind.Unknown : StoreKind.Part);
        }

        Step[] rest = place.Steps[target.Steps.Length..];
        if (computed || Array.Exists(rest, step => !step.IsNumber))
        {
            return new Stored(StoreKind.Unknown);
        }

        return new Stored(StoreKind.Whole, instruction.Operands[1], [.. rest.Select(step => step.Number)]);
    }

    /// <summary>The last store to a place before an instruction, when it is the same on every path; None: there is none.</summary>
    private Stored LastStore(in Path place, int position)
    {
        int current = _blockOf[position], from = position - 1;
        if (current < 0 || _blocks[current].Dominator < 0)
        {
            return new Stored(StoreKind.Unknown);
        }

        while (true)
        {
            Block block = _blocks[current];
            for (int at = from; at > block.Start; at--)
            {
                Stored stored = StoreOf(_instructions[at], place);
                if (stored.Kind != StoreKind.None)
                {
                    return stored;
                }
            }

            if (block.Entry)
            {
                return default;
            }

            if (StoresBetween(block.Dominator, current, place))
            {
                return new Stored(StoreKind.Unknown);
            }

            current = block.Dominator;
            from = _blocks[current].End;
        }
    }

    /// <summary>A block on a path from the end of <paramref name="dominator"/> to the start of <paramref name="block"/>
    /// stores to the place (the block itself too, when a loop brings it back).</summary>
    private bool StoresBetween(int dominator, int block, in Path place)
    {
        var seen = new HashSet<int> { dominator };
        var open = new Stack<int>(_blocks[block].Before);
        while (open.TryPop(out int next))
        {
            if (!seen.Add(next) || _blocks[next].Dominator < 0)
            {
                continue;
            }

            for (int at = _blocks[next].Start; at <= _blocks[next].End; at++)
            {
                if (StoreOf(_instructions[at], place).Kind != StoreKind.None)
                {
                    return true;
                }
            }

            foreach (int before in _blocks[next].Before)
            {
                open.Push(before);
            }
        }

        return false;
    }

    // ------------------------------------------------------------------ text

    /// <summary>Writes one value as text.</summary>
    private sealed class Writer(SpirvReader module, bool throughMemory)
    {
        private const string Cut = "...";
        private const string Components = "xyzw";

        private int _left = TextBudget;

        /// <summary>The value <paramref name="id"/>, or the part of it the numbers of <paramref name="part"/> lead to.</summary>
        public string Value(uint id, uint[] part, int depth)
        {
            if (depth <= 0 || _left <= 0)
            {
                return Cut;
            }

            _left--;
            SpirvInstruction definition = module.Definition(id);
            uint[] operands = definition.Operands.ToArray();
            switch (definition.Op)
            {
                case SpirvOp.Constant:
                    return Number(definition);
                case SpirvOp.ConstantTrue:
                    return "true";
                case SpirvOp.ConstantFalse:
                    return "false";
                case CopyObject:
                    return Value(operands[0], part, depth);
                case SpirvOp.CompositeExtract:
                    return Value(operands[0], [.. operands[1..], .. part], depth);
                case SpirvOp.ConstantComposite or SpirvOp.CompositeConstruct:
                    // a vector may be made of vectors: then a number does not tell which one
                    if (part.Length > 0 && part[0] < operands.Length && operands.Length == MemberCount(definition.Type))
                    {
                        return Value(operands[part[0]], part[1..], depth);
                    }

                    string members = operands.Distinct().Count() == 1 ? Value(operands[0], [], depth - 1) : List(operands, depth);
                    return $"{module.TypeName(definition.Type)}({members}){PartOf(definition.Type, part)}";
                case SpirvOp.Load:
                    Path path = module.PathOf(operands[0]);
                    return Loaded(definition, path with { Steps = [.. path.Steps, .. part.Select(number => new Step(number))] }, part, depth);
                case SpirvOp.Variable or SpirvOp.AccessChain or InBoundsAccessChain:
                    return Place(module.PathOf(id), depth);
                default:
                    if (part.Length == 1 && WorksByComponent(definition))
                    {
                        return Operation(definition, operands, part, depth);
                    }

                    return Operation(definition, operands, [], depth) + PartOf(definition.Type, part);
            }
        }

        private string Loaded(in SpirvInstruction load, in Path place, uint[] part, int depth)
        {
            SpirvInstruction root = module.Definition(place.Root);
            if (!throughMemory || root.Op != SpirvOp.Variable || (SpirvStorage)root.Operands[0] is not (SpirvStorage.Private or SpirvStorage.Function or SpirvStorage.Output))
            {
                return Place(place, depth);
            }

            Stored stored = module.LastStore(place, load.Position);
            switch (stored.Kind)
            {
                case StoreKind.Whole:
                    return Value(stored.Value, stored.Rest!, depth - 1);
                case StoreKind.Part when part.Length == 0 && module.Definition(load.Type).Op == SpirvOp.TypeVector:
                    // written component by component: each has its own last store
                    uint loaded = load.Result;
                    IEnumerable<string> components = Enumerable.Range(0, MemberCount(load.Type)).Select(component => Value(loaded, [(uint)component], depth - 1));
                    return $"{module.TypeName(load.Type)}({string.Join(", ", components)})";
                case StoreKind.None when root.Operands.Length == 1:
                    return Place(place, depth);
                case StoreKind.None when Array.TrueForAll(place.Steps, step => step.IsNumber): // still what it starts with
                    return Value(root.Operands[1], [.. place.Steps.Select(step => step.Number)], depth - 1);
                default:
                    return $"merge({Place(place, depth)})";
            }
        }

        /// <summary>Each component of the result comes from the same component of the operands, so <c>(a * b).x</c> is written
        /// <c>a.x * b.x</c>, whichever of the two the module has.</summary>
        private static bool WorksByComponent(in SpirvInstruction operation) => operation.Op switch
        {
            SpirvOp.ExtInst => (GlslStd450)operation.Operands[1] is not (GlslStd450.PackHalf2x16 or GlslStd450.UnpackHalf2x16) && Enum.IsDefined((GlslStd450)operation.Operands[1]),
            >= SpirvOp.ConvertFToU and <= SpirvOp.SMod or >= SpirvOp.IsNan and <= SpirvOp.DPdy => true,
            _ => false,
        };

        /// <param name="part">the component of the result to write, of an operation that works by component; empty: all</param>
        private string Operation(in SpirvInstruction operation, uint[] operands, uint[] part, int depth)
        {
            int components = part.Length == 0 ? 0 : MemberCount(operation.Type);

            // a scalar among vectors (a bit count, a condition) serves every component
            string Operand(uint id) => Value(id, components != 0 && MemberCount(module.Definition(id).Type) == components ? part : [], depth - 1);

            if (IdOperands(operation) is not { } isId)
            {
                return $"{NameOf(operation.Op)}({string.Join(", ", operands.Select(operand => "#" + Text(operand)))})"; // ids or numbers: not known
            }

            if (operation.Op == SpirvOp.ExtInst)
            {
                var instruction = (GlslStd450)operands[1];
                return $"{(Enum.IsDefined(instruction) ? instruction.ToString() : "Ext" + Text(operands[1]))}({string.Join(", ", operands[2..].Select(Operand))})";
            }

            if (operation.Op == Phi)
            {
                return $"Phi({string.Join(", ", operands.Where((_, index) => index % 2 == 0).Select(Operand))})"; // without the blocks they come from
            }

            string name = NameOf(operation.Op) + (operation.Op == SpirvOp.Bitcast ? $"<{module.TypeName(part.Length == 0 ? operation.Type : module.Definition(operation.Type).Operands[0])}>" : "");
            return $"{name}({string.Join(", ", operands.Select((operand, index) => isId(index) ? Operand(operand) : Text(operand)))})";
        }

        private string List(uint[] ids, int depth) => string.Join(", ", ids.Select(id => Value(id, [], depth - 1)));

        private string Number(in SpirvInstruction constant)
        {
            uint bits = constant.Operands[0];
            switch (module.TypeName(constant.Type))
            {
                case "float":
                    float number = BitConverter.UInt32BitsToSingle(bits);
                    return float.IsFinite(number) ? number.ToString("R", CultureInfo.InvariantCulture) : $"float(0x{bits:X8})";
                case "int":
                    return ((int)bits).ToString(CultureInfo.InvariantCulture);
                case "uint":
                    return Text(bits) + "u";
                default:
                    return string.Join(' ', constant.Operands.ToArray().Select(word => $"0x{word:X8}"));
            }
        }

        /// <summary>The components of a vector, the elements of an array or the members of a struct.</summary>
        private int MemberCount(uint type)
        {
            SpirvInstruction declaration = module.Definition(type);
            return declaration.Op switch
            {
                SpirvOp.TypeVector => (int)declaration.Operands[1],
                SpirvOp.TypeArray => (int)(module.ConstantBits(declaration.Operands[1]) ?? 0),
                SpirvOp.TypeStruct => declaration.Operands.Length,
                _ => 0,
            };
        }

        public string Place(in Path path, int depth)
        {
            SpirvInstruction root = module.Definition(path.Root);
            string name = root.Op == SpirvOp.Variable ? module.NameOf(path.Root) : NameOf(root.Op);
            return path.Steps.Length == 0 ? name : Walk(name, module.Pointee(path.Root), path.Steps, depth);
        }

        private string PartOf(uint type, uint[] part) => Walk("", type, [.. part.Select(number => new Step(number))], depth: 1);

        private string Walk(string name, uint type, Step[] steps, int depth)
        {
            foreach (Step step in steps)
            {
                string number = step.IsNumber ? Text(step.Number) : Value(step.Id, [], depth - 1);
                SpirvInstruction declaration = module.Definition(type);
                ReadOnlySpan<uint> operands = declaration.Operands;
                switch (declaration.Op)
                {
                    case SpirvOp.TypeVector:
                        name += step.IsNumber && step.Number < Components.Length ? "." + Components[(int)step.Number] : $"[{number}]";
                        type = operands[0];
                        break;
                    case SpirvOp.TypeArray or SpirvOp.TypeRuntimeArray:
                        name += $"[{number}]";
                        type = operands[0];
                        break;
                    case SpirvOp.TypeStruct when step.IsNumber && step.Number < operands.Length:
                        // a block of one array is that array, as GLSL writes it
                        if (module._memberBuiltIns.TryGetValue((type, step.Number), out uint builtIn))
                        {
                            name = BuiltInName(builtIn);
                        }
                        else if (operands.Length > 1)
                        {
                            name += $"[{number}]";
                        }

                        type = operands[(int)step.Number];
                        break;
                    default:
                        throw new InvalidDataException($"SPIR-V: a step into a {module.TypeName(type)}");
                }
            }

            return name;
        }
    }
}
