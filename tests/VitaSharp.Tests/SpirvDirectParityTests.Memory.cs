using System.Buffers.Binary;
using System.Text.RegularExpressions;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// Memory loads and stores (VLDST) and the index registers written as SPIR-V. The loads read a buffer whose bytes count
/// up from 0x40 through its pointer (uniform buffer 0 in sa0), at offsets in the buffer, at its last word, past its end
/// and before its start, from a slot copied into the per-draw data and from one read in place; the program shows the
/// four bytes of what it read. The stores write 32-, 16- and 8-bit values that a second program reads back; the index
/// registers pick the temporary a value is written to and read from.
/// </summary>
public sealed partial class SpirvDirectParityTests
{
    private const string VldstPattern = "111oopppsnmycrbakkkkddeetgffihjlqquuvvvvvvvwwwwwwwxxxxxxxzzzzzzz";

    /// <summary>A slot copied into the per-draw uniform data and one read in place (above the mapped-slot threshold).</summary>
    private const uint CopiedBytes = 64, MappedBytes = 0x40000;

    /// <summary>The program's second buffer pointer (literal, texture or thread buffer) is sa2.</summary>
    private const uint SecondPointer = 2;

    /// <summary>VLDST load of <paramref name="words"/> words into temporaries from <see cref="Result"/> on, at the pointer
    /// in sa<paramref name="pointer"/> + <paramref name="byteOffset"/> (an immediate; null: the byte offset in the literal
    /// sa1, which <see cref="RendererMemoryStoreTests.OffsetLiteral"/> sets).</summary>
    private static ulong LoadWords(uint? byteOffset, uint words = 1, uint pointer = 0) => UsseEncoding.Encode(VldstPattern,
        ('o', 1), ('f', 0), ('k', words - 1), ('m', 1), ('r', 1), ('h', 1), ('w', pointer), ('b', byteOffset == null ? 0u : 1u), ('q', byteOffset == null ? 3u : 2u),
        ('x', byteOffset == null ? 1u : byteOffset.Value / 4), ('a', 1), ('u', 2), ('z', byteOffset % 4 ?? 0), ('t', 0), ('v', Result));

    /// <summary>VLDST store of the float word 0x40E00000 (7) at sa<paramref name="pointer"/> + 4 * <paramref name="word"/>.</summary>
    private static ulong StoreWord(uint pointer, uint word) => UsseEncoding.Encode(VldstPattern,
        ('o', 2), ('f', 0), ('m', 1), ('r', 1), ('h', 1), ('w', pointer), ('b', 1), ('q', 2), ('x', word), ('a', 1), ('u', 2), ('z', 7));

    private static byte[] BufferGxp(ulong[] code, uint bufferBytes) => RendererMemoryStoreTests.BufferProgramGxp(code, nativeColour: false, bufferBytes);

    /// <summary>Shows the word a load of <paramref name="words"/> words at the literal offset put in temporary
    /// <see cref="Result"/> + <paramref name="shown"/>.</summary>
    private static byte[] LoadAtGxp(uint byteOffset, uint bufferBytes, uint words = 1, uint shown = 0)
    {
        byte[] gxp = BufferGxp([LoadWords(null, words), ShowBytes(Result + shown)], bufferBytes);
        RendererMemoryStoreTests.OffsetLiteral(gxp, 0xE8, byteOffset);
        return gxp;
    }

    /// <summary>A second uniform buffer info: buffer <paramref name="buffer"/> (15 texture, 16 literal, 18 thread buffer)
    /// with its pointer in sa2.</summary>
    private static byte[] SecondBufferGxp(ulong[] code, ushort buffer, uint count)
    {
        byte[] gxp = BufferGxp(code, CopiedBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(gxp.AsSpan(0x78), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(gxp.AsSpan(0xE8), buffer);
        BinaryPrimitives.WriteUInt16LittleEndian(gxp.AsSpan(0xEA), (ushort)SecondPointer);
        BinaryPrimitives.WriteUInt32LittleEndian(gxp.AsSpan(buffer switch { 15 => 0x60, 16 => 0x58, _ => 0x54 }), count);
        if (buffer == 16)
        {
            // the literal buffer's words: 2.5 and the float of 0x7FC01234 (a NaN with a payload)
            BinaryPrimitives.WriteUInt32LittleEndian(gxp.AsSpan(0x68), 0xF0 - 0x68);
            BinaryPrimitives.WriteSingleLittleEndian(gxp.AsSpan(0xF0), 2.5f);
            BinaryPrimitives.WriteUInt32LittleEndian(gxp.AsSpan(0xF4), 0x7FC01234);
        }

        return gxp;
    }

    // index registers: LIMM idx1, LIMM into the indexed temporaries, VBW from them
    private static ulong LoadIndex(uint value) => UsseEncoding.Encode(LimmPattern, ('d', 1), ('t', 2), ('u', 1), ('v', value & 0x1FFFFF), ('m', value >> 21 & 31), ('i', value >> 26));

    private static ulong LoadIndexed(uint offset, uint value) => UsseEncoding.Encode(LimmPattern, ('t', 3), ('u', offset), ('v', value & 0x1FFFFF), ('m', value >> 21 & 31), ('i', value >> 26));

    private static ulong CopyIndexed(uint offset) => UsseEncoding.Encode(VbwPattern, ('o', 2), ('b', 1), ('c', 1), ('f', 0), ('m', offset), ('x', 1), ('g', 2), ('j', Result));

    /// <summary>The programs by name: memory loads and stores, the literal, texture and thread buffers, the index registers.</summary>
    internal static readonly Dictionary<string, byte[]> s_memoryPrograms = BuildMemoryPrograms();

    private static Dictionary<string, byte[]> BuildMemoryPrograms()
    {
        var programs = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach ((string slot, uint bytes) in new[] { ("copied", CopiedBytes), ("mapped", MappedBytes) })
        {
            programs[$"{slot} word at an immediate offset"] = BufferGxp([LoadWords(12), ShowBytes(Result)], bytes);
            programs[$"{slot} word at an immediate unaligned offset"] = BufferGxp([LoadWords(13), ShowBytes(Result)], bytes);
            foreach (uint offset in new[] { 0u, 4u, bytes - 4, bytes, bytes + 64, 0xFFFFFFF0u, 0x0FFFFFF0u })
            {
                programs[$"{slot} word at offset 0x{offset:X}"] = LoadAtGxp(offset, bytes);
            }

            foreach (uint offset in new[] { 16u, 4u, bytes - 16, bytes - 8 })
            {
                for (uint shown = 0; shown < 4; shown++)
                {
                    programs[$"{slot} four words at offset 0x{offset:X}, word {shown}"] = LoadAtGxp(offset, bytes, 4, shown);
                }
            }

            programs[$"{slot} store"] = BufferGxp([StoreWord(0, 1), LoadWords(4), ShowBytes(Result)], bytes);
        }

        programs["stores of every size"] = RendererMemoryStoreTests.StoringGxp();
        programs["literal buffer"] = SecondBufferGxp([LoadWords(4, pointer: SecondPointer), ShowBytes(Result)], 16, 2);
        programs["literal buffer past its end"] = SecondBufferGxp([LoadWords(64, pointer: SecondPointer), ShowBytes(Result)], 16, 2);
        programs["texture buffer"] = SecondBufferGxp([LoadWords(8, pointer: SecondPointer), ShowBytes(Result)], 15, 16);
        programs["thread buffer"] = SecondBufferGxp([StoreWord(SecondPointer, 3), LoadWords(12, pointer: SecondPointer), ShowBytes(Result)], 18, 1024);
        foreach (uint index in new[] { 0u, 1u, 0x10002u, 3u })
        {
            ulong[] fill = [.. Enumerable.Range(0, 4).Select(register => Load((uint)register, s_edges[register * 7 % s_edges.Length]))];
            programs[$"index 0x{index:X}: written and read"] = FlowGxp([.. fill, LoadIndex(index), LoadIndexed(1, 0x12345678), CopyIndexed(1), ShowBytes(Result)]);
            programs[$"index 0x{index:X}: read"] = FlowGxp([.. fill, LoadIndex(index), CopyIndexed(0), ShowBytes(Result)]);
        }

        return programs;
    }

    public static TheoryData<string> MemoryPrograms => [.. s_memoryPrograms.Keys];

    private static readonly ShaderHints s_noHints = new([], [], 0, false, 0);

    [Theory]
    [MemberData(nameof(MemoryPrograms))]
    public void MemoryAndIndexRegistersAreWrittenAsValidSpirv(string name)
    {
        foreach (bool vectorLoads in new[] { false, true })
        {
            GeneratedShader shader = Direct(s_memoryPrograms[name], s_noHints, s_options with { VectorLoads = vectorLoads });
            AssertValid(shader, name);
            Assert.Equal(shader.Glsl, ShaderGenerator.Generate(new GxpProgram(s_memoryPrograms[name], 0x81000000), s_noHints, s_options with { VectorLoads = vectorLoads }).Glsl);
        }
    }

    private const string MemoryFamily = "memory", MemoryDrawn = "memory", MemoryStructure = "memory structure", MemoryStores = "memory stores";

    /// <summary>The programs whose instructions are compared without drawing them.</summary>
    private static readonly string[] s_comparedMemoryPrograms =
    [
        "mapped four words at offset 0x10, word 0", "copied four words at offset 0x10, word 0", "stores of every size", "mapped store", "thread buffer",
        "index 0x1: written and read",
    ];

    /// <summary>The programs drawn with one picture each. Not drawn: the offsets 0xFFFFFFF0 and 0x0FFFFFF0, hundreds of MB
    /// past the buffer. Their loads are behind a bounds test, in the GLSL as in the SPIR-V, but drawing them on SwiftShader
    /// (no robustBufferAccess) took the test host down in 1 of 4 to 12 runs, right after them and with the GLSL as well.
    /// Their modules are checked by <see cref="MemoryAndIndexRegistersAreWrittenAsValidSpirv"/>.</summary>
    private static string[] DrawnMemoryPrograms =>
        [.. s_memoryPrograms.Keys.Where(name => !name.Contains("store", StringComparison.Ordinal) && !name.Contains("FFFFF", StringComparison.Ordinal))];

    private static string WithLoads(string scene, bool vectorLoads) => vectorLoads ? scene + ", vector loads" : scene;

    /// <summary>The programs whose frozen modules are the family "memory".</summary>
    internal static FrozenShaders.Case[] MemoryCases =>
    [
        .. new[] { false, true }.SelectMany(vectorLoads => DrawnMemoryPrograms
            .Select(name => new FrozenShaders.Case(WithLoads(MemoryDrawn, vectorLoads), name, s_memoryPrograms[name]))
            .Append(new(WithLoads(MemoryDrawn, vectorLoads), FrozenShaders.VertexCase, RendererTextureTests.VertexGxp()))
            .Concat(s_comparedMemoryPrograms.Select(name => new FrozenShaders.Case(WithLoads(MemoryStructure, vectorLoads), name, s_memoryPrograms[name])))),
        .. StorePrograms().Zip(s_storeNames, (gxp, name) => new FrozenShaders.Case(MemoryStores, name, gxp)),
        new(MemoryStores, FrozenShaders.VertexCase, RendererTextureTests.VertexGxp()),
    ];

    private static FrozenShaders.Scene MemoryReference(string scene, in ShaderGenerator.DeviceOptions options) =>
        FrozenShaders.Load(MemoryFamily).SceneOf(scene, MemoryCases, options, FrozenShaders.RecordsNow ? FrozenShaders.Compile : null);

    /// <summary>The instructions, capabilities, modes and decorations a module reaches its memory with.</summary>
    /// <param name="decorated">false for a program that reads no memory: glslang also declares the buffers its unused
    /// helpers name</param>
    private static string DescribeMemory(byte[] module, bool decorated)
    {
        // OpArrayLength, OpAtomicAnd, OpAtomicOr; the decorations BufferBlock, Restrict, NonWritable
        uint[] compared = [68, 240, 241];
        uint[] decorations = [3, 19, 24];
        string described = string.Join(' ', compared.Where(Opcodes(module).Contains))
            + " | capabilities " + string.Join(' ', Operands(module, 17).Select(operands => operands[0]).Order())
            + " | modes " + string.Join(' ', Operands(module, 16).Select(operands => operands[1]).Order());
        if (!decorated)
        {
            return described;
        }

        List<uint[]> ofVariables = Operands(module, 71);
        IEnumerable<uint> all = ofVariables.Select(operands => operands[1]).Concat(Operands(module, 72).Select(operands => operands[2]));
        return described + " | decorations " + string.Join(' ', all.Where(decorations.Contains).Distinct().Order())
            + " | strides " + string.Join(' ', ofVariables.Where(operands => operands[1] == 6).Select(operands => operands[2]).Distinct().Order());
    }

    /// <summary>The loads, the views, the atomics and the early tests are the ones glslang wrote for the GLSL: the same
    /// capabilities, decorations, execution modes and memory instructions. (A program that reads no memory has the same
    /// capabilities and modes.)</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("ShaderReference", MemoryFamily)]
    public void MemoryIsWrittenWithTheInstructionsOfTheFrozenModules(bool vectorLoads)
    {
        ShaderGenerator.DeviceOptions options = s_options with { VectorLoads = vectorLoads };
        FrozenShaders.Scene scene = MemoryReference(WithLoads(MemoryStructure, vectorLoads), options);
        var modules = new List<(string Name, byte[]? Frozen, byte[] Direct)>();
        foreach (string name in s_comparedMemoryPrograms)
        {
            GeneratedShader shader = Direct(s_memoryPrograms[name], s_noHints, options);
            Assert.True(shader.Spirv != null, $"{name} not translated: {shader.NoModuleReason}");
            modules.Add((name, scene.Spirv(new GxpProgram(s_memoryPrograms[name], 0x81000000), s_noHints, shader), shader.Spirv));
        }

        Assert.Empty(scene.Problems());
        foreach ((string name, byte[]? frozen, byte[] direct) in modules)
        {
            bool decorated = !name.StartsWith("index", StringComparison.Ordinal) && !name.StartsWith("thread", StringComparison.Ordinal);
            Assert.Equal($"{name}: {DescribeMemory(frozen!, decorated)}", $"{name}: {DescribeMemory(direct, decorated)}");
        }

        scene.Keep();
    }

    /// <summary>Each descriptor (set, binding) is one variable of the module, with vector loads too, in the direct SPIR-V
    /// and in the GLSL: a second variable on a binding (a uvec4 view of the uniform data, of the mapped memory or of
    /// a split slot) is aliasing, and MoltenVK refused every such pipeline (vkCreateGraphicsPipelines
    /// ErrorInitializationFailed in the macOS CI).</summary>
    [Fact]
    public void EveryBindingIsOneVariableWithVectorLoads()
    {
        const uint BindingDecoration = 33;
        var shared = new List<string>();
        int bound = 0;
        foreach (string name in s_memoryPrograms.Keys)
        {
            GeneratedShader shader = Direct(s_memoryPrograms[name], s_noHints, s_options with { VectorLoads = true });
            Assert.True(shader.Spirv != null, $"{name} not translated: {shader.NoModuleReason}");
            // the programs of the index registers read constants only: no buffer, no binding
            if (Operands(shader.Spirv, 71).Any(operands => operands[1] == BindingDecoration))
            {
                bound++;
                Assert.True(BindingDeclaration().IsMatch(shader.Glsl), $"{name}: the module has bindings, the GLSL declares none");
            }

            foreach ((string path, string[] repeated) in new[] { ("direct", SharedBindings(shader.Spirv).ToArray()), ("GLSL", [.. SharedBindings(shader.Glsl)]) })
            {
                if (repeated.Length > 0)
                {
                    shared.Add($"{name} ({path}): {string.Join(", ", repeated)}");
                }
            }
        }

        Assert.True(bound >= s_memoryPrograms.Keys.Count(name => !name.StartsWith("index", StringComparison.Ordinal)), $"only {bound} modules have bindings");
        Assert.True(shared.Count == 0, $"{shared.Count} modules with two variables on one binding: {string.Join("; ", shared)}");
    }

    /// <summary>The (set, binding) pairs of more than one declaration of a GLSL text.</summary>
    private static IEnumerable<string> SharedBindings(string glsl)
    {
        return BindingDeclaration().Matches(glsl).GroupBy(match => (Set: match.Groups[1].Value, Binding: match.Groups[2].Value))
            .Where(group => group.Count() > 1)
            .Select(group => $"set {group.Key.Set} binding {group.Key.Binding} x{group.Count()}");
    }

    [GeneratedRegex(@"^\s*layout\([^)]*\bset = (\d+), binding = (\d+)", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex BindingDeclaration();

    /// <summary>The check of <see cref="EveryBindingIsOneVariableWithVectorLoads"/> sees a second view of a binding.</summary>
    [Fact]
    public void ASecondViewOfABindingIsTold()
    {
        const uint Decorate = 71, FourWords = 4u << 16, BindingDecoration = 33, DescriptorSetDecoration = 34, View = uint.MaxValue;
        byte[] module = Direct(s_memoryPrograms["mapped four words at offset 0x10, word 0"], s_noHints, s_options with { VectorLoads = true }).Spirv!;
        Assert.Empty(SharedBindings(module));
        List<uint[]> decorations = Operands(module, Decorate);
        uint[] binding = decorations.First(operands => operands[1] == BindingDecoration);
        uint[] set = decorations.First(operands => operands[0] == binding[0] && operands[1] == DescriptorSetDecoration);
        uint[] second = [FourWords | Decorate, View, DescriptorSetDecoration, set[2], FourWords | Decorate, View, BindingDecoration, binding[2]];
        byte[] shared = [.. module, .. second.SelectMany(word => BitConverter.GetBytes(word))];
        Assert.Equal($"set {set[2]} binding {binding[2]} x2", Assert.Single(SharedBindings(shared)));
    }

    /// <summary>The (set, binding) pairs decorated on more than one variable of a module.</summary>
    private static IEnumerable<string> SharedBindings(byte[] module)
    {
        const uint BindingDecoration = 33, DescriptorSetDecoration = 34;
        List<uint[]> decorations = Operands(module, 71);
        var sets = decorations.Where(operands => operands[1] == DescriptorSetDecoration).ToDictionary(operands => operands[0], operands => operands[2]);
        return decorations.Where(operands => operands[1] == BindingDecoration)
            .GroupBy(operands => (Set: sets.GetValueOrDefault(operands[0]), Binding: operands[2]))
            .Where(group => group.Count() > 1)
            .Select(group => $"set {group.Key.Set} binding {group.Key.Binding} x{group.Count()}");
    }

    /// <summary>The report's shader path line says <paramref name="expected"/>; a failure shows the whole line (the
    /// assertion's own excerpt stops at the report's first 40 characters).</summary>
    private static void AssertShaderPath(string expected, string report)
    {
        int start = report.IndexOf("shader path: ", StringComparison.Ordinal);
        string line = start < 0 ? "(no shader path line)" : report[start..].Split('\n')[0];
        Assert.True(line.StartsWith("shader path: " + expected, StringComparison.Ordinal), $"expected \"shader path: {expected}\", the report has \"{line}\"");
    }

    /// <summary>The operands of every instruction <paramref name="opcode"/> of a module.</summary>
    private static List<uint[]> Operands(byte[] module, uint opcode)
    {
        var found = new List<uint[]>();
        for (int at = 20; at < module.Length;)
        {
            uint word = BinaryPrimitives.ReadUInt32LittleEndian(module.AsSpan(at));
            int length = (int)(word >> 16);
            if ((word & 0xFFFF) == opcode)
            {
                found.Add([.. Enumerable.Range(1, length - 1).Select(i => BinaryPrimitives.ReadUInt32LittleEndian(module.AsSpan(at + i * 4)))]);
            }

            at += length * sizeof(uint);
        }

        return found;
    }

    /// <summary>The device that lowers dynamic indexing reads and writes the indexed registers through a switch, which names the
    /// component by a constant.</summary>
    [Fact]
    public void LoweredDynamicIndexingIsWrittenAsSpirv()
    {
        GeneratedShader shader = Direct(s_memoryPrograms["index 0x1: written and read"], s_noHints, s_options with { LowerDynamicIndexing = true });
        Assert.True(shader.Spirv != null, shader.NoModuleReason);
        SpirvReader module = Reader(shader);
        Assert.NotEmpty(module.Find(SpirvOp.Switch));
        string[] indexed = [.. module.Find(SpirvOp.Store).Select(store => module.Place(store.Operands[0])).Where(place => place.StartsWith("r[ShiftRightArithmetic(", StringComparison.Ordinal))];
        Assert.Equal(["x", "y", "z", "w"], indexed.Select(place => place[(place.LastIndexOf('.') + 1)..]).Distinct());
    }

    /// <summary>Draws the programs with the frozen modules and with the translator's own, both with the generator options of
    /// the modules.</summary>
    private (List<byte[]> Frozen, List<byte[]> Direct) RenderBoth(byte[][] programs, DrawFrame draw, FrozenShaders.Scene scene)
    {
        List<byte[]> frozen = RenderPrograms(programs, draw, scene.Pin, scene), direct = RenderPrograms(programs, draw, scene.Pin, reference: null);
        return (frozen, direct);
    }

    /// <summary>One frame for each program; every shader is the translator's and no pipeline is refused.</summary>
    private List<byte[]> RenderPrograms(byte[][] programs, DrawFrame draw, Func<ShaderGenerator.DeviceOptions, ShaderGenerator.DeviceOptions> adjust, FrozenShaders.Scene? reference)
    {
        List<byte[]> images = RenderFrames(out string report, gpuQuirks: "", programs.Length, (harness, workload, gxm) =>
        {
            uint texture = workload.Textures[workload.TextureFormats.IndexOf(TexBase.U8U8U8U8)];
            uint triangle = RendererNearPlaneTests.Triangle(harness, 0.5f, [1, 1, 1]);
            uint[] created = [.. programs.Select(program => workload.CreateFragmentProgram(program, 0))];
            for (int i = 0; i < created.Length; i++)
            {
                draw(harness, workload, gxm, created, i, triangle, texture);
            }
        }, adjust, reference: reference);
        AssertShaderPath($"direct ({programs.Length + 5} direct, 0 not translated)", report); // with the vertex program and the workload's four
        Assert.Contains(", 0 refused by the driver;", report);
        return images;
    }

    [SoftwareVulkanTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("ShaderReference", MemoryFamily)]
    public void MemoryAndIndexRegistersDrawThePixelsOfTheFrozenModules(bool vectorLoads)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        string[] names = DrawnMemoryPrograms;
        FrozenShaders.Scene scene = MemoryReference(WithLoads(MemoryDrawn, vectorLoads), s_options with { VectorLoads = vectorLoads });
        (List<byte[]> frozen, List<byte[]> direct) = RenderBoth([.. names.Select(name => s_memoryPrograms[name])], MemoryScene, scene);
        Assert.Empty(scene.Problems());
        string[] different = [.. names.Where((_, i) => !frozen[i].SequenceEqual(direct[i]))];
        Assert.True(different.Length == 0, $"{different.Length} of {names.Length} programs draw other pixels: {string.Join(", ", different)}");
        int pictures = frozen.Select(image => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(image))).Distinct().Count();
        Assert.True(pictures >= names.Length / 3, $"only {pictures} different pictures in {names.Length} programs");
        scene.Keep();
    }

    /// <summary>The comparison sees a module in the place of another: the two loads that swapped theirs, and only they, differ.</summary>
    [SoftwareVulkanFact]
    public void TheMemoryModuleOfAnotherCaseDrawsOtherPixels()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        string[] names = ["mapped word at an immediate offset", "mapped word at offset 0x4", "index 0x1: read"];
        var swapped = FrozenShaders.Load(MemoryFamily);
        swapped.Swap(MemoryDrawn, names[0], names[1]);
        FrozenShaders.Case[] cases = [.. MemoryCases.Where(one => one.Name == FrozenShaders.VertexCase || names.Contains(one.Name))];
        FrozenShaders.Scene scene = swapped.SceneOf(MemoryDrawn, cases, s_options, compile: null);
        (List<byte[]> frozen, List<byte[]> direct) = RenderBoth([.. names.Select(name => s_memoryPrograms[name])], MemoryScene, scene);
        Assert.DoesNotContain(scene.Problems(), problem => !problem.StartsWith("left over", StringComparison.Ordinal)); // the cases not drawn here
        Assert.Equal([names[0], names[1]], names.Where((_, i) => !frozen[i].SequenceEqual(direct[i])));
    }

    /// <summary>The shader path line counts the shaders queued when the workload created its programs although the
    /// workers ran only after every frame was drawn (the macOS and Windows CI read it before they were done).</summary>
    [SoftwareVulkanFact]
    public void TheShaderPathCountsTheProgramLoadShadersOfASlowMachine()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        byte[][] programs = StorePrograms();
        using var workersHeld = new ManualResetEventSlim(false);
        Render(programs, out string report, draw: StoreScene, workersHeld: workersHeld);
        AssertShaderPath($"direct ({programs.Length + 5} direct, 0 not translated)", report); // with the vertex program and the workload's four
    }

    /// <summary>Each storing program, then a program that reads the word it stored (a 16- and an 8-bit store share the
    /// second word with the bytes the CPU wrote).</summary>
    [SoftwareVulkanFact]
    [Trait("ShaderReference", MemoryFamily)]
    public void StoredMemoryIsReadBackAsWithTheFrozenModules()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        FrozenShaders.Scene scene = MemoryReference(MemoryStores, s_options);
        (List<byte[]> frozen, List<byte[]> direct) = RenderBoth(StorePrograms(), StoreScene, scene);
        Assert.Empty(scene.Problems());
        string[] different = [.. s_storeNames.Where((_, i) => !frozen[i].SequenceEqual(direct[i]))];
        Assert.True(different.Length == 0, "frames with other pixels: " + string.Join(", ", different));
        Assert.False(frozen[0].SequenceEqual(frozen[4]), "the stored bytes were not read back");
        scene.Keep();
    }

    /// <summary>The names of <see cref="StorePrograms"/>.</summary>
    private static readonly string[] s_storeNames = ["stores of every size", "mapped store", "copied store", "reader of the first word", "reader of the second word"];

    /// <summary>The programs of <see cref="StoreScene"/>: three that store, then the two readers.</summary>
    private static byte[][] StorePrograms()
    {
        return
        [
            s_memoryPrograms["stores of every size"], s_memoryPrograms["mapped store"], s_memoryPrograms["copied store"],
            BufferGxp([LoadWords(0), ShowBytes(Result)], MappedBytes), BufferGxp([LoadWords(4), ShowBytes(Result)], MappedBytes),
        ];
    }

    private (HleHarness? Harness, uint Address) _memoryBuffer;

    /// <summary>One program over a buffer of bytes 0x40, 0x41, ... (the buffer is <see cref="MappedBytes"/> long: a copied
    /// slot reads its first <see cref="CopiedBytes"/>).</summary>
    private void MemoryScene(HleHarness harness, RendererTextureTests.Workload workload, Gxm gxm, uint[] programs, int index, uint triangle, uint texture)
    {
        uint buffer = Buffer(harness, 0);
        Assert.Equal(0, HleHarness.Call(gxm, "sceGxmSetFragmentUniformBuffer", workload.Ctx, 0u, buffer));
        RendererNearPlaneTests.Scene(harness, workload, gxm, (programs[index], triangle, texture));
    }

    /// <summary>Frames 0-2: a storing program, then the reader of the word it stored; frames 3-4: the readers alone. The
    /// buffer is filled again before each frame.</summary>
    private void StoreScene(HleHarness harness, RendererTextureTests.Workload workload, Gxm gxm, uint[] programs, int index, uint triangle, uint texture)
    {
        const uint Size = 64;
        uint buffer = Buffer(harness, 0x11);
        uint data = harness.Alloc(Size * Size * 4), colour = harness.Alloc(0x40);
        Assert.Equal(0, HleHarness.Call(gxm, "sceGxmColorSurfaceInit", colour, 0u, 0u, 0u, 0u, Size, Size, Size, data));
        Assert.Equal(0, HleHarness.Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, colour, 0u));
        HleHarness.Invoke(gxm, "sceGxmSetViewport", workload.Ctx, Size / 2f, Size / 2f, Size / 2f, Size / -2f, 0f, 1f);
        HleHarness.Invoke(gxm, "sceGxmSetVertexProgram", workload.Ctx, workload.Vp);
        HleHarness.Invoke(gxm, "sceGxmSetFrontDepthFunc", workload.Ctx, 0x00E00000u);
        HleHarness.Invoke(gxm, "sceGxmSetCullMode", workload.Ctx, 0u);
        Assert.Equal(0, HleHarness.Call(gxm, "sceGxmSetVertexStream", workload.Ctx, 0u, triangle));
        int[] draws = index switch { 0 => [0, 4], 1 => [1, 3], 2 => [2, 3], _ => [index] };
        foreach (int draw in draws)
        {
            HleHarness.Invoke(gxm, "sceGxmSetFragmentProgram", workload.Ctx, programs[draw]);
            Assert.Equal(0, HleHarness.Call(gxm, "sceGxmSetFragmentUniformBuffer", workload.Ctx, 0u, buffer));
            Assert.Equal(0, HleHarness.Call(gxm, "sceGxmDraw", workload.Ctx, 0u, 0u, workload.Idx, 3u));
        }

        Assert.Equal(0, HleHarness.Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
        harness.Emu.Gpu.Submit(new PresentCommand { Frame = new DisplayFrame(data, (int)Size, (int)Size, (int)Size, DisplayPixelFormat.A8B8G8R8) });
        Assert.Equal(0, HleHarness.Call(gxm, "sceGxmFinish", workload.Ctx));
        harness.Emu.Gpu.WaitIdle();
    }

    /// <summary>The test's buffer, filled with <paramref name="fill"/> (0: bytes counting up from 0x40).</summary>
    private uint Buffer(HleHarness harness, byte fill)
    {
        if (_memoryBuffer.Harness != harness)
        {
            _memoryBuffer = (harness, harness.Alloc(MappedBytes));
        }

        uint buffer = _memoryBuffer.Address;
        if (fill != 0)
        {
            GuestMemory.Fill(buffer, fill, MappedBytes);
            return buffer;
        }

        for (uint word = 0; word < MappedBytes / 4; word++)
        {
            uint first = (0x40 + word * 4) & 0xFF;
            GuestMemory.Write(buffer + word * 4, first | ((first + 1) & 0xFF) << 8 | ((first + 2) & 0xFF) << 16 | ((first + 3) & 0xFF) << 24);
        }

        return buffer;
    }
}
