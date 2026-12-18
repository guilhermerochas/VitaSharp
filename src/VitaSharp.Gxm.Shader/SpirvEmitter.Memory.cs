namespace VitaSharp.Core.Gxm.Shader;

/// <summary>
/// Memory loads and stores (VLDST) and the thread buffer, as the GLSL helpers do them (<see cref="ShaderGenerator"/>):
/// <c>fetchMemory</c> reads a word of the first of the split slots, the mapped memory or the uniform data whose flag the
/// address has, 0 past the end of it; <c>fetch4</c> reads a 16-byte aligned quad inside one of them with one load through
/// a view of four words, any other through four word reads; <c>storeMemory</c> writes the mapped memory only, inside it,
/// a 16- or 8-bit value with two atomics that keep the word's other bytes. The checks are branches, not selects: a load
/// past the end never runs.
/// </summary>
internal sealed partial class SpirvEmitter
{
    private const uint DeviceScope = 1, RelaxedSemantics = 0;

    private bool _vertex;
    private bool _hasUniforms;
    private bool _hasMapped;
    private IReadOnlyList<UniformBufferSlot> _splitSlots = [];
    private bool _storesMemory;
    private int _threadFloats;

    // while building
    private readonly Dictionary<int, uint> _quadViews = []; // by binding

    /// <summary>The buffers of the program's stage: uniform data, mapped memory (<paramref name="hasMapped"/>) and the
    /// split slots, in the order fetchMemory tests them.</summary>
    public void UseMemory(bool vertex, bool hasUniforms, bool hasMapped, IReadOnlyList<UniformBufferSlot> splitSlots)
    {
        (_vertex, _hasUniforms, _hasMapped, _splitSlots) = (vertex, hasUniforms, hasMapped, splitSlots);
    }

    /// <summary>The thread buffer has <paramref name="floats"/> floats.</summary>
    public void UseThreadBuffer(int floats) => _threadFloats = floats;

    public Val ThreadWord(Val index)
    {
        Val text = _glsl.ThreadWord(index);
        return _threadFloats > 0 && index.Node is { Kind: 'i', Count: 1 } node ? With(text, ShaderOp.ThreadWord, [node]) : text;
    }

    public Val MemoryWord(Val address)
    {
        Val text = _glsl.MemoryWord(address);
        return address.Node is { Kind: 'i', Count: 1 } node ? With(text, ShaderOp.MemoryWord, [node]) : text;
    }

    public Val MemoryQuad(Val address)
    {
        Val text = _glsl.MemoryQuad(address);
        return address.Node is { Kind: 'i', Count: 1 } node ? With(text, ShaderOp.MemoryQuad, [node]) : text;
    }

    public void StoreMemory(Val address, Val value, int bits)
    {
        _glsl.StoreMemory(address, value, bits);
        _storesMemory = true;
        if (address.Node is { Kind: 'i', Count: 1 } at && value.Node is { Count: 1 } stored && stored.Kind == (bits == 32 ? 'f' : 'i'))
        {
            _statements.Add(new Statement(StatementKind.StoreMemory, new ShaderExpression(ShaderOp.MemoryWord, 'i', 1, [at], (uint)bits), stored));
        }
        else
        {
            NotCovered(value.Node == null ? value : address);
        }
    }

    // ------------------------------------------------------------------ SPIR-V

    private uint EvaluateMemory(ShaderExpression expression) => expression.Op switch
    {
        ShaderOp.MemoryWord => FetchWord(Evaluate(expression.Args[0])),
        ShaderOp.MemoryQuad => FetchQuad(Evaluate(expression.Args[0])),
        _ => _module.Emit(SpirvOp.Load, _module.Type(expression.Kind, expression.Count), IndexedPointer(expression)),
    };

    private uint ThreadWordPointer(ShaderExpression target)
    {
        uint floatType = _module.Type('f', 1);
        if (!_variables.TryGetValue((ShaderOp.ThreadWord, 0), out Variable buffer))
        {
            buffer = new Variable(_module.GlobalVariable(SpirvStorage.Private, _module.ArrayType(floatType, _threadFloats)), SpirvStorage.Private);
            _variables.Add((ShaderOp.ThreadWord, 0), buffer);
        }

        return _module.Emit(SpirvOp.AccessChain, _module.PointerType(SpirvStorage.Private, floatType), buffer.Id, Evaluate(target.Args[0]));
    }

    private int UniformBinding => _vertex ? 0 : 1;

    private int MappedBinding => _vertex ? 2 : 3;

    /// <summary>The flag of each region fetchMemory tests before the uniform data, with its binding.</summary>
    private (uint Flag, int Binding, int Bytes)[] Regions(bool mapped)
    {
        var regions = new List<(uint, int, int)>();
        foreach (UniformBufferSlot slot in _splitSlots)
        {
            regions.Add((ShaderGenerator.SplitFlag(slot.Split), ShaderGenerator.SplitBinding(_vertex, slot.Split), slot.ByteSize));
        }

        if (mapped)
        {
            regions.Add((ShaderGenerator.MappedFlag, MappedBinding, -1)); // its length is the binding's
        }

        return [.. regions];
    }

    private uint IntConstant(uint bits) => _module.Constant('i', bits);

    private uint UintConstant(uint bits) => _module.Constant('u', bits);

    /// <summary>(address &amp; flag) != 0.</summary>
    private uint HasFlag(uint address, uint flag)
    {
        uint intType = _module.Type('i', 1);
        uint masked = _module.Emit(SpirvOp.BitwiseAnd, intType, address, IntConstant(flag));
        return _module.Emit(SpirvOp.INotEqual, _module.Type('b', 1), masked, Index(0));
    }

    /// <summary>uint(address &amp; mask) &gt;&gt; shift.</summary>
    private uint Offset(uint address, uint mask, int shift)
    {
        uint uintType = _module.Type('u', 1);
        uint bytes = _module.Emit(SpirvOp.Bitcast, uintType, mask == uint.MaxValue ? address : _module.Emit(SpirvOp.BitwiseAnd, _module.Type('i', 1), address, IntConstant(mask)));
        return shift == 0 ? bytes : _module.Emit(SpirvOp.ShiftRightLogical, uintType, bytes, UintConstant((uint)shift));
    }

    private uint Length(uint buffer) => _module.Emit(SpirvOp.ArrayLength, _module.Type('u', 1), buffer, 0);

    /// <summary>fetchMemory(address).</summary>
    private uint FetchWord(uint address)
    {
        uint floatType = _module.Type('f', 1);
        if (!_hasUniforms)
        {
            return _module.Constant('f', 0);
        }

        uint result = _module.LocalVariable(floatType);
        FetchWord(Regions(_hasMapped), 0, address, result);
        return _module.Emit(SpirvOp.Load, floatType, result);
    }

    private void FetchWord((uint Flag, int Binding, int Bytes)[] regions, int region, uint address, uint result)
    {
        if (region == regions.Length)
        {
            uint uniforms = BufferAt(UniformBinding).Variable;
            ReadChecked(result, uniforms, Offset(address, uint.MaxValue, 2), Length(uniforms), 1);
            return;
        }

        (uint flag, int binding, int bytes) = regions[region];
        (uint Else, uint Merge, bool InElse) branch = OpenBranch(HasFlag(address, flag));
        uint buffer = BufferAt(binding).Variable;
        uint word = Offset(address, (flag == ShaderGenerator.MappedFlag ? flag : ShaderGenerator.SplitFlag(0)) - 1, 2);
        ReadChecked(result, buffer, word, bytes < 0 ? Length(buffer) : UintConstant((uint)bytes / 4), 1);
        _module.EmitStatement(SpirvOp.Branch, branch.Merge);
        _module.EmitStatement(SpirvOp.Label, branch.Else);
        FetchWord(regions, region + 1, address, result);
        CloseBranch(branch with { InElse = true });
    }

    /// <summary>result = the float bits of buffer[index] when index &lt; length, else (one word) 0: a quad out of its region
    /// leaves the result to the word reads.</summary>
    /// <param name="hit">set true when the quad was read</param>
    private void ReadChecked(uint result, uint buffer, uint index, uint length, int components, uint hit = 0)
    {
        uint type = _module.Type('u', components);
        (uint Else, uint Merge, bool InElse) branch = OpenBranch(_module.Emit(SpirvOp.ULessThan, _module.Type('b', 1), index, length));
        uint pointer = _module.Emit(SpirvOp.AccessChain, _module.PointerType(SpirvStorage.Uniform, type), buffer, Index(0), index);
        uint bits = _module.Emit(SpirvOp.Load, type, pointer);
        _module.EmitStatement(SpirvOp.Store, result, _module.Emit(SpirvOp.Bitcast, _module.Type('f', components), bits));
        if (components == 1)
        {
            _module.EmitStatement(SpirvOp.Branch, branch.Merge);
            _module.EmitStatement(SpirvOp.Label, branch.Else);
            _module.EmitStatement(SpirvOp.Store, result, _module.Constant('f', 0));
            branch = branch with { InElse = true };
        }
        else
        {
            _module.EmitStatement(SpirvOp.Store, hit, _module.BoolConstant(true));
        }

        CloseBranch(branch);
    }

    /// <summary>fetch4(address): a 16-byte aligned quad inside one region in one load, any other word by word.</summary>
    private uint FetchQuad(uint address)
    {
        uint vectorType = _module.Type('f', 4);
        uint result = _module.LocalVariable(vectorType);
        if (_hasUniforms)
        {
            uint boolType = _module.Type('b', 1), hit = _module.LocalVariable(boolType);
            _module.EmitStatement(SpirvOp.Store, hit, _module.BoolConstant(false));
            uint aligned = _module.Emit(SpirvOp.IEqual, boolType, _module.Emit(SpirvOp.BitwiseAnd, _module.Type('i', 1), address, Index(15)), Index(0));
            (uint Else, uint Merge, bool InElse) branch = OpenBranch(aligned);
            // a program that stores to the mapped memory reads it word by word (its writable binding has no view)
            FetchQuad(Regions(_hasMapped && !_storesMemory), 0, address, result, hit);
            CloseBranch(branch);
            branch = OpenBranch(_module.Emit(SpirvOp.LogicalNot, boolType, _module.Emit(SpirvOp.Load, boolType, hit)));
            FetchWords(address, result);
            CloseBranch(branch);
        }
        else
        {
            FetchWords(address, result);
        }

        return _module.Emit(SpirvOp.Load, vectorType, result);
    }

    private void FetchQuad((uint Flag, int Binding, int Bytes)[] regions, int region, uint address, uint result, uint hit)
    {
        if (region == regions.Length)
        {
            uint uniforms = QuadView(UniformBinding);
            ReadChecked(result, uniforms, Offset(address, uint.MaxValue, 4), Length(uniforms), 4, hit);
            return;
        }

        (uint flag, int binding, int bytes) = regions[region];
        (uint Else, uint Merge, bool InElse) branch = OpenBranch(HasFlag(address, flag));
        uint view = QuadView(binding);
        uint quad = Offset(address, (flag == ShaderGenerator.MappedFlag ? flag : ShaderGenerator.SplitFlag(0)) - 1, 4);
        ReadChecked(result, view, quad, bytes < 0 ? Length(view) : UintConstant((uint)bytes / 16), 4, hit);
        _module.EmitStatement(SpirvOp.Branch, branch.Merge);
        _module.EmitStatement(SpirvOp.Label, branch.Else);
        FetchQuad(regions, region + 1, address, result, hit);
        CloseBranch(branch with { InElse = true });
    }

    /// <summary>result = the words at address, + 4, + 8 and + 12.</summary>
    private void FetchWords(uint address, uint result)
    {
        Span<uint> words = stackalloc uint[4];
        for (int i = 0; i < words.Length; i++)
        {
            words[i] = FetchWord(i == 0 ? address : _module.Emit(SpirvOp.IAdd, _module.Type('i', 1), address, Index(i * 4)));
        }

        _module.EmitStatement(SpirvOp.Store, result, _module.Emit(SpirvOp.CompositeConstruct, _module.Type('f', 4), words));
    }

    private uint QuadView(int binding)
    {
        if (!_quadViews.TryGetValue(binding, out uint view))
        {
            view = _module.StorageBuffer(binding, 4, writable: false);
            _quadViews.Add(binding, view);
        }

        return view;
    }

    /// <summary>storeMemory(address, value): only into the mapped memory, inside it; nothing without a mapped slot.</summary>
    private void BuildStoreMemory(ShaderExpression target, ShaderExpression value)
    {
        uint address = Evaluate(target.Args[0]);
        uint stored = Evaluate(value);
        if (!_hasMapped)
        {
            return;
        }

        uint uintType = _module.Type('u', 1);
        uint memory = BufferAt(MappedBinding).Variable;
        (uint Else, uint Merge, bool InElse) flagged = OpenBranch(HasFlag(address, ShaderGenerator.MappedFlag));
        uint bytes = Offset(address, ShaderGenerator.MappedFlag - 1, 0);
        uint word = _module.Emit(SpirvOp.ShiftRightLogical, uintType, bytes, UintConstant(2));
        (uint Else, uint Merge, bool InElse) inside = OpenBranch(_module.Emit(SpirvOp.ULessThan, _module.Type('b', 1), word, Length(memory)));
        uint pointer = _module.Emit(SpirvOp.AccessChain, _module.PointerType(SpirvStorage.Uniform, uintType), memory, Index(0), word);
        int bits = (int)target.Data;
        if (bits == 32)
        {
            _module.EmitStatement(SpirvOp.Store, pointer, _module.Emit(SpirvOp.Bitcast, uintType, stored));
        }
        else
        {
            uint lane = bits == 16 ? 2u : 3u, valueMask = (1u << bits) - 1;
            uint shift = _module.Emit(SpirvOp.IMul, uintType, _module.Emit(SpirvOp.BitwiseAnd, uintType, bytes, UintConstant(lane)), UintConstant(8));
            uint kept = _module.Emit(SpirvOp.Not, uintType, _module.Emit(SpirvOp.ShiftLeftLogical, uintType, UintConstant(valueMask), shift));
            _module.Emit(SpirvOp.AtomicAnd, uintType, pointer, UintConstant(DeviceScope), UintConstant(RelaxedSemantics), kept);
            uint field = _module.Emit(SpirvOp.BitwiseAnd, uintType, _module.Emit(SpirvOp.Bitcast, uintType, stored), UintConstant(valueMask));
            _module.Emit(SpirvOp.AtomicOr, uintType, pointer, UintConstant(DeviceScope), UintConstant(RelaxedSemantics), _module.Emit(SpirvOp.ShiftLeftLogical, uintType, field, shift));
        }

        CloseBranch(inside);
        CloseBranch(flagged);
    }
}
