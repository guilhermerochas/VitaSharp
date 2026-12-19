using System.Buffers.Binary;
using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using VitaSharp.Core.Gpu;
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

    /// <summary>SMP whose texture state is in r4-r7, copied there from sa0-sa3 (Silent Hill: Book of Memories' blur passes).</summary>
    private static ulong FromCopy(ulong smp) => (smp & ~(3ul << 30)) | 2ul << 7;

    /// <summary>r4-r7 = sa0-sa3 | 0, the texture's state.</summary>
    private static readonly ulong s_copyState = UsseEncoding.Encode("01ooopppsnrydecxaaaaittttthhbwkkffggjjjjjjjlllllllmmmmmmmqqqqqqq",
        ('o', 2), ('b', 1), ('s', 1), ('a', 3), ('f', 3), ('x', 1), ('g', 2), ('j', 4));

    /// <summary>A program without symbols that copies the texture's state before the read: a cube when every read has three
    /// coordinates; with a read of two beside it nothing says which texture it is, and it stays 2D with the warning.</summary>
    [Fact]
    public void AReadThroughACopyOfTheStateIsACubeReadWhenNothingSaysOtherwise()
    {
        ulong two = FromCopy(Smp(dest: 4)), three = FromCopy(Smp(dimensions: 3));
        (string Name, ulong[] Code, uint Dimensionality, string Warning)[] programs =
        [
            ("two coordinates", [s_copyState, two], 1, ""),
            ("three coordinates", [s_copyState, three], CubeDimensionality, ""),
            ("both", [s_copyState, two, three], 1, ThirdCoordinate),
        ];
        foreach ((string name, ulong[] code, uint dimensionality, string warning) in programs)
        {
            GeneratedShader shader = Translate(Fragment(code, halves: false));
            AssertValid(name, shader);
            Assert.Equal((name, dimensionality, warning), (name, Assert.Single(Dimensionalities(shader.Spirv!)), string.Join("; ", shader.Warnings)));
        }
    }

    /// <summary>The pictures: the third coordinate of a 2D texture changes nothing, a cube read without symbols is the named
    /// one's, over a cube and over a 2D texture, and a reserved read draws its zeros over the picture under it.</summary>
    [SoftwareVulkanFact]
    public void TheDrawsWithAnInvalidReadAppear()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        ulong two = Smp(), three = Smp(dimensions: 3);
        byte[] reservedRead = Read(Smp(dimensions: 4)), picture = Read(two);
        (byte[] Gxp, Source Source)[][] scenes =
        [
            [(ReadNamed2D(two), Source.Flat)],
            [(ReadNamed2D(three), Source.Flat)],
            [(Read(three, cube: true), Source.Cube)],
            [(Read(three), Source.Cube)],
            [(Read(three, cube: true), Source.Flat)],
            [(Read(three), Source.Flat)],
            [(picture, Source.Flat), (reservedRead, Source.Flat)],
            [(reservedRead, Source.Flat), (picture, Source.Flat)],
        ];
        List<byte[]> frames = [];
        List<string> warnings = LogCapture.Warnings(() =>
        {
            // the log has one line for each program: unused bytes make this one new in every try
            BinaryPrimitives.WriteUInt64LittleEndian(reservedRead.AsSpan(0x1F0), (ulong)Stopwatch.GetTimestamp());
            frames = Render(scenes).Frames;
        });

        Assert.True(frames[0].Distinct().Count() > 3, "the 2D texture draws no picture");
        Assert.True(frames[0].SequenceEqual(frames[1]), "the third coordinate changes the 2D read");
        Assert.True(frames[2].Distinct().Count() > 3, "the cube draws no picture");
        Assert.True(frames[2].SequenceEqual(frames[3]), "the cube without a name draws other pixels");
        Assert.True(frames[4].SequenceEqual(frames[5]), "a 2D texture in the cube without a name draws other pixels");
        Assert.True(frames[6].All(channel => channel == 0), "the picture is still there: the reserved read was not drawn, or is not zero");
        Assert.True(frames[7].SequenceEqual(frames[0]), "the draw after the reserved read changed");
        Assert.Contains(warnings, line => line.Contains(Reserved, StringComparison.Ordinal));
    }

    /// <summary>A cube with a colour on each face, read at (x, y, 0.5) of the screen by a program without symbols, directly and
    /// through a copy of the state: five faces are seen, each where the cube's axes put it.</summary>
    [SoftwareVulkanFact]
    public void TheFacesOfACubeWithoutANameAreWhereTheyShouldBe()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        ulong three = Smp(dimensions: 3);
        (List<byte[]> frames, List<DrawnShader> shaders) = Render(
        [
            [(Read(three), Source.Faces)],
            [(Read(three, cube: true), Source.Faces)],
            [(Fragment([s_copyState, FromCopy(three)], halves: false), Source.Faces)],
        ]);
        (string Face, int X, int Y, int Index)[] points = [("+X", 61, 32, 0), ("-X", 2, 32, 1), ("+Y", 32, 2, 2), ("-Y", 32, 61, 3), ("+Z", 32, 32, 4)];
        foreach ((string face, int x, int y, int index) in points)
        {
            uint colour = s_faceColours[index];
            int at = (y * (int)SceneSize + x) * 3;
            for (int frame = 0; frame < frames.Count; frame++)
            {
                byte[] image = frames[frame];
                Assert.Equal((frame, face, (byte)colour, (byte)(colour >> 8), (byte)(colour >> 16)), (frame, face, image[at], image[at + 1], image[at + 2]));
            }
        }

        Assert.True(frames[0].SequenceEqual(frames[1]) && frames[0].SequenceEqual(frames[2]), "the three programs draw different pixels");
        AssertBoundAsDeclared(shaders);
        Assert.Equal(3, shaders.Count(shader => shader.CubeBound));
    }

    /// <summary>A half-float target read as bytes with three coordinates by a program without symbols. Above native the shader
    /// fetches the byte from a 2D texture, the read that always was; at native it is a cube read. The renderer binds what the
    /// shader declares in both.</summary>
    [SoftwareVulkanFact]
    public void AReinterpretedTargetIsBoundAsTheShaderDeclaresIt()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        byte[][] readers = [Read(Smp()), Read(Smp(dimensions: 3)), Read(Smp(dimensions: 3), cube: true)];
        ulong[] hashes = [.. readers.Select(reader => new GxpProgram(reader, 0x81000000).Hash)];
        foreach (float scale in new[] { 0f, 2f }) // 0: native
        {
            (List<byte[]> frames, List<DrawnShader> shaders) = RenderFrames(readers.Length, scale, (harness, workload, gxm) => DrawReaders(harness, workload, gxm, readers));

            AssertBoundAsDeclared(shaders);
            bool[] cubes = [.. hashes.Select(hash => shaders.Single(shader => shader.Program == hash).CubeBound)];
            bool scaled = scale > 1;
            Assert.Equal((scale, false, !scaled, true), (scale, cubes[0], cubes[1], cubes[2]));
            Assert.True(frames[0].Distinct().Count() > 3, $"scale {scale}: the target was not read");
            Assert.True(frames[1].SequenceEqual(frames[scaled ? 0 : 2]), $"scale {scale}: the read without symbols draws other pixels");
        }
    }

    private void DrawReaders(HleHarness harness, RendererTextureTests.Workload workload, Gxm gxm, byte[][] readers)
    {
        const uint HalfSurface = 0x01000000;
        uint source = Texture(harness, gxm, Source.Flat);
        uint triangle = RendererNearPlaneTests.Triangle(harness, 0.5f, [1, 1, 1]);
        uint writer = workload.CreateFragmentProgram(RendererTextureTests.SamplingFragmentGxp(output: ParamType.F16), 0);
        // video memory: the renderer looks for targets read in another format only there
        uint target = fx.Memory.Alloc(SceneSize * SceneSize * 8, "reinterpreted target", MemoryRegion.Cdram);
        foreach (byte[] reader in readers)
        {
            BeginScene(harness, workload, gxm, HalfSurface, target);
            Draw(workload, gxm, writer, triangle, source);
            EndScene(workload, gxm);
            uint alias = harness.Alloc(16);
            Assert.Equal(0, Call(gxm, "sceGxmTextureInitLinear", alias, target, (uint)TexBase.U8U8U8U8, SceneSize * 2, SceneSize, 1u));
            DrawScene(harness, workload, gxm, [(workload.CreateFragmentProgram(reader, 0), alias)], triangle);
        }

        harness.Emu.Gpu.WaitIdle();
        fx.Memory.Free(target);
    }

    private const uint SceneSize = 64;

    /// <summary>The faces of <see cref="Source.Faces"/>, +X, -X, +Y, -Y, +Z and -Z, as A8B8G8R8.</summary>
    private static readonly uint[] s_faceColours = [0xFF0000FF, 0xFF00FF00, 0xFFFF0000, 0xFF00FFFF, 0xFFFF00FF, 0xFFFFFF00];

    private enum Source
    {
        /// <summary>A 2D texture of random texels.</summary>
        Flat,
        /// <summary>A cube of random texels.</summary>
        Cube,
        /// <summary>A cube with a colour on each face.</summary>
        Faces,
    }

    /// <summary>A fragment shader the renderer drew with.</summary>
    /// <param name="Dimensionalities">of the image types its module declares</param>
    /// <param name="CubeBound">unit 3 gets a cube view</param>
    private sealed record DrawnShader(ulong Program, uint[] Dimensionalities, bool CubeBound);

    /// <summary>A view of another type than the shader's image is undefined in Vulkan, and may draw the right pixels here.</summary>
    private static void AssertBoundAsDeclared(List<DrawnShader> shaders)
    {
        Assert.NotEmpty(shaders);
        Assert.All(shaders, shader => Assert.All(shader.Dimensionalities, dimensionality => Assert.Equal(shader.CubeBound, dimensionality == CubeDimensionality)));
    }

    private static List<DrawnShader> DrawnShaders(VulkanRenderer renderer)
    {
        object cache = typeof(VulkanRenderer).GetField("_fsCache", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(renderer)!;
        var shaders = new List<DrawnShader>();
        foreach (object entry in ((IDictionary)cache).Values)
        {
            object? Field(string name) => entry.GetType().GetField(name)!.GetValue(entry);
            if (Field("Gen") is GeneratedShader { Spirv: { } module })
            {
                shaders.Add(new DrawnShader((ulong)Field("ProgramHash")!, Dimensionalities(module), ((uint)Field("CubeSamplers")! >> 3 & 1) != 0));
            }
        }

        return shaders;
    }

    /// <summary>A frame for each scene, its draws one over the other.</summary>
    private (List<byte[]> Frames, List<DrawnShader> Shaders) Render((byte[] Gxp, Source Source)[][] scenes) =>
        RenderFrames(scenes.Length, 0, (harness, workload, gxm) =>
        {
            uint[] textures = [.. Enum.GetValues<Source>().Select(source => Texture(harness, gxm, source))];
            uint triangle = RendererNearPlaneTests.Triangle(harness, 0.5f, [1, 1, 1]);
            foreach ((byte[] Gxp, Source Source)[] scene in scenes)
            {
                DrawScene(harness, workload, gxm, [.. scene.Select(draw => (workload.CreateFragmentProgram(draw.Gxp, 0), textures[(int)draw.Source]))], triangle);
            }
        });

    private static void BeginScene(HleHarness harness, RendererTextureTests.Workload workload, Gxm gxm, uint format, uint data)
    {
        uint colour = harness.Alloc(0x40);
        Assert.Equal(0, Call(gxm, "sceGxmColorSurfaceInit", colour, format, 0u, 0u, 0u, SceneSize, SceneSize, SceneSize, data));
        Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, colour, 0u));
        Invoke(gxm, "sceGxmSetViewport", workload.Ctx, SceneSize / 2f, SceneSize / 2f, SceneSize / 2f, SceneSize / -2f, 0f, 1f);
        Invoke(gxm, "sceGxmSetFrontDepthFunc", workload.Ctx, 0x00E00000u); // ALWAYS
        Invoke(gxm, "sceGxmSetCullMode", workload.Ctx, 0u);
    }

    private static void EndScene(RendererTextureTests.Workload workload, Gxm gxm) => Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));

    private static void Draw(RendererTextureTests.Workload workload, Gxm gxm, uint fragment, uint vertices, uint texture)
    {
        Invoke(gxm, "sceGxmSetVertexProgram", workload.Ctx, workload.Vp);
        Invoke(gxm, "sceGxmSetFragmentProgram", workload.Ctx, fragment);
        Assert.Equal(0, Call(gxm, "sceGxmSetVertexStream", workload.Ctx, 0u, vertices));
        Assert.Equal(0, Call(gxm, "sceGxmSetFragmentTexture", workload.Ctx, 3u, texture));
        Assert.Equal(0, Call(gxm, "sceGxmDraw", workload.Ctx, 0u, 0u, workload.Idx, 3u));
    }

    /// <summary>Draws and presents one scene.</summary>
    private static void DrawScene(HleHarness harness, RendererTextureTests.Workload workload, Gxm gxm, (uint Fragment, uint Texture)[] draws, uint triangle)
    {
        uint data = harness.Alloc(SceneSize * SceneSize * sizeof(uint));
        BeginScene(harness, workload, gxm, 0, data);
        foreach ((uint fragment, uint texture) in draws)
        {
            Draw(workload, gxm, fragment, triangle, texture);
        }

        EndScene(workload, gxm);
        harness.Emu.Gpu.Submit(new PresentCommand { Frame = new DisplayFrame(data, (int)SceneSize, (int)SceneSize, (int)SceneSize, DisplayPixelFormat.A8B8G8R8) });
        Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
    }

    /// <summary>The frames <paramref name="drawAll"/> presents and the fragment shaders it drew with.</summary>
    /// <param name="resScale">the internal resolution (0: native)</param>
    private (List<byte[]> Frames, List<DrawnShader> Shaders) RenderFrames(int frames, float resScale, Action<HleHarness, RendererTextureTests.Workload, Gxm> drawAll)
    {
        string folder = Path.Combine(Path.GetTempPath(), "vitasharp-invalidread-" + Guid.NewGuid().ToString("N"));
        try
        {
            List<DrawnShader> shaders;
            VulkanRenderer renderer = new(new VulkanRendererOptions
            {
                VSync = false,
                AsyncShaders = false,
                AsyncPipelines = false,
                SpirvDirect = true,
                ResScale = resScale,
                DumpFramesDir = folder,
                DumpEvery = 1,
            });
            using (HleHarness harness = new(fx, "invalidread"))
            {
                try
                {
                    harness.Emu.Gpu.Backend = renderer;
                    RendererTextureTests.Workload workload = new(harness);
                    drawAll(harness, workload, harness.Module<Gxm>());
                    harness.Emu.Gpu.WaitIdle();
                    shaders = DrawnShaders(renderer);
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
            Assert.Equal(frames, files.Length);
            return ([.. files.Select(RendererNearPlaneTests.Pixels)], shaders);
        }
        finally
        {
            TempFolder.DeleteQuietly(folder);
        }
    }

    private static uint Texture(HleHarness harness, Gxm gxm, Source source)
    {
        // the faces of a 32x32 cube of one level are back to back, the ones of a 64x64 one need not be (TextureLayoutTests)
        uint size = source == Source.Faces ? 32u : 64u, faceBytes = size * size * 4, bytes = faceBytes * 6;
        uint texture = harness.Alloc(16), texels = harness.Alloc(bytes * 2);
        var random = new Random(7);
        for (uint offset = 0; offset < bytes; offset += 4)
        {
            GuestMemory.Write(texels + offset, source == Source.Faces ? s_faceColours[offset / faceBytes] : (uint)random.NextInt64(1L << 32));
        }

        Assert.Equal(0, Call(gxm, source == Source.Flat ? "sceGxmTextureInitLinear" : "sceGxmTextureInitCube", texture, texels, (uint)TexBase.U8U8U8U8, size, size, 1u));
        return texture;
    }
}
