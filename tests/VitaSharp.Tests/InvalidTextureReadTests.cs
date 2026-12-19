using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Renderer.Vulkan;
using static VitaSharp.Tests.HleHarness;
using static VitaSharp.Tests.TextureReadPrograms;

namespace VitaSharp.Tests;

/// <summary>
/// The translator that writes SPIR-V never refuses a program: what the instruction does not say (a reserved number of
/// coordinates) or the texture does not have (a third coordinate of a 2D one) is a warning and a valid module, and a cube
/// read of a program without symbols is a cube read. The draws of such programs were lost.
/// </summary>
[Collection("guest")]
public sealed class InvalidTextureReadTests(GuestMemoryFixture fx)
{
    private const string Reserved = "SMP: reserved number of coordinates (the read gives 0)";
    private const string ThirdCoordinate = "SMP: 2D texture read with 3 coordinates (the third is not used)";
    private const string VertexKill = "KILL in a vertex program (left out)";
    private const string KillPattern = "11111001--11000000000pp0000001101111----------------------------";
    private const uint CubeDimensionality = 3;

    private static readonly ShaderGenerator.DeviceOptions s_options =
        new(true, false, ShaderGenerator.FarPlaneClip.ClipDistance, true, true, false, false, false, false);

    private static readonly Dictionary<Bank, int> s_bankSizes = new()
    {
        [Bank.PrimAttr] = 8,
        [Bank.SecAttr] = 8,
        [Bank.Temp] = 8,
        [Bank.Output] = 16,
        [Bank.FpInternal] = 8,
    };

    private static GeneratedShader Translate(byte[] gxp, uint format = (uint)TexBase.U8U8U8U8) =>
        ShaderGenerator.Generate(new GxpProgram(gxp, 0x81000000), Hints(format), s_options, spirvDirect: true);

    private static byte[] Read(ulong smp, bool cube = false) => Fragment([smp], halves: false, cube);

    /// <summary>The sampler of unit 3 has a parameter that names it as a 2D one.</summary>
    private static byte[] ReadNamed2D(ulong smp)
    {
        byte[] gxp = Read(smp, cube: true);
        gxp[0xB7] = 0;
        return gxp;
    }

    private static byte[] VertexWith(ulong smp)
    {
        byte[] gxp = Vertex();
        BinaryPrimitives.WriteUInt64LittleEndian(gxp.AsSpan(0x100), smp);
        return gxp;
    }

    private static void AssertValid(string name, GeneratedShader shader)
    {
        Assert.True(shader.Spirv != null, $"{name}: no module ({shader.GlslReason})");
        Assert.Null(shader.GlslReason);
        AssertValid(name, shader.Spirv);
    }

    /// <summary>spirv-val, where there is one (the CI has it on Linux and macOS).</summary>
    private static void AssertValid(string name, byte[] module)
    {
        string tool = OperatingSystem.IsWindows() ? "spirv-val.exe" : "spirv-val";
        string sdk = Environment.GetEnvironmentVariable("VULKAN_SDK") ?? "";
        string path = Environment.GetEnvironmentVariable("PATH") ?? "";
        string? validator = path.Split(Path.PathSeparator).Prepend(Path.Combine(sdk, "bin")).Where(folder => folder.Length > 0)
            .Select(folder => Path.Combine(folder, tool)).FirstOrDefault(File.Exists);
        if (validator == null)
        {
            return;
        }

        string file = Path.Combine(Path.GetTempPath(), "vitasharp-invalidread-" + Guid.NewGuid().ToString("N") + ".spv");
        File.WriteAllBytes(file, module);
        try
        {
            var start = new ProcessStartInfo(validator, ["--target-env", "vulkan1.0", file])
            {
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using Process process = Process.Start(start)!;
            string error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, $"{name}: {error}");
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>The dimensionality of the module's image types (1: 2D, 3: cube).</summary>
    private static uint[] Dimensionalities(byte[] module)
    {
        var found = new List<uint>();
        ReadOnlySpan<uint> words = MemoryMarshal.Cast<byte, uint>(module)[5..];
        while (words.Length > 0)
        {
            if ((SpirvOp)(words[0] & 0xFFFF) == SpirvOp.TypeImage)
            {
                found.Add(words[3]);
            }

            words = words[(int)(words[0] >> 16)..];
        }

        return [.. found];
    }

    [Fact]
    public void AnInvalidReadIsAWarningAndAValidModule()
    {
        for (uint mode = 0; mode < 4; mode++)
        {
            foreach (bool cube in new[] { false, true })
            {
                GeneratedShader shader = Translate(Read(Smp(dimensions: 4, mode: mode, level: mode), cube));
                AssertValid($"reserved coordinates, mode {mode}, cube {cube}", shader);
                Assert.Equal(Reserved, string.Join("; ", shader.Warnings));
            }

            GeneratedShader third = Translate(ReadNamed2D(Smp(dimensions: 3, mode: mode, level: mode == 0 ? 3u : 0)));
            AssertValid($"three coordinates of a 2D texture, mode {mode}", third);
            Assert.Equal(ThirdCoordinate, string.Join("; ", third.Warnings));
        }

        GeneratedShader gradients = Translate(Read(Smp(level: 3), cube: true));
        AssertValid("cube with two coordinates and gradients", gradients);
        Assert.Equal("cube sampled with 2D coords", string.Join("; ", gradients.Warnings));
    }

    /// <summary>Every combination of the instruction's fields has a module; only the reserved number of coordinates and the
    /// reads of a reinterpreted 2D target with a third coordinate say something new.</summary>
    [Fact]
    public void NoTextureReadIsRefused()
    {
        int programs = 0, refused = 0, reserved = 0, third = 0;
        foreach ((GxpProgram program, ShaderHints hints) in All())
        {
            GeneratedShader shader = ShaderGenerator.Generate(program, hints, s_options, spirvDirect: true);
            programs++;
            refused += shader.Spirv == null ? 1 : 0;
            reserved += shader.Warnings.Contains(Reserved) ? 1 : 0;
            third += shader.Warnings.Contains(ThirdCoordinate) ? 1 : 0;
        }

        Assert.Equal((5975, 0, 1440, 108), (programs, refused, reserved, third));
    }

    /// <summary>Three coordinates and no symbols: a GXM texture is 2D or a cube, so the read is of a cube, and is written as
    /// the one of a program that names it.</summary>
    [Fact]
    public void ACubeReadOfAProgramWithoutSymbolsIsACubeRead()
    {
        for (uint mode = 0; mode < 4; mode++)
        {
            GeneratedShader stripped = Translate(Read(Smp(dimensions: 3, mode: mode)));
            AssertValid($"mode {mode}", stripped);
            Assert.Empty(stripped.Warnings);
            Assert.Equal(CubeDimensionality, Assert.Single(Dimensionalities(stripped.Spirv!)));
            Assert.Equal(Translate(Read(Smp(dimensions: 3, mode: mode), cube: true)).Spirv, stripped.Spirv);
        }
    }

    /// <summary>What was valid says nothing new, with the same sampler.</summary>
    [Fact]
    public void TheValidReadsStayAsTheyWere()
    {
        uint scaledTarget = (uint)TexBase.U8U8U8U8 | ShaderGenerator.RtReinterpretHint(2, 2);
        (string Name, GeneratedShader Shader, uint Dimensionality)[] reads =
        [
            ("2D", Translate(Read(Smp())), 1),
            ("2D with a name", Translate(ReadNamed2D(Smp())), 1),
            ("gradients", Translate(Read(Smp(level: 3))), 1),
            ("cube", Translate(Read(Smp(dimensions: 3), cube: true)), CubeDimensionality),
            ("reinterpreted target, three coordinates", Translate(Read(Smp(dimensions: 3)), scaledTarget), 1),
            ("by input", Translate(Fragment([], halves: false, input: 0xF000)), 1),
            ("vertex program", Translate(Vertex()), 1),
        ];
        foreach ((string name, GeneratedShader shader, uint dimensionality) in reads)
        {
            AssertValid(name, shader);
            Assert.True(shader.Warnings.Count == 0, $"{name}: {string.Join("; ", shader.Warnings)}");
            Assert.Equal((name, dimensionality), (name, Assert.Single(Dimensionalities(shader.Spirv!))));
        }
    }

    /// <summary>A vertex program has no derivatives: a bias is added to level 0, the level a query gives.</summary>
    [Fact]
    public void AVertexProgramReadsWithABiasAndAsksForTheLevel()
    {
        AssertValid("bias", Translate(VertexWith(Smp(level: 1, levelRegister: 2, dest: 4))));
        AssertValid("level query", Translate(VertexWith(Smp(mode: 2, dest: 4))));
        AssertValid("gather and weights", Translate(VertexWith(Smp(mode: 3, dest: 4))));
    }

    [Fact]
    public void AKillInAVertexProgramIsAWarning()
    {
        ulong kill = UsseEncoding.Encode(KillPattern, ('p', 0));
        GeneratedShader shader = ShaderGenerator.Generate(ShaderGlslSnapshotTests.CodeProgram([kill], fragment: false), new ShaderHints([], [], 0, false, 0), s_options, spirvDirect: true);
        AssertValid("vertex KILL", shader);
        Assert.Contains(VertexKill, shader.Warnings);
    }

    /// <summary>GLSL's implicit conversions (a scalar over a vector, int to float, a bool as a number) have operations, and a
    /// value or a target that names nothing is left out: the rest of the program is written.</summary>
    [Fact]
    public void TheEmitterWritesWhatHasNoOperation()
    {
        var emitter = new SpirvEmitter { Context = "test" };
        Val one = emitter.Constant("1.0", 'f', BitConverter.SingleToUInt32Bits(1f));
        Val integer = emitter.Constant("2", 'i', 2);
        Val colour = emitter.Output("out_color", 0);
        Val vector = emitter.Splat(one, 4);
        Val isLess = emitter.Apply(ShaderOp.Less, 'b', 1, one, one);
        emitter.Assign(colour, emitter.Apply(ShaderOp.Add, 'f', 4, vector, one));
        emitter.Assign(colour, emitter.Splat(emitter.Convert(isLess, 'f'), 4));
        emitter.Assign(emitter.Component(colour, 0), integer);
        emitter.Assign(colour, emitter.Compose([one, integer, one, one], 'f'));
        emitter.Assign(emitter.Predicate(9), isLess);
        emitter.If(emitter.Predicate(9));
        emitter.Assign(colour, vector);
        emitter.EndIf();

        byte[]? module = emitter.Build(vertex: false, s_bankSizes);

        Assert.True(module != null, emitter.Unsupported);
        AssertValid("emitter", module);
    }

    /// <summary>The F8 table (shaders.tsv) has the warning and no need of the GLSL compiler.</summary>
    [Fact]
    public void TheCaptureTableHasTheWarning()
    {
        ShaderCorpusEntry entry = ShaderCorpusTable.Evaluate("TEST00001", new GxpProgram(Read(Smp(dimensions: 4)), 0x81000000), null);
        Assert.Equal((ShaderVerdict.TranslatorWarning, Reserved, ""), (entry.Verdict, entry.Detail, entry.NeedsGlsl));
    }

    /// <summary>The pictures: the third coordinate of a 2D texture changes nothing, a cube read without symbols is the named
    /// one's, over a cube and over a 2D texture, and a reserved read gives black beside draws that stay.</summary>
    [SoftwareVulkanFact]
    public void TheDrawsWithAnInvalidReadAppear()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        ulong two = Smp(), three = Smp(dimensions: 3);
        byte[] reservedRead = Read(Smp(dimensions: 4));
        (byte[] Gxp, bool Cube)[] draws =
        [
            (ReadNamed2D(two), false),
            (ReadNamed2D(three), false),
            (Read(three, cube: true), true),
            (Read(three), true),
            (Read(three, cube: true), false),
            (Read(three), false),
            (reservedRead, false),
            (Read(two), false),
        ];
        List<byte[]> frames = [];
        List<string> warnings = LogCapture.Warnings(() =>
        {
            // the log has one line for each program: unused bytes make this one new in every try
            BinaryPrimitives.WriteUInt64LittleEndian(reservedRead.AsSpan(0x1F0), (ulong)Stopwatch.GetTimestamp());
            frames = Render(draws);
        });

        Assert.True(frames[0].Distinct().Count() > 3, "the 2D texture draws no picture");
        Assert.True(frames[0].SequenceEqual(frames[1]), "the third coordinate changes the 2D read");
        Assert.True(frames[2].Distinct().Count() > 3, "the cube draws no picture");
        Assert.True(frames[2].SequenceEqual(frames[3]), "the cube without a name draws other pixels");
        Assert.True(frames[4].SequenceEqual(frames[5]), "a 2D texture in the cube without a name draws other pixels");
        Assert.True(frames[6].All(channel => channel == 0), "the reserved read is not zero");
        Assert.True(frames[7].SequenceEqual(frames[0]), "the draw after the reserved read changed");
        Assert.Contains(warnings, line => line.Contains(Reserved, StringComparison.Ordinal));
    }

    /// <summary>A frame for each fragment program, over a cube or a 2D texture.</summary>
    private List<byte[]> Render((byte[] Gxp, bool Cube)[] draws)
    {
        string folder = Path.Combine(Path.GetTempPath(), "vitasharp-invalidread-" + Guid.NewGuid().ToString("N"));
        try
        {
            VulkanRenderer renderer = new(new VulkanRendererOptions
            {
                VSync = false,
                AsyncShaders = false,
                AsyncPipelines = false,
                SpirvDirect = true,
                DumpFramesDir = folder,
                DumpEvery = 1,
            });
            using (HleHarness harness = new(fx, "invalidread"))
            {
                try
                {
                    harness.Emu.Gpu.Backend = renderer;
                    RendererTextureTests.Workload workload = new(harness);
                    Gxm gxm = harness.Module<Gxm>();
                    uint flat = Texture(harness, gxm, cube: false), cube = Texture(harness, gxm, cube: true);
                    uint triangle = RendererNearPlaneTests.Triangle(harness, 0.5f, [1, 1, 1]);
                    foreach ((byte[] gxp, bool overCube) in draws)
                    {
                        uint program = workload.CreateFragmentProgram(gxp, 0);
                        RendererNearPlaneTests.Scene(harness, workload, gxm, (program, triangle, overCube ? cube : flat));
                    }

                    harness.Emu.Gpu.WaitIdle();
                    workload.Terminate();
                }
                finally
                {
                    harness.Emu.Gpu.WaitIdle();
                    harness.Emu.Gpu.Backend = null;
                    renderer.Dispose();
                }
            }

            string[] files = [.. Directory.GetFiles(folder, "frame_*.png").Order()];
            Assert.Equal(draws.Length, files.Length);
            return [.. files.Select(RendererNearPlaneTests.Pixels)];
        }
        finally
        {
            TempFolder.DeleteQuietly(folder);
        }
    }

    /// <summary>A 64x64 texture of random texels, or a cube of six.</summary>
    private static uint Texture(HleHarness harness, Gxm gxm, bool cube)
    {
        const uint Size = 64, Bytes = Size * Size * 4 * 6;
        uint texture = harness.Alloc(16), texels = harness.Alloc(Bytes);
        var random = new Random(7);
        for (uint offset = 0; offset < Bytes; offset += 4)
        {
            GuestMemory.Write(texels + offset, (uint)random.NextInt64(1L << 32));
        }

        Assert.Equal(0, Call(gxm, cube ? "sceGxmTextureInitCube" : "sceGxmTextureInitLinear", texture, texels, (uint)TexBase.U8U8U8U8, Size, Size, 1u));
        return texture;
    }
}
