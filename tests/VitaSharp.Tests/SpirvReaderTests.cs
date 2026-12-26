using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary><see cref="SpirvReader"/> over modules written here by hand: names, values, order and malformed modules. The
/// translator's own modules are read in <see cref="SpirvDirectParityTests"/>, at the end of this file.</summary>
public sealed class SpirvReaderTests
{
    private const uint BuiltIn = 11, Location = 30, Binding = 33, DescriptorSet = 34;

    private readonly SpirvModuleBuilder _module = new();

    private uint Float => _module.Type('f', 1);

    private uint Float4 => _module.Type('f', 4);

    private uint FloatConstant(float value) => _module.Constant('f', BitConverter.SingleToUInt32Bits(value));

    private uint Index(int index) => _module.Constant('i', (uint)index);

    private uint Variable(SpirvStorage storage, uint type, params ReadOnlySpan<uint> decoration)
    {
        uint variable = _module.GlobalVariable(storage, type);
        if (decoration.Length > 0)
        {
            _module.Decorate(variable, decoration);
        }

        return variable;
    }

    private uint Element(uint variable, SpirvStorage storage, params ReadOnlySpan<uint> indices) =>
        _module.Emit(SpirvOp.AccessChain, _module.PointerType(storage, Float), [variable, .. indices]);

    private SpirvReader Read(bool vertex = false) => SpirvReader.Read(_module.Build(vertex));

    [Fact]
    public void VariablesAreNamedByTheirDecorations()
    {
        uint input = Variable(SpirvStorage.Input, Float4, Location, 4), output = Variable(SpirvStorage.Output, Float4, Location, 0);
        uint position = Variable(SpirvStorage.Input, Float4, BuiltIn, 15), unknown = Variable(SpirvStorage.Input, Float, BuiltIn, 99);
        uint distances = Variable(SpirvStorage.Output, _module.ArrayType(Float, 8), BuiltIn, 3);
        uint buffer = _module.StorageBuffer(3), constants = Variable(SpirvStorage.PushConstant, _module.FloatBlockType(9));
        uint sampler = Variable(SpirvStorage.UniformConstant, _module.SampledImageType(cube: false), Binding, 5);
        _module.Decorate(sampler, DescriptorSet, 2);
        uint lone = Variable(SpirvStorage.Private, Float4), local = _module.LocalVariable(Float);
        uint distance = Element(distances, SpirvStorage.Output, Index(1)), field = Element(constants, SpirvStorage.PushConstant, Index(8));
        uint word = _module.Emit(SpirvOp.AccessChain, _module.PointerType(SpirvStorage.Uniform, _module.Type('u', 1)), buffer, Index(0), Index(7));

        SpirvReader reader = Read();
        uint[] variables = [input, output, position, unknown, distances, buffer, constants, sampler, lone, local];
        Assert.Equal(["in4", "out0", "FragCoord", "BuiltIn99", "ClipDistance", "set0.b3", "rinfo", "set2.b5", "private0", "local0"], variables.Select(reader.NameOf));
        Assert.Equal(["ClipDistance[1]", "rinfo[8]", "set0.b3[7]"], new[] { distance, field, word }.Select(pointer => reader.Place(pointer)));
    }

    /// <summary>The banks are only named in a module laid out as the emitter's.</summary>
    [Fact]
    public void FivePrivateVectorArraysAreTheBanks()
    {
        uint[] banks = [.. Enumerable.Range(1, 5).Select(size => _module.GlobalVariable(SpirvStorage.Private, _module.ArrayType(Float4, size)))];
        uint predicates = _module.GlobalVariable(SpirvStorage.Private, _module.ArrayType(_module.Type('b', 1), 4));
        uint indices = _module.GlobalVariable(SpirvStorage.Private, _module.ArrayType(_module.Type('i', 1), 2));
        uint thread = _module.GlobalVariable(SpirvStorage.Private, _module.ArrayType(Float, 16));
        uint other = _module.GlobalVariable(SpirvStorage.Private, Float4);
        byte[] module = _module.Build(vertex: false);
        uint[] variables = [.. banks, predicates, indices, thread, other];

        Assert.Equal(["pa", "sa", "r", "o", "fi", "p", "idx", "thread", "private0"], variables.Select(SpirvReader.Read(module).NameOf));

        module[2 * sizeof(uint)] = 1; // another tool wrote it
        Assert.Equal(Enumerable.Range(0, 9).Select(i => $"private{i}"), variables.Select(SpirvReader.Read(module).NameOf));
    }

    [Fact]
    public void AValueIsFollowedThroughTheMemoryItWasStoredIn()
    {
        uint input = Variable(SpirvStorage.Input, Float4, Location, 0), output = Variable(SpirvStorage.Output, Float4, Location, 0);
        uint vector = _module.LocalVariable(Float4), never = _module.LocalVariable(Float);
        _module.EmitStatement(SpirvOp.Store, vector, _module.Emit(SpirvOp.Load, Float4, input));
        _module.EmitStatement(SpirvOp.Store, Element(vector, SpirvStorage.Function, Index(3)), FloatConstant(0.5f));
        uint green = _module.Emit(SpirvOp.Load, Float, Element(vector, SpirvStorage.Function, Index(1)));
        uint doubled = _module.Emit(SpirvOp.FAdd, Float, green, _module.Emit(SpirvOp.Load, Float, never));
        uint whole = _module.Emit(SpirvOp.Load, Float4, vector);
        _module.EmitStatement(SpirvOp.Store, vector, _module.RepeatedConstant(Float4, FloatConstant(1), 4)); // after the loads: it changes nothing
        _module.EmitStatement(SpirvOp.Store, output, whole);

        SpirvReader reader = Read();
        Assert.Equal("local0", reader.Describe(whole));
        Assert.Equal("float4(in0.x, in0.y, in0.z, 0.5)", reader.Source(whole));
        Assert.Equal(reader.Source(whole), reader.SourceOf("out0"));
        Assert.Equal("FAdd(local0.y, local1)", reader.Describe(doubled));
        Assert.Equal("FAdd(in0.y, local1)", reader.Source(doubled));
        Assert.Equal("...", reader.Source(doubled, depth: 0));
        Assert.Equal("FAdd(..., ...)", reader.Source(doubled, depth: 1));
        Assert.Throws<InvalidOperationException>(() => reader.SourceOf("out1"));
    }

    /// <summary>A component of a vector operation and the operation of the components are the same text; a scalar operand
    /// serves them all, and an operation across components keeps its own.</summary>
    [Fact]
    public void AComponentOfAVectorOperationIsTheOperationOfTheComponents()
    {
        uint left = _module.Emit(SpirvOp.Load, Float4, Variable(SpirvStorage.Input, Float4, Location, 0));
        uint right = _module.Emit(SpirvOp.Load, Float4, Variable(SpirvStorage.Input, Float4, Location, 1));
        uint product = _module.Emit(SpirvOp.FMul, Float4, left, right);
        uint rounded = _module.EmitExtended(GlslStd450.Floor, Float4, product);
        uint chosen = _module.Emit(SpirvOp.Select, Float4, _module.BoolConstant(true), rounded, right);
        uint bits = _module.Emit(SpirvOp.Bitcast, _module.Type('u', 4), chosen);
        uint blue = _module.Emit(SpirvOp.CompositeExtract, _module.Type('u', 1), bits, 2);
        uint scalar = _module.Emit(SpirvOp.FMul, Float, _module.Emit(SpirvOp.CompositeExtract, Float, left, 2), _module.Emit(SpirvOp.CompositeExtract, Float, right, 2));
        uint halves = _module.EmitExtended(GlslStd450.UnpackHalf2x16, _module.Type('f', 2), _module.Constant('u', 5));
        uint half = _module.Emit(SpirvOp.CompositeExtract, Float, halves, 1);

        SpirvReader reader = Read();
        Assert.Equal("FMul(in0.z, in1.z)", reader.Source(scalar));
        Assert.Equal("FMul(in0, in1)", reader.Source(product));
        Assert.Equal("Bitcast<uint>(Select(true, Floor(FMul(in0.z, in1.z)), in1.z))", reader.Source(blue));
        Assert.Equal("UnpackHalf2x16(5u).y", reader.Source(half));
    }

    /// <summary>A value squared forty times would be a text of 2^40 names.</summary>
    [Fact]
    public void ATextOfSharedValuesStaysShort()
    {
        uint value = _module.Emit(SpirvOp.Load, Float, Variable(SpirvStorage.Input, Float, Location, 0));
        for (int i = 0; i < 40; i++)
        {
            value = _module.Emit(SpirvOp.FMul, Float, value, value);
        }

        Assert.InRange(Read().Source(value, depth: 100).Length, 1000, 100_000);
    }

    /// <summary>One path stores to the word and the other does not: the value is neither; a word both leave alone keeps the
    /// store before the branch. A computed index may be any word.</summary>
    [Fact]
    public void AStoreOfOnePathOrOfAComputedIndexIsNotTheSource()
    {
        uint word = _module.LocalVariable(Float), kept = _module.LocalVariable(Float), array = _module.LocalVariable(_module.ArrayType(Float, 4));
        uint index = _module.Emit(SpirvOp.Load, _module.Type('i', 1), Variable(SpirvStorage.Input, _module.Type('i', 1), BuiltIn, 42));
        uint then = _module.NewId(), merge = _module.NewId();
        _module.EmitStatement(SpirvOp.Store, word, FloatConstant(1));
        _module.EmitStatement(SpirvOp.Store, kept, FloatConstant(2));
        _module.EmitStatement(SpirvOp.SelectionMerge, merge, 0);
        _module.EmitStatement(SpirvOp.BranchConditional, _module.BoolConstant(true), then, merge);
        _module.StartBlock(then);
        _module.EmitStatement(SpirvOp.Store, word, FloatConstant(3));
        uint inside = _module.Emit(SpirvOp.Load, Float, word);
        _module.EmitStatement(SpirvOp.Branch, merge);
        _module.StartBlock(merge);
        uint after = _module.Emit(SpirvOp.Load, Float, word), still = _module.Emit(SpirvOp.Load, Float, kept);
        uint second = Element(array, SpirvStorage.Function, Index(1));
        _module.EmitStatement(SpirvOp.Store, second, FloatConstant(4));
        uint before = _module.Emit(SpirvOp.Load, Float, second);
        _module.EmitStatement(SpirvOp.Store, Element(array, SpirvStorage.Function, index), FloatConstant(5));
        uint perhaps = _module.Emit(SpirvOp.Load, Float, second);

        SpirvReader reader = Read(vertex: true);
        Assert.Equal(["3", "merge(local0)", "2", "4", "merge(local2[1])"], new[] { inside, after, still, before, perhaps }.Select(id => reader.Source(id)));
        Assert.Equal(["1", "3"], reader.StoresTo("local0").Select(store => reader.Source(store.Operands[1])));
        Assert.Equal("local2[VertexIndex]", reader.Place(reader.StoresTo("local2").Last().Operands[0]));
        Assert.True(reader.RunsBefore(reader.StoresTo("local0").First(), reader.Definition(after)));
        Assert.True(reader.RunsBefore(reader.StoresTo("local0").Last(), reader.Definition(inside)));
        Assert.False(reader.RunsBefore(reader.Definition(inside), reader.Definition(after))); // first in the module, but not on every path
        Assert.False(reader.RunsBefore(reader.Definition(after), reader.Definition(inside)));
    }

    /// <summary>What a loop's later rounds store is seen at its start.</summary>
    [Fact]
    public void AStoreLaterInALoopIsNotLost()
    {
        uint counter = _module.LocalVariable(Float), constant = _module.LocalVariable(Float);
        uint header = _module.NewId(), next = _module.NewId(), merge = _module.NewId();
        _module.EmitStatement(SpirvOp.Store, counter, FloatConstant(0));
        _module.EmitStatement(SpirvOp.Store, constant, FloatConstant(7));
        _module.EmitStatement(SpirvOp.Branch, header);
        _module.StartBlock(header);
        uint round = _module.Emit(SpirvOp.Load, Float, counter), same = _module.Emit(SpirvOp.Load, Float, constant);
        _module.EmitStatement(SpirvOp.LoopMerge, merge, next, 0);
        _module.EmitStatement(SpirvOp.BranchConditional, _module.BoolConstant(true), next, merge);
        _module.StartBlock(next);
        _module.EmitStatement(SpirvOp.Store, counter, _module.Emit(SpirvOp.FAdd, Float, round, FloatConstant(1)));
        _module.EmitStatement(SpirvOp.Branch, header);
        _module.StartBlock(merge);

        SpirvReader reader = Read();
        Assert.Equal("merge(local0)", reader.Source(round));
        Assert.Equal("7", reader.Source(same));
    }

    /// <summary>The interlock that begins on one path only, and what stands after its end.</summary>
    [Fact]
    public void OnlyWhatEveryPathHasInTheCriticalSectionIsInside()
    {
        uint variable = Variable(SpirvStorage.Input, Float, Location, 0);
        uint then = _module.NewId(), merge = _module.NewId();
        uint outside = _module.Emit(SpirvOp.Load, Float, variable);
        _module.EmitStatement(SpirvOp.SelectionMerge, merge, 0);
        _module.EmitStatement(SpirvOp.BranchConditional, _module.BoolConstant(true), then, merge);
        _module.StartBlock(then);
        _module.EmitStatement(SpirvOp.BeginInvocationInterlock);
        uint inside = _module.Emit(SpirvOp.Load, Float, variable);
        _module.EmitStatement(SpirvOp.Branch, merge);
        _module.StartBlock(merge);
        uint perhaps = _module.Emit(SpirvOp.Load, Float, variable);
        _module.EmitStatement(SpirvOp.BeginInvocationInterlock);
        uint again = _module.Emit(SpirvOp.Load, Float, variable);
        _module.EmitStatement(SpirvOp.EndInvocationInterlock);
        uint after = _module.Emit(SpirvOp.Load, Float, variable);

        SpirvReader reader = Read();
        Assert.Equal([false, true, false, true, false], new[] { outside, inside, perhaps, again, after }.Select(id => reader.InsideInterlock(reader.Definition(id))));
    }

    [Fact]
    public void AMalformedModuleIsRefusedWithItsReason()
    {
        uint variable = Variable(SpirvStorage.Input, Float, Location, 0);
        uint loaded = _module.Emit(SpirvOp.Load, Float, variable), sum = _module.Emit(SpirvOp.FAdd, Float, loaded, loaded);
        uint[] good = MemoryMarshal.Cast<byte, uint>(_module.Build(vertex: false)).ToArray();
        SpirvReader reader = Reader(good);
        int add = Array.IndexOf(good, 5u << 16 | (uint)SpirvOp.FAdd);
        Assert.Equal("FAdd(in0, in0)", reader.Describe(sum));

        Refused("word 0 is 0x03022307", words => words[0] = 0x03022307);
        Refused("FAdd at word", words => words[add] = (uint)SpirvOp.FAdd); // no words
        Refused("are left", words => words[^1] = 2u << 16 | (uint)SpirvOp.FunctionEnd);
        Refused("has only 2 words", words => words[add] = 2u << 16 | (uint)SpirvOp.FAdd);
        Refused($"uses id {reader.Bound + 1}, which has no definition", words => words[add + 3] = reader.Bound + 1);
        Refused($"uses id {reader.Bound + 1}, which has no definition", words => words[add + 1] = reader.Bound + 1); // the type
        Refused($"uses id {sum} before its definition", words => words[add + 3] = sum);
        Refused($"defines id {loaded} again", words => words[add + 2] = loaded);
        Refused($"the bound is {sum}", words => words[3] = sum);
        Refused("has no end", words => words[^2] = 1u << 16); // OpNop in the place of OpReturn
        byte[] bytes = MemoryMarshal.AsBytes(good.AsSpan()).ToArray();
        Assert.Contains("not a whole number of words", Assert.Throws<InvalidDataException>(() => SpirvReader.Read(bytes.AsSpan(0, bytes.Length - 1))).Message, StringComparison.Ordinal);
        Assert.Contains("not a whole number of words", Assert.Throws<InvalidDataException>(() => SpirvReader.Read([])).Message, StringComparison.Ordinal);

        SpirvReader Reader(uint[] words) => SpirvReader.Read(MemoryMarshal.AsBytes(words.AsSpan()));

        void Refused(string reason, Action<uint[]> damage)
        {
            uint[] words = [.. good];
            damage(words);
            Assert.Contains(reason, Assert.Throws<InvalidDataException>(() => Reader(words)).Message, StringComparison.Ordinal);
        }
    }

    /// <summary>Modules of another compiler: every built-in shader of the renderer, at each optimisation level.</summary>
    [Fact]
    public void TheRenderersOwnShadersAreRead()
    {
        string[] files = Directory.GetFiles(Path.Combine(TestRepoRoot.Get(), "src", "VitaSharp.Renderer.Vulkan", "Shaders"), "*.spv");
        Assert.NotEmpty(files);
        foreach (string file in files)
        {
            var reader = SpirvReader.Read(File.ReadAllBytes(file));
            Assert.NotEqual(0u, reader.Generator);
            foreach (SpirvInstruction store in reader.Find(SpirvOp.Store))
            {
                Assert.True(reader.Place(store.Operands[0]).Length > 0 && reader.Source(store.Operands[1]).Length > 0, Path.GetFileName(file));
            }
        }
    }
}

/// <summary>The reader over the modules the translator writes.</summary>
public sealed partial class SpirvDirectParityTests
{
    private static SpirvReader Reader(GeneratedShader shader)
    {
        Assert.True(shader.Spirv != null, $"not translated: {shader.NoModuleReason}");
        return SpirvReader.Read(shader.Spirv);
    }

    /// <summary>pa0-pa3 = pa0-pa3 * sa0-sa3: the colour output is, component by component, the texture coordinate times the
    /// uniform word, each through its register. The vertex program's position is the clip position of its attribute.</summary>
    [Fact]
    public void TheReaderNamesEveryRegisterAndFollowsAnOutputToItsSource()
    {
        SpirvReader reader = Reader(Direct(UniformFragmentGxp(), s_noHints, s_options with { UncheckedUniformLoads = true }));
        Assert.Equal(["pa", "sa", "r", "o", "fi"], reader.Find(SpirvOp.Variable).Where(variable => variable.Operands[0] == (uint)SpirvStorage.Private).Take(5).Select(variable => reader.NameOf(variable.Result)));
        Assert.Equal("float4(pa[0].x, pa[0].y, pa[0].z, pa[0].w)", reader.Describe(reader.StoresTo("out0").First().Operands[1]));
        string[] products = [.. "xyzw".Select((component, word) => $"FMul(in4.{component}, Bitcast<float>(set0.b1[{word}]))")];
        Assert.Equal($"float4({string.Join(", ", products)})", reader.SourceOf("out0"));
    }

    /// <summary>The banks in the order <see cref="ShaderGenerator"/> gives them to <see cref="SpirvEmitter"/>: the first five
    /// private variables, each an array of vectors with room for every register word the program names, and of the sizes glslang's
    /// module of the same program has.</summary>
    [Fact]
    public void TheBanksAreTheFirstFivePrivateArrays()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        GeneratedShader vertex = ShaderGenerator.Generate(new GxpProgram(RendererTextureTests.VertexGxp(), 0x81000000), new ShaderHints([], [(0, 4, 9)], 0, false, 0), s_options, spirvDirect: true);
        GeneratedShader[] memory = [.. s_memoryPrograms.Values.Select(gxp => Direct(gxp, s_noHints, s_options))];
        foreach (GeneratedShader shader in s_basePrograms.Select(BaseShader).Concat(memory).Append(vertex))
        {
            SpirvReader reader = Reader(shader);
            SpirvInstruction[] banks = [.. reader.Find(SpirvOp.Variable).Where(variable => variable.Operands[0] == (uint)SpirvStorage.Private).Take(5)];
            Assert.Equal(["pa", "sa", "r", "o", "fi"], banks.Select(variable => reader.NameOf(variable.Result)));
            var sizes = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (SpirvInstruction variable in banks)
            {
                Match array = Regex.Match(reader.TypeName(reader.Definition(variable.Type).Operands[1]), @"^float4\[(\d+)\]$");
                Assert.True(array.Success, reader.NameOf(variable.Result));
                sizes.Add(reader.NameOf(variable.Result), int.Parse(array.Groups[1].ValueSpan, CultureInfo.InvariantCulture));
            }

            foreach (SpirvInstruction access in reader.Find(SpirvOp.AccessChain))
            {
                Match word = RegisterWord().Match(reader.Place(access.Result));
                if (word.Success)
                {
                    Assert.InRange(int.Parse(word.Groups[2].ValueSpan, CultureInfo.InvariantCulture), 0, sizes[word.Groups[1].Value] - 1);
                }
            }

            seen.UnionWith(reader.Find(SpirvOp.Store).Select(store => RegisterWord().Match(reader.Place(store.Operands[0]))).Where(word => word.Success).Select(word => word.Groups[1].Value));
        }

        Assert.Equal(["fi", "o", "pa", "r", "sa"], seen.Order(StringComparer.Ordinal));
        var frozen = FrozenShaders.Load("base");
        foreach (FrozenProgram program in s_basePrograms.Where(program => program.Defined))
        {
            int[] expected = ModuleInterface.BankSizes(SpirvReader.Read(frozen.Module(BaseScene, program.Name)));
            Assert.Equal((program.Name, string.Join(' ', expected)), (program.Name, string.Join(' ', ModuleInterface.BankSizes(Reader(BaseShader(program))))));
        }
    }

    [GeneratedRegex(@"^(pa|sa|r|o|fi)\[(\d+)\]\.[xyzw]$")]
    private static partial Regex RegisterWord();

    /// <summary>The pixel is read and written inside the critical section, in this order; a discard that depends on the
    /// pixel is between them.</summary>
    [Fact]
    public void ThePixelOfTheInterlockIsReadAndWrittenInsideTheCriticalSection()
    {
        foreach (PixelAccessPrograms.PixelCase pixel in PixelAccessPrograms.Cases().Where(pixel => pixel.Hints.FetchInterlock))
        {
            SpirvReader reader = Reader(Direct(pixel.Gxp, pixel.Hints, s_options));
            SpirvInstruction write = Assert.Single(reader.Find(SpirvOp.ImageWrite)), read = reader.Find(SpirvOp.ImageRead).First();
            Assert.True(reader.InsideInterlock(read) && reader.InsideInterlock(write), pixel.Name);
            Assert.True(reader.RunsBefore(read, write), pixel.Name);
            Assert.False(reader.RunsBefore(write, read), pixel.Name);
            Assert.False(reader.InsideInterlock(reader.Find(SpirvOp.Return).Single()), pixel.Name);
        }
    }

    /// <summary>What the tests' own loops find in a module is what the reader finds.</summary>
    [Fact]
    public void TheReaderSeesWhatTheOtherHelpersSee()
    {
        byte[][] modules =
        [
            .. s_flowPrograms.Values.Select(program => Direct(FlowGxp(program.Code), s_noHints, s_options).Spirv!),
            .. s_memoryPrograms.Values.Select(gxp => Direct(gxp, s_noHints, s_options with { VectorLoads = true }).Spirv!),
            .. s_textureCases.Select(read => Translate(read).Spirv!),
            .. PixelAccessPrograms.Cases().Select(pixel => Direct(pixel.Gxp, pixel.Hints, s_options).Spirv!),
        ];
        foreach (byte[] module in modules)
        {
            var reader = SpirvReader.Read(module);
            HashSet<uint> opcodes = Opcodes(module);
            Assert.Equal(opcodes.Order(), reader.Instructions.Select(instruction => (uint)instruction.Op).Distinct().Order());
            foreach (uint opcode in opcodes)
            {
                Assert.Equal(Operands(module, opcode), reader.Find((SpirvOp)opcode).Select(instruction => instruction.Words.ToArray()));
            }

            Assert.Equal(Interface(module), InterfaceOf(reader));
            Assert.Equal(PixelAccess(module), PixelAccessOf(reader));
        }
    }

    /// <summary><see cref="Interface"/>, through the reader.</summary>
    private static string[] InterfaceOf(SpirvReader reader)
    {
        const uint RelaxedPrecision = 0, Binding = 33, DescriptorSet = 34;
        var found = new List<string>();
        foreach (SpirvInstruction instruction in reader.Instructions)
        {
            uint[] operands = instruction.Operands.ToArray();
            switch (instruction.Op)
            {
                case SpirvOp.Capability or SpirvOp.TypeImage:
                    found.Add($"{instruction.Op} {string.Join(' ', operands.Skip(instruction.Op == SpirvOp.TypeImage ? 1 : 0))}");
                    break;
                case SpirvOp.Decorate when operands[1] is RelaxedPrecision or Binding or DescriptorSet:
                    found.Add($"{instruction.Op} {string.Join(' ', operands.Skip(1))}");
                    break;
                case SpirvOp.Variable when operands[0] == (uint)SpirvStorage.UniformConstant:
                    found.Add($"{instruction.Op} {operands[0]}");
                    break;
                case >= SpirvOp.ImageSampleImplicitLod and <= SpirvOp.ImageQueryLod:
                    bool sampled = instruction.Op is SpirvOp.ImageSampleImplicitLod or SpirvOp.ImageSampleExplicitLod;
                    found.Add($"{instruction.Op} {(sampled ? operands.ElementAtOrDefault(2) : 0)}");
                    break;
            }
        }

        return [.. found.Order(StringComparer.Ordinal)];
    }

    /// <summary><see cref="PixelAccess"/>, through the reader.</summary>
    private static string PixelAccessOf(SpirvReader reader)
    {
        const uint Block = 2, DescriptorSet = 34, InputAttachmentIndex = 43;
        var declared = new List<string>();
        var instructions = new List<string>();
        foreach (SpirvInstruction instruction in reader.Instructions)
        {
            uint[] operands = instruction.Operands.ToArray();
            uint op = (uint)instruction.Op;
            switch (instruction.Op)
            {
                case SpirvOp.Capability or SpirvOp.Extension:
                    declared.Add($"{op}: {string.Join(' ', operands)}");
                    break;
                case SpirvOp.ExecutionMode or SpirvOp.TypeImage:
                case SpirvOp.Decorate when operands[1] is (<= DescriptorSet and not Block) or InputAttachmentIndex:
                    declared.Add($"{op}: {string.Join(' ', operands.Skip(1))}");
                    break;
                case SpirvOp.ImageFetch or SpirvOp.ImageRead:
                    instructions.Add($"{op}: {operands.ElementAtOrDefault(2)}");
                    break;
                case SpirvOp.ImageWrite or SpirvOp.BeginInvocationInterlock or SpirvOp.EndInvocationInterlock or SpirvOp.Kill:
                    instructions.Add($"{op}");
                    break;
            }
        }

        return string.Join('\n', declared.Order(StringComparer.Ordinal).Concat(instructions));
    }
}
