using System.Buffers.Binary;
using System.Text.RegularExpressions;
using VitaSharp.Core.Gxm.Shader;

namespace VitaSharp.Tests;

/// <summary>
/// <see cref="ShaderGenerator.VectorLoads"/>: a USSE memory load of four words (Killzone's skinning vertex programs
/// read their bone matrices that way) becomes one quad load, which reads the four words with one 128-bit load
/// through a uvec4 view of the same binding when the address is 16-byte aligned and all four words are in range, and
/// falls back to the four <c>fetchMemory</c> word loads otherwise, so the values never change. Off, the program
/// keeps the word loads. The instruction is the load Killzone's vertex programs use (VLDST, four F32 words through
/// the pointer in sa[5].z), in a synthetic program with one uniform buffer.
/// </summary>
[Collection("guest")]
public sealed class VectorLoadsTests
{
    private const ulong FourWordLoad = 0xE8833084A3C58000;
    private const ulong PositionMoveA = 0x6081000460600003;
    private const ulong PositionMoveB = 0x50C9000A20200180;

    /// <summary>A program with one uniform buffer of <paramref name="bufferBytes"/> bytes (memory only) and <paramref name="code"/>.</summary>
    private static GxpProgram Program(ulong[] code, bool fragment, uint bufferBytes)
    {
        byte[] d = new byte[0x100 + code.Length * 8];
        void W32(int o, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(o), v);
        if (fragment)
        {
            W32(0x14, GxpProgram.FlagFragment);
        }

        W32(0x24, 1); // parameter count
        W32(0x28, 0xC0 - 0x28); // parameter table
        W32(0xC0, 0xF0 - 0xC0); // name (empty)
        d[0xC4] = (byte)ParamCategory.UniformBuffer | ((byte)ParamType.Aggregate << 4);
        W32(0xC8, bufferBytes); // array size: bytes of the buffer
        W32(0xCC, 0); // resource index: buffer 0
        W32(0x3C, (uint)code.Length);
        W32(0x40, 0x100 - 0x40);
        for (int i = 0; i < code.Length; i++)
        {
            W32(0x100 + i * 8, (uint)code[i]);
            W32(0x104 + i * 8, (uint)(code[i] >> 32));
        }
        return new GxpProgram(d, 0x81000000);
    }

    private static GeneratedShader Generate(bool vectorLoads, bool fragment, uint bufferBytes = 256, bool split = false)
    {
        bool savedVector = ShaderGenerator.VectorLoads;
        bool savedSplit = ShaderGenerator.SplitUniformSlots;
        ShaderGenerator.VectorLoads = vectorLoads;
        ShaderGenerator.SplitUniformSlots = split;
        try
        {
            ulong[] code = fragment ? [FourWordLoad] : [FourWordLoad, PositionMoveA, PositionMoveB];
            return RegisterModules.Translate(Program(code, fragment, bufferBytes), new ShaderHints([], [], 0x00000000, false, 0));
        }
        finally
        {
            ShaderGenerator.VectorLoads = savedVector;
            ShaderGenerator.SplitUniformSlots = savedSplit;
        }
    }

    // ------------------------------------------------------------------ the module, its variables of main all named "local"

    /// <summary>The address of the load: the program computes it into a variable.</summary>
    private const string Address = "IAdd(local, 0)";

    /// <summary>The addresses of four loads of one word, and of the four that stand in for a quad.</summary>
    private static readonly string[] s_words = [Address, "IAdd(local, 4)", "IAdd(local, 8)", "IAdd(local, 12)"];
    private static readonly string[] s_fallbackWords = [Address, $"IAdd({Address}, 4)", $"IAdd({Address}, 8)", $"IAdd({Address}, 12)"];

    private static string WithoutNumbers(string text) => Regex.Replace(text, @"\blocal\d+", "local");

    /// <summary>The buffer words loaded, in order.</summary>
    private static string[] Loads(SpirvReader module) => [.. RegisterModules.BufferLoads(module).Select(load => WithoutNumbers(module.Place(load.Operands[0])))];

    /// <summary>The branches of the memory loads (not the one of the vertex position, on the push constants).</summary>
    private static SpirvInstruction[] Branches(SpirvReader module) =>
        [.. module.Find(SpirvOp.BranchConditional).Where(branch => !module.Describe(branch.Operands[0]).Contains("rinfo", StringComparison.Ordinal))];

    private static string[] Conditions(SpirvReader module) => [.. Branches(module).Select(branch => WithoutNumbers(module.Describe(branch.Operands[0])))];

    /// <summary>An instruction runs only when <paramref name="branch"/> takes its first way (or, <paramref name="otherwise"/>, its
    /// second).</summary>
    private static bool Inside(SpirvReader module, SpirvInstruction branch, SpirvInstruction instruction, bool otherwise = false) =>
        module.RunsBefore(module.Definition(branch.Operands[otherwise ? 2 : 1]), instruction);

    private static string WordIndex(string address) => $"ShiftRightLogical(Bitcast<uint>({address}), 2u)";

    private static string QuadIndex(string address) => $"ShiftRightLogical(Bitcast<uint>({address}), 4u)";

    private static string[] WordLoads(string buffer, string[] addresses) => [.. addresses.Select(address => $"{buffer}[{WordIndex(address)}]")];

    /// <summary>The four words of the quad <paramref name="index"/>.</summary>
    private static string[] QuadLoads(string buffer, string index)
    {
        string first = $"ShiftLeftLogical({index}, 2u)";
        return [$"{buffer}[{first}]", $"{buffer}[IAdd({first}, 1u)]", $"{buffer}[IAdd({first}, 2u)]", $"{buffer}[IAdd({first}, 3u)]"];
    }

    private static string[] WordBounds(string buffer, string[] addresses) => [.. addresses.Select(address => $"ULessThan({WordIndex(address)}, ArrayLength({buffer}, 0))")];

    /// <summary>One read-only block of words on the binding (no second view: aliasing, refused by MoltenVK).</summary>
    private static void AssertOneReadOnlyWordBlock(SpirvReader module, string buffer)
    {
        const uint NonWritable = 24, Restrict = 19;
        SpirvInstruction variable = Assert.Single(module.Find(SpirvOp.Variable), candidate => module.NameOf(candidate.Result) == buffer);
        Assert.NotNull(module.Decoration(variable.Result, Restrict));
        uint block = RegisterModules.VariableType(module, buffer);
        Assert.Equal("uint[]", module.TypeName(module.Definition(block).Operands[0]));
        Assert.Contains(module.Find(SpirvOp.MemberDecorate), member => member.Operands[0] == block && member.Operands[2] == NonWritable);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OffTheFourWordsAreLoadedOneByOne(bool fragment)
    {
        SpirvReader module = RegisterModules.Read(Generate(false, fragment));

        string buffer = fragment ? "set0.b1" : "set0.b0";
        Assert.Equal(WordLoads(buffer, s_words), Loads(module));
        Assert.Equal(WordBounds(buffer, s_words), Conditions(module));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnTheFourWordsComeFromOneAlignedLoadWithTheWordLoadsAsFallback(bool fragment)
    {
        SpirvReader module = RegisterModules.Read(Generate(true, fragment));

        // one quad for the four words, its components into the four destination registers
        string buffer = fragment ? "set0.b1" : "set0.b0";
        string[] quad = QuadLoads(buffer, QuadIndex(Address));
        string[] values = [.. RegisterModules.StoredValues(module).Select(WithoutNumbers)];
        Assert.Equal([.. quad, .. WordLoads(buffer, s_fallbackWords)], Loads(module));
        Assert.Contains($"Bitcast<float4>(uint4({string.Join(", ", quad)}))", values);
        Assert.Contains("float4(local, local, local, local)", values);
        SpirvInstruction[] components = [.. module.Find(SpirvOp.Store).Where(store => Regex.IsMatch(module.Describe(store.Operands[1]), @"^local\d+\.[xyzw]$"))];
        Assert.Equal(["local.x", "local.y", "local.z", "local.w"], components.Select(store => WithoutNumbers(module.Describe(store.Operands[1]))));
        Assert.Equal(["pa[7].z", "pa[7].w", "pa[8].x", "pa[8].y"], components.Select(store => module.Place(store.Operands[0])));
        // the aligned in-range test of the whole quad guards the four word reads, and the words are read when it was not
        Assert.Equal([buffer], RegisterModules.VariableNames(module).Where(name => name.StartsWith("set0.", StringComparison.Ordinal)));
        AssertOneReadOnlyWordBlock(module, buffer);
        string quadBound = $"ULessThan({QuadIndex(Address)}, ShiftRightLogical(ArrayLength({buffer}, 0), 2u))";
        Assert.Equal([$"IEqual(BitwiseAnd({Address}, 15), 0)", quadBound, "LogicalNot(local)", .. WordBounds(buffer, s_fallbackWords)], Conditions(module));
        SpirvInstruction[] branches = Branches(module), loads = RegisterModules.BufferLoads(module);
        Assert.All(loads[..4], load => Assert.True(Inside(module, branches[0], load) && Inside(module, branches[1], load)));
        Assert.All(loads[4..], load => Assert.True(Inside(module, branches[2], load)));
    }

    [Fact]
    public void SplitSlotsAreTestedBeforeTheUniformData()
    {
        SpirvReader module = RegisterModules.Read(Generate(true, fragment: false, bufferBytes: 8192, split: true));

        string buffer = $"set0.b{ShaderGenerator.SplitBinding(true, 0)}";
        AssertOneReadOnlyWordBlock(module, buffer);
        uint flag = ShaderGenerator.SplitFlag(0);
        string splitQuad = QuadIndex($"BitwiseAnd({Address}, {flag - 1})"), uniformQuad = QuadIndex(Address);
        Assert.Equal([.. QuadLoads(buffer, splitQuad), .. QuadLoads("set0.b0", uniformQuad)], Loads(module)[..8]);
        // the split slot's flag is tested before the uniform data, as a word load does
        string[] conditions =
        [
            $"IEqual(BitwiseAnd({Address}, 15), 0)",
            $"INotEqual(BitwiseAnd({Address}, {flag}), 0)",
            $"ULessThan({splitQuad}, 512u)",
            $"ULessThan({uniformQuad}, ShiftRightLogical(ArrayLength(set0.b0, 0), 2u))",
        ];
        Assert.Equal(conditions, Conditions(module)[..4]);
        SpirvInstruction[] branches = Branches(module), loads = RegisterModules.BufferLoads(module);
        Assert.All(loads[..4], load => Assert.True(Inside(module, branches[1], load) && Inside(module, branches[2], load)));
        Assert.All(loads[4..8], load => Assert.True(Inside(module, branches[1], load, otherwise: true) && Inside(module, branches[3], load)));
    }

    /// <summary>The load's pointer register in the secondary program (per-draw setup), sa[5].z: secondary-attribute word 22.</summary>
    private const int PointerWord = 22;

    private static SpirvReader TranslateLoad(bool constantPointer)
    {
        bool saved = ShaderGenerator.VectorLoads;
        ShaderGenerator.VectorLoads = true;
        try
        {
            var emitter = new SpirvEmitter();
            emitter.UseMemory(vertex: false, hasUniforms: true, hasMapped: false, splitSlots: []);
            var translator = new UsseTranslator(Program([FourWordLoad], fragment: true, 256), emitter);
            if (constantPointer)
            {
                translator.ConstantPointerWords.Add(PointerWord);
            }

            translator.TranslateProgram([FourWordLoad], true);
            // the banks in the order the reader names them
            Bank[] banks = [Bank.PrimAttr, Bank.SecAttr, Bank.Temp, Bank.Output, Bank.FpInternal];
            byte[]? spirv = emitter.Build(vertex: false, banks.ToDictionary(bank => bank, _ => 16));
            Assert.True(spirv != null, $"not translated: {emitter.Unsupported}");
            return SpirvReader.Read(spirv);
        }
        finally
        {
            ShaderGenerator.VectorLoads = saved;
        }
    }

    [Fact]
    public void ALoadThroughAConstantPointerStaysWordLoads()
    {
        // a compile-time address: the Mali driver promotes the word loads to uniform registers (malioc, Killzone's
        // dd6a78762dffd68a varying shader: 30 load/store cycles with them as word loads, 78 as vector loads)
        SpirvReader constant = TranslateLoad(constantPointer: true);
        SpirvReader computed = TranslateLoad(constantPointer: false);

        Assert.Equal(WordLoads("set0.b1", s_words), Loads(constant));
        Assert.Equal([.. QuadLoads("set0.b1", QuadIndex(Address)), .. WordLoads("set0.b1", s_fallbackWords)], Loads(computed));
    }

    /// <summary>Each variant's module is whole, and valid for spirv-val where it is installed.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void TheVectorLoadsGiveAWholeModule(bool fragment, bool split)
    {
        GeneratedShader shader = Generate(true, fragment, split ? 8192u : 256u, split);

        Assert.True(shader.Spirv != null, $"not translated: {shader.NoModuleReason}");
        Assert.Null(ModuleCheck.Error(shader.Spirv));
    }

    /// <summary>The check of the variants' modules tells a whole module with a value of the wrong type.</summary>
    [SpirvValidatorTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void AVectorLoadModuleWithAnInvalidOperandIsTold(bool fragment, bool split)
    {
        byte[] invalid = ModuleCheck.WithAStoreOfTheWrongType(Generate(true, fragment, split ? 8192u : 256u, split).Spirv!);

        Assert.Null(ShaderCorpusTable.ModuleError(invalid));
        Assert.StartsWith("spirv-val: ", ModuleCheck.Error(invalid));
    }
}
