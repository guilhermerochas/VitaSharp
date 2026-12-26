using System.Buffers.Binary;
using VitaSharp.Core.Gxm.Shader;

namespace VitaSharp.Tests;

/// <summary>
/// Loops, jumps, predicates and discard written as SPIR-V. Every program but the discards halves the colour a number of
/// times that depends on the pixel, so a jump to the wrong place gives another picture.
/// </summary>
public sealed partial class SpirvDirectParityTests
{
    private const string NmadPattern = "00001pppsrrydcbawwwwneeeemmoiittkkllffffffzzzzzzzggghhhhhhjjjjjj";
    private const string TestPattern = "01001ppps-oydrceavttiizzmhhhnnbbkkffgggggggwlluuuujjjjjjjqqqqqqq";
    private const string KillPattern = "11111001--11000000000pp0000001101111----------------------------";
    private const string BranchPattern = "11111ppps000e-----wynba00r----------------iloooooooooooooooooooo";

    // register numbers; the coordinate is in pa0-pa3
    private const uint Colour = 0, Round = 4, Limit = 8, InnerRound = 12;

    // banks, operations and swizzles as the instructions encode them
    private const uint Temporary = 0, PrimaryAttribute = 2, Multiply = 0, Add = 1;

    private enum Test : uint
    {
        NotEqual = 0 << 2,
        Equal = (0 << 2) | 1,
        Less = 1 << 2,
        LessOrEqual = (1 << 2) | 1,
        Greater = 2 << 2,
        GreaterOrEqual = (2 << 2) | 1,
        Always = 3 << 2,
    }

    /// <summary>V32NMAD: destination = constants (0, 1, 2 or h(alf) for each component) operation source.</summary>
    private static ulong Nmad(uint operation, uint bank, uint register, string constants, uint sourceBank, uint source)
    {
        uint swizzle = 0;
        for (int i = 0; i < 4; i++)
        {
            swizzle |= (uint)(4 + "012h".IndexOf(constants[i], StringComparison.Ordinal)) << (i * 3);
        }

        return UsseEncoding.Encode(NmadPattern, ('s', 1), ('e', 15), ('w', 4) /* XYZW */, ('g', operation), ('t', bank), ('f', register / 2),
            ('z', swizzle & 0x7F), ('i', swizzle >> 7 & 3), ('c', swizzle >> 9 & 1), ('r', swizzle >> 10), ('l', sourceBank), ('j', source / 2));
    }

    private static readonly ulong s_colourIsCoordinate = Nmad(Add, Temporary, Colour, "0000", PrimaryAttribute, 0);
    private static readonly ulong s_roundIsZero = Nmad(Multiply, Temporary, Round, "0000", PrimaryAttribute, 0);
    private static readonly ulong s_limitIsCoordinatePlus2 = Nmad(Add, Temporary, Limit, "2222", PrimaryAttribute, 0);
    private static readonly ulong s_innerRoundIsZero = Nmad(Multiply, Temporary, InnerRound, "0000", PrimaryAttribute, 0);
    private static readonly ulong s_nextRound = Nmad(Add, Temporary, Round, "1111", Temporary, Round);
    private static readonly ulong s_nextInnerRound = Nmad(Add, Temporary, InnerRound, "1111", Temporary, InnerRound);
    private static readonly ulong s_halve = Nmad(Multiply, Temporary, Colour, "hhhh", Temporary, Colour);
    private static readonly ulong s_halveRedAndBlue = Nmad(Multiply, Temporary, Colour, "h1h1", Temporary, Colour);
    private static readonly ulong s_output = Nmad(Add, PrimaryAttribute, 0, "0000", Temporary, Colour);

    /// <summary>VTST.F32: predicate = first.channel test second.channel (temporaries).</summary>
    private static ulong Compare(uint predicate, uint first, Test test, uint second, uint channel) => UsseEncoding.Encode(TestPattern,
        ('s', 1), ('a', 1) /* F32 */, ('u', 14) /* subtract */, ('i', (uint)test >> 2), ('z', (uint)test & 1), ('h', channel), ('n', predicate), ('j', first / 2), ('q', second / 2));

    /// <summary>VTST of one operation of a primary attribute word and zero.</summary>
    private static ulong CompareResult(uint predicate, uint operation, Test test, uint channel) => UsseEncoding.Encode(TestPattern,
        ('s', 1), ('a', 1), ('u', operation), ('i', (uint)test >> 2), ('z', (uint)test & 1), ('h', channel), ('n', predicate), ('k', PrimaryAttribute), ('f', PrimaryAttribute));

    /// <summary>VTST of two primary attribute words as 32-bit integers.</summary>
    private static ulong CompareIntegers(bool signed, Test test) => UsseEncoding.Encode(TestPattern,
        ('s', 1), ('l', 1), ('u', signed ? 14u : 15u), ('i', (uint)test >> 2), ('z', (uint)test & 1), ('k', PrimaryAttribute), ('f', PrimaryAttribute), ('q', 1));

    /// <summary>BR at <paramref name="from"/> to <paramref name="to"/>, when the predicate is set (null: always).</summary>
    private static ulong Branch(int from, int to, uint? predicate = null) =>
        UsseEncoding.Encode(BranchPattern, ('p', predicate + 1 ?? 0), ('r', 1), ('o', (uint)(to - from) & 0xFFFFF));

    /// <summary>KILL, when predicate 0 or 1 is clear (null: always).</summary>
    private static ulong Kill(uint? unlessPredicate = null) => UsseEncoding.Encode(KillPattern, ('p', unlessPredicate + 1 ?? 0));

    /// <summary>The program after the three instructions (0-2) that set the colour, the round and the limits.</summary>
    private static ulong[] Flow(params ulong[] code) => [s_colourIsCoordinate, s_roundIsZero, s_limitIsCoordinatePlus2, .. code];

    /// <summary>Predicate 0 (x) or 1 (y): the rounds are past the pixel's limit.</summary>
    private static ulong PastLimit(uint predicate, uint round = Round) => Compare(predicate, round, Test.Greater, Limit, predicate);

    /// <summary>The programs by name, with the branches (<see cref="SpirvModules.Branches"/>) and the conditions each must
    /// have.</summary>
    private static readonly Dictionary<string, (string Branches, string[] Shown, ulong[] Code)> s_flowPrograms = new(StringComparer.Ordinal)
    {
        ["conditional break"] = ("if 1, break 1, continue 1", ["if p[0]"], Flow(s_nextRound, s_halve, PastLimit(0), Branch(6, 8, 0), Branch(7, 3), s_output)),
        ["break, code after it"] = ("break 1", ["0.5"], Flow(s_nextRound, s_halve, Branch(5, 8), s_halveRedAndBlue, Branch(7, 3), s_output)),
        ["conditional continue"] = ("if 2, break 1, continue 2", ["if p[0]", "if p[1]"], Flow(s_nextRound, PastLimit(0), Branch(5, 10, 0), PastLimit(1), Branch(7, 3, 1), s_halve, Branch(9, 3), s_output)),
        ["continue in a branch"] = ("if 2, break 1, continue 2", ["FOrdGreaterThan("], Flow(s_nextRound, PastLimit(1), Branch(5, 7, 1), Branch(6, 3), s_halve, PastLimit(0), Branch(9, 11, 0), Branch(10, 3), s_output)),
        ["nested loops"] = ("if 2, break 2, continue 2", ["if p[1]"], Flow(s_nextRound, s_innerRoundIsZero, s_nextInnerRound, s_halve, PastLimit(1, InnerRound), Branch(8, 10, 1), Branch(9, 5), PastLimit(0), Branch(11, 13, 0), Branch(12, 3), s_output)),
        ["if and else in a loop"] = ("if 1, if-else 1, break 1, continue 1", ["FOrdGreaterThan("], Flow(s_nextRound, PastLimit(1), Branch(5, 8, 1), s_halve, Branch(7, 9), s_halveRedAndBlue, PastLimit(0), Branch(10, 12, 0), Branch(11, 3), s_output)),
        ["if and else that both leave"] = ("if-else 1, break 1, continue 1", ["FOrdLessThan("], Flow(s_nextRound, s_halve, Compare(0, Round, Test.Less, Limit, 0), Branch(6, 8, 0), Branch(7, 11), s_halve, s_halveRedAndBlue, Branch(10, 3), s_output)),
        ["conditional discard"] = ("if 1, discard 1", ["if LogicalNot(p[0])", "FOrdLessThan("], Flow(Compare(0, Round, Test.Less, Colour, 0), Kill(0), s_output)),
        ["discard"] = ("discard 1", [], Flow(Kill(), s_output)),
        ["discard in a loop"] = ("if 2, break 1, continue 1, discard 1", ["FOrdLessThanEqual("], Flow(s_nextRound, s_halve, Compare(1, Round, Test.LessOrEqual, Limit, 1), Kill(1), PastLimit(0), Branch(8, 10, 0), Branch(9, 3), s_output)),
        ["test of nothing"] = ("if 1, discard 1", ["p[0] = true"], Flow(Compare(0, Round, Test.Always, Limit, 0), Kill(0), s_output)),
        ["not equal with NaN"] = ("if 1, discard 1", ["InverseSqrt(pa[0].x)", "FUnordNotEqual("], Flow(CompareResult(0, 5, Test.NotEqual, 0), Kill(0), s_output)),
        ["equal with NaN"] = ("if 1, discard 1", ["InverseSqrt(pa[0].x)", "FOrdEqual("], Flow(CompareResult(0, 5, Test.Equal, 0), Kill(0), s_output)),
        ["less or equal with NaN"] = ("if 1, discard 1", ["InverseSqrt(pa[0].x)", "FOrdLessThanEqual("], Flow(CompareResult(0, 5, Test.LessOrEqual, 0), Kill(0), s_output)),
        ["greater with NaN"] = ("if 1, discard 1", ["InverseSqrt(pa[0].x)", "FOrdGreaterThan("], Flow(CompareResult(0, 5, Test.Greater, 0), Kill(0), s_output)),
        ["greater or equal"] = ("if 1, discard 1", ["FOrdGreaterThanEqual("], Flow(CompareResult(0, 13, Test.GreaterOrEqual, 1), Kill(0), s_output)),
        ["signed less"] = ("if 1, discard 1", ["SLessThan("], Flow(CompareIntegers(true, Test.Less), Kill(0), s_output)),
        ["signed greater or equal"] = ("if 1, discard 1", ["SGreaterThanEqual("], Flow(CompareIntegers(true, Test.GreaterOrEqual), Kill(0), s_output)),
        ["unsigned greater"] = ("if 1, discard 1", ["UGreaterThan("], Flow(CompareIntegers(false, Test.Greater), Kill(0), s_output)),
        ["unsigned less or equal"] = ("if 1, discard 1", ["ULessThanEqual("], Flow(CompareIntegers(false, Test.LessOrEqual), Kill(0), s_output)),
        ["integers equal"] = ("if 1, discard 1", ["IEqual("], Flow(CompareIntegers(false, Test.Equal), Kill(0), s_output)),
        ["integers different"] = ("if 1, discard 1", ["INotEqual("], Flow(CompareIntegers(true, Test.NotEqual), Kill(0), s_output)),
    };

    public static TheoryData<string> FlowPrograms => [.. s_flowPrograms.Keys];

    /// <summary><see cref="FragmentGxp"/> with more code than it has room for: the code goes after everything else.</summary>
    private static byte[] FlowGxp(ulong[] code)
    {
        byte[] template = FragmentGxp(0);
        byte[] gxp = new byte[template.Length + code.Length * sizeof(ulong)];
        template.CopyTo(gxp, 0);
        BinaryPrimitives.WriteInt32LittleEndian(gxp.AsSpan(0x08), gxp.Length);
        BinaryPrimitives.WriteInt32LittleEndian(gxp.AsSpan(0x3C), code.Length);
        BinaryPrimitives.WriteInt32LittleEndian(gxp.AsSpan(0x40), template.Length - 0x40);
        for (int i = 0; i < code.Length; i++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(gxp.AsSpan(template.Length + i * sizeof(ulong)), code[i]);
        }

        return gxp;
    }

    /// <summary>The program with a discard that depends on the pixel, with more flags.</summary>
    internal static byte[] DiscardingGxp(uint flags)
    {
        byte[] gxp = FlowGxp(s_flowPrograms["conditional discard"].Code);
        BinaryPrimitives.WriteUInt32LittleEndian(gxp.AsSpan(0x14), GxpProgram.FlagFragment | flags);
        return gxp;
    }

    private static GeneratedShader Direct(byte[] gxp, ShaderHints hints, in ShaderGenerator.DeviceOptions options) =>
        ShaderGenerator.Generate(new GxpProgram(gxp, 0x81000000), hints, options, spirvDirect: true);

    private static void AssertValid(GeneratedShader shader, string name = "")
    {
        Assert.True(shader.Spirv != null, $"{name} not translated: {shader.NoModuleReason}");
        if (Validator() is { } validator)
        {
            string error = Validate(validator, shader.Spirv!);
            Assert.True(error.Length == 0, $"{name} {error}");
        }
    }

    private static HashSet<uint> Opcodes(byte[] module)
    {
        var opcodes = new HashSet<uint>();
        for (int at = 20; at < module.Length;)
        {
            uint word = BinaryPrimitives.ReadUInt32LittleEndian(module.AsSpan(at));
            opcodes.Add(word & 0xFFFF);
            at += (int)(word >> 16) * sizeof(uint);
        }

        return opcodes;
    }

    [Theory]
    [MemberData(nameof(FlowPrograms))]
    public void ControlFlowIsWrittenAsValidSpirv(string name)
    {
        (string branches, string[] shown, ulong[] code) = s_flowPrograms[name];
        GeneratedShader shader = Direct(FlowGxp(code), new ShaderHints([], [], 0, false, 0), s_options);
        AssertValid(shader);
        SpirvReader module = Reader(shader);
        Assert.Equal(branches, module.Branches());
        string[] lines = module.Lines();
        Assert.All(shown, text => Assert.Contains(lines, line => line.Contains(text, StringComparison.Ordinal)));
    }

    /// <summary>shaderc decides what a discard is (kill, terminate or demote): derivatives and stores after it depend on it.</summary>
    [Fact]
    public void ADiscardIsTheInstructionShadercWrites()
    {
        uint[] endings = [252 /* OpKill */, 4416 /* OpTerminateInvocation */, 5380 /* OpDemoteToHelperInvocation */];
        GeneratedShader shader = Direct(FlowGxp(s_flowPrograms["conditional discard"].Code), new ShaderHints([], [], 0, false, 0), s_options);
        AssertValid(shader);
        byte[] frozen = FrozenShaders.Load("flow").Module(FlowScene, "conditional discard");
        Assert.Equal(endings.Where(Opcodes(frozen).Contains), endings.Where(Opcodes(shader.Spirv!).Contains));
        Assert.Contains(252u, Opcodes(shader.Spirv!));
    }

    /// <summary>The discards the generator adds for the far plane and the user clip planes; a discard has no meaning in a
    /// vertex program, which is written without it, with a warning.</summary>
    [Fact]
    public void TheClipDiscardsAreWrittenAsValidSpirv()
    {
        byte[] gxp = FlowGxp([s_colourIsCoordinate, s_output]);
        ShaderHints plain = new([], [], 0, false, 0);
        GeneratedShader farPlane = Direct(gxp, plain, s_options with { FarPlane = ShaderGenerator.FarPlaneClip.Discard });
        AssertValid(farPlane);
        SpirvReader farModule = Reader(farPlane);
        Assert.Equal("FOrdLessThan(in14, 0)", farModule.ConditionOf(Assert.Single(farModule.Discards())));
        GeneratedShader planes = Direct(gxp, plain with { FragmentClip = ShaderGenerator.FragmentClipFar | 0x1F }, s_options);
        AssertValid(planes);
        // the far plane, then the five user planes
        string beyondAny = new[] { "in14", "in15.x", "in15.y", "in15.z", "in15.w", "in0.x" }.Select(distance => $"FOrdLessThan({distance}, 0)")
            .Aggregate((before, next) => $"LogicalOr({before}, {next})");
        SpirvReader planesModule = Reader(planes);
        Assert.Equal(beyondAny, planesModule.ConditionOf(Assert.Single(planesModule.Discards())));
        GeneratedShader vertex = ShaderGenerator.Generate(ShaderGlslSnapshotTests.CodeProgram([Kill()], fragment: false), plain, s_options, spirvDirect: true);
        AssertValid(vertex);
        Assert.Null(vertex.NoModuleReason);
        Assert.Contains("KILL in a vertex program (left out)", vertex.Warnings);
        Assert.DoesNotContain((uint)SpirvOp.Kill, Opcodes(vertex.Spirv!));
    }

    private const string FlowScene = "control flow", FarPlaneScene = "far plane";
    private const string FarPlaneCase = "far plane discard";

    private static readonly byte[] s_farPlaneGxp = FlowGxp([s_colourIsCoordinate, s_output]);

    /// <summary>The programs whose frozen modules are the family "flow".</summary>
    internal static FrozenShaders.Case[] FlowCases =>
    [
        .. s_flowPrograms.Select(program => new FrozenShaders.Case(FlowScene, program.Key, FlowGxp(program.Value.Code))),
        new(FlowScene, FrozenShaders.VertexCase, RendererTextureTests.VertexGxp()),
        new(FarPlaneScene, FarPlaneCase, s_farPlaneGxp),
        new(FarPlaneScene, FrozenShaders.VertexCase, RendererTextureTests.VertexGxp()),
    ];

    private static FrozenShaders.Scene FlowReference(string scene, in ShaderGenerator.DeviceOptions options) =>
        FrozenShaders.Load("flow").SceneOf(scene, FlowCases, options, FrozenShaders.RecordsNow ? FrozenShaders.Compile : null);

    [SoftwareVulkanFact]
    [Trait("ShaderReference", "flow")]
    public void TheDirectModulesDrawThePixelsOfTheFrozenModules()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        string[] names = [.. s_flowPrograms.Keys];
        Drawing[] programs = [.. names.Select(name => Drawing.Of(FlowGxp(s_flowPrograms[name].Code)))];
        FrozenShaders.Scene scene = FlowReference(FlowScene, s_options);
        (List<byte[]> frozen, List<byte[]> spirv) = RenderBoth(programs, scene);
        Assert.Empty(scene.Problems());
        string[] different = [.. names.Where((_, i) => !frozen[i].SequenceEqual(spirv[i]))];
        Assert.True(different.Length == 0, $"other pixels: {string.Join(", ", different)}");
        string[] pictures = [.. frozen.Select(image => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(image)))];
        string described = string.Join('\n', names.Select((name, i) => $"{pictures[i][..8]} {frozen[i].Distinct().Count()} {name}"));
        // the loops and the discards that depend on the pixel are each a picture of their own
        string[] flow = [.. names.TakeWhile(name => name != "test of nothing")];
        Assert.True(pictures.Take(flow.Length).Distinct().Count() == flow.Length, described);
        Assert.True(pictures.Distinct().Count() >= flow.Length + 4, described);
        scene.Keep();
    }

    /// <summary>The comparison sees a module in the place of another: the two cases that swapped theirs, and only they, differ.</summary>
    [SoftwareVulkanFact]
    public void TheModuleOfAnotherCaseDrawsOtherPixels()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        string[] names = ["conditional break", "nested loops", "conditional discard"];
        Drawing[] programs = [.. names.Select(name => Drawing.Of(FlowGxp(s_flowPrograms[name].Code)))];
        var swapped = FrozenShaders.Load("flow");
        swapped.Swap(FlowScene, names[0], names[2]);
        FrozenShaders.Case[] cases = [.. FlowCases.Where(one => one.Name == FrozenShaders.VertexCase || names.Contains(one.Name))];
        FrozenShaders.Scene scene = swapped.SceneOf(FlowScene, cases, s_options, compile: null);
        (List<byte[]> frozen, List<byte[]> spirv) = RenderBoth(programs, scene);
        Assert.DoesNotContain(scene.Problems(), problem => !problem.StartsWith("left over", StringComparison.Ordinal)); // the cases not drawn here
        Assert.Equal([names[0], names[2]], names.Where((_, i) => !frozen[i].SequenceEqual(spirv[i])));
    }

    /// <summary>The far plane as a discard: the corner of the triangle with a w below its z is cut.</summary>
    [SoftwareVulkanFact]
    [Trait("ShaderReference", "flow")]
    public void TheFarPlaneDiscardDrawsThePixelsOfTheFrozenModules()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        Drawing[] wholeAndCut = [Drawing.Of(s_farPlaneGxp), Drawing.Of(s_farPlaneGxp, firstW: 0.25f)];
        FrozenShaders.Scene scene = FlowReference(FarPlaneScene, s_options with { FarPlane = ShaderGenerator.FarPlaneClip.Discard });
        (List<byte[]> frozen, List<byte[]> spirv) = RenderBoth(wholeAndCut, scene, "+FarPlaneDiscard"); // the vertex program writes the far plane too
        Assert.Empty(scene.Problems());
        Assert.False(frozen[0].SequenceEqual(frozen[1]), "nothing was cut");
        Assert.True(frozen[0].SequenceEqual(spirv[0]), "other pixels in the whole triangle");
        Assert.True(frozen[1].SequenceEqual(spirv[1]), "other pixels");
        scene.Keep();
    }
}
