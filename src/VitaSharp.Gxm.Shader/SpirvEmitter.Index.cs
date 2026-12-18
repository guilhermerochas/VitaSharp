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
