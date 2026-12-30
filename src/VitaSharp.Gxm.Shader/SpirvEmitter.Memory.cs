namespace VitaSharp.Core.Gxm.Shader;

/// <summary>
/// Memory loads and stores (VLDST) and the thread buffer:
/// <c>fetchMemory</c> reads a word of the first of the split slots, the mapped memory or the uniform data whose flag the
/// address has, 0 past the end of it; <c>fetch4</c> reads a 16-byte aligned quad inside one of them behind one bounds test
/// from the binding's own word array (one variable per binding: MoltenVK refuses two on one binding), any other through
/// four word reads; <c>storeMemory</c> writes the mapped memory only, inside it,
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
    private ShaderExpression? _storesNothing;

    /// <summary>The program's memory stores do nothing where <paramref name="condition"/> holds, wherever they stand in it.</summary>
    public void DropStoresWhere(Val condition)
    {
        _storesNothing = condition.Node;
        if (condition.Node == null)
        {
            LeaveOut();
        }
    }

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
        var value = new Val('f', 1) { UnpacksHalf = index.UnpacksHalf };
        return _threadFloats > 0 && index.Node is { Kind: 'i', Count: 1 } node ? With(value, ShaderOp.ThreadWord, [node]) : value;
    }

    public Val MemoryWord(Val address)
    {
        var value = new Val('f', 1) { UnpacksHalf = address.UnpacksHalf };
        return address.Node is { Kind: 'i', Count: 1 } node ? With(value, ShaderOp.MemoryWord, [node]) : value;
    }

    public Val MemoryQuad(Val address)
    {
        var value = new Val('f', 4) { UnpacksHalf = address.UnpacksHalf };
        return address.Node is { Kind: 'i', Count: 1 } node ? With(value, ShaderOp.MemoryQuad, [node]) : value;
    }

    public void StoreMemory(Val address, Val value, int bits)
    {
        Use(address);
        Use(value);
        _storesMemory = true;
        if (address.Node is { Kind: 'i', Count: 1 } at && value.Node is { Count: 1 } stored && stored.Kind == (bits == 32 ? 'f' : 'i'))
        {
            _statements.Add(new Statement(StatementKind.StoreMemory, new ShaderExpression(ShaderOp.MemoryWord, 'i', 1, [at], (uint)bits), stored));
        }
        else
        {
            LeaveOut(); // no store: a wrong value would stay in the guest's memory
        }
    }

    private int _updatedBinding = -1;

    public void UpdateWord(int binding, Val index, Val value, WordUpdate update)
    {
        Use(index);
        Use(value);
        _updatedBinding = binding;
        if (index.Node is { Kind: 'u', Count: 1 } at && value.Node is { Kind: 'u', Count: 1 } stored)
        {
            _statements.Add(new Statement(StatementKind.UpdateWord, at, stored, Update: update));
        }
        else
        {
            LeaveOut();
        }
    }

    // ------------------------------------------------------------------ SPIR-V

    private void BuildUpdateWord(in Statement statement)
    {
        uint uintType = _module.Type('u', 1);
        uint index = Evaluate(statement.Target!), value = Evaluate(statement.Value!);
        uint buffer = BufferAt(_updatedBinding).Variable;
        uint pointer = _module.Emit(SpirvOp.AccessChain, _module.PointerType(SpirvStorage.Uniform, uintType), buffer, Index(0), index);
        SpirvOp op = statement.Update switch
        {
            WordUpdate.Lowest or WordUpdate.LowestIfBelow => SpirvOp.AtomicUMin,
            WordUpdate.Highest or WordUpdate.HighestIfAbove => SpirvOp.AtomicUMax,
            WordUpdate.Add => SpirvOp.AtomicIAdd,
            _ => SpirvOp.AtomicOr,
        };
        if (statement.Update is not (WordUpdate.LowestIfBelow or WordUpdate.HighestIfAbove))
        {
            _module.Emit(op, uintType, pointer, UintConstant(DeviceScope), UintConstant(RelaxedSemantics), value);
            return;
        }

        // read first, the atomic only when it changes the word: the result is the same (a stale read is never
        // past the word's final value, so a value that changes it always runs the atomic)
        uint current = _module.Emit(SpirvOp.AtomicLoad, uintType, pointer, UintConstant(DeviceScope), UintConstant(RelaxedSemantics));
        SpirvOp compare = op == SpirvOp.AtomicUMin ? SpirvOp.ULessThan : SpirvOp.UGreaterThan;
        (uint Else, uint Merge, bool InElse) changes = OpenBranch(_module.Emit(compare, _module.Type('b', 1), value, current));
        _module.Emit(op, uintType, pointer, UintConstant(DeviceScope), UintConstant(RelaxedSemantics), value);
        CloseBranch(changes);
    }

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

    /// <summary>A temporary that holds only a value built in a variable of its own (a memory read, <see cref="MemoryWord"/>,
    /// or a choice, <see cref="Chosen"/>) is that variable: fetchMemory, fetch4 and the choice's blocks write the temporary,
    /// with no copy into it. A word read without uniform data is the constant 0 (<see cref="FindConstantTemporaries"/>).
    /// False for any other assignment.</summary>
    private bool BuildInto(ShaderExpression target, ShaderExpression value)
    {
        if (target.Op != ShaderOp.Temporary || target.Kind != value.Kind || target.Count != value.Count)
        {
            return false;
        }

        switch (value.Op)
        {
            case ShaderOp.MemoryWord when _hasUniforms:
                FetchWord(Regions(_hasMapped), 0, Evaluate(value.Args[0]), Pointer(target));
                return true;
            case ShaderOp.MemoryQuad:
                uint address = Evaluate(value.Args[0]);
                FetchQuad(address, Pointer(target));
                return true;
            case ShaderOp.Choose:
                Chosen(value, Evaluate(value.Args[0]), Pointer(target));
                return true;
            default:
                return false;
        }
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
        (uint Else, uint Merge, bool InElse) branch = OpenBranch(_module.Emit(SpirvOp.ULessThan, _module.Type('b', 1), index, length));
        uint bits = components == 1 ? LoadWord(buffer, index) : LoadQuad(buffer, index);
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

    /// <summary>buffer[index] of a word array.</summary>
    private uint LoadWord(uint buffer, uint index)
    {
        uint uintType = _module.Type('u', 1);
        uint pointer = _module.Emit(SpirvOp.AccessChain, _module.PointerType(SpirvStorage.Uniform, uintType), buffer, Index(0), index);
        return _module.Emit(SpirvOp.Load, uintType, pointer);
    }

    /// <summary>The words 4 * quad to 4 * quad + 3 of a word array, as a uvec4.</summary>
    private uint LoadQuad(uint buffer, uint quad)
    {
        uint uintType = _module.Type('u', 1);
        uint first = _module.Emit(SpirvOp.ShiftLeftLogical, uintType, quad, UintConstant(2));
        Span<uint> words = stackalloc uint[4];
        for (int i = 0; i < words.Length; i++)
        {
            words[i] = LoadWord(buffer, i == 0 ? first : _module.Emit(SpirvOp.IAdd, uintType, first, UintConstant((uint)i)));
        }

        return _module.Emit(SpirvOp.CompositeConstruct, _module.Type('u', 4), words);
    }

    /// <summary>The number of whole quads of a word array.</summary>
    private uint QuadLength(uint buffer) => _module.Emit(SpirvOp.ShiftRightLogical, _module.Type('u', 1), Length(buffer), UintConstant(2));

    /// <summary>fetch4(address): a 16-byte aligned quad inside one region in one load, any other word by word.</summary>
    private uint FetchQuad(uint address)
    {
        uint vectorType = _module.Type('f', 4);
        uint result = _module.LocalVariable(vectorType);
        FetchQuad(address, result);
        return _module.Emit(SpirvOp.Load, vectorType, result);
    }

    /// <summary>result = fetch4(address).</summary>
    private void FetchQuad(uint address, uint result)
    {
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
    }

    private void FetchQuad((uint Flag, int Binding, int Bytes)[] regions, int region, uint address, uint result, uint hit)
    {
        if (region == regions.Length)
        {
            uint uniforms = BufferAt(UniformBinding).Variable;
            ReadChecked(result, uniforms, Offset(address, uint.MaxValue, 4), QuadLength(uniforms), 4, hit);
            return;
        }

        (uint flag, int binding, int bytes) = regions[region];
        (uint Else, uint Merge, bool InElse) branch = OpenBranch(HasFlag(address, flag));
        uint buffer = BufferAt(binding).Variable;
        uint quad = Offset(address, (flag == ShaderGenerator.MappedFlag ? flag : ShaderGenerator.SplitFlag(0)) - 1, 4);
        ReadChecked(result, buffer, quad, bytes < 0 ? QuadLength(buffer) : UintConstant((uint)bytes / 16), 4, hit);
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

    /// <summary>storeMemory(address, value): only into the mapped memory, inside it; nothing without a mapped slot.</summary>
    private void BuildStoreMemory(ShaderExpression target, ShaderExpression value)
    {
        uint address = Evaluate(target.Args[0]);
        uint stored = Evaluate(value);
        if (!_hasMapped)
        {
            return;
        }

        (uint Else, uint Merge, bool InElse) kept = default;
        if (_storesNothing != null)
        {
            kept = OpenBranch(_module.Emit(SpirvOp.LogicalNot, _module.Type('b', 1), Evaluate(_storesNothing)));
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
            uint others = _module.Emit(SpirvOp.Not, uintType, _module.Emit(SpirvOp.ShiftLeftLogical, uintType, UintConstant(valueMask), shift));
            _module.Emit(SpirvOp.AtomicAnd, uintType, pointer, UintConstant(DeviceScope), UintConstant(RelaxedSemantics), others);
            uint field = _module.Emit(SpirvOp.BitwiseAnd, uintType, _module.Emit(SpirvOp.Bitcast, uintType, stored), UintConstant(valueMask));
            _module.Emit(SpirvOp.AtomicOr, uintType, pointer, UintConstant(DeviceScope), UintConstant(RelaxedSemantics), _module.Emit(SpirvOp.ShiftLeftLogical, uintType, field, shift));
        }

        CloseBranch(inside);
        CloseBranch(flagged);
        if (_storesNothing != null)
        {
            CloseBranch(kept);
        }
    }
}
