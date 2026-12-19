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

    /// <summary>The register the instructions under test write (a number of 32-bit words).</summary>
    private const uint Result = 8;

    /// <summary>Integer limits, shift amounts around the word's size, halves and bytes at their sign change, NaN (quiet, with
    /// a payload), infinities, negative zero, a denormal.</summary>
    private static readonly uint[] s_edges =
    [
        0, 1, 15, 16, 31, 32, 33, 0x7FFFFFFF, 0x80000000, 0xFFFFFFFF, 0x7FFF, 0x8000, 0xFFFF, 0x00010000, 0x80008000, 0x7FFF8001,
        0x80FF7F01, 0x7FC00000, 0xFFC12345, 0x7F800000, 0xFF800000, 0x00000400, 0x3C00BC00, 0x7E00FC00, 0x80000001, 0x3F800000, 0xBF800000,
    ];

    private static bool IsOrdinaryFloat(uint bits)
    {
        uint exponent = (bits >> 23) & 0xFF;
        // far from the denormal and infinite ends, so a sum, a product or a dot product of them stays normal too
        return (bits & 0x7FFFFFFF) == 0 || (exponent >= 0x40 && exponent <= 0xBF);
    }

    /// <summary>
    /// The float mask tests load only ordinary floats (zero, or normal and far from both ends): without float controls
    /// Vulkan leaves NaN, infinities and denormals undefined, and MoltenVK's fast maths compares them differently in two
    /// pipelines of the same instructions (macOS CI). Which comparison treats NaN as true stays checked against glslang's
    /// instructions (ordered or unordered). The other instructions load every edge value.
    /// </summary>
    [Fact]
    public void TheFloatMaskProgramsLoadOnlyOrdinaryFloats()
    {
        var loadedByOthers = new HashSet<uint>();
        foreach (FrozenProgram program in s_aluPrograms)
        {
            for (uint register = 0; register < 4; register++)
            {
                uint edge = s_edges.Single(value => Load(register, value) == program.Code[register]);
                if (IsFloatMaskTest(program))
                {
                    Assert.True(IsOrdinaryFloat(edge), $"{program.Name}: {edge:X8}");
                }
                else
                {
                    loadedByOthers.Add(edge);
                }
            }
        }

        Assert.Equal(s_edges.Order(), loadedByOthers.Order());
    }

    private static bool IsFloatMaskTest(FrozenProgram program) => program.Name.StartsWith("VTSTMSK of floats", StringComparison.Ordinal);

    /// <summary>The instructions of alu.programs.tsv: what its cases are named after.</summary>
    private static readonly string[] s_testedInstructions =
    [
        .. new[] { 2, 3, 4, 5 }.SelectMany(operation => new[] { $"VBW {operation}", $"VBW {operation} immediate" }),
        "I32MAD", "I16MAD", "I32MAD2", "I8MAD",
        .. new[] { 0, 1, 2 }.Select(mask => $"VTSTMSK of floats {mask}"),
        .. new[] { 1, 2, 3 }.Select(kind => $"VTSTMSK of integers {kind}"),
        .. new[] { 4, 5 }.SelectMany(type => new[] { $"VMOV of floats {type} 1", $"VMOV of floats {type} 2" }),
        .. new[] { 0, 1, 2, 6, 7 }.SelectMany(type => new[] { $"VMOV of integers {type} 1", $"VMOV of integers {type} 2" }),
        "VCOMP log2", "V32NMAD max",
    ];

    /// <summary>The operations that have to be in the instructions drawn.</summary>
    private static readonly string[] s_testedOperations =
    [
        "Not", "BitwiseXor", "BitwiseAnd", "BitwiseOr", "ShiftLeftLogical", "ShiftRightLogical", "ShiftRightArithmetic", "BitFieldSExtract", "IMul",
        "FOrdEqual", "FUnordNotEqual", "FOrdLessThan", "FOrdLessThanEqual", "FOrdGreaterThan", "FOrdGreaterThanEqual", "Select f4", "Select f2",
        "SLessThanEqual", "ULessThan", "Log2", "FMax",
    ];

    /// <summary>LIMM: temporary <paramref name="register"/> = <paramref name="value"/>.</summary>
    private static ulong Load(uint register, uint value) =>
        UsseEncoding.Encode(LimmPattern, ('u', register), ('v', value & 0x1FFFFF), ('m', value >> 21 & 31), ('i', value >> 26));

    /// <summary>VPCK: pa0-pa3 = the four bytes of a temporary, 0 to 1.</summary>
    private static ulong ShowBytes(uint register) => UsseEncoding.Encode(VpckPattern,
        ('t', 6) /* F32 */, ('m', 15), ('b', PrimaryAttribute), ('h', 1), ('q', register / 2), ('v', register % 2), ('i', 1), ('j', 2), ('o', 3));

    private static GeneratedShader AluShader(ulong[] code) => Direct(FlowGxp(code), new ShaderHints([], [], 0, false, 0), s_options);

    [Fact]
    public void TheOtherArithmeticIsWrittenAsValidSpirv()
    {
        foreach (FrozenProgram program in s_aluPrograms)
        {
            AssertValid(AluShader(program.Code), program.Name);
        }
    }

    /// <summary>A float comparison with a NaN depends on whether it is an ordered one: the same as glslang's (the integer
    /// ones are also in its loops).</summary>
    [Fact]
    public void TheMaskTestsCompareWithTheInstructionsOfTheFrozenModules()
    {
        uint[] comparisons = [.. Enumerable.Range(180, 12).Select(opcode => (uint)opcode)]; // OpFOrdEqual to OpFUnordGreaterThanEqual
        var frozen = FrozenShaders.Load("alu");
        var compared = new HashSet<uint>();
        foreach (FrozenProgram program in s_aluPrograms.Where(IsFloatMaskTest))
        {
            uint[] expected = [.. comparisons.Where(Opcodes(frozen.Module(AluScene, program.Name)).Contains)];
            uint[] written = [.. comparisons.Where(Opcodes(AluShader(program.Code).Spirv!).Contains)];
            Assert.True(expected.SequenceEqual(written), $"{program.Name}: {string.Join(' ', expected)} x {string.Join(' ', written)}");
            compared.UnionWith(expected);
        }

        Assert.True(compared.Count >= 4, $"only {compared.Count} comparisons");
    }

    private const string AluScene = "other arithmetic", DepthSceneName = "fragment depth";
    private const string DepthCase = "depth from the coordinate", NoDepthCase = "no depth";

    private static byte[] DepthGxp =>
        FlowGxp([s_colourIsCoordinate, UsseEncoding.Encode(DepthfPattern, ('a', 1)), Nmad(Multiply, PrimaryAttribute, 0, "0101", Temporary, Colour)]);

    /// <summary>The programs whose frozen modules are the family "alu".</summary>
    internal static FrozenShaders.Case[] AluCases =>
    [
        .. s_aluPrograms.Select(program => new FrozenShaders.Case(AluScene, program.Name, FlowGxp(program.Code))),
        new(AluScene, FrozenShaders.VertexCase, RendererTextureTests.VertexGxp()),
        new(DepthSceneName, DepthCase, DepthGxp),
        new(DepthSceneName, NoDepthCase, FlowGxp([s_colourIsCoordinate, s_output])),
        new(DepthSceneName, FrozenShaders.VertexCase, RendererTextureTests.VertexGxp()),
    ];

    private static FrozenShaders.Scene AluReference(string scene) =>
        FrozenShaders.Load("alu").SceneOf(scene, AluCases, s_options, FrozenShaders.RecordsNow ? FrozenShaders.Compile : null);

    [SoftwareVulkanFact]
    [Trait("ShaderReference", "alu")]
    public void TheOtherArithmeticDrawsThePixelsOfTheFrozenModules()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        Assert.NotEmpty(s_aluPrograms);
        byte[][] programs = [.. s_aluPrograms.Select(program => FlowGxp(program.Code))];
        FrozenShaders.Scene scene = AluReference(AluScene);
        (List<byte[]> frozen, List<byte[]> spirv) = RenderProgramsBoth(programs, scene);
        Assert.Empty(scene.Problems());
        string[] different = [.. s_aluPrograms.Where((_, i) => !frozen[i].SequenceEqual(spirv[i])).Select(program => program.Name)];
        Assert.True(different.Length == 0, $"{different.Length} of {programs.Length} programs draw other pixels: {string.Join(", ", different)}");
        int pictures = frozen.Select(image => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(image))).Distinct().Count();
        Assert.True(pictures >= programs.Length / 4, $"only {pictures} different pictures in {programs.Length} programs");
        scene.Keep();
    }

    /// <summary>DEPTHF: the depth is pa0.x, so the second draw (at depth 0.5) only passes where the coordinate is larger.</summary>
    [SoftwareVulkanFact]
    [Trait("ShaderReference", "alu")]
    public void TheFragmentDepthIsTheOneOfTheFrozenModule()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        GeneratedShader shader = Direct(DepthGxp, new ShaderHints([], [], 0, false, 0), s_options);
        Assert.True(shader.WritesDepth);
        AssertValid(shader);
        FrozenShaders.Scene scene = AluReference(DepthSceneName);
        byte[][] programs = [.. AluCases.Where(one => one.Scene == DepthSceneName && one.Name != FrozenShaders.VertexCase).Select(one => one.Gxp)];
        (List<byte[]> frozen, List<byte[]> spirv) = RenderProgramsBoth(programs, scene, DepthScene);
        Assert.Empty(scene.Problems());
        Assert.False(frozen[0].SequenceEqual(frozen[1]), "the second draw covers the first: the depth was not written");
        Assert.True(frozen[0].SequenceEqual(spirv[0]), "other pixels");
        scene.Keep();
        Assert.Equal(1, DepthStores(FrozenShaders.Load("alu").Module(DepthSceneName, DepthCase)));
        Assert.Equal(1, DepthStores(shader.Spirv!));
    }

    /// <summary>How often a module writes the fragment's depth.</summary>
    private static int DepthStores(byte[] module)
    {
        const uint BuiltIn = 11, FragDepth = 22;
        ReadOnlySpan<uint> words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(module);
        uint depth = 0;
        int stores = 0;
        for (int at = 5; at < words.Length; at += (int)(words[at] >> 16))
        {
            var op = (SpirvOp)(words[at] & 0xFFFF);
            if (op == SpirvOp.Decorate && words[at + 2] == BuiltIn && words[at + 3] == FragDepth)
            {
                depth = words[at + 1];
            }
            else if (op == SpirvOp.Store && words[at + 1] == depth)
            {
                stores++;
            }
        }

        return stores;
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

    /// <summary>A shader with two things that are not covered names both, whatever the order they come in. A 2D texture read
    /// with three coordinates is no longer one of them: it is a warning, with the same two orders, and the relaxed half
    /// precision is the only reason left; without it the shader has its module.</summary>
    [Fact]
    public void EveryReasonForTheGlslIsReported()
    {
        ulong invalid = TextureReadPrograms.Smp(dimensions: 3), valid = TextureReadPrograms.Smp();
        ShaderGenerator.DeviceOptions options = s_options with { RelaxHalfPrecision = true };
        foreach (ulong[] code in new[] { new[] { invalid, valid }, [valid, invalid] })
        {
            GeneratedShader shader = Direct(TextureReadPrograms.Fragment(code, halves: true), TextureReadPrograms.Hints((uint)TexBase.U8U8U8U8), options);
            Assert.Null(shader.Spirv);
            Assert.Equal("half precision", shader.NoModuleReason);
            Assert.Equal("SMP: 2D texture read with 3 coordinates (the third is not used)", string.Join("; ", shader.Warnings));
            GeneratedShader full = Direct(TextureReadPrograms.Fragment(code, halves: true), TextureReadPrograms.Hints((uint)TexBase.U8U8U8U8), s_options);
            AssertValid(full);
            Assert.Null(full.NoModuleReason);
            Assert.Equal(string.Join("; ", shader.Warnings), string.Join("; ", full.Warnings));
        }

        foreach (string[] reasons in new[] { new[] { "a debug output", "half precision" }, ["half precision", "a debug output"] })
        {
            var emitter = new SpirvEmitter();
            foreach (string reason in reasons)
            {
                emitter.NotCovered(reason);
            }

            Assert.Equal("a debug output + half precision", emitter.Unsupported);
            Assert.Null(emitter.Build(vertex: false, new Dictionary<Bank, int>()));
        }
    }
}
