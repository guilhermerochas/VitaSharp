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
/// The SPIR-V the translator writes itself (<see cref="SpirvEmitter"/>) draws the same pixels as the GLSL of the same
/// program through shaderc. The programs are single random instructions over the interpolated texture coordinate, taken
/// until every operation the emitter covers is in one that writes the colour output.
/// </summary>
[Collection("guest")]
public sealed partial class SpirvDirectParityTests(GuestMemoryFixture fx)
{
    /// <summary>GLSL of the operations that have to be drawn.</summary>
    private static readonly string[] s_operations =
    [
        "fma(", "dot(", "(1.0 / ", "inversesqrt(", "log2(", "exp2(", "fract(", "floor(", "min(", "max(", "dFdx(", "dFdy(", "abs(", "(-",
        " + ", " - ", " * ", "packHalf2x16(", "unpackHalf2x16(", "bitfieldExtract(", "bitfieldInsert(", "round(clamp(",
    ];

    private static readonly UsseOp[] s_instructions =
        [UsseOp.VMAD2, UsseOp.V32NMAD, UsseOp.V16NMAD, UsseOp.VMAD, UsseOp.VDP, UsseOp.VDUAL, UsseOp.VCOMP, UsseOp.VMOV, UsseOp.VPCK];

    /// <summary>V32NMAD, the fraction of pa0-pa3: one operand twice, which random words do not give.</summary>
    private static readonly ulong s_fraction = UsseEncoding.Encode("00001pppsrrydcbawwwwneeeemmoiittkkllffffffzzzzzzzggghhhhhhjjjjjj",
        ('s', 1), ('r', 1), ('c', 1), ('i', 1), ('z', 8) /* XYZW */, ('w', 4) /* XYZW */, ('e', 15), ('t', 2), ('k', 2), ('l', 2), ('g', 2));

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

    private static List<(ulong Code, GeneratedShader Shader)> CoveredPrograms(out HashSet<string> seen)
    {
        var programs = new List<(ulong, GeneratedShader)>();
        seen = new HashSet<string>(StringComparer.Ordinal);
        var random = new Random(20261217);
        for (int n = 0; n < 60_000; n++)
        {
            // opcodes 0 to 8, no predicate
            ulong code = n == 0 ? s_fraction : ((ulong)random.Next(0, 9) << 59) | (uint)random.Next() | ((ulong)(uint)random.Next(1 << 24) << 32);
            UsseOp op = UsseDecoder.Decode(code).Op;
            if (!s_instructions.Contains(op))
            {
                continue;
            }

            GeneratedShader shader;
            try
            {
                shader = ShaderGenerator.Generate(new GxpProgram(FragmentGxp(code), 0x81000000), new ShaderHints([], [], 0, false, 0), s_options, spirvDirect: true);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                continue;
            }

            string body = shader.Glsl[(shader.Glsl.IndexOf("// 0: ", StringComparison.Ordinal) + 1)..];
            if (shader.Spirv == null || !body.Contains("pa[0].", StringComparison.Ordinal) || !body.Split('\n').Any(line => line.TrimStart().StartsWith("pa[0].", StringComparison.Ordinal)))
            {
                continue;
            }

            bool adds = seen.Add(op.ToString());
            foreach (string operation in s_operations)
            {
                if (body.Contains(operation, StringComparison.Ordinal))
                {
                    adds |= seen.Add(operation);
                    adds |= seen.Add($"{op} {operation}");
                }
            }

            if (adds)
            {
                programs.Add((code, shader));
            }
        }

        return programs;
    }

    [Fact]
    public void EveryCoveredOperationIsWrittenAsValidSpirv()
    {
        List<(ulong Code, GeneratedShader Shader)> programs = CoveredPrograms(out HashSet<string> seen);
        string[] missing = [.. s_instructions.Select(op => op.ToString()).Concat(s_operations).Where(needed => !seen.Contains(needed))];
        Assert.True(missing.Length == 0, "not in any program: " + string.Join(", ", missing));
        GeneratedShader vertex = ShaderGenerator.Generate(new GxpProgram(RendererTextureTests.VertexGxp(), 0x81000000), new ShaderHints([], [(0, 4, 9)], 0, false, 0), s_options, spirvDirect: true);
        Assert.True(vertex.Spirv != null, vertex.GlslReason);
        string? validator = Validator();
        foreach ((ulong code, GeneratedShader shader) in programs.Append((0ul, vertex)))
        {
            byte[] module = shader.Spirv!;
            Assert.Equal(0x07230203u, BinaryPrimitives.ReadUInt32LittleEndian(module));
            if (validator != null)
            {
                string error = Validate(validator, module);
                Assert.True(error.Length == 0, $"{code:X16}: {error}\n{shader.Glsl}");
            }
        }
    }

    /// <summary>Uniform words read with and without the check of the buffer's length.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UniformWordsAreWrittenAsValidSpirv(bool uncheckedLoads)
    {
        GxpProgram program = new(UniformFragmentGxp(), 0x81000000);
        GeneratedShader shader = ShaderGenerator.Generate(program, new ShaderHints([], [], 0, false, 0), s_options with { UncheckedUniformLoads = uncheckedLoads }, spirvDirect: true);
        Assert.Contains(uncheckedLoads ? "sa[0].x = uintBitsToFloat(ub[0]);" : "sa[0].x = fetchMemory(0);", shader.Glsl);
        Assert.True(shader.Spirv != null, shader.GlslReason);
        if (Validator() is { } validator)
        {
            Assert.Equal("", Validate(validator, shader.Spirv!));
        }
    }

    /// <summary>What is not covered keeps the GLSL and says why; without the option there is neither.</summary>
    [Fact]
    public void AnythingElseStaysGlslWithItsReason()
    {
        // three coordinates into a 2D texture: GLSL has no such read
        GxpProgram sampling = new(TextureReadPrograms.Fragment([TextureReadPrograms.Smp(dimensions: 3)], halves: false), 0x81000000);
        ShaderHints hints = TextureReadPrograms.Hints((uint)TexBase.U8U8U8U8);
        GeneratedShader direct = ShaderGenerator.Generate(sampling, hints, s_options, spirvDirect: true);
        Assert.Null(direct.Spirv);
        Assert.Equal("instruction SMP", direct.GlslReason);
        GeneratedShader plain = ShaderGenerator.Generate(sampling, hints, s_options);
        Assert.Null(plain.GlslReason);
        Assert.Equal(plain.Glsl, direct.Glsl);
        Assert.NotEqual(VulkanRenderer.CompilerKey(0, false), VulkanRenderer.CompilerKey(0, true));
    }

    /// <summary>
    /// The programs whose pixels are defined: a fragment program's output registers start uncleared (they may hold the
    /// word an earlier program left in the tile, ShaderGenerator), so a program that reads one it never wrote draws
    /// whatever the driver leaves in an uninitialised variable, which differs between two pipelines on MoltenVK.
    /// </summary>
    private static List<(ulong Code, GeneratedShader Shader)> DefinedPrograms(List<(ulong Code, GeneratedShader Shader)> programs)
    {
        return programs.FindAll(program => !ReadsTheOutputBank(program.Shader));
    }

    private static bool ReadsTheOutputBank(GeneratedShader shader)
    {
        string body = shader.Glsl[(shader.Glsl.IndexOf("// 0: ", StringComparison.Ordinal) + 1)..];
        return s_outputBankRead.IsMatch(body);
    }

    private static readonly Regex s_outputBankRead = new(@"(?<![A-Za-z0-9_])o\[", RegexOptions.CultureInvariant);

    [Fact]
    public void ThePixelComparisonLeavesOutTheProgramsThatReadUnwrittenOutputs()
    {
        List<(ulong Code, GeneratedShader Shader)> programs = CoveredPrograms(out _);
        List<(ulong Code, GeneratedShader Shader)> defined = DefinedPrograms(programs);
        int reading = programs.Count(program => ReadsTheOutputBank(program.Shader));
        Assert.True(reading > 0, "no covered program reads the output bank: the case is gone");
        Assert.Equal(programs.Count - reading, defined.Count);
        Assert.DoesNotContain(defined, program => ReadsTheOutputBank(program.Shader));
        // the programs the macOS run saw drawing other pixels read o[] (CI 50212789350, 50214124549)
        foreach (ulong code in new ulong[] { 0x28722AF650499056, 0x20934E5A50346883, 0x3010024A70389803, 0x0841BF1640323F65 })
        {
            (ulong Code, GeneratedShader Shader) program = programs.Find(candidate => candidate.Code == code);
            if (program.Shader != null)
            {
                Assert.True(ReadsTheOutputBank(program.Shader), $"{code:X16} does not read the output bank");
                Assert.DoesNotContain(defined, candidate => candidate.Code == code);
            }
        }
    }

    [SoftwareVulkanFact]
    public void TheDirectModulesDrawThePixelsOfTheGlsl()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        ulong[] codes = [.. DefinedPrograms(CoveredPrograms(out _)).Select(program => program.Code)];
        Assert.NotEmpty(codes);
        Drawing[] drawings = [.. codes.Select(code => Drawing.Of(FragmentGxp(code))), Drawing.Of(UniformFragmentGxp())];
        List<byte[]> glsl = Render(drawings, direct: false, out string glslReport), spirv = Render(drawings, direct: true, out string directReport);
        Assert.Contains("shader path: glsl;", glslReport);
        AssertDirect(directReport, drawings.Length + 1); // the programs and their vertex program
        string[] different = [.. codes.Where((_, i) => !glsl[i].SequenceEqual(spirv[i])).Select(code => $"{UsseDecoder.Decode(code).Op} {code:X16}")];
        Assert.True(glsl[^1].SequenceEqual(spirv[^1]), "the uniform program draws other pixels");
        Assert.True(glsl[^1].Distinct().Count() > 2, "the uniform program draws one colour: its uniforms were not read");
        Assert.True(different.Length == 0, $"{different.Length} of {codes.Length} programs draw other pixels: {string.Join(", ", different)}");
        int pictures = glsl.Select(image => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(image))).Distinct().Count();
        Assert.True(pictures > codes.Length / 4, $"only {pictures} different pictures in {codes.Length} programs");
    }

    /// <summary>One scene: a triangle over the whole surface whose position is also its texture coordinate 0.</summary>
    /// <param name="InVertex">the program is the vertex program; the fragment program shows the texture at its coordinate</param>
    private sealed record Drawing(byte[] Gxp, TexBase Format, bool Cube, float Z, float[] Ws, bool InVertex)
    {
        public static Drawing Of(byte[] gxp, float firstW = 1) => new(gxp, TexBase.U8U8U8U8, Cube: false, 0.5f, [firstW, 1, 1], InVertex: false);
    }

    /// <summary>The renderer took at least <paramref name="shaders"/> shaders from the translator's own SPIR-V (the scenes
    /// have others: the workload's own programs), and these needed GLSL.</summary>
    private static void AssertDirect(string report, int shaders, string byGlsl = "0 by GLSL")
    {
        Match path = Regex.Match(report, @"shader path: direct \((\d+) direct, (\d+ by GLSL[^)]*)\)");
        Assert.True(path.Success && int.Parse(path.Groups[1].Value, CultureInfo.InvariantCulture) >= shaders && path.Groups[2].Value == byGlsl, path.Success ? path.Value : report);
    }

    /// <summary>Draws and presents one frame of <see cref="Render(byte[][], bool, out string, string, float, DrawFrame?)"/>.</summary>
    private delegate void DrawFrame(HleHarness harness, RendererTextureTests.Workload workload, Gxm gxm, uint[] programs, int index, uint triangle, uint texture);

    /// <summary>Draws every scene of <paramref name="drawings"/>, one frame each.</summary>
    /// <param name="adjust">changes the generator options of the device</param>
    /// <param name="reference">the frozen modules to draw with instead of the renderer's own</param>
    private List<byte[]> Render(Drawing[] drawings, bool direct, out string report, string gpuQuirks = "",
        Func<ShaderGenerator.DeviceOptions, ShaderGenerator.DeviceOptions>? adjust = null, FrozenShaders.Scene? reference = null) =>
        RenderFrames(direct, out report, gpuQuirks, drawings.Length, (harness, workload, gxm) =>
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
        List<byte[]> frozen = Render(drawings, direct: true, out string frozenReport, gpuQuirks, scene.Pin, scene);
        List<byte[]> spirv = Render(drawings, direct: true, out string report, gpuQuirks, scene.Pin);
        int shaders = drawings.Select(drawing => drawing.Gxp).Distinct().Count() + 1; // the programs and their vertex program
        AssertDirect(frozenReport, shaders);
        AssertDirect(report, shaders);
        return (frozen, spirv);
    }

    /// <summary>Draws one frame for each of the fragment <paramref name="programs"/>.</summary>
    /// <param name="draw">the frame of each program (null: a triangle with it)</param>
    /// <param name="adjust">changes the generator options of the device</param>
    private List<byte[]> Render(byte[][] programs, bool direct, out string report, string gpuQuirks = "", float firstW = 1, DrawFrame? draw = null,
        Func<ShaderGenerator.DeviceOptions, ShaderGenerator.DeviceOptions>? adjust = null, ManualResetEventSlim? workersHeld = null) =>
        RenderFrames(direct, out report, gpuQuirks, programs.Length, (harness, workload, gxm) =>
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
        }, adjust, workersHeld);

    /// <summary>The pixels of the <paramref name="frames"/> frames that <paramref name="drawAll"/> presents, the fragment
    /// uniform buffer holding four factors.</summary>
    /// <param name="adjust">changes the generator options of the device</param>
    /// <param name="workersHeld">holds the shader workers until the frames are drawn (a slow machine)</param>
    /// <param name="gpuProfile">the device profile (null: the software GPU as it is)</param>
    /// <param name="resScale">the internal resolution (0: native)</param>
    /// <param name="reference">the frozen modules to draw with instead of the renderer's own</param>
    private List<byte[]> RenderFrames(bool direct, out string report, string gpuQuirks, int frames, Action<HleHarness, RendererTextureTests.Workload, Gxm> drawAll,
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
                SpirvDirect = direct,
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
