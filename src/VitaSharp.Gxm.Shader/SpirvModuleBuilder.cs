using System.Runtime.InteropServices;

namespace VitaSharp.Core.Gxm.Shader;

/// <summary>The SPIR-V instructions the emitter writes (numbers of the SPIR-V 1.0 specification).</summary>
internal enum SpirvOp : ushort
{
    Extension = 10,
    ExtInstImport = 11,
    ExtInst = 12,
    MemoryModel = 14,
    EntryPoint = 15,
    ExecutionMode = 16,
    Capability = 17,
    TypeVoid = 19,
    TypeBool = 20,
    TypeInt = 21,
    TypeFloat = 22,
    TypeVector = 23,
    TypeImage = 25,
    TypeSampledImage = 27,
    TypeArray = 28,
    TypeRuntimeArray = 29,
    TypeStruct = 30,
    TypePointer = 32,
    TypeFunction = 33,
    ConstantTrue = 41,
    ConstantFalse = 42,
    Constant = 43,
    ConstantComposite = 44,
    Function = 54,
    FunctionEnd = 56,
    Variable = 59,
    Load = 61,
    Store = 62,
    AccessChain = 65,
    ArrayLength = 68,
    Decorate = 71,
    MemberDecorate = 72,
    CompositeConstruct = 80,
    CompositeExtract = 81,
    ImageSampleImplicitLod = 87,
    ImageSampleExplicitLod = 88,
    ImageSampleProjImplicitLod = 91,
    ImageFetch = 95,
    ImageGather = 96,
    ImageRead = 98,
    ImageWrite = 99,
    Image = 100,
    ImageQuerySizeLod = 103,
    ImageQueryLod = 105,
    ConvertFToU = 109,
    ConvertFToS = 110,
    ConvertSToF = 111,
    ConvertUToF = 112,
    Bitcast = 124,
    SNegate = 126,
    FNegate = 127,
    IAdd = 128,
    FAdd = 129,
    ISub = 130,
    FSub = 131,
    IMul = 132,
    FMul = 133,
    FDiv = 136,
    Dot = 148,
    IsNan = 156,
    LogicalOr = 166,
    LogicalAnd = 167,
    LogicalNot = 168,
    Select = 169,
    IEqual = 170,
    INotEqual = 171,
    UGreaterThan = 172,
    SGreaterThan = 173,
    UGreaterThanEqual = 174,
    SGreaterThanEqual = 175,
    ULessThan = 176,
    SLessThan = 177,
    ULessThanEqual = 178,
    SLessThanEqual = 179,
    FOrdEqual = 180,
    FUnordNotEqual = 183,
    FOrdLessThan = 184,
    FOrdGreaterThan = 186,
    FOrdLessThanEqual = 188,
    FOrdGreaterThanEqual = 190,
    ShiftRightLogical = 194,
    ShiftRightArithmetic = 195,
    ShiftLeftLogical = 196,
    BitwiseOr = 197,
    BitwiseXor = 198,
    BitwiseAnd = 199,
    Not = 200,
    BitFieldInsert = 201,
    BitFieldSExtract = 202,
    BitFieldUExtract = 203,
    DPdx = 207,
    DPdy = 208,
    LoopMerge = 246,
    SelectionMerge = 247,
    Label = 248,
    Branch = 249,
    BranchConditional = 250,
    Kill = 252,
    Return = 253,
    Unreachable = 255,
    BeginInvocationInterlock = 5364,
    EndInvocationInterlock = 5365,
}

/// <summary>The GLSL.std.450 extended instructions the emitter uses.</summary>
internal enum GlslStd450 : uint
{
    Round = 1,
    FAbs = 4,
    SAbs = 5,
    Floor = 8,
    Fract = 10,
    Exp2 = 29,
    Log2 = 30,
    InverseSqrt = 32,
    FMin = 37,
    UMin = 38,
    SMin = 39,
    FMax = 40,
    UMax = 41,
    SMax = 42,
    FClamp = 43,
    Fma = 50,
    PackHalf2x16 = 58,
    UnpackHalf2x16 = 62,
}

internal enum SpirvStorage : uint
{
    UniformConstant = 0,
    Input = 1,
    Uniform = 2,
    Output = 3,
    Private = 6,
    Function = 7,
    PushConstant = 9,
}

/// <summary>
/// Builds one SPIR-V 1.0 module: the sections in the order the specification asks for, each type and constant declared
/// once. <see cref="Reset"/> starts the next module in the same buffers.
/// </summary>
internal sealed partial class SpirvModuleBuilder
{
    private const uint Magic = 0x07230203, Version10 = 0x00010000;

    /// <summary>A growing run of words; clearing it keeps the memory.</summary>
    private sealed class WordBuffer
    {
        private uint[] _words = new uint[256];

        public int Count { get; private set; }

        public ReadOnlySpan<uint> Words => _words.AsSpan(0, Count);

        public void Clear() => Count = 0;

        public void Write(SpirvOp op, ReadOnlySpan<uint> operands)
        {
            int length = operands.Length + 1;
            if (Count + length > _words.Length)
            {
                Array.Resize(ref _words, Math.Max(_words.Length * 2, Count + length));
            }

            _words[Count] = (uint)length << 16 | (uint)op;
            operands.CopyTo(_words.AsSpan(Count + 1));
            Count += length;
        }
    }

    /// <summary>A type or constant: what tells it from every other (a composite constant repeats its constituent
    /// <paramref name="B"/> times).</summary>
    private readonly record struct Declaration(SpirvOp Op, uint Type, uint A = 0, uint B = 0);

    private readonly WordBuffer _capabilities = new();
    private readonly WordBuffer _extensions = new();
    private readonly WordBuffer _header = new(); // extended instructions, memory model, entry point, execution modes
    private readonly WordBuffer _decorations = new();
    private readonly WordBuffer _globals = new();
    private readonly WordBuffer _locals = new();
    private readonly WordBuffer _body = new();
    private readonly WordBuffer[] _sections;
    private readonly Dictionary<Declaration, uint> _declared = [];
    private readonly List<uint> _interface = [];
    private readonly List<uint> _executionModes = [];
    private uint _nextId;
    private uint _glslStd450;

    public SpirvModuleBuilder()
    {
        _sections = [_capabilities, _extensions, _header, _decorations, _globals, _locals, _body];
        Reset();
    }

    public void Reset()
    {
        foreach (WordBuffer section in _sections)
        {
            section.Clear();
        }

        _declared.Clear();
        _interface.Clear();
        _executionModes.Clear();
        _nextId = 1;
        _glslStd450 = NewId();
    }

    public uint NewId() => _nextId++;

    public void Capability(uint capability) => _capabilities.Write(SpirvOp.Capability, [capability]);

    public void Extension(ReadOnlySpan<byte> name)
    {
        // a string operand is UTF-8, zero-terminated, padded to a whole word
        uint[] words = new uint[name.Length / sizeof(uint) + 1];
        name.CopyTo(MemoryMarshal.AsBytes(words.AsSpan()));
        _extensions.Write(SpirvOp.Extension, words);
    }

    public void ExecutionMode(uint mode) => _executionModes.Add(mode);

    public void Decorate(uint target, params ReadOnlySpan<uint> decoration) => _decorations.Write(SpirvOp.Decorate, [target, .. decoration]);

    private uint Declare(in Declaration declaration, params ReadOnlySpan<uint> operands)
    {
        if (_declared.TryGetValue(declaration, out uint id))
        {
            return id;
        }

        id = NewId();
        _declared.Add(declaration, id);
        bool typed = declaration.Type != 0; // a constant
        _globals.Write(declaration.Op, typed ? [declaration.Type, id, .. operands] : [id, .. operands]);
        return id;
    }

    /// <summary>The type of <paramref name="count"/> components of <paramref name="kind"/> (f/i/u/b).</summary>
    public uint Type(char kind, int count)
    {
        uint scalar = kind switch
        {
            'f' => Declare(new Declaration(SpirvOp.TypeFloat, 0, 32), 32),
            'i' => Declare(new Declaration(SpirvOp.TypeInt, 0, 32, 1), 32, 1),
            'u' => Declare(new Declaration(SpirvOp.TypeInt, 0, 32, 0), 32, 0),
            _ => Declare(new Declaration(SpirvOp.TypeBool, 0)),
        };
        return count == 1 ? scalar : Declare(new Declaration(SpirvOp.TypeVector, 0, scalar, (uint)count), scalar, (uint)count);
    }

    public uint ArrayType(uint element, int length)
    {
        uint size = Constant('u', (uint)length);
        return Declare(new Declaration(SpirvOp.TypeArray, 0, element, size), element, size);
    }

    /// <summary>A block of <paramref name="floats"/> floats, four bytes apart (called once per module).</summary>
    public uint FloatBlockType(int floats)
    {
        const uint Block = 2, Offset = 35;
        uint[] members = new uint[floats];
        Array.Fill(members, Type('f', 1));
        uint id = NewId();
        _globals.Write(SpirvOp.TypeStruct, [id, .. members]);
        Decorate(id, Block);
        for (uint member = 0; member < floats; member++)
        {
            _decorations.Write(SpirvOp.MemberDecorate, [id, member, Offset, member * 4]);
        }

        return id;
    }

    public uint PointerType(SpirvStorage storage, uint pointee) =>
        Declare(new Declaration(SpirvOp.TypePointer, 0, (uint)storage, pointee), (uint)storage, pointee);

    public uint Constant(char kind, uint bits)
    {
        uint type = Type(kind, 1);
        return Declare(new Declaration(SpirvOp.Constant, type, bits), bits);
    }

    /// <summary>A vector or array constant whose <paramref name="count"/> constituents are all <paramref name="constituent"/>.</summary>
    public uint RepeatedConstant(uint type, uint constituent, int count)
    {
        uint[] constituents = new uint[count];
        Array.Fill(constituents, constituent);
        return Declare(new Declaration(SpirvOp.ConstantComposite, type, constituent, (uint)count), constituents);
    }

    /// <summary>A module variable; the stage's inputs and outputs join the entry point's interface.</summary>
    public uint GlobalVariable(SpirvStorage storage, uint type)
    {
        uint pointer = PointerType(storage, type);
        uint id = NewId();
        _globals.Write(SpirvOp.Variable, [pointer, id, (uint)storage]);
        if (storage is SpirvStorage.Input or SpirvStorage.Output)
        {
            _interface.Add(id);
        }

        return id;
    }

    /// <summary>The storage buffer of uints at <paramref name="binding"/> of set 0, read only (once per binding).</summary>
    public uint StorageBuffer(int binding)
    {
        const uint BufferBlock = 3, ArrayStride = 6, Restrict = 19, NonWritable = 24, Binding = 33, DescriptorSet = 34, Offset = 35;
        var block = new Declaration(SpirvOp.TypeStruct, 0, (uint)SpirvOp.TypeRuntimeArray);
        if (!_declared.TryGetValue(block, out uint type))
        {
            uint element = Type('u', 1);
            uint array = Declare(new Declaration(SpirvOp.TypeRuntimeArray, 0, element), element);
            Decorate(array, ArrayStride, sizeof(uint));
            type = Declare(block, array);
            Decorate(type, BufferBlock);
            _decorations.Write(SpirvOp.MemberDecorate, [type, 0, NonWritable]);
            _decorations.Write(SpirvOp.MemberDecorate, [type, 0, Offset, 0]);
        }

        uint variable = GlobalVariable(SpirvStorage.Uniform, type);
        Decorate(variable, Restrict);
        Decorate(variable, DescriptorSet, 0);
        Decorate(variable, Binding, (uint)binding);
        return variable;
    }

    /// <summary>A variable of main.</summary>
    public uint LocalVariable(uint type)
    {
        uint pointer = PointerType(SpirvStorage.Function, type);
        uint id = NewId();
        _locals.Write(SpirvOp.Variable, [pointer, id, (uint)SpirvStorage.Function]);
        return id;
    }

    /// <summary>An instruction of main with a result.</summary>
    public uint Emit(SpirvOp op, uint type, params ReadOnlySpan<uint> operands)
    {
        uint id = NewId();
        _body.Write(op, [type, id, .. operands]);
        return id;
    }

    public uint EmitExtended(GlslStd450 instruction, uint type, params ReadOnlySpan<uint> operands) =>
        Emit(SpirvOp.ExtInst, type, [_glslStd450, (uint)instruction, .. operands]);

    /// <summary>An instruction of main without a result.</summary>
    public void EmitStatement(SpirvOp op, params ReadOnlySpan<uint> operands) => _body.Write(op, operands);

    /// <summary>The finished module, with main as its only function.</summary>
    /// <param name="returns">the end of main is reached (false: its last block already ended)</param>
    /// <param name="writesDepth">a fragment program that writes its depth</param>
    public byte[] Build(bool vertex, bool returns = true, bool writesDepth = false)
    {
        const uint LogicalAddressing = 0, Glsl450 = 1, Vertex = 0, Fragment = 4, OriginUpperLeft = 7, DepthReplacing = 12;
        uint voidType = Declare(new Declaration(SpirvOp.TypeVoid, 0));
        uint functionType = Declare(new Declaration(SpirvOp.TypeFunction, 0, voidType), voidType);
        uint main = NewId(), entry = NewId();
        // a string operand is UTF-8, zero-terminated, padded to a whole word
        _header.Write(SpirvOp.ExtInstImport, [_glslStd450, .. MemoryMarshal.Cast<byte, uint>("GLSL.std.450\0\0\0\0"u8)]);
        _header.Write(SpirvOp.MemoryModel, [LogicalAddressing, Glsl450]);
        _header.Write(SpirvOp.EntryPoint, [vertex ? Vertex : Fragment, main, .. MemoryMarshal.Cast<byte, uint>("main\0\0\0\0"u8), .. _interface]);
        if (!vertex)
        {
            _header.Write(SpirvOp.ExecutionMode, [main, OriginUpperLeft]);
        }

        foreach (uint mode in _executionModes)
        {
            _header.Write(SpirvOp.ExecutionMode, [main, mode]);
        }

        if (writesDepth)
        {
            _header.Write(SpirvOp.ExecutionMode, [main, DepthReplacing]);
        }

        _globals.Write(SpirvOp.Function, [voidType, main, 0, functionType]);
        _globals.Write(SpirvOp.Label, [entry]);
        if (returns)
        {
            _body.Write(SpirvOp.Return, []);
        }

        _body.Write(SpirvOp.FunctionEnd, []);

        ReadOnlySpan<uint> preamble = [Magic, Version10, 0, _nextId, 0];
        byte[] module = new byte[(preamble.Length + _sections.Sum(section => section.Count)) * sizeof(uint)];
        Span<uint> output = MemoryMarshal.Cast<byte, uint>(module.AsSpan());
        preamble.CopyTo(output);
        output = output[preamble.Length..];
        foreach (WordBuffer section in _sections)
        {
            section.Words.CopyTo(output);
            output = output[section.Count..];
        }

        return module;
    }
}
