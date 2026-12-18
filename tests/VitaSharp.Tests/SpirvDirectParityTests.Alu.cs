using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// The integer, bitwise, mask-test and conditional-move instructions and the fragment depth written as SPIR-V. Each program
/// loads four edge values (<see cref="s_edges"/>), runs one instruction over them and the bits of the coordinate, and shows
/// the four bytes of the result as the colour, so every bit of the result is in the picture.
/// </summary>
public sealed partial class SpirvDirectParityTests
{
    private const string LimmPattern = "11111100sn10deiiiiiipppmmmmm--tt----uuuuuuuvvvvvvvvvvvvvvvvvvvvv";
    private const string VpckPattern = "01000pppsnuydercaaaaffftttmmmmbbkkllgggggggoohiijjqqqqqqvwwwwwwx";
    private const string VbwPattern = "01ooopppsnrydecxaaaaittttthhbwkkffggjjjjjjjlllllllmmmmmmmqqqqqqq";
    private const string DepthfPattern = "11111011s-11recb----npp---tffa--kkddggggggghhhhhhhiiiiiiijjjjjjj";
    private const string VtstmskPattern = "01111ppps-oydtrcevuuiizzm-aa--bbnnkkfffffffwllgggghhhhhhhjjjjjjj";
    private const string VmovPattern = "00111pppstrydecbmmaanoooiwwwwkllffgghhhhjjjjjjqqqqqquuuuuuvvvvvv";

    /// <summary>The register the instructions under test write (a number of 32-bit words).</summary>
    private const uint Result = 8;

    /// <summary>Integer limits, shift amounts around the word's size, halves and bytes at their sign change, NaN (quiet, with
    /// a payload), infinities, negative zero, a denormal.</summary>
    private static readonly uint[] s_edges =
    [
        0, 1, 15, 16, 31, 32, 33, 0x7FFFFFFF, 0x80000000, 0xFFFFFFFF, 0x7FFF, 0x8000, 0xFFFF, 0x00010000, 0x80008000, 0x7FFF8001,
        0x80FF7F01, 0x7FC00000, 0xFFC12345, 0x7F800000, 0xFF800000, 0x00000400, 0x3C00BC00, 0x7E00FC00, 0x80000001, 0x3F800000, 0xBF800000,
    ];

    /// <summary>
    /// The edge value a program loads. The float mask tests draw only ordinary floats (zero, or normal and far
    /// from both ends): without float controls Vulkan leaves NaN, infinities and denormals undefined, and
    /// MoltenVK's fast maths compares them differently in two pipelines of the same instructions (macOS CI).
    /// Which comparison treats NaN as true stays checked against shaderc's instructions (ordered or unordered).
    /// </summary>
    private static uint Edge(Tested instruction, int index)
    {
        uint edge = s_edges[index];
        if (!instruction.Name.StartsWith("VTSTMSK of floats", StringComparison.Ordinal) || IsOrdinaryFloat(edge))
        {
            return edge;
        }

        uint[] ordinary = [.. s_edges.Where(IsOrdinaryFloat)];
        return ordinary[index % ordinary.Length];
    }

    private static bool IsOrdinaryFloat(uint bits)
    {
        uint exponent = (bits >> 23) & 0xFF;
        // far from the denormal and infinite ends, so a sum, a product or a dot product of them stays normal too
        return (bits & 0x7FFFFFFF) == 0 || (exponent >= 0x40 && exponent <= 0xBF);
    }

    [Fact]
    public void TheFloatMaskProgramsLoadOnlyOrdinaryFloats()
    {
        var floatMask = new Tested("VTSTMSK of floats 0", VtstmskPattern, [], "", []);
        var integerMask = new Tested("VTSTMSK of integers 0", VtstmskPattern, [], "", []);
        Assert.Contains(s_edges, edge => !IsOrdinaryFloat(edge));
        for (int index = 0; index < s_edges.Length; index++)
        {
            Assert.True(IsOrdinaryFloat(Edge(floatMask, index)), $"edge {index}: {Edge(floatMask, index):X8}");
            Assert.Equal(s_edges[index], Edge(integerMask, index));
        }
    }

    /// <summary>An instruction to test.</summary>
    /// <param name="Free">the fields that get random values</param>
    /// <param name="Sources">bank and number field of each source that names its bank as 0 (temporary) or 2 (primary attribute)</param>
    /// <param name="First">the same of source 0, whose bank is 0 or 1</param>
    /// <param name="Double">the registers are numbered in pairs</param>
    private sealed record Tested(string Name, string Pattern, (char Field, uint Value)[] Fixed, string Free, string[] Sources, string First = "", bool Double = false)
    {
        public ulong Encode(Random random)
        {
            var fields = new List<(char, uint)>(Fixed);
            foreach (char field in Free)
            {
                fields.Add((field, (uint)random.Next(1 << Pattern.Count(letter => letter == field))));
            }

            foreach (string source in First.Length == 0 ? Sources : Sources.Append(First))
            {
                fields.Add((source[0], (uint)random.Next(2) * (source == First ? 1 : PrimaryAttribute)));
                fields.Add((source[1], (uint)random.Next(Double ? 2 : 4)));
            }

            return UsseEncoding.Encode(Pattern, [.. fields]);
        }
    }

    private static readonly Tested[] s_tested =
    [
        .. new uint[] { 2, 3, 4, 5 }.SelectMany(operation => new Tested[]
        {
            new($"VBW {operation}", VbwPattern, [('o', operation), ('j', Result)], "itbw", ["fm", "gq"]),
            new($"VBW {operation} immediate", VbwPattern, [('o', operation), ('j', Result), ('x', 1), ('g', 2)], "itbwhlq", ["fm"]),
        }),
        new("I32MAD", "10101pps-nrcdeba0tttif00yy000kgghhjjlllllllmmmmmmmoooooooqqqqqqq", [('l', Result)], "iyrcs", ["ho", "jq"], "km"),
        new("I16MAD", "10100ppasnredbck-tttmmffoolhhgiijjqquuuuuuuvvvvvvvwwwwwwwxxxxxxx", [('u', Result)], "mfoel", ["jw", "qx"], "gv"),
        new("I32MAD2", "11010ppp-nssdercbooo00iga0000kttffhhjjjjjjjlllllllmmmmmmmqqqqqqq", [('j', Result)], "iga", ["fm", "hq"], "kl"),
        new("I8MAD", "10011ppcsneedarbmtttuolfghijkqvvwwxxyyyyyyyzzzzzzzAAAAAAABBBBBBB", [('y', Result)], "ijk", ["wA", "xB"], "qz"),
        .. new uint[] { 0, 1, 2 }.Select(mask => new Tested($"VTSTMSK of floats {mask}", VtstmskPattern, [('w', 1), ('f', Result / 2), ('a', mask)], "egzivt", ["nh", "kj"], Double: true)),
        .. new uint[] { 1, 2, 3 }.Select(kind => new Tested($"VTSTMSK of integers {kind}", VtstmskPattern, [('w', 1), ('f', Result), ('l', kind)], "gzi", ["nh", "kj"])),
        .. new uint[] { 4, 5 }.SelectMany(type => new uint[] { 1, 2 }.Select(test =>
            new Tested($"VMOV of floats {type} {test}", VmovPattern, [('o', type), ('m', test), ('j', Result / 2), ('h', 15)], "wtir", ["fu", "gv"], "kq", Double: true))),
        .. new uint[] { 0, 1, 2, 6, 7 }.SelectMany(type => new uint[] { 1, 2 }.Select(test =>
            new Tested($"VMOV of integers {type} {test}", VmovPattern, [('o', type), ('m', test), ('j', Result), ('h', 15)], "ti", ["fu", "gv"], "kq"))),
    ];

    /// <summary>GLSL of the operations that have to be in the instructions drawn.</summary>
    private static readonly string[] s_testedOperations =
    [
        "(~", " ^ ", " & ", " | ", " << ", " >> ", "uint(int(", " & 31u)) | (", "(int(", "(uint(", "bitfieldExtract(int(", " * ", "equal(", "notEqual(",
        "lessThan(", "lessThanEqual(", "greaterThan(", "greaterThanEqual(", "mix(vec4(0.0), vec4(1.0), ", "mix(vec2(", " <= 0) ? ", " < 0u) ? ",
    ];

    /// <summary>LIMM: temporary <paramref name="register"/> = <paramref name="value"/>.</summary>
    private static ulong Load(uint register, uint value) =>
        UsseEncoding.Encode(LimmPattern, ('u', register), ('v', value & 0x1FFFFF), ('m', value >> 21 & 31), ('i', value >> 26));

    /// <summary>VPCK: pa0-pa3 = the four bytes of a temporary, 0 to 1.</summary>
    private static ulong ShowBytes(uint register) => UsseEncoding.Encode(VpckPattern,
        ('t', 6) /* F32 */, ('m', 15), ('b', PrimaryAttribute), ('h', 1), ('q', register / 2), ('v', register % 2), ('i', 1), ('j', 2), ('o', 3));

    /// <summary>Per instruction, a few programs and every other one whose GLSL has something new.</summary>
    private static List<(string Name, ulong[] Code, GeneratedShader Shader)> TestedPrograms(out HashSet<string> seen)
    {
        var programs = new List<(string, ulong[], GeneratedShader)>();
        seen = new HashSet<string>(StringComparer.Ordinal);
        var random = new Random(20261217);
        foreach (Tested instruction in s_tested)
        {
            int plain = 4;
            for (int n = 0; n < 200; n++)
            {
                ulong[] code = [.. Enumerable.Range(0, 4).Select(register => Load((uint)register, Edge(instruction, random.Next(s_edges.Length)))), instruction.Encode(random), ShowBytes(Result)];
                GeneratedShader shader = Direct(FlowGxp(code), new ShaderHints([], [], 0, false, 0), s_options);
                string body = shader.Glsl[shader.Glsl.IndexOf("// 4: ", StringComparison.Ordinal)..shader.Glsl.IndexOf("// 5: ", StringComparison.Ordinal)];
                if (shader.Spirv == null || !body.Contains("r[2].x = ", StringComparison.Ordinal))
                {
                    continue;
                }

                bool adds = seen.Add(instruction.Name) | plain-- > 0;
                foreach (string operation in s_testedOperations)
                {
                    if (body.Contains(operation, StringComparison.Ordinal))
                    {
                        adds |= seen.Add(operation) | seen.Add($"{instruction.Name} {operation}");
                    }
                }

                if (adds)
                {
                    programs.Add(($"{instruction.Name} {string.Join(' ', code.Select(word => word.ToString("X16")))}", code, shader));
                }
            }
        }

        return programs;
    }

    [Fact]
    public void TheOtherArithmeticIsWrittenAsValidSpirv()
    {
        List<(string Name, ulong[] Code, GeneratedShader Shader)> programs = TestedPrograms(out HashSet<string> seen);
        string[] missing = [.. s_tested.Select(instruction => instruction.Name).Concat(s_testedOperations).Where(needed => !seen.Contains(needed))];
        Assert.True(missing.Length == 0, "not in any program: " + string.Join(", ", missing));
        foreach ((string name, ulong[] _, GeneratedShader shader) in programs)
        {
            AssertValid(shader, name);
        }
    }

    /// <summary>A float comparison with a NaN depends on whether it is an ordered one: the same as shaderc's (the integer
    /// ones are also in its loops).</summary>
    [Fact]
    public void TheMaskTestsCompareWithTheInstructionsOfShaderc()
    {
        uint[] comparisons = [.. Enumerable.Range(180, 12).Select(opcode => (uint)opcode)]; // OpFOrdEqual to OpFUnordGreaterThanEqual
        using var compiler = new ShaderCompiler(null);
        var compared = new HashSet<uint>();
        foreach ((string name, ulong[] _, GeneratedShader shader) in TestedPrograms(out _).Where(program => program.Name.StartsWith("VTSTMSK of floats", StringComparison.Ordinal)))
        {
            byte[]? compiled = compiler.Compile(shader.Glsl, vertex: false, out string? error);
            Assert.True(compiled != null, error);
            uint[] expected = [.. comparisons.Where(Opcodes(compiled!).Contains)];
            Assert.True(expected.SequenceEqual(comparisons.Where(Opcodes(shader.Spirv!).Contains)), $"{name}: {string.Join(' ', expected)} x {string.Join(' ', comparisons.Where(Opcodes(shader.Spirv!).Contains))}");
            compared.UnionWith(expected);
        }

        Assert.True(compared.Count >= 4, $"only {compared.Count} comparisons");
    }

    [SoftwareVulkanFact]
    public void TheOtherArithmeticDrawsThePixelsOfTheGlsl()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        List<(string Name, ulong[] Code, GeneratedShader Shader)> tested = TestedPrograms(out _);
        Assert.NotEmpty(tested);
        byte[][] programs = [.. tested.Select(program => FlowGxp(program.Code))];
        List<byte[]> glsl = Render(programs, direct: false, out _), spirv = Render(programs, direct: true, out string report);
        // the programs, their vertex program and the four of the workload (texture reads), none by GLSL
        Assert.Contains($"shader path: direct ({programs.Length + 5} direct, 0 by GLSL)", report);
        string[] different = [.. tested.Where((_, i) => !glsl[i].SequenceEqual(spirv[i])).Select(program => program.Name)];
        Assert.True(different.Length == 0, $"{different.Length} of {programs.Length} programs draw other pixels: {string.Join(", ", different)}");
        int pictures = glsl.Select(image => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(image))).Distinct().Count();
        Assert.True(pictures >= programs.Length / 4, $"only {pictures} different pictures in {programs.Length} programs");
    }

    /// <summary>DEPTHF: the depth is pa0.x, so the second draw (at depth 0.5) only passes where the coordinate is larger.</summary>
    [SoftwareVulkanFact]
    public void TheFragmentDepthIsTheOneOfTheGlsl()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        byte[][] programs =
        [
            FlowGxp([s_colourIsCoordinate, UsseEncoding.Encode(DepthfPattern, ('a', 1)), Nmad(Multiply, PrimaryAttribute, 0, "0101", Temporary, Colour)]),
            FlowGxp([s_colourIsCoordinate, s_output]),
        ];
        GeneratedShader shader = Direct(programs[0], new ShaderHints([], [], 0, false, 0), s_options);
        Assert.Contains("gl_FragDepth = pa[0].x;", shader.Glsl, StringComparison.Ordinal);
        AssertValid(shader);
        List<byte[]> glsl = Render(programs, direct: false, out _, draw: DepthScene), spirv = Render(programs, direct: true, out string report, draw: DepthScene);
        Assert.Contains("shader path: direct (7 direct, 0 by GLSL)", report); // the two, the vertex program, the workload's four
        Assert.False(glsl[0].SequenceEqual(glsl[1]), "the second draw covers the first: the depth was not written");
        Assert.True(glsl[0].SequenceEqual(spirv[0]), "other pixels");
    }

    /// <summary>Frame 0: the first program, then the second where its depth passes; frame 1: the second alone.</summary>
    private static void DepthScene(HleHarness harness, RendererTextureTests.Workload workload, Gxm gxm, uint[] programs, int index, uint triangle, uint texture)
    {
        const uint DepthLessEqual = 0x00C00000, DepthAlways = 0x01C00000, Size = 64;
        uint data = harness.Alloc(Size * Size * 4), colour = harness.Alloc(0x40);
        Assert.Equal(0, HleHarness.Call(gxm, "sceGxmColorSurfaceInit", colour, 0u, 0u, 0u, 0u, Size, Size, Size, data));
        Assert.Equal(0, HleHarness.Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, colour, 0u));
        HleHarness.Invoke(gxm, "sceGxmSetViewport", workload.Ctx, Size / 2f, Size / 2f, Size / 2f, Size / -2f, 0f, 1f);
        HleHarness.Invoke(gxm, "sceGxmSetVertexProgram", workload.Ctx, workload.Vp);
        HleHarness.Invoke(gxm, "sceGxmSetCullMode", workload.Ctx, 0u);
        Assert.Equal(0, HleHarness.Call(gxm, "sceGxmSetVertexStream", workload.Ctx, 0u, triangle));
        Assert.Equal(0, HleHarness.Call(gxm, "sceGxmSetFragmentTexture", workload.Ctx, 3u, texture));
        for (int draw = index; draw < programs.Length; draw++)
        {
            HleHarness.Invoke(gxm, "sceGxmSetFragmentProgram", workload.Ctx, programs[draw]);
            HleHarness.Invoke(gxm, "sceGxmSetFrontDepthFunc", workload.Ctx, draw == 0 ? DepthAlways : DepthLessEqual);
            Assert.Equal(0, HleHarness.Call(gxm, "sceGxmDraw", workload.Ctx, 0u, 0u, workload.Idx, 3u));
        }

        Assert.Equal(0, HleHarness.Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
        harness.Emu.Gpu.Submit(new PresentCommand { Frame = new DisplayFrame(data, (int)Size, (int)Size, (int)Size, DisplayPixelFormat.A8B8G8R8) });
        Assert.Equal(0, HleHarness.Call(gxm, "sceGxmFinish", workload.Ctx));
    }

    /// <summary>A shader with two things that are not covered names both, whatever the order they come in (the framebuffer
    /// fetch and the texture read of the first version of this test, then the vector load and the indexed operand, are
    /// written as SPIR-V since: an indexed operand through the switch helpers and the relaxed half precision).</summary>
    [Fact]
    public void EveryReasonForTheGlslIsReported()
    {
        const ulong VectorLoad = 0xE8833084A3C58000, IndexedOperand = 0x048292822183CF86; // VectorLoadsTests, IndexRegisterTests
        ShaderGenerator.DeviceOptions options = s_options with { LowerDynamicIndexing = true, RelaxHalfPrecision = true };
        foreach (ulong[] code in new[] { new[] { IndexedOperand, s_output }, [VectorLoad, IndexedOperand, s_output] })
        {
            GeneratedShader shader = Direct(FlowGxp(code), new ShaderHints([], [], 0, false, 0), options);
            Assert.Null(shader.Spirv);
            Assert.Equal("half precision + index register", shader.GlslReason);
        }
    }
}
