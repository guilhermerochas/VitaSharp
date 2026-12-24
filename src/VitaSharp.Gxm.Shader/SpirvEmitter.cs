namespace VitaSharp.Core.Gxm.Shader;

/// <summary>
/// Keeps the operations of the program and writes them as SPIR-V, the way glslang's unoptimised output has them (register
/// banks as private arrays, a load and a store per statement). The register banks' sizes are known only at the end of the
/// translation: the statements are recorded and written by <see cref="Build"/>. What has no operation does not cost the
/// shader: it is left out, reads zero and is a warning (<see cref="LeftOut"/>). What leaves the shader without a module is
/// in <see cref="Unsupported"/>.
/// </summary>
internal sealed partial class SpirvEmitter : IShaderEmitter
{
    private const int RenderInfoFields = (int)RenderInfoField.FaceCull + 1;

    private enum StatementKind : byte
    {
        Assign,
        ClearBank,
        CopyUniform,
        If,
        Else,
        EndIf,
        Loop,
        EndLoop,
        Break,
        Continue,
        Discard,
        BeginPixelInterlock,
        EndPixelInterlock,
        ClearIndexRegisters,
        StoreMemory,
        UpdateWord,
        AssignBySwitch,
    }

    private readonly record struct Statement(StatementKind Kind, ShaderExpression? Target = null, ShaderExpression? Value = null, Bank Bank = default, UniformWord Uniform = default,
        WordUpdate Update = default);

    private readonly record struct Variable(uint Id, SpirvStorage Storage);

    [ThreadStatic]
    private static SpirvModuleBuilder? s_builder;

    private readonly List<Statement> _statements = [];
    private readonly List<ShaderExpression> _temporaries = [];
    private readonly SortedSet<string> _notCovered = new(StringComparer.Ordinal);
    private readonly SortedSet<string> _leftOut = new(StringComparer.Ordinal);
    private int _clipDistances;

    // while building
    private readonly Dictionary<(ShaderOp Op, uint Data), Variable> _variables = [];
    private readonly Dictionary<ShaderExpression, uint> _values = []; // of the current statement
    private readonly Dictionary<uint, ShaderExpression> _constantTemporaries = []; // by temporary: its only value
    private readonly Dictionary<int, (uint Variable, uint Length)> _uniformBuffers = []; // by binding; length 0: not asked yet
    private SpirvModuleBuilder _module = null!;

    public int Depth { get; private set; } = 1;

    public string Context { get; set; } = "";

    /// <summary>A statement uses a value unpacked from two halves (<see cref="ShaderOp.UnpackHalf"/>).</summary>
    public bool UnpacksHalves { get; private set; }

    /// <summary>Everything that leaves this shader without a module, in alphabetical order, or null while nothing does.</summary>
    public string? Unsupported => _notCovered.Count == 0 ? null : string.Join(" + ", _notCovered);

    /// <summary>Notes why the shader gets no module (each reason once).</summary>
    public void NotCovered(string reason) => _notCovered.Add(reason);

    /// <summary>The warnings about what the module does not have: the program's other instructions are all there.</summary>
    public IReadOnlyCollection<string> LeftOut => _leftOut;

    /// <summary>Notes that something the program does has no operation.</summary>
    private void LeaveOut() => _leftOut.Add($"{Context}: a part with no operation is left out (0)");

    /// <summary>Notes what the statement being written uses.</summary>
    private void Use(Val value) => UnpacksHalves |= value.UnpacksHalf;

    private static bool AnyUnpacksHalf(ReadOnlySpan<Val> values)
    {
        foreach (Val value in values)
        {
            if (value.UnpacksHalf)
            {
                return true;
            }
        }

        return false;
    }

    private static Val Name(char kind, int count) => new(kind, count) { IsName = true };

    /// <summary>The operation of <paramref name="value"/> as <paramref name="count"/> components of <paramref name="kind"/>;
    /// zero, with a warning, when it has none.</summary>
    private ShaderExpression NodeOf(Val value, char kind, int count)
    {
        if (value.Node is { } node && node.Count == count && Fitted(node, kind) is { } fitted)
        {
            return fitted;
        }

        LeaveOut();
        return Filled(0, kind, count);
    }

    /// <summary><paramref name="node"/> as <paramref name="kind"/>, with the conversions GLSL makes by itself (an integer to
    /// float, an int to uint), or null when it has none for it.</summary>
    private static ShaderExpression? Fitted(ShaderExpression node, char kind)
    {
        if (node.Kind == kind)
        {
            return node;
        }

        bool converts = (node.Kind, kind) is ('i', 'f') or ('u', 'f') or ('i', 'u');
        return converts ? new ShaderExpression(ShaderOp.Convert, kind, node.Count, [node]) : null;
    }

    /// <summary>The constant with <paramref name="bits"/> in every component.</summary>
    private static ShaderExpression Filled(uint bits, char kind, int count)
    {
        var scalar = new ShaderExpression(ShaderOp.Constant, kind, 1, [], bits);
        return count <= 1 ? scalar : new ShaderExpression(ShaderOp.Splat, kind, count, [scalar]);
    }

    private static Val With(Val value, ShaderOp op, ShaderExpression[] args, uint data = 0, int index = 0) =>
        value with { Node = new ShaderExpression(op, value.K, value.N, args, data, index) };

    /// <summary>The operations of <paramref name="values"/>, or null when one of them has none.</summary>
    private static ShaderExpression[]? Nodes(ReadOnlySpan<Val> values)
    {
        var nodes = new ShaderExpression[values.Length];
        for (int i = 0; i < nodes.Length; i++)
        {
            if (values[i].Node is not { } node)
            {
                return null;
            }

            nodes[i] = node;
        }

        return nodes;
    }

    public Val Constant(char kind, uint bits, bool isName = true) => With(new Val(kind, 1) { IsName = isName }, ShaderOp.Constant, [], bits);

    public Val Apply(ShaderOp op, char kind, int count, params ReadOnlySpan<Val> args)
    {
        var result = new Val(kind, count) { UnpacksHalf = op == ShaderOp.UnpackHalf || AnyUnpacksHalf(args) };
        return Nodes(args) is { } nodes && (!MixesTypes(op, args) || Unify(op, result, nodes)) ? With(result, op, nodes) : result;
    }

    /// <summary>GLSL spreads a scalar operand over a vector one, converts an int one to uint and takes the first component
    /// in <c>int(vector)</c>: SPIR-V wants those written (<see cref="Unify"/>).</summary>
    private static bool MixesTypes(ShaderOp op, ReadOnlySpan<Val> args)
    {
        if (op is ShaderOp.SignedShiftRight or ShaderOp.SignedSubtract)
        {
            return args[0].N != 1 || args[1].N != 1;
        }

        if (op is ShaderOp.ExtractBits or ShaderOp.InsertBits)
        {
            return false; // the offset and the count are always int scalars
        }

        if (op == ShaderOp.Select)
        {
            return args[1].N != args[0].N || MixesTypes(ShaderOp.Equal, args[1..]);
        }

        foreach (Val arg in args)
        {
            if (arg.N != args[0].N || (arg.K != args[0].K && op is not (ShaderOp.ShiftLeft or ShaderOp.ShiftRight)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Gives the operands of an operation that mixes types one kind and one count, as GLSL does; false when GLSL has no
    /// such operation.</summary>
    private static bool Unify(ShaderOp op, Val result, ShaderExpression[] nodes)
    {
        if (op is ShaderOp.SignedShiftRight or ShaderOp.SignedSubtract)
        {
            for (int i = 0; i < nodes.Length; i++)
            {
                nodes[i] = nodes[i].Count == 1 ? nodes[i] : new ShaderExpression(ShaderOp.Component, nodes[i].Kind, 1, [nodes[i]]);
            }

            return result.N == 1;
        }

        int first = op == ShaderOp.Select ? 1 : 0; // the condition keeps its kind
        bool shift = op is ShaderOp.ShiftLeft or ShaderOp.ShiftRight; // so does the number of bits
        int count = nodes.Max(node => node.Count);
        char kind = nodes[first].Kind;
        foreach (ShaderExpression node in nodes.AsSpan(first + 1))
        {
            kind = shift || Fitted(node, kind) != null ? kind : node.Kind;
        }

        bool compares = result.K == 'b';
        if ((!compares && result.K != kind) || (op != ShaderOp.Dot && result.N != count))
        {
            return false;
        }

        for (int i = 0; i < nodes.Length; i++)
        {
            bool keepsKind = i < first || (shift && i > 0);
            if ((keepsKind ? nodes[i] : Fitted(nodes[i], kind)) is not { } node || (node.Count != 1 && node.Count != count))
            {
                return false;
            }

            nodes[i] = node.Count == count ? node : new ShaderExpression(ShaderOp.Splat, node.Kind, count, [node]);
        }

        return true;
    }

    public Val Convert(Val value, char kind)
    {
        var result = new Val(kind, value.N) { UnpacksHalf = value.UnpacksHalf };
        if (value.Node is not { } node)
        {
            return result;
        }

        if (node.Kind != 'b')
        {
            return With(result, ShaderOp.Convert, [node]);
        }

        // a bool is the number 1 or 0
        uint one = kind == 'f' ? BitConverter.SingleToUInt32Bits(1f) : 1;
        return kind == 'b' ? result with { Node = node } : With(result, ShaderOp.Select, [node, Filled(one, kind, node.Count), Filled(0, kind, node.Count)]);
    }

    public Val Splat(Val scalar, int count)
    {
        if (count == 1)
        {
            return scalar;
        }

        var result = new Val(scalar.K, count) { UnpacksHalf = scalar.UnpacksHalf };
        return count > 1 && scalar.Node is { } node ? With(result, ShaderOp.Splat, [node]) : result;
    }

    public Val Compose(IReadOnlyList<Val> components, char kind)
    {
        Val[] parts = [.. components];
        var result = new Val(kind, parts.Length) { IsName = parts.Length == 1 && parts[0].IsName, UnpacksHalf = AnyUnpacksHalf(parts) };
        if (Nodes(parts) is not { } nodes)
        {
            return result;
        }

        for (int i = 0; i < nodes.Length; i++)
        {
            if (nodes[i].Count != 1 || Fitted(nodes[i], kind) is not { } component)
            {
                return result;
            }

            nodes[i] = component;
        }

        return nodes.Length == 1 ? result with { Node = nodes[0] } : With(result, ShaderOp.Compose, nodes);
    }

    public Val Component(Val value, int index)
    {
        if (value.N == 1)
        {
            return value;
        }

        ArgumentOutOfRangeException.ThrowIfZero(value.N, nameof(value)); // the program is refused, not drawn with a made up value
        var result = new Val(value.K, 1) { IsName = value.IsName, UnpacksHalf = value.UnpacksHalf };
        return value.Node is { } node ? With(result, ShaderOp.Component, [node], index: Math.Min(index, value.N - 1)) : result;
    }

    public Val Word(Bank bank, int word) => With(Name('f', 1), ShaderOp.Word, [], (uint)bank, word);

    public Val Input(int location, char kind, int count, bool centroid) =>
        With(Name(kind, count), ShaderOp.Input, [], (uint)location, centroid ? 1 : 0);

    public Val Output(int location, char kind = 'f', int count = 4) =>
        With(Name(kind, count), ShaderOp.Output, [], (uint)location);

    public Val BuiltIn(ShaderBuiltIn builtIn)
    {
        Val value = builtIn switch
        {
            ShaderBuiltIn.Position or ShaderBuiltIn.FragCoord => Name('f', 4),
            ShaderBuiltIn.PointCoord => Name('f', 2),
            ShaderBuiltIn.PointSize or ShaderBuiltIn.FragDepth => Name('f', 1),
            ShaderBuiltIn.FrontFacing => Name('b', 1),
            _ => Name('i', 1),
        };
        return With(value, ShaderOp.BuiltIn, [], (uint)builtIn);
    }

    public Val ClipDistance(int index)
    {
        _clipDistances = Math.Max(_clipDistances, index + 1);
        return With(Name('f', 1), ShaderOp.ClipDistance, [], index: index);
    }

    public Val RenderInfo(RenderInfoField field) => With(Name('f', 1), ShaderOp.RenderInfo, [], index: (int)field);

    public Val Declare(Val value)
    {
        Val declared = With(Name(value.K, value.N), ShaderOp.Temporary, [], (uint)_temporaries.Count);
        _temporaries.Add(declared.Node!);
        Record(declared, value);
        return declared;
    }

    public void Assign(Val target, Val value) => Record(target, value);

    private void Record(Val target, Val value)
    {
        Use(target);
        Use(value);
        if (target.Node is { } to)
        {
            _statements.Add(new Statement(StatementKind.Assign, to, NodeOf(value, to.Kind, to.Count)));
        }
        else
        {
            LeaveOut();
        }
    }

    public void ClearBank(Bank bank) => _statements.Add(new Statement(StatementKind.ClearBank, Bank: bank));

    public void CopyUniforms(int firstWord, IReadOnlyList<UniformWord> words)
    {
        for (int i = 0; i < words.Count; i++)
        {
            _statements.Add(new Statement(StatementKind.CopyUniform, Word(Bank.SecAttr, firstWord + i).Node, Uniform: words[i]));
        }
    }

    // ------------------------------------------------------------------ SPIR-V

    /// <summary>The module, or null when the shader gets none (<see cref="Unsupported"/>).</summary>
    /// <param name="bankSizes">vec4 registers of each bank</param>
    /// <param name="earlyTests">the fragment's depth and stencil tests run before it (a program that stores to memory)</param>
    public byte[]? Build(bool vertex, IReadOnlyDictionary<Bank, int> bankSizes, bool earlyTests = false)
    {
        const uint ShaderCapability = 1, ClipDistanceCapability = 32;
        if (_notCovered.Count > 0)
        {
            return null;
        }

        _module = s_builder ??= new SpirvModuleBuilder();
        _module.Reset();
        _module.Capability(ShaderCapability);
        if (_clipDistances > 0)
        {
            _module.Capability(ClipDistanceCapability);
        }

        DeclareImageQueries();
        DeclarePixelAccess();

        foreach ((Bank bank, int size) in bankSizes)
        {
            uint type = _module.ArrayType(_module.Type('f', 4), size);
            _variables[(ShaderOp.Word, (uint)bank)] = new Variable(_module.GlobalVariable(SpirvStorage.Private, type), SpirvStorage.Private);
        }

        FindConstantTemporaries();
        foreach (ShaderExpression temporary in _temporaries)
        {
            if (_constantTemporaries.ContainsKey(temporary.Data))
            {
                continue;
            }

            uint type = _module.Type(temporary.Kind, temporary.Count);
            _variables[(ShaderOp.Temporary, temporary.Data)] = new Variable(_module.LocalVariable(type), SpirvStorage.Function);
        }

        // these two start at zero
        Clear(Bank.PrimAttr, bankSizes);
        Clear(Bank.SecAttr, bankSizes);
        ClearPredicates();
        foreach (Statement statement in _statements)
        {
            _values.Clear();
            if (BuildFlow(statement))
            {
                continue;
            }

            switch (statement.Kind)
            {
                case StatementKind.Assign:
                    if (statement.Target!.Op == ShaderOp.Temporary && _constantTemporaries.ContainsKey(statement.Target.Data))
                    {
                        break;
                    }

                    if (BuildInto(statement.Target!, statement.Value!))
                    {
                        break;
                    }

                    uint value = Evaluate(statement.Value!);
                    _module.EmitStatement(SpirvOp.Store, Pointer(statement.Target!), value);
                    break;
                case StatementKind.ClearBank:
                    Clear(statement.Bank, bankSizes);
                    break;
                case StatementKind.CopyUniform:
                    CopyUniform(statement.Target!, statement.Uniform);
                    break;
                case StatementKind.BeginPixelInterlock:
                    _module.EmitStatement(SpirvOp.BeginInvocationInterlock);
                    break;
                case StatementKind.EndPixelInterlock:
                    StorePixel(statement.Value!);
                    break;
                case StatementKind.ClearIndexRegisters:
                    BuildClearIndexRegisters();
                    break;
                case StatementKind.StoreMemory:
                    BuildStoreMemory(statement.Target!, statement.Value!);
                    break;
                case StatementKind.UpdateWord:
                    BuildUpdateWord(statement);
                    break;
                case StatementKind.AssignBySwitch:
                    BuildAssignBySwitch(statement.Target!, statement.Value!);
                    break;
                default:
                    throw new InvalidOperationException($"no SPIR-V for {statement.Kind}");
            }
        }

        return _module.Build(vertex, returns: !_ended, writesDepth: _variables.ContainsKey((ShaderOp.BuiltIn, (uint)ShaderBuiltIn.FragDepth)), earlyTests);
    }

    /// <summary>The temporaries written once, as a whole, with a constant (a number of the constant table read by its bits, a
    /// memory word without uniform data): the
    /// constant itself is used where they are read, not a variable that only holds it. One written again, in part or by any
    /// other statement keeps its variable.</summary>
    private void FindConstantTemporaries()
    {
        _constantTemporaries.Clear();
        var writes = new Dictionary<uint, int>();
        foreach (Statement statement in _statements)
        {
            if (statement.Target is not { } target)
            {
                continue;
            }

            ShaderExpression written = target.Op == ShaderOp.Component && target.Args.Length > 0 ? target.Args[0] : target;
            if (written.Op != ShaderOp.Temporary)
            {
                continue;
            }

            writes[written.Data] = writes.GetValueOrDefault(written.Data) + 1;
            // a word of memory read without uniform data is fetchMemory's 0
            if (statement.Kind == StatementKind.Assign && ReferenceEquals(target, written) && statement.Value is { } constant
                && (constant.Op == ShaderOp.Constant || (constant.Op == ShaderOp.MemoryWord && !_hasUniforms))
                && constant.Kind == written.Kind && constant.Count == written.Count)
            {
                _constantTemporaries[written.Data] = constant;
            }
        }

        foreach ((uint temporary, int count) in writes)
        {
            if (count != 1)
            {
                _constantTemporaries.Remove(temporary);
            }
        }
    }

    /// <summary>The copies stand before everything else of main, so a buffer's length is asked once for all of them.</summary>
    private void CopyUniform(ShaderExpression target, in UniformWord word)
    {
        uint pointer = Pointer(target), zero = _module.Constant('f', 0);
        if (word.Missing)
        {
            _module.EmitStatement(SpirvOp.Store, pointer, zero);
            return;
        }

        (uint Variable, uint Length) buffer = BufferAt(word.Binding);
        if (word.Checked && buffer.Length == 0)
        {
            buffer.Length = _module.Emit(SpirvOp.ArrayLength, _module.Type('u', 1), buffer.Variable, 0);
        }

        _uniformBuffers[word.Binding] = buffer;
        (uint Else, uint Merge, bool InElse) branch = default;
        if (word.Checked)
        {
            uint inside = _module.Emit(SpirvOp.ULessThan, _module.Type('b', 1), _module.Constant('u', (uint)word.Word), buffer.Length);
            branch = OpenBranch(inside);
        }

        uint bits = LoadBufferWord(buffer.Variable, word.Word);
        _module.EmitStatement(SpirvOp.Store, pointer, _module.Emit(SpirvOp.Bitcast, _module.Type('f', 1), bits));
        if (word.Checked)
        {
            _module.EmitStatement(SpirvOp.Branch, branch.Merge);
            _module.EmitStatement(SpirvOp.Label, branch.Else);
            _module.EmitStatement(SpirvOp.Store, pointer, zero);
            CloseBranch(branch with { InElse = true });
        }
    }

    private (uint Else, uint Merge, bool InElse) OpenBranch(uint condition)
    {
        uint then = _module.NewId(), otherwise = _module.NewId(), merge = _module.NewId();
        _module.EmitStatement(SpirvOp.SelectionMerge, merge, 0);
        _module.EmitStatement(SpirvOp.BranchConditional, condition, then, otherwise);
        _module.EmitStatement(SpirvOp.Label, then);
        return (otherwise, merge, false);
    }

    private void CloseBranch((uint Else, uint Merge, bool InElse) branch)
    {
        _module.EmitStatement(SpirvOp.Branch, branch.Merge);
        if (!branch.InElse)
        {
            _module.EmitStatement(SpirvOp.Label, branch.Else);
            _module.EmitStatement(SpirvOp.Branch, branch.Merge);
        }

        _module.EmitStatement(SpirvOp.Label, branch.Merge);
    }

    private void Clear(Bank bank, IReadOnlyDictionary<Bank, int> bankSizes)
    {
        uint vector = _module.Type('f', 4);
        uint zero = _module.RepeatedConstant(vector, _module.Constant('f', 0), 4);
        uint zeros = _module.RepeatedConstant(_module.ArrayType(vector, bankSizes[bank]), zero, bankSizes[bank]);
        _module.EmitStatement(SpirvOp.Store, _variables[(ShaderOp.Word, (uint)bank)].Id, zeros);
    }

    /// <summary>The variable a leaf names, declared with its decorations the first time.</summary>
    private Variable VariableOf(ShaderExpression leaf)
    {
        const uint BuiltInDecoration = 11, Centroid = 16, Location = 30, ClipDistanceBuiltIn = 3;
        (ShaderOp Op, uint Data) key = (leaf.Op, leaf.Data);
        if (_variables.TryGetValue(key, out Variable variable))
        {
            return variable;
        }

        uint type = leaf.Op switch
        {
            ShaderOp.ClipDistance => _module.ArrayType(_module.Type('f', 1), _clipDistances),
            ShaderOp.RenderInfo => _module.FloatBlockType(RenderInfoFields),
            _ => _module.Type(leaf.Kind, leaf.Count),
        };
        SpirvStorage storage = leaf.Op switch
        {
            ShaderOp.Input => SpirvStorage.Input,
            ShaderOp.RenderInfo => SpirvStorage.PushConstant,
            ShaderOp.Global => SpirvStorage.Private,
            ShaderOp.BuiltIn when (ShaderBuiltIn)leaf.Data is not (ShaderBuiltIn.Position or ShaderBuiltIn.PointSize or ShaderBuiltIn.FragDepth) => SpirvStorage.Input,
            _ => SpirvStorage.Output,
        };
        variable = new Variable(_module.GlobalVariable(storage, type), storage);
        _variables.Add(key, variable);
        switch (leaf.Op)
        {
            case ShaderOp.Input:
            case ShaderOp.Output:
                _module.Decorate(variable.Id, Location, leaf.Data);
                if (leaf.Op == ShaderOp.Input && leaf.Index != 0)
                {
                    _module.Decorate(variable.Id, Centroid);
                }

                break;
            case ShaderOp.BuiltIn:
                _module.Decorate(variable.Id, BuiltInDecoration, leaf.Data);
                break;
            case ShaderOp.ClipDistance:
                _module.Decorate(variable.Id, BuiltInDecoration, ClipDistanceBuiltIn);
                break;
        }

        return variable;
    }

    /// <summary>A pointer to what an expression names: a variable, a register word or a component of a variable.</summary>
    private uint Pointer(ShaderExpression target)
    {
        if (target.Op is >= ShaderOp.IndexRegister and <= ShaderOp.MemoryQuad)
        {
            return IndexedPointer(target);
        }

        Variable variable = VariableOf(target.Op == ShaderOp.Component ? target.Args[0] : target);
        uint pointer = _module.PointerType(variable.Storage, _module.Type(target.Kind, target.Count));
        return target.Op switch
        {
            ShaderOp.Word => _module.Emit(SpirvOp.AccessChain, pointer, variable.Id, Index(target.Index >> 2), Index(target.Index & 3)),
            ShaderOp.Predicate or ShaderOp.Component or ShaderOp.ClipDistance or ShaderOp.RenderInfo => _module.Emit(SpirvOp.AccessChain, pointer, variable.Id, Index(target.Index)),
            _ => variable.Id,
        };
    }

    private uint Index(int index) => _module.Constant('i', (uint)index);

    private uint Evaluate(ShaderExpression expression)
    {
        if (_values.TryGetValue(expression, out uint id))
        {
            return id;
        }

        id = expression.Op switch
        {
            ShaderOp.Constant => ConstantValue(expression),
            ShaderOp.Temporary when _constantTemporaries.TryGetValue(expression.Data, out ShaderExpression? constant) => Evaluate(constant),
            ShaderOp.BufferWord => LoadBufferWord(BufferAt((int)expression.Data).Variable, expression.Index),
            >= ShaderOp.IndexRegister and <= ShaderOp.MemoryQuad => EvaluateMemory(expression),
            < ShaderOp.Component => _module.Emit(SpirvOp.Load, _module.Type(expression.Kind, expression.Count), Pointer(expression)),
            >= ShaderOp.Sample => TextureOperation(expression),
            ShaderOp.SwitchedWord => ReadBySwitch(expression),
            ShaderOp.ReadPixel => PixelRead(expression),
            ShaderOp.Choose => Chosen(expression),
            _ => Operation(expression),
        };
        _values.Add(expression, id);
        return id;
    }

    /// <summary>A NaN, infinity or denormal float is packed data: its bits, as GLSL's uintBitsToFloat gives them.</summary>
    private uint ConstantValue(ShaderExpression constant)
    {
        if (constant.Kind == 'b')
        {
            return _module.BoolConstant(constant.Data != 0);
        }

        bool plain = constant.Kind != 'f' || constant.Data == 0 || float.IsNormal(BitConverter.UInt32BitsToSingle(constant.Data));
        return plain ? _module.Constant(constant.Kind, constant.Data) : _module.Emit(SpirvOp.Bitcast, _module.Type('f', 1), _module.Constant('u', constant.Data));
    }

    private uint Operation(ShaderExpression expression)
    {
        Span<uint> a = stackalloc uint[4];
        for (int i = 0; i < expression.Args.Length; i++)
        {
            a[i] = Evaluate(expression.Args[i]);
        }

        char kind = expression.Kind;
        char from = expression.Args[0].Kind;
        int count = expression.Count;
        uint type = _module.Type(kind, count);
        switch (expression.Op)
        {
            case ShaderOp.Component:
                return _module.Emit(SpirvOp.CompositeExtract, type, a[0], (uint)expression.Index);
            case ShaderOp.Compose:
                return _module.Emit(SpirvOp.CompositeConstruct, type, a[..count]);
            case ShaderOp.Splat:
                return Spread(a[0], type, count);
            case ShaderOp.Convert:
                return Converted(a[0], from, kind, type);
            case ShaderOp.Abs:
                return _module.EmitExtended(kind == 'f' ? GlslStd450.FAbs : GlslStd450.SAbs, type, a[0]);
            case ShaderOp.Negate:
                return _module.Emit(kind == 'f' ? SpirvOp.FNegate : SpirvOp.SNegate, type, a[0]);
            case ShaderOp.NegateUnsigned:
                return _module.Emit(SpirvOp.ISub, type, Spread(_module.Constant('u', 0), type, count), a[0]);
            case ShaderOp.Add:
                return _module.Emit(kind == 'f' ? SpirvOp.FAdd : SpirvOp.IAdd, type, a[0], a[1]);
            case ShaderOp.Subtract:
                return _module.Emit(kind == 'f' ? SpirvOp.FSub : SpirvOp.ISub, type, a[0], a[1]);
            case ShaderOp.Multiply:
                return _module.Emit(kind == 'f' ? SpirvOp.FMul : SpirvOp.IMul, type, a[0], a[1]);
            case ShaderOp.Divide:
                return _module.Emit(kind switch { 'f' => SpirvOp.FDiv, 'i' => SpirvOp.SDiv, _ => SpirvOp.UDiv }, type, a[0], a[1]);
            case ShaderOp.MultiplyAdd:
                uint product = _module.Emit(kind == 'f' ? SpirvOp.FMul : SpirvOp.IMul, type, a[0], a[1]);
                return _module.Emit(kind == 'f' ? SpirvOp.FAdd : SpirvOp.IAdd, type, product, a[2]);
            case ShaderOp.FusedMultiplyAdd:
                return _module.EmitExtended(GlslStd450.Fma, type, a[0], a[1], a[2]);
            case ShaderOp.Dot:
                return _module.Emit(SpirvOp.Dot, type, a[0], a[1]);
            case ShaderOp.Min:
                return _module.EmitExtended(kind switch { 'f' => GlslStd450.FMin, 'i' => GlslStd450.SMin, _ => GlslStd450.UMin }, type, a[0], a[1]);
            case ShaderOp.Max:
                return _module.EmitExtended(kind switch { 'f' => GlslStd450.FMax, 'i' => GlslStd450.SMax, _ => GlslStd450.UMax }, type, a[0], a[1]);
            case ShaderOp.Clamp:
                return _module.EmitExtended(kind switch { 'f' => GlslStd450.FClamp, 'i' => GlslStd450.SClamp, _ => GlslStd450.UClamp }, type, a[0], a[1], a[2]);
            case ShaderOp.Power:
                return _module.EmitExtended(GlslStd450.Pow, type, a[0], a[1]);
            case ShaderOp.Floor:
                return _module.EmitExtended(GlslStd450.Floor, type, a[0]);
            case ShaderOp.Remainder:
                return _module.Emit(kind == 'i' ? SpirvOp.SMod : SpirvOp.UMod, type, a[0], a[1]);
            case ShaderOp.Fract:
                return _module.EmitExtended(GlslStd450.Fract, type, a[0]);
            case ShaderOp.Round:
                return _module.EmitExtended(GlslStd450.Round, type, a[0]);
            case ShaderOp.SubtractFloor:
                return _module.Emit(SpirvOp.FSub, type, a[0], _module.EmitExtended(GlslStd450.Floor, type, a[1]));
            case ShaderOp.DerivativeX:
                return _module.Emit(SpirvOp.DPdx, type, a[0]);
            case ShaderOp.DerivativeY:
                return _module.Emit(SpirvOp.DPdy, type, a[0]);
            case ShaderOp.Reciprocal:
                return _module.Emit(SpirvOp.FDiv, type, Spread(One(), type, count), a[0]);
            case ShaderOp.InverseSqrt:
                return _module.EmitExtended(GlslStd450.InverseSqrt, type, a[0]);
            case ShaderOp.Log2:
                return _module.EmitExtended(GlslStd450.Log2, type, a[0]);
            case ShaderOp.Exp2:
                return _module.EmitExtended(GlslStd450.Exp2, type, a[0]);
            case ShaderOp.Exp2OrOne:
                uint isNan = _module.Emit(SpirvOp.IsNan, _module.Type('b', count), a[0]);
                return _module.Emit(SpirvOp.Select, type, isNan, One(), _module.EmitExtended(GlslStd450.Exp2, type, a[0]));
            case ShaderOp.Exp2OrOneByComponent:
                uint power = _module.EmitExtended(GlslStd450.Exp2, type, a[0]);
                return _module.Emit(SpirvOp.Select, type, _module.Emit(SpirvOp.IsNan, _module.Type('b', count), power), a[1], power);
            case ShaderOp.And:
                return _module.Emit(kind == 'b' ? SpirvOp.LogicalAnd : SpirvOp.BitwiseAnd, type, a[0], a[1]);
            case ShaderOp.Or:
                return _module.Emit(kind == 'b' ? SpirvOp.LogicalOr : SpirvOp.BitwiseOr, type, a[0], a[1]);
            case ShaderOp.Xor:
                return _module.Emit(SpirvOp.BitwiseXor, type, a[0], a[1]);
            case ShaderOp.ShiftLeft:
                return _module.Emit(SpirvOp.ShiftLeftLogical, type, a[0], a[1]);
            case ShaderOp.ShiftRight:
                return _module.Emit(kind == 'i' ? SpirvOp.ShiftRightArithmetic : SpirvOp.ShiftRightLogical, type, a[0], a[1]);
            case ShaderOp.SignedShiftRight:
            case ShaderOp.SignedSubtract:
                uint left = Converted(a[0], from, 'i', type);
                uint right = Converted(a[1], expression.Args[1].Kind, 'i', type);
                return _module.Emit(expression.Op == ShaderOp.SignedSubtract ? SpirvOp.ISub : SpirvOp.ShiftRightArithmetic, type, left, right);
            case ShaderOp.FloatBitsToUint:
            case ShaderOp.FloatBitsToInt:
            case ShaderOp.UintBitsToFloat:
            case ShaderOp.IntBitsToFloat:
                return _module.Emit(SpirvOp.Bitcast, type, a[0]);
            case ShaderOp.UnpackHalf:
                return _module.EmitExtended(GlslStd450.UnpackHalf2x16, type, a[0]);
            case ShaderOp.PackHalf:
                return _module.EmitExtended(GlslStd450.PackHalf2x16, type, a[0]);
            case ShaderOp.ExtractBits:
                return _module.Emit(kind == 'i' ? SpirvOp.BitFieldSExtract : SpirvOp.BitFieldUExtract, type, a[0], a[1], a[2]);
            case ShaderOp.InsertBits:
                return _module.Emit(SpirvOp.BitFieldInsert, type, a[0], a[1], a[2], a[3]);
            case ShaderOp.QuantizeNormalized:
                uint clamped = _module.EmitExtended(GlslStd450.FClamp, type, a[0], a[1], a[2]);
                return _module.EmitExtended(GlslStd450.Round, type, _module.Emit(SpirvOp.FMul, type, clamped, a[3]));
            case ShaderOp.Less:
            case ShaderOp.Equal:
            case ShaderOp.NotEqual:
            case ShaderOp.LessOrEqual:
            case ShaderOp.Greater:
            case ShaderOp.GreaterOrEqual:
                return _module.Emit(Comparison(expression.Op, from), type, a[0], a[1]);
            case ShaderOp.Not:
                return _module.Emit(SpirvOp.LogicalNot, type, a[0]);
            case ShaderOp.Complement:
                return _module.Emit(SpirvOp.Not, type, a[0]);
            case ShaderOp.Select:
                return _module.Emit(SpirvOp.Select, type, a[0], a[1], a[2]);
            default:
                throw new InvalidOperationException($"no SPIR-V for {expression.Op}");
        }
    }

    private uint Converted(uint value, char from, char to, uint type) => (from, to) switch
    {
        ('f', 'u') => _module.Emit(SpirvOp.ConvertFToU, type, value),
        ('f', 'i') => _module.Emit(SpirvOp.ConvertFToS, type, value),
        ('i', 'f') => _module.Emit(SpirvOp.ConvertSToF, type, value),
        ('u', 'f') => _module.Emit(SpirvOp.ConvertUToF, type, value),
        _ => from == to ? value : _module.Emit(SpirvOp.Bitcast, type, value),
    };

    private uint One() => _module.Constant('f', BitConverter.SingleToUInt32Bits(1f));

    /// <summary><paramref name="scalar"/> in every component of <paramref name="type"/>.</summary>
    private uint Spread(uint scalar, uint type, int count)
    {
        if (count == 1)
        {
            return scalar;
        }

        Span<uint> components = stackalloc uint[count];
        components.Fill(scalar);
        return _module.Emit(SpirvOp.CompositeConstruct, type, components);
    }
}
