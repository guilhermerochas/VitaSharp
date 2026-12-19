using VitaSharp.Core.Gxm.Shader;

namespace VitaSharp.Tests;

/// <summary>What the vertex and clip tests ask of a module of the translator, over <see cref="SpirvReader"/>.</summary>
internal static class SpirvModules
{
    public const uint EarlyFragmentTests = 9, DepthReplacing = 12;

    /// <summary>w - z of the final position: negative beyond the far plane.</summary>
    public const string FarDistance = "FSub(Position.w, Position.z)";

    /// <summary>The module of a shader; one the translator leaves to the GLSL compiler fails with its reason.</summary>
    public static SpirvReader Read(GeneratedShader shader)
    {
        Assert.True(shader.Spirv != null, $"not translated: {shader.NoModuleReason}");
        return SpirvReader.Read(shader.Spirv);
    }

    public static SpirvReader Read(GxpProgram program, ShaderHints hints, in ShaderGenerator.DeviceOptions options) =>
        Read(ShaderGenerator.Generate(program, hints, options, spirvDirect: true));

    public static SpirvReader Read(GxpProgram program, ShaderHints hints) => Read(program, hints, ShaderGenerator.CaptureDeviceOptions());

    /// <summary>The type of each variable of the module, by its name.</summary>
    public static Dictionary<string, string> Variables(this SpirvReader reader) =>
        reader.Find(SpirvOp.Variable).ToDictionary(variable => reader.NameOf(variable.Result), variable => reader.TypeName(reader.Definition(variable.Type).Operands[1]), StringComparer.Ordinal);

    /// <summary>The location of each output.</summary>
    public static int[] OutputLocations(this SpirvReader reader)
    {
        const uint Location = 30;
        return [.. reader.Find(SpirvOp.Variable).Where(variable => variable.Operands[0] == (uint)SpirvStorage.Output)
            .Select(variable => reader.Decoration(variable.Result, Location)).OfType<uint>().Select(location => (int)location)];
    }

    /// <summary>What each store to <paramref name="place"/> writes, in the order of the module.</summary>
    public static string[] ValuesOf(this SpirvReader reader, string place) => [.. reader.StoresTo(place).Select(store => reader.Describe(store.Operands[1]))];

    public static bool HasMode(this SpirvReader reader, uint mode) => reader.Find(SpirvOp.ExecutionMode).Any(instruction => instruction.Operands[1] == mode);

    /// <summary>The branch into each block that only drops the fragment; a drop without a condition fails.</summary>
    public static SpirvInstruction[] Discards(this SpirvReader reader) =>
        [.. reader.Find(SpirvOp.Kill).Select(kill => Assert.Single(reader.Find(SpirvOp.BranchConditional), branch => reader.Definition(branch.Operands[1]).Position == kill.Position - 1))];

    public static string ConditionOf(this SpirvReader reader, in SpirvInstruction branch) => reader.Describe(branch.Operands[0]);

    /// <summary>The stores, then the atomics, on the memory bound at <paramref name="buffer"/> (<c>set0.b3</c>).</summary>
    public static SpirvInstruction[] MemoryWrites(this SpirvReader reader, string buffer) =>
    [
        .. reader.StoresTo(buffer),
        .. reader.Instructions.Where(instruction => instruction.Op is SpirvOp.AtomicAnd or SpirvOp.AtomicOr or SpirvOp.AtomicUMin or SpirvOp.AtomicUMax
            && reader.Place(instruction.Operands[0]).StartsWith(buffer + "[", StringComparison.Ordinal)),
    ];

    /// <summary>What a module declares and does, a line each: capabilities, modes, variables, stores, branches, drops,
    /// texture reads and the other instructions with an effect.</summary>
    public static string[] Lines(this SpirvReader reader)
    {
        var lines = new List<string>();
        foreach (SpirvInstruction instruction in reader.Instructions)
        {
            uint[] operands = instruction.Operands.ToArray();
            switch (instruction.Op)
            {
                case SpirvOp.Capability:
                case SpirvOp.ExecutionMode:
                    lines.Add($"{instruction.Op} {operands[^1]}");
                    break;
                case SpirvOp.Variable:
                    lines.Add($"{(SpirvStorage)operands[0]} {reader.TypeName(reader.Definition(instruction.Type).Operands[1])} {reader.NameOf(instruction.Result)}");
                    break;
                case SpirvOp.Store:
                    lines.Add($"{reader.Place(operands[0])} = {reader.Describe(operands[1])}");
                    break;
                case SpirvOp.BranchConditional:
                    lines.Add($"if {reader.ConditionOf(instruction)}");
                    break;
                case SpirvOp.ImageWrite or SpirvOp.BeginInvocationInterlock or SpirvOp.EndInvocationInterlock or SpirvOp.Kill or SpirvOp.Return:
                case >= SpirvOp.ImageSampleImplicitLod and <= SpirvOp.ImageRead:
                case >= SpirvOp.AtomicUMin and <= SpirvOp.AtomicOr:
                    lines.Add($"{instruction.Op}");
                    break;
            }
        }

        return [.. lines];
    }

    /// <summary>The branches of a module by kind, the kinds it has: the ifs, the ifs with an else, the jumps out of a loop and
    /// to its next round (the end of its body is one) and the drops: <c>if 2, break 1, continue 2</c>.</summary>
    public static string Branches(this SpirvReader reader)
    {
        uint[] ends = [.. reader.Find(SpirvOp.LoopMerge).Select(loop => loop.Operands[0])];
        uint[] rounds = [.. reader.Find(SpirvOp.LoopMerge).Select(loop => loop.Operands[1])];
        int alone = 0, withElse = 0;
        foreach (SpirvInstruction selection in reader.Find(SpirvOp.SelectionMerge))
        {
            SpirvInstruction branch = reader.Instructions[selection.Position + 1];
            if (branch.Op != SpirvOp.BranchConditional)
            {
                continue;
            }

            uint merge = selection.Operands[0], otherwise = branch.Operands[2];
            SpirvInstruction first = reader.Instructions[reader.Definition(otherwise).Position + 1];
            if (otherwise == merge || (first.Op == SpirvOp.Branch && first.Operands[0] == merge))
            {
                alone++;
            }
            else
            {
                withElse++;
            }
        }

        uint[] jumps = [.. reader.Find(SpirvOp.Branch).Select(jump => jump.Operands[0])];
        (string Name, int Count)[] kinds =
        [
            ("if", alone), ("if-else", withElse), ("break", jumps.Count(target => ends.Contains(target))), ("continue", jumps.Count(target => rounds.Contains(target))),
            ("discard", reader.Find(SpirvOp.Kill).Count()),
        ];
        return string.Join(", ", kinds.Where(kind => kind.Count > 0).Select(kind => $"{kind.Name} {kind.Count}"));
    }

    /// <summary>The position's z of the program's clip position <paramref name="clip"/>: screen z = z * scale + offset * w,
    /// affine in clip space.</summary>
    public static string ScreenDepth(string clip) =>
        $"FAdd(FMul({clip}.z, rinfo[{(int)RenderInfoField.ZScale}]), FMul(rinfo[{(int)RenderInfoField.ZOffset}], {clip}.w))";

    /// <summary>The vertex epilogue every program shares: the depth is never limited, and only the far plane is cut, by the
    /// one clip distance.</summary>
    public static void AssertOnlyTheFarPlaneIsClipped(SpirvReader vertex)
    {
        string clip = Assert.Single(vertex.ValuesOf("Position"), value => value.StartsWith("local", StringComparison.Ordinal));
        Assert.Equal(["Position.w", ScreenDepth(clip)], vertex.ValuesOf("Position.z"));
        Assert.Equal([FarDistance], vertex.ValuesOf("ClipDistance[0]"));
        Assert.Single(vertex.StoresTo("ClipDistance"));
        Assert.Equal("float[1]", vertex.Variables()["ClipDistance"]);
    }
}
