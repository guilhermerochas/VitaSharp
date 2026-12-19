using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// The SPIR-V the translator writes itself (<see cref="SpirvEmitter"/>) draws the same pixels as the module glslang wrote
/// for the same program (<see cref="FrozenShaders"/>, or still shaderc in some families). The programs here are single
/// instructions over the interpolated texture coordinate, once taken at random until every operation the emitter covers
/// was in one that writes the colour output, and since then the list of base.programs.tsv.
/// </summary>
[Collection("guest")]
public sealed partial class SpirvDirectParityTests(GuestMemoryFixture fx)
{
    /// <summary>The operations that have to be in the programs.</summary>
    private static readonly string[] s_operations =
    [
        "Fma", "Dot", "FDiv", "InverseSqrt", "Log2", "Exp2", "Fract", "Floor", "FMin", "FMax", "DPdx", "DPdy", "FAbs", "FNegate",
        "FAdd", "FSub", "FMul", "PackHalf2x16", "UnpackHalf2x16", "BitFieldUExtract", "BitFieldInsert", "Round", "FClamp",
    ];

    private static readonly UsseOp[] s_instructions =
        [UsseOp.VMAD2, UsseOp.V32NMAD, UsseOp.V16NMAD, UsseOp.VMAD, UsseOp.VDP, UsseOp.VDUAL, UsseOp.VCOMP, UsseOp.VMOV, UsseOp.VPCK];

    private static readonly ShaderGenerator.DeviceOptions s_options =
        new(true, false, ShaderGenerator.FarPlaneClip.ClipDistance, true, true, false, false, false, false);

    /// <summary>A fragment program whose input is texture coordinate 0 in pa0-pa3 and whose output is pa0-pa3 (F32x4).</summary>
    private static byte[] FragmentGxp(ulong code)
    {
        byte[] gxp = RendererTextureTests.SamplingFragmentGxp();
        BinaryPrimitives.WriteUInt32LittleEndian(gxp.AsSpan(0x130), 0x0000000F | (3u << 22)); // texture coordinate 0, F32x4, no texture
        BinaryPrimitives.WriteUInt32LittleEndian(gxp.AsSpan(0x134), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(gxp.AsSpan(0x138), 3 << 4); // four registers
        BinaryPrimitives.WriteUInt32LittleEndian(gxp.AsSpan(0x13C), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(gxp.AsSpan(0x3C), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(gxp.AsSpan(0x40), 0x180 - 0x40);
        BinaryPrimitives.WriteUInt64LittleEndian(gxp.AsSpan(0x180), code);
        return gxp;
    }

    /// <summary>The program of one instruction, pa0-pa3 = pa0-pa3 * sa0-sa3, whose sa0-sa3 are the four words of uniform
    /// buffer 4.</summary>
    private static byte[] UniformFragmentGxp()
    {
        byte[] gxp = FragmentGxp(UsseEncoding.Encode("00001pppsrrydcbawwwwneeeemmoiittkkllffffffzzzzzzzggghhhhhhjjjjjj",
            ('s', 1), ('r', 1), ('c', 1), ('i', 1), ('z', 8) /* XYZW */, ('w', 4) /* XYZW */, ('e', 15), ('t', 2), ('k', 2), ('l', 3)));
        BinaryPrimitives.WriteUInt32LittleEndian(gxp.AsSpan(0x24), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(gxp.AsSpan(0x28), 0x1A0 - 0x28); // parameters at 0x1A0
        BinaryPrimitives.WriteUInt32LittleEndian(gxp.AsSpan(0x1A0), 0x1D0 - 0x1A0); // no name
        gxp[0x1A4] = (byte)ParamCategory.UniformBuffer | ((byte)ParamType.Aggregate << 4);
        BinaryPrimitives.WriteUInt32LittleEndian(gxp.AsSpan(0x1A8), 16); // bytes
        BinaryPrimitives.WriteUInt32LittleEndian(gxp.AsSpan(0x1AC), UniformBuffer);
        BinaryPrimitives.WriteUInt32LittleEndian(gxp.AsSpan(0x90), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(gxp.AsSpan(0x94), 0x1C0 - 0x94); // containers at 0x1C0
        BinaryPrimitives.WriteUInt16LittleEndian(gxp.AsSpan(0x1C0), UniformBuffer);
        BinaryPrimitives.WriteUInt16LittleEndian(gxp.AsSpan(0x1C6), 4); // sa0-sa3
        return gxp;
    }

    private const ushort UniformBuffer = 4;

    private const string DefinedPixels = "defined", UndefinedPixels = "reads o[]";

    /// <summary>A program of a frozen list.</summary>
    /// <param name="Defined">its pixels do not depend on what the driver leaves in an uninitialised variable</param>
    private sealed record FrozenProgram(string Name, bool Defined, ulong[] Code);

    private static readonly FrozenProgram[] s_basePrograms = FrozenPrograms("base"), s_aluPrograms = FrozenPrograms("alu");

    /// <summary>The instruction words of the programs of a family, from family.programs.tsv: what is tested does not depend
    /// on what the translator writes today.</summary>
    private static FrozenProgram[] FrozenPrograms(string family)
    {
        string[] lines = File.ReadAllLines(Path.Combine(FrozenShaders.Folder, family + ".programs.tsv"));
        Assert.Equal("case\tpixels\twords", lines[0]);
        return [.. lines.Skip(1).Select(line =>
        {
            string[] cells = line.Split('\t');
            Assert.True(cells.Length == 3 && cells[1] is DefinedPixels or UndefinedPixels, line);
            ulong[] code = [.. cells[2].Split(' ').Select(word => ulong.Parse(word, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture))];
            return new FrozenProgram(cells[0], cells[1] == DefinedPixels, code);
        })];
    }

    private static GeneratedShader BaseShader(FrozenProgram program) => Direct(FragmentGxp(program.Code[0]), new ShaderHints([], [], 0, false, 0), s_options);

    /// <summary>How often a module has each operation that calculates a value, by name ("FMul") and by name and result
    /// ("FMul f4").</summary>
    private static Dictionary<string, int> Operations(byte[] module)
    {
        var types = new Dictionary<uint, string>();
        var operations = new Dictionary<string, int>(StringComparer.Ordinal);
        ReadOnlySpan<uint> words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(module);
        for (int at = 5; at < words.Length; at += (int)(words[at] >> 16))
        {
            var op = (SpirvOp)(words[at] & 0xFFFF);
            switch (op)
            {
                case SpirvOp.TypeBool:
                    types[words[at + 1]] = "b1";
                    break;
                case SpirvOp.TypeInt:
                    types[words[at + 1]] = words[at + 3] == 0 ? "u1" : "i1";
                    break;
                case SpirvOp.TypeFloat:
                    types[words[at + 1]] = "f1";
                    break;
                case SpirvOp.TypeVector:
                    types[words[at + 1]] = types[words[at + 2]][..1] + words[at + 3];
                    break;
                case SpirvOp.ExtInst:
                case >= SpirvOp.ConvertFToU and <= SpirvOp.DPdy:
                    string name = op == SpirvOp.ExtInst ? ((GlslStd450)words[at + 4]).ToString() : op.ToString();
                    operations[name] = operations.GetValueOrDefault(name) + 1;
                    string typed = $"{name} {types[words[at + 1]]}";
                    operations[typed] = operations.GetValueOrDefault(typed) + 1;
                    break;
            }
        }

        return operations;
    }

    /// <summary>The operations a module has more often than the one of the program without the instruction under test: what
    /// every program calculates (its inputs, its output) proves nothing about the instruction.</summary>
    private static string[] AddedOperations(byte[] module, byte[] without)
    {
        Dictionary<string, int> always = Operations(without);
        return [.. Operations(module).Where(operation => operation.Value > always.GetValueOrDefault(operation.Key)).Select(operation => operation.Key)];
    }

    private static void AssertCovered(IEnumerable<string> needed, HashSet<string> seen)
    {
        string[] missing = [.. needed.Where(one => !seen.Contains(one))];
        Assert.True(missing.Length == 0, "not in any program: " + string.Join(", ", missing));
    }

    /// <summary>Every instruction and operation is in a program of its own list, and in one whose pixels are compared: Log2 and
    /// FMax only in the other arithmetic, the single instructions that have them read o[].</summary>
    [Fact]
    public void TheFrozenProgramsStillCoverEveryOperation()
    {
        byte[] empty = Direct(FlowGxp([]), new ShaderHints([], [], 0, false, 0), s_options).Spirv!;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var drawn = new HashSet<string>(StringComparer.Ordinal);
        foreach (FrozenProgram program in s_basePrograms)
        {
            string[] added = [UsseDecoder.Decode(program.Code[0]).Op.ToString(), .. AddedOperations(BaseShader(program).Spirv!, empty)];
            seen.UnionWith(added);
            if (program.Defined)
            {
                drawn.UnionWith(added);
            }
        }

        string[] needed = [.. s_instructions.Select(op => op.ToString()), .. s_operations];
        AssertCovered(needed, seen);

        seen.Clear();
        foreach (FrozenProgram program in s_aluPrograms)
        {
            seen.Add(program.Name[..program.Name.IndexOf(" #", StringComparison.Ordinal)]);
            string[] added = AddedOperations(AluShader(program.Code).Spirv!, AluShader([.. program.Code[..4], program.Code[5]]).Spirv!);
            seen.UnionWith(added);
            Assert.True(program.Defined, program.Name); // every one is drawn and compared
            drawn.UnionWith(added);
        }

        AssertCovered(s_testedInstructions.Concat(s_testedOperations), seen);
        AssertCovered(needed, drawn);
    }

    /// <summary>The instruction that shows a result calculates too: it only counts where the one under test adds some.</summary>
    [Fact]
    public void WhatEveryProgramCalculatesCoversNothing()
    {
        GeneratedShader shown = AluShader([ShowBytes(Result)]);
        Assert.NotEmpty(Operations(shown.Spirv!));
        Assert.Empty(AddedOperations(shown.Spirv!, shown.Spirv!));
    }

    [Fact]
    public void EveryCoveredOperationIsWrittenAsValidSpirv()
    {
        foreach (FrozenProgram program in s_basePrograms)
        {
            AssertValid(BaseShader(program), program.Name);
        }

        AssertValid(Direct(RendererTextureTests.VertexGxp(), new ShaderHints([], [(0, 4, 9)], 0, false, 0), s_options), "vertex program");
    }

    /// <summary>Uniform words read with and without the check of the buffer's length.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UniformWordsAreWrittenAsValidSpirv(bool uncheckedLoads)
    {
        GxpProgram program = new(UniformFragmentGxp(), 0x81000000);
        GeneratedShader shader = ShaderGenerator.Generate(program, new ShaderHints([], [], 0, false, 0), s_options with { UncheckedUniformLoads = uncheckedLoads }, spirvDirect: true);
        AssertValid(shader);
        Assert.Equal(!uncheckedLoads, Opcodes(shader.Spirv!).Contains((uint)SpirvOp.ArrayLength));
    }

    /// <summary>What needs the GLSL compiler (the relaxed half precision) keeps the GLSL and says why; without the option there is
    /// neither. The read of three coordinates without symbols, which GLSL does not have and was left to it, is a cube read
    /// with a module: only the sampler's declaration differs from the GLSL of the other path.</summary>
    [Fact]
    public void AnythingElseStaysGlslWithItsReason()
    {
        // three coordinates and no name: the GLSL of the other path declares a 2D texture, which has no such read
        GxpProgram sampling = new(TextureReadPrograms.Fragment([TextureReadPrograms.Smp(dimensions: 3)], halves: false), 0x81000000);
        ShaderHints hints = TextureReadPrograms.Hints((uint)TexBase.U8U8U8U8);
        GeneratedShader direct = ShaderGenerator.Generate(sampling, hints, s_options, spirvDirect: true);
        AssertValid(direct);
        Assert.Null(direct.NoModuleReason);
        Assert.Empty(direct.Warnings);
        GeneratedShader plain = ShaderGenerator.Generate(sampling, hints, s_options);
        Assert.Null(plain.Spirv);
        Assert.Null(plain.NoModuleReason);
        Assert.Contains("uniform sampler2D ftex3;", plain.Glsl, StringComparison.Ordinal);
        Assert.Equal(plain.Glsl.Replace("uniform sampler2D ftex3;", "uniform samplerCube ftex3;", StringComparison.Ordinal), direct.Glsl);

        GxpProgram halves = new(TextureReadPrograms.Fragment([TextureReadPrograms.Smp()], halves: true), 0x81000000);
        ShaderGenerator.DeviceOptions relaxed = s_options with { RelaxHalfPrecision = true };
        GeneratedShader kept = ShaderGenerator.Generate(halves, hints, relaxed, spirvDirect: true);
        Assert.Null(kept.Spirv);
        Assert.Equal("half precision", kept.NoModuleReason);
        GeneratedShader plainHalves = ShaderGenerator.Generate(halves, hints, relaxed);
        Assert.Null(plainHalves.NoModuleReason);
        Assert.Equal(plainHalves.Glsl, kept.Glsl);
    }

    /// <summary>The part of the shader pack's key that says what wrote the module: the value that the direct path has always had,
    /// so that the packs players have stay valid, and never one of the modules compiled from GLSL (bit 8 clear).</summary>
    [Fact]
    public void TheShaderPacksOfTheDirectPathStayValid()
    {
        Assert.Equal([0x100u, 0x101u, 0x102u], BuiltinShaders.Levels.Select(VulkanRenderer.CompilerKey));
        // the level is no longer a choice: the one that was the default stays in use
        Assert.Equal(0x100u, VulkanRenderer.CompilerKey(BuiltinShaders.UsedLevel));
        Assert.Equal("--shaderc-opt=fast", RetiredShaderSwitches.OptionNote(["--vulkan", "--shaderc-opt=fast"])?.Split(' ')[0]);
        Assert.Null(RetiredShaderSwitches.OptionNote(["--vulkan", "--shaderc-optimum=1"]));
    }

    /// <summary>
    /// Whether the code of a module of ours names the output bank. The pixels of such a program are not defined: a fragment
    /// program's output registers start uncleared (they may hold the word an earlier program left in the tile,
    /// ShaderGenerator), so a program that reads one it never wrote draws whatever the driver leaves in an uninitialised
    /// variable, which differs between two pipelines on MoltenVK.
    /// </summary>
    private static bool NamesTheOutputBank(byte[] module)
    {
        const int OutputBank = 3; // the private variables are the banks: pa, sa, r, o, the internal ones
        var banks = new List<uint>();
        ReadOnlySpan<uint> words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(module);
        for (int at = 5; at < words.Length; at += (int)(words[at] >> 16))
        {
            switch ((SpirvOp)(words[at] & 0xFFFF))
            {
                case SpirvOp.Variable when words[at + 3] == (uint)SpirvStorage.Private:
                    banks.Add(words[at + 2]);
                    break;
                case SpirvOp.AccessChain when words[at + 3] == banks[OutputBank]:
                    return true;
            }
        }

        return false;
    }

    [Fact]
    public void ThePixelComparisonLeavesOutTheProgramsThatReadUnwrittenOutputs()
    {
        Assert.Contains(s_basePrograms, program => !program.Defined);
        foreach (FrozenProgram program in s_basePrograms)
        {
            Assert.True(program.Defined != NamesTheOutputBank(BaseShader(program).Spirv!), $"{program.Name}: {(program.Defined ? "compared, but it names" : "left out, but it does not name")} the output bank");
        }

        // the programs the macOS run saw drawing other pixels read o[] (CI 50212789350, 50214124549)
        foreach (ulong code in new ulong[] { 0x28722AF650499056, 0x20934E5A50346883, 0x3010024A70389803, 0x0841BF1640323F65 })
        {
            Assert.DoesNotContain(s_basePrograms, program => program.Defined && program.Code[0] == code);
        }
    }

    private const string BaseScene = "one instruction", UniformCase = "uniform words";

    /// <summary>The programs whose frozen modules are the family "base".</summary>
    internal static FrozenShaders.Case[] BaseCases =>
    [
        .. s_basePrograms.Where(program => program.Defined).Select(program => new FrozenShaders.Case(BaseScene, program.Name, FragmentGxp(program.Code[0]))),
        new(BaseScene, UniformCase, UniformFragmentGxp()),
        new(BaseScene, FrozenShaders.VertexCase, RendererTextureTests.VertexGxp()),
    ];

    [SoftwareVulkanFact]
    [Trait("ShaderReference", "base")]
    public void TheSingleInstructionsDrawThePixelsOfTheFrozenModules()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        FrozenShaders.Case[] programs = [.. BaseCases.Where(one => one.Name != FrozenShaders.VertexCase)];
        FrozenShaders.Scene scene = FrozenShaders.Load("base").SceneOf(BaseScene, BaseCases, s_options, FrozenShaders.RecordsNow ? FrozenShaders.Compile : null);
        (List<byte[]> frozen, List<byte[]> spirv) = RenderBoth([.. programs.Select(one => Drawing.Of(one.Gxp))], scene);
        Assert.Empty(scene.Problems());
        Assert.Equal(UniformCase, programs[^1].Name);
        Assert.True(frozen[^1].Distinct().Count() > 2, "the uniform program draws one colour: its uniforms were not read");
        string[] different = [.. programs.Where((_, i) => !frozen[i].SequenceEqual(spirv[i])).Select(one => one.Name)];
        Assert.True(different.Length == 0, $"{different.Length} of {programs.Length} programs draw other pixels: {string.Join(", ", different)}");
        int pictures = frozen.Select(image => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(image))).Distinct().Count();
        Assert.True(pictures > (programs.Length - 1) / 4, $"only {pictures} different pictures in {programs.Length} programs");
        scene.Keep();
    }

    /// <summary>The comparison sees a module in the place of another in these families too (<see cref="TheModuleOfAnotherCaseDrawsOtherPixels"/>).</summary>
    [SoftwareVulkanTheory]
    [InlineData("base", BaseScene)]
    [InlineData("alu", AluScene)]
    public void TheModuleOfAnotherInstructionDrawsOtherPixels(string family, string sceneName)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        string[] names = family == "base" ? [s_basePrograms[0].Name, s_basePrograms.Last(program => program.Defined).Name, UniformCase] : ["VBW 2 #1", "VBW 4 #1", "I32MAD #1"];
        FrozenShaders.Case[] all = family == "base" ? BaseCases : AluCases;
        FrozenShaders.Case[] programs = [.. names.Select(name => all.Single(one => one.Scene == sceneName && one.Name == name))];
        var swapped = FrozenShaders.Load(family);
        swapped.Swap(sceneName, names[0], names[2]);
        FrozenShaders.Case[] cases = [.. programs, new(sceneName, FrozenShaders.VertexCase, RendererTextureTests.VertexGxp())];
        FrozenShaders.Scene scene = swapped.SceneOf(sceneName, cases, s_options, compile: null);
        (List<byte[]> frozen, List<byte[]> spirv) = RenderBoth([.. programs.Select(one => Drawing.Of(one.Gxp))], scene);
        Assert.DoesNotContain(scene.Problems(), problem => !problem.StartsWith("left over", StringComparison.Ordinal)); // the cases not drawn here
        Assert.Equal([names[0], names[2]], names.Where((_, i) => !frozen[i].SequenceEqual(spirv[i])));
    }

    /// <summary>One scene: a triangle over the whole surface whose position is also its texture coordinate 0.</summary>
    /// <param name="InVertex">the program is the vertex program; the fragment program shows the texture at its coordinate</param>
    private sealed record Drawing(byte[] Gxp, TexBase Format, bool Cube, float Z, float[] Ws, bool InVertex)
    {
        public static Drawing Of(byte[] gxp, float firstW = 1) => new(gxp, TexBase.U8U8U8U8, Cube: false, 0.5f, [firstW, 1, 1], InVertex: false);
    }

    /// <summary>The renderer took at least <paramref name="shaders"/> shaders from the translator's own SPIR-V (the scenes
    /// have others: the workload's own programs), and these have no module.</summary>
    private static void AssertDirect(string report, int shaders, string refused = "0 not translated")
    {
        Match path = Regex.Match(report, @"shader path: direct \((\d+) direct, (\d+ not translated[^)]*)\)");
        Assert.True(path.Success && int.Parse(path.Groups[1].Value, CultureInfo.InvariantCulture) >= shaders && path.Groups[2].Value == refused, path.Success ? path.Value : report);
    }

    /// <summary>Draws and presents one frame of <see cref="Render(byte[][], out string, string, float, DrawFrame?)"/>.</summary>
    private delegate void DrawFrame(HleHarness harness, RendererTextureTests.Workload workload, Gxm gxm, uint[] programs, int index, uint triangle, uint texture);

    /// <summary>Draws every scene of <paramref name="drawings"/>, one frame each.</summary>
    /// <param name="adjust">changes the generator options of the device</param>
    /// <param name="reference">the frozen modules to draw with instead of the renderer's own</param>
    private List<byte[]> Render(Drawing[] drawings, out string report, string gpuQuirks = "",
        Func<ShaderGenerator.DeviceOptions, ShaderGenerator.DeviceOptions>? adjust = null, FrozenShaders.Scene? reference = null) =>
        RenderFrames(out report, gpuQuirks, drawings.Length, (harness, workload, gxm) =>
        {
            uint passThrough = workload.Vp;
            var textures = new Dictionary<(TexBase, bool), uint>();
            foreach (Drawing drawing in drawings)
            {
                if (!textures.TryGetValue((drawing.Format, drawing.Cube), out uint texture))
                {
                    texture = Texture(harness, gxm, drawing.Format, drawing.Cube);
                    textures.Add((drawing.Format, drawing.Cube), texture);
                }

                Assert.Equal(0, HleHarness.Call(gxm, "sceGxmSetVertexTexture", workload.Ctx, 3u, texture));
                workload.Vp = drawing.InVertex ? workload.CreateVertexProgram(drawing.Gxp) : passThrough;
                uint fragment = drawing.InVertex ? workload.Fp : workload.CreateFragmentProgram(drawing.Gxp, 0);
                RendererNearPlaneTests.Scene(harness, workload, gxm, (fragment, RendererNearPlaneTests.Triangle(harness, drawing.Z, drawing.Ws), texture));
            }
        }, adjust, reference: reference);

    /// <summary>Draws every scene with the frozen modules and with the translator's own, both with the generator options of
    /// the modules and neither with a GLSL compiler (but for a recording).</summary>
    private (List<byte[]> Frozen, List<byte[]> Direct) RenderBoth(Drawing[] drawings, FrozenShaders.Scene scene, string gpuQuirks = "")
    {
        List<byte[]> frozen = Render(drawings, out string frozenReport, gpuQuirks, scene.Pin, scene);
        List<byte[]> spirv = Render(drawings, out string report, gpuQuirks, scene.Pin);
        int shaders = drawings.Select(drawing => drawing.Gxp).Distinct().Count() + 1; // the programs and their vertex program
        AssertDirect(frozenReport, shaders);
        AssertDirect(report, shaders);
        return (frozen, spirv);
    }

    /// <summary>The same for fragment programs created before the first frame. The shaders of both sides are counted exactly:
    /// the programs, their vertex program and the four of the workload (texture reads).</summary>
    private (List<byte[]> Frozen, List<byte[]> Direct) RenderProgramsBoth(byte[][] programs, FrozenShaders.Scene scene, DrawFrame? draw = null)
    {
        List<byte[]> frozen = Render(programs, out string frozenReport, draw: draw, adjust: scene.Pin, reference: scene);
        List<byte[]> spirv = Render(programs, out string report, draw: draw, adjust: scene.Pin);
        AssertShaderPath($"direct ({programs.Length + 5} direct, 0 not translated)", frozenReport);
        AssertShaderPath($"direct ({programs.Length + 5} direct, 0 not translated)", report);
        return (frozen, spirv);
    }

    /// <summary>Draws one frame for each of the fragment <paramref name="programs"/>.</summary>
    /// <param name="draw">the frame of each program (null: a triangle with it)</param>
    /// <param name="adjust">changes the generator options of the device</param>
    /// <param name="reference">the frozen modules to draw with instead of the renderer's own</param>
    private List<byte[]> Render(byte[][] programs, out string report, string gpuQuirks = "", float firstW = 1, DrawFrame? draw = null,
        Func<ShaderGenerator.DeviceOptions, ShaderGenerator.DeviceOptions>? adjust = null, ManualResetEventSlim? workersHeld = null, FrozenShaders.Scene? reference = null) =>
        RenderFrames(out report, gpuQuirks, programs.Length, (harness, workload, gxm) =>
        {
            uint texture = workload.Textures[workload.TextureFormats.IndexOf(TexBase.U8U8U8U8)];
            uint triangle = RendererNearPlaneTests.Triangle(harness, 0.5f, [firstW, 1, 1]);
            uint[] created = [.. programs.Select(program => workload.CreateFragmentProgram(program, 0))];
            for (int i = 0; i < created.Length; i++)
            {
                if (draw != null)
                {
                    draw(harness, workload, gxm, created, i, triangle, texture);
                }
                else
                {
                    RendererNearPlaneTests.Scene(harness, workload, gxm, (created[i], triangle, texture));
                }
            }
        }, adjust, workersHeld, reference: reference);

    /// <summary>The pixels of the <paramref name="frames"/> frames that <paramref name="drawAll"/> presents, the fragment
    /// uniform buffer holding four factors.</summary>
    /// <param name="adjust">changes the generator options of the device</param>
    /// <param name="workersHeld">holds the shader workers until the frames are drawn (a slow machine)</param>
    /// <param name="gpuProfile">the device profile (null: the software GPU as it is)</param>
    /// <param name="resScale">the internal resolution (0: native)</param>
    /// <param name="reference">the frozen modules to draw with instead of the renderer's own</param>
    private List<byte[]> RenderFrames(out string report, string gpuQuirks, int frames, Action<HleHarness, RendererTextureTests.Workload, Gxm> drawAll,
        Func<ShaderGenerator.DeviceOptions, ShaderGenerator.DeviceOptions>? adjust = null, ManualResetEventSlim? workersHeld = null, string? gpuProfile = null,
        float resScale = 0, FrozenShaders.Scene? reference = null)
    {
        string folder = Path.Combine(Path.GetTempPath(), "vitasharp-spirvdirect-" + Guid.NewGuid().ToString("N"));
        try
        {
            VulkanRenderer renderer = new(new VulkanRendererOptions
            {
                VSync = false,
                AsyncShaders = false,
                AsyncPipelines = false,
                GpuQuirks = gpuQuirks,
                GpuProfile = gpuProfile,
                ResScale = resScale,
                DumpFramesDir = folder,
                DumpEvery = 1,
                AdjustGeneratorOptions = adjust,
                ReferenceSpirv = reference == null ? null : reference.Spirv,
            });
            if (workersHeld != null)
            {
                typeof(VulkanRenderer).GetProperty("TestWorkerGate", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(renderer, workersHeld);
            }

            using (HleHarness harness = new(fx, "spirvdirect"))
            {
                try
                {
                    harness.Emu.Gpu.Backend = renderer;
                    RendererTextureTests.Workload workload = new(harness);
                    Gxm gxm = harness.Module<Gxm>();
                    uint uniforms = harness.Alloc(16);
                    float[] factors = [0.25f, 0.5f, 1.5f, 1f];
                    for (uint i = 0; i < factors.Length; i++)
                    {
                        GuestMemory.Write(uniforms + i * 4, factors[i]);
                    }

                    Assert.Equal(0, HleHarness.Call(gxm, "sceGxmSetFragmentUniformBuffer", workload.Ctx, (uint)UniformBuffer, uniforms));
                    drawAll(harness, workload, gxm);
                    harness.Emu.Gpu.WaitIdle();
                    workersHeld?.Set();
                    // the shaders queued when the workload created its programs are counted once a worker translated them;
                    // on a busy machine some were still queued here (CI: "N+1" to "N+4 direct")
                    Assert.True(renderer.WaitForBackgroundCompiles(CancellationToken.None));
                    report = renderer.DescribeForDiagnostics();
                    workload.Terminate();
                }
                finally
                {
                    workersHeld?.Set(); // Dispose waits for the workers: a failed frame must not hang the run
                    harness.Emu.Gpu.WaitIdle();
                    harness.Emu.Gpu.Backend = null;
                    renderer.Dispose();
                }
            }

            string[] files = [.. Directory.GetFiles(folder, "frame_*.png").Order()];
            Assert.Equal(frames, files.Length);
            return [.. files.Select(RendererNearPlaneTests.Pixels)];
        }
        finally
        {
            TempFolder.DeleteQuietly(folder);
        }
    }

    /// <summary>spirv-val (SPIRV-Tools, in the Vulkan SDK) from VULKAN_SDK or PATH, or null: the modules are then only
    /// checked by the driver.</summary>
    /// <summary>Without spirv-val the module checks say nothing: the CI's Linux and macOS jobs install it.</summary>
    [Fact]
    public void TheCiHasAValidator()
    {
        if (FFmpegRequirement.IsCi(Environment.GetEnvironmentVariable("CI")) && !OperatingSystem.IsWindows())
        {
            Assert.True(Validator() != null, "spirv-val not found (Linux: apt install spirv-tools; macOS: brew install spirv-tools)");
        }
    }

    private static string? Validator()
    {
        string name = OperatingSystem.IsWindows() ? "spirv-val.exe" : "spirv-val";
        string sdk = Environment.GetEnvironmentVariable("VULKAN_SDK") ?? "";
        string path = Environment.GetEnvironmentVariable("PATH") ?? "";
        return path.Split(Path.PathSeparator).Prepend(Path.Combine(sdk, "bin")).Where(folder => folder.Length > 0).Select(folder => Path.Combine(folder, name)).FirstOrDefault(File.Exists);
    }

    private static string Validate(string validator, byte[] module)
    {
        string file = Path.Combine(Path.GetTempPath(), "vitasharp-spirv-" + Guid.NewGuid().ToString("N") + ".spv");
        File.WriteAllBytes(file, module);
        try
        {
            using Process process = Process.Start(new ProcessStartInfo(validator, ["--target-env", "vulkan1.0", file]) { RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true })!;
            string error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            return process.ExitCode == 0 ? "" : $"exit {process.ExitCode} {error}";
        }
        finally
        {
            File.Delete(file);
        }
    }
}
