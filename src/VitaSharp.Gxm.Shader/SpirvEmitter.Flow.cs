namespace VitaSharp.Core.Gxm.Shader;

/// <summary>
/// Predicates, branches, loops and discard. A block ends at a break, a continue or a discard: what the program has after it
/// in the same branch never runs and is not written (glslang drops it too), and a merge block no branch reaches is
/// <c>OpUnreachable</c>. A discard is <c>OpKill</c>, what shaderc writes for it in a Vulkan 1.0 module.
/// </summary>
internal sealed partial class SpirvEmitter
{
    private const int PredicateCount = 4;

    /// <summary>An open branch or loop.</summary>
    /// <param name="Next">the else block of a branch, the continue block of a loop</param>
    /// <param name="Header">the first block of a loop, 0 for a branch</param>
    /// <param name="Counter">the variable that counts a loop's rounds</param>
    /// <param name="InElse">the branch is in its second part</param>
    /// <param name="Merges">the branch's first part goes on after the branch</param>
    private readonly record struct Construct(uint Next, uint Merge, uint Header = 0, uint Counter = 0, bool InElse = false, bool Merges = false)
    {
        public bool IsLoop => Header != 0;
    }

    private bool _usesPredicates;

    // while building
    private readonly Stack<Construct> _constructs = [];
    private bool _ended; // the current block has its last instruction
    private int _skipped; // branches and loops opened since then

    public Val Predicate(int index)
    {
        Val text = _glsl.Predicate(index);
        if (index >= PredicateCount)
        {
            return text;
        }

        _usesPredicates = true;
        return With(text, ShaderOp.Predicate, [], index: index);
    }

    public void If(Val condition)
    {
        _glsl.If(condition);
        RecordIf(condition);
    }

    private void RecordIf(Val condition)
    {
        _statements.Add(new Statement(StatementKind.If, Value: NodeOf(condition, 'b', 1)));
    }

    public void Else(bool sameLine = false)
    {
        _glsl.Else(sameLine);
        _statements.Add(new Statement(StatementKind.Else));
    }

    public void EndIf()
    {
        _glsl.EndIf();
        _statements.Add(new Statement(StatementKind.EndIf));
    }

    public void Loop()
    {
        _glsl.Loop();
        _statements.Add(new Statement(StatementKind.Loop));
    }

    public void EndLoop()
    {
        _glsl.EndLoop();
        _statements.Add(new Statement(StatementKind.EndLoop));
    }

    public void Break(Val? condition = null)
    {
        _glsl.Break(condition);
        RecordJump(StatementKind.Break, condition);
    }

    public void Continue(Val? condition = null)
    {
        _glsl.Continue(condition);
        RecordJump(StatementKind.Continue, condition);
    }

    public void Discard(Val? condition = null)
    {
        if (Vertex)
        {
            // neither GLSL nor SPIR-V has it: there is no fragment to remove
            _leftOut.Add("KILL in a vertex program (left out)");
            return;
        }

        _glsl.Discard(condition);
        RecordJump(StatementKind.Discard, condition);
    }

    private void RecordJump(StatementKind jump, Val? condition)
    {
        if (condition is { } test)
        {
            RecordIf(test);
        }

        _statements.Add(new Statement(jump));
        if (condition != null)
        {
            _statements.Add(new Statement(StatementKind.EndIf));
        }
    }

    // ------------------------------------------------------------------ SPIR-V

    /// <summary>The GLSL has the predicates start false in their declaration.</summary>
    private void ClearPredicates()
    {
        if (!_usesPredicates)
        {
            return;
        }

        uint type = _module.ArrayType(_module.Type('b', 1), PredicateCount);
        uint variable = _module.GlobalVariable(SpirvStorage.Private, type);
        _variables[(ShaderOp.Predicate, 0)] = new Variable(variable, SpirvStorage.Private);
        _module.EmitStatement(SpirvOp.Store, variable, _module.RepeatedConstant(type, _module.BoolConstant(false), PredicateCount));
    }

    /// <summary>Writes a control-flow statement, or passes over one that never runs; false: the statement is another one.</summary>
    private bool BuildFlow(in Statement statement)
    {
        if (_ended && Skip(statement.Kind))
        {
            return true;
        }

        switch (statement.Kind)
        {
            case StatementKind.If:
                (uint otherwise, uint merge, _) = OpenBranch(Evaluate(statement.Value!));
                _constructs.Push(new Construct(otherwise, merge));
                return true;
            case StatementKind.Else:
                Construct branch = _constructs.Pop();
                _constructs.Push(branch with { InElse = true, Merges = !_ended });
                EndBlock(SpirvOp.Branch, branch.Merge);
                StartBlock(branch.Next);
                return true;
            case StatementKind.EndIf:
                CloseBranch(_constructs.Pop());
                return true;
            case StatementKind.Loop:
                OpenLoop();
                return true;
            case StatementKind.EndLoop:
                CloseLoop(_constructs.Pop());
                return true;
            case StatementKind.Break:
                EndBlock(SpirvOp.Branch, _constructs.First(construct => construct.IsLoop).Merge);
                return true;
            case StatementKind.Continue:
                EndBlock(SpirvOp.Branch, _constructs.First(construct => construct.IsLoop).Next);
                return true;
            case StatementKind.Discard:
                EndBlock(SpirvOp.Kill);
                return true;
            default:
                return false;
        }
    }

    /// <summary>After the end of a block only the end of the branch or loop it is in (or its else) counts.</summary>
    private bool Skip(StatementKind kind)
    {
        switch (kind)
        {
            case StatementKind.If:
            case StatementKind.Loop:
                _skipped++;
                return true;
            case StatementKind.EndIf or StatementKind.EndLoop when _skipped > 0:
                _skipped--;
                return true;
            case StatementKind.Else or StatementKind.EndIf or StatementKind.EndLoop:
                return _skipped > 0;
            default:
                return true;
        }
    }

    /// <summary>The last instruction of the current block, unless it has one.</summary>
    private void EndBlock(SpirvOp op, params ReadOnlySpan<uint> operands)
    {
        if (!_ended)
        {
            _module.EmitStatement(op, operands);
            _ended = true;
        }
    }

    private void StartBlock(uint label)
    {
        _module.StartBlock(label);
        _ended = false;
    }

    private void CloseBranch(in Construct branch)
    {
        bool reached = branch.Merges || !branch.InElse || !_ended;
        EndBlock(SpirvOp.Branch, branch.Merge);
        if (!branch.InElse)
        {
            StartBlock(branch.Next);
            EndBlock(SpirvOp.Branch, branch.Merge);
        }

        StartBlock(branch.Merge);
        if (!reached)
        {
            EndBlock(SpirvOp.Unreachable);
        }
    }

    private void OpenLoop()
    {
        uint type = _module.Type('i', 1), counter = _module.LocalVariable(type);
        uint header = _module.NewId(), test = _module.NewId(), body = _module.NewId(), next = _module.NewId(), merge = _module.NewId();
        _module.EmitStatement(SpirvOp.Store, counter, Index(0));
        EndBlock(SpirvOp.Branch, header);
        StartBlock(header);
        _module.EmitStatement(SpirvOp.LoopMerge, merge, next, 0);
        EndBlock(SpirvOp.Branch, test);
        StartBlock(test);
        uint round = _module.Emit(SpirvOp.Load, type, counter);
        uint goesOn = _module.Emit(SpirvOp.SLessThan, _module.Type('b', 1), round, Index(ShaderEmitterText.LoopLimit));
        EndBlock(SpirvOp.BranchConditional, goesOn, body, merge);
        StartBlock(body);
        _constructs.Push(new Construct(next, merge, header, counter));
    }

    private void CloseLoop(in Construct loop)
    {
        EndBlock(SpirvOp.Branch, loop.Next);
        StartBlock(loop.Next);
        uint type = _module.Type('i', 1);
        uint round = _module.Emit(SpirvOp.Load, type, loop.Counter);
        _module.EmitStatement(SpirvOp.Store, loop.Counter, _module.Emit(SpirvOp.IAdd, type, round, Index(1)));
        EndBlock(SpirvOp.Branch, loop.Header);
        StartBlock(loop.Merge);
    }

    /// <summary>GLSL's comparison: false with a NaN, but for <c>!=</c>.</summary>
    private static SpirvOp Comparison(ShaderOp comparison, char kind) => (comparison, kind) switch
    {
        (ShaderOp.Equal, 'f') => SpirvOp.FOrdEqual,
        (ShaderOp.Equal, _) => SpirvOp.IEqual,
        (ShaderOp.NotEqual, 'f') => SpirvOp.FUnordNotEqual,
        (ShaderOp.NotEqual, _) => SpirvOp.INotEqual,
        (ShaderOp.Less, 'f') => SpirvOp.FOrdLessThan,
        (ShaderOp.Less, 'i') => SpirvOp.SLessThan,
        (ShaderOp.Less, _) => SpirvOp.ULessThan,
        (ShaderOp.LessOrEqual, 'f') => SpirvOp.FOrdLessThanEqual,
        (ShaderOp.LessOrEqual, 'i') => SpirvOp.SLessThanEqual,
        (ShaderOp.LessOrEqual, _) => SpirvOp.ULessThanEqual,
        (ShaderOp.Greater, 'f') => SpirvOp.FOrdGreaterThan,
        (ShaderOp.Greater, 'i') => SpirvOp.SGreaterThan,
        (ShaderOp.Greater, _) => SpirvOp.UGreaterThan,
        (_, 'f') => SpirvOp.FOrdGreaterThanEqual,
        (_, 'i') => SpirvOp.SGreaterThanEqual,
        _ => SpirvOp.UGreaterThanEqual,
    };
}
