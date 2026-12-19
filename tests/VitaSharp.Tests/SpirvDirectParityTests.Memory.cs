using System.Buffers.Binary;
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

    /// <summary>The loads, the views, the atomics and the early tests are the ones shaderc writes for the GLSL: the same
    /// capabilities, decorations, execution modes and memory instructions. (A program that reads no memory has the same
    /// capabilities and modes; glslang also declares the buffers its unused helpers name.)</summary>
    [Fact]
    public void MemoryIsWrittenWithTheInstructionsOfShaderc()
    {
        // OpArrayLength, OpAtomicAnd, OpAtomicOr; the decorations BufferBlock, Restrict, NonWritable
        uint[] compared = [68, 240, 241];
        uint[] decorations = [3, 19, 24];
        using var compiler = new ShaderCompiler(null);
        string[] checkedPrograms = ["mapped four words at offset 0x10, word 0", "copied four words at offset 0x10, word 0", "stores of every size", "mapped store", "thread buffer", "index 0x1: written and read"];
        foreach (string name in checkedPrograms)
        {
            foreach (bool vectorLoads in new[] { false, true })
            {
                GeneratedShader shader = Direct(s_memoryPrograms[name], s_noHints, s_options with { VectorLoads = vectorLoads });
                Assert.True(shader.Spirv != null, $"{name} by GLSL: {shader.GlslReason}");
                byte[]? glsl = compiler.Compile(shader.Glsl, vertex: false, out string? error);
                Assert.True(glsl != null, error);
                string Describe(byte[] module) => string.Join(' ', compared.Where(Opcodes(module).Contains)) + " | capabilities " + string.Join(' ', Operands(module, 17).Select(operands => operands[0]).Order())
                    + " | modes " + string.Join(' ', Operands(module, 16).Select(operands => operands[1]).Order())
                    + (name.StartsWith("index", StringComparison.Ordinal) || name.StartsWith("thread", StringComparison.Ordinal) ? "" : " | decorations " + string.Join(' ', Operands(module, 71).Select(operands => operands[1]).Concat(Operands(module, 72).Select(operands => operands[2])).Where(decorations.Contains).Distinct().Order())
                    + " | strides " + string.Join(' ', Operands(module, 71).Where(operands => operands[1] == 6).Select(operands => operands[2]).Distinct().Order()));
                Assert.Equal($"{name}, vector loads {vectorLoads}: {Describe(glsl!)}", $"{name}, vector loads {vectorLoads}: {Describe(shader.Spirv!)}");
            }
        }
    }

    /// <summary>Each descriptor (set, binding) is one variable of the module, with vector loads too, in the direct SPIR-V
    /// and in the GLSL's: a second variable on a binding (a uvec4 view of the uniform data, of the mapped memory or of
    /// a split slot) is aliasing, and MoltenVK refused every such pipeline (vkCreateGraphicsPipelines
    /// ErrorInitializationFailed in the macOS CI).</summary>
    [Fact]
    public void EveryBindingIsOneVariableWithVectorLoads()
    {
        using var compiler = new ShaderCompiler(null);
        var shared = new List<string>();
        foreach (string name in s_memoryPrograms.Keys)
        {
            GeneratedShader shader = Direct(s_memoryPrograms[name], s_noHints, s_options with { VectorLoads = true });
            byte[]? glsl = compiler.Compile(shader.Glsl, vertex: false, out string? error);
            Assert.True(glsl != null, error);
            foreach ((string path, byte[]? module) in new[] { ("direct", shader.Spirv), ("GLSL", glsl) })
            {
                if (module == null)
                {
                    continue;
                }

                string[] repeated = [.. SharedBindings(module)];
                if (repeated.Length > 0)
                {
                    shared.Add($"{name} ({path}): {string.Join(", ", repeated)}");
                }
            }
        }

        Assert.True(shared.Count == 0, $"{shared.Count} modules with two variables on one binding: {string.Join("; ", shared)}");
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

    /// <summary>The device that lowers dynamic indexing reads and writes the indexed registers through a switch, in the module
    /// as in the GLSL helpers.</summary>
    [Fact]
    public void LoweredDynamicIndexingIsWrittenAsSpirv()
    {
        GeneratedShader shader = Direct(s_memoryPrograms["index 0x1: written and read"], s_noHints, s_options with { LowerDynamicIndexing = true });
        Assert.True(shader.Spirv != null, shader.GlslReason);
        Assert.Contains("dynW_r(", shader.Glsl, StringComparison.Ordinal);
    }

    [SoftwareVulkanTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void MemoryAndIndexRegistersDrawThePixelsOfTheGlsl(bool vectorLoads)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        // not drawn: the offsets 0xFFFFFFF0 and 0x0FFFFFF0, hundreds of MB past the buffer. Their loads are behind a bounds
        // test, in the GLSL as in the SPIR-V, but drawing them on SwiftShader (no robustBufferAccess) took the test host
        // down in 1 of 4 to 12 runs, right after them and with the GLSL as well. Their modules are checked above.
        string[] names = [.. s_memoryPrograms.Keys.Where(name => !name.Contains("store", StringComparison.Ordinal) && !name.Contains("FFFFF", StringComparison.Ordinal))];
        byte[][] programs = [.. names.Select(name => s_memoryPrograms[name])];
        List<byte[]> glsl = Render(programs, direct: false, out string glslReport, draw: MemoryScene, adjust: options => options with { VectorLoads = vectorLoads });
        List<byte[]> spirv = Render(programs, direct: true, out string report, draw: MemoryScene, adjust: options => options with { VectorLoads = vectorLoads });
        AssertShaderPath($"direct ({programs.Length + 5} direct, 0 by GLSL)", report); // with the vertex program and the workload's four
        Assert.Contains(", 0 refused by the driver;", glslReport); // every pipeline of both paths was created
        Assert.Contains(", 0 refused by the driver;", report);
        string[] different = [.. names.Where((_, i) => !glsl[i].SequenceEqual(spirv[i]))];
        Assert.True(different.Length == 0, $"{different.Length} of {programs.Length} programs draw other pixels: {string.Join(", ", different)}");
        int pictures = glsl.Select(image => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(image))).Distinct().Count();
        Assert.True(pictures >= programs.Length / 3, $"only {pictures} different pictures in {programs.Length} programs");
    }

    /// <summary>The shader path line counts the shaders queued when the workload created its programs although the
    /// workers ran only after every frame was drawn (the macOS and Windows CI read it before they were done).</summary>
    [SoftwareVulkanFact]
    public void TheShaderPathCountsTheProgramLoadShadersOfASlowMachine()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        byte[][] programs = StorePrograms();
        using var workersHeld = new ManualResetEventSlim(false);
        Render(programs, direct: true, out string report, draw: StoreScene, workersHeld: workersHeld);
        AssertShaderPath($"direct ({programs.Length + 5} direct, 0 by GLSL)", report); // with the vertex program and the workload's four
    }

    /// <summary>Each storing program, then a program that reads the word it stored (a 16- and an 8-bit store share the
    /// second word with the bytes the CPU wrote).</summary>
    [SoftwareVulkanFact]
    public void StoredMemoryIsReadBackAsWithTheGlsl()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        byte[][] programs = StorePrograms();
        List<byte[]> glsl = Render(programs, direct: false, out _, draw: StoreScene), spirv = Render(programs, direct: true, out string report, draw: StoreScene);
        AssertShaderPath($"direct ({programs.Length + 5} direct, 0 by GLSL)", report); // with the vertex program and the workload's four
        string[] different = [.. Enumerable.Range(0, programs.Length).Where(i => !glsl[i].SequenceEqual(spirv[i])).Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture))];
        Assert.True(different.Length == 0, "frames with other pixels: " + string.Join(", ", different));
        Assert.False(glsl[0].SequenceEqual(glsl[4]), "the stored bytes were not read back");
    }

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
