namespace VitaSharp.Core.Gxm.Shader;

/// <summary>
/// The index registers (<c>int idx[2]</c>, a private array cleared at the start of main, as the GLSL does) and the register
/// words a program names through them: <c>bank[(word) &gt;&gt; 2][(word) &amp; 3]</c>, a dynamic index into the bank's
/// array and into its vector, with no bounds check, as glslang writes it.
/// </summary>
internal sealed partial class SpirvEmitter
{
    private const int IndexRegisterCount = 2;

    private bool _usesIndexRegisters;

    public Val IndexRegister(int index)
    {
        _usesIndexRegisters = true;
        return With(_glsl.IndexRegister(index), ShaderOp.IndexRegister, [], index: index);
    }

    public Val WordAt(Bank bank, Val word)
    {
        Val text = _glsl.WordAt(bank, word);
        return word.Node is { Kind: 'i', Count: 1 } index ? With(text, ShaderOp.DynamicWord, [index], (uint)bank) : text;
    }

    public Val WordBySwitch(Bank bank, Val word)
    {
        Val text = _glsl.WordBySwitch(bank, word);
        return word.Node is { Kind: 'i', Count: 1 } index ? With(text, ShaderOp.SwitchedWord, [index], (uint)bank) : text;
    }

    public void AssignBySwitch(Bank bank, Val word, Val value)
    {
        _glsl.AssignBySwitch(bank, word, value);
        if (word.Node is { Kind: 'i', Count: 1 } index && value.Node is { Kind: 'f', Count: 1 } stored)
        {
            _statements.Add(new Statement(StatementKind.AssignBySwitch, new ShaderExpression(ShaderOp.SwitchedWord, 'f', 1, [index], (uint)bank), stored));
        }
        else
        {
            NotCovered(value.Node == null ? value : word);
        }
    }

    public void ClearIndexRegisters()
    {
        _glsl.ClearIndexRegisters();
        _statements.Add(new Statement(StatementKind.ClearIndexRegisters));
    }

    // ------------------------------------------------------------------ SPIR-V

    /// <summary>Only a program that names an index register has them.</summary>
    private void BuildClearIndexRegisters()
    {
        if (_usesIndexRegisters)
        {
            uint type = _module.ArrayType(_module.Type('i', 1), IndexRegisterCount);
            _module.EmitStatement(SpirvOp.Store, IndexRegisters(), _module.RepeatedConstant(type, Index(0), IndexRegisterCount));
        }
    }

    private uint IndexRegisters()
    {
        if (!_variables.TryGetValue((ShaderOp.IndexRegister, 0), out Variable variable))
        {
            uint type = _module.ArrayType(_module.Type('i', 1), IndexRegisterCount);
            variable = new Variable(_module.GlobalVariable(SpirvStorage.Private, type), SpirvStorage.Private);
            _variables.Add((ShaderOp.IndexRegister, 0), variable);
        }

        return variable.Id;
    }

    /// <summary>dynR: the whole vector is loaded and the switch takes the component.</summary>
    private uint ReadBySwitch(ShaderExpression read)
    {
        uint floatType = _module.Type('f', 1), vectorType = _module.Type('f', 4), intType = _module.Type('i', 1);
        uint word = Evaluate(read.Args[0]), result = _module.LocalVariable(floatType);
        uint register = _module.Emit(SpirvOp.ShiftRightArithmetic, intType, word, Index(2));
        uint pointer = _module.Emit(SpirvOp.AccessChain, _module.PointerType(SpirvStorage.Private, vectorType), _variables[(ShaderOp.Word, read.Data)].Id, register);
        uint vector = _module.Emit(SpirvOp.Load, vectorType, pointer);
        ForEachComponent(word, component => _module.EmitStatement(SpirvOp.Store, result, _module.Emit(SpirvOp.CompositeExtract, floatType, vector, (uint)component)));
        return _module.Emit(SpirvOp.Load, floatType, result);
    }

    /// <summary>dynW: the switch stores to a component named by a constant.</summary>
    private void BuildAssignBySwitch(ShaderExpression target, ShaderExpression value)
    {
        uint word = Evaluate(target.Args[0]), stored = Evaluate(value);
        uint register = _module.Emit(SpirvOp.ShiftRightArithmetic, _module.Type('i', 1), word, Index(2));
        uint pointerType = _module.PointerType(SpirvStorage.Private, _module.Type('f', 1)), bank = _variables[(ShaderOp.Word, target.Data)].Id;
        ForEachComponent(word, component => _module.EmitStatement(SpirvOp.Store, _module.Emit(SpirvOp.AccessChain, pointerType, bank, register, Index(component)), stored));
    }

    /// <summary>switch (word &amp; 3), with what <paramref name="write"/> writes in the block of each component (3: the default).</summary>
    private void ForEachComponent(uint word, Action<int> write)
    {
        uint selector = _module.Emit(SpirvOp.BitwiseAnd, _module.Type('i', 1), word, Index(3));
        uint x = _module.NewId(), y = _module.NewId(), z = _module.NewId(), w = _module.NewId(), merge = _module.NewId();
        _module.EmitStatement(SpirvOp.SelectionMerge, merge, 0);
        _module.EmitStatement(SpirvOp.Switch, selector, w, 0, x, 1, y, 2, z);
        ReadOnlySpan<uint> blocks = [x, y, z, w];
        for (int component = 0; component < blocks.Length; component++)
        {
            _module.StartBlock(blocks[component]);
            write(component);
            _module.EmitStatement(SpirvOp.Branch, merge);
        }

        _module.StartBlock(merge);
    }

    /// <summary>A pointer to an index register, a register word at a computed index or a thread buffer word.</summary>
    private uint IndexedPointer(ShaderExpression target)
    {
        uint intType = _module.Type('i', 1);
        switch (target.Op)
        {
            case ShaderOp.IndexRegister:
                return _module.Emit(SpirvOp.AccessChain, _module.PointerType(SpirvStorage.Private, intType), IndexRegisters(), Index(target.Index));
            case ShaderOp.DynamicWord:
                uint word = Evaluate(target.Args[0]);
                uint vector = _module.Emit(SpirvOp.ShiftRightArithmetic, intType, word, Index(2));
                uint component = _module.Emit(SpirvOp.BitwiseAnd, intType, word, Index(3));
                uint bank = _variables[(ShaderOp.Word, target.Data)].Id;
                return _module.Emit(SpirvOp.AccessChain, _module.PointerType(SpirvStorage.Private, _module.Type('f', 1)), bank, vector, component);
            default:
                return ThreadWordPointer(target);
        }
    }
}
