using System.Security.Cryptography;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using static VitaSharp.Tests.HleHarness;
using static VitaSharp.Tests.TextureReadPrograms;

namespace VitaSharp.Tests;

/// <summary>
/// The programs only some devices have: clip planes and the far plane by varyings and stores of a cut fragment (no
/// shaderClipDistance: Mali), register words picked by a switch (Qualcomm's driver), a reinterpreted render target above
/// native scale, the read at the point coordinate, the interlock on a surface with gamma and the F8 position range. "The
/// pixels of the GLSL" are the ones of the modules glslang wrote for it (the family "profiles" of <see cref="FrozenShaders"/>).
/// </summary>
public sealed partial class SpirvDirectParityTests
{
    /// <summary>The generator options of each kind of device, forced whatever the GPU of the test.</summary>
    private static readonly (string Name, ShaderGenerator.DeviceOptions Options)[] s_deviceProfiles =
    [
        ("PC", s_options),
        ("Mali", new(true, false, ShaderGenerator.FarPlaneClip.Hardware, true, true, false, true, true, true)),
        ("Qualcomm", s_options with { LowerDynamicIndexing = true }),
        ("no clip distances, far plane discard", s_options with { FarPlane = ShaderGenerator.FarPlaneClip.Discard, VectorLoads = true }),
    ];

    private static readonly uint[] s_planeSets = [0x00, 0x01, 0x05, 0x08, 0x7F, 0xFF];

    private static readonly (int Scale, int Ratio)[] s_aliases = [(1, 2), (2, 2), (3, 2), (4, 4)];

    private static IEnumerable<(string Name, byte[] Gxp, ShaderHints Hints)> ProfileCases(ShaderGenerator.FarPlaneClip farPlane)
    {
        foreach (uint planes in s_planeSets)
        {
            uint clip = ShaderGenerator.FragmentClipPlanes(planes);
            uint[] fragmentClips = farPlane == ShaderGenerator.FarPlaneClip.ClipDistance ? [0] : [clip, clip | ShaderGenerator.FragmentClipFar];
            foreach (uint fragmentClip in fragmentClips)
            {
                ShaderHints vertex = new([], [(0, 4, 9)], 0, FragmentClip: fragmentClip);
                string clipped = $"planes {planes:X2}, clipped by the fragment {fragmentClip:X3}";
                yield return ($"vertex, {clipped}", RendererRasterStateTests.ClipPlaneVertexGxp(planes), vertex);
                yield return ($"position range, {clipped}", RendererRasterStateTests.ClipPlaneVertexGxp(planes), vertex with { PositionRange = true });
                foreach (string name in new[] { "stores of every size", "mapped store", "copied store" })
                {
                    yield return ($"{name}, {clipped}", s_memoryPrograms[name], s_noHints with { FragmentClip = fragmentClip });
                }

                yield return ($"texture, {clipped}", Read(Smp()), Hints((uint)TexBase.U8U8U8U8) with { FragmentClip = fragmentClip });
            }
        }

        foreach ((int scale, int ratio) in s_aliases)
        {
            ShaderHints alias = Hints((uint)TexBase.U8U8U8U8 | ShaderGenerator.RtReinterpretHint(scale, ratio));
            yield return ($"alias {scale}/{ratio}", Read(Smp()), alias);
            foreach (uint input in new uint[] { 0xF000, 0xF200, 0xF300, 0xF400 })
            {
                yield return ($"alias {scale}/{ratio}, input {input:X}", Fragment([], halves: false, input: input), alias);
            }
        }

        yield return ("texture at the point coordinate", Fragment([], halves: false, input: 0xF400), Hints((uint)TexBase.U8U8U8U8));
        foreach (bool samples in new[] { false, true })
        {
            ShaderHints gamma = new([0, 0, 0, 0x0C000000], [], 0, FetchInterlock: true, InterlockSrgb: true, InterlockSamples: samples);
            yield return ($"interlock with gamma, samples {samples}", RendererTextureTests.SamplingFragmentGxp(fragColor: true), gamma);
        }

        foreach (PixelAccessPrograms.PixelCase pixel in PixelAccessPrograms.Cases())
        {
            yield return (pixel.Name, pixel.Gxp, pixel.Hints);
        }

        foreach (TextureCase read in s_textureCases)
        {
            yield return (read.Name, read.Gxp, Hints((uint)read.Format));
        }

        foreach ((string name, byte[] gxp) in s_memoryPrograms)
        {
            yield return (name, gxp, s_noHints);
        }
    }

    /// <summary>No case of any device needs the GLSL compiler, spirv-val has nothing to say of the modules and the GLSL is
    /// the one without the direct path.</summary>
    [Fact]
    public void EveryDeviceProfileWritesEveryCaseAsSpirv()
    {
        string? validator = Validator();
        var refused = new List<string>();
        var validated = new HashSet<string>(StringComparer.Ordinal);
        foreach ((string profile, ShaderGenerator.DeviceOptions options) in s_deviceProfiles)
        {
            foreach ((string name, byte[] gxp, ShaderHints hints) in ProfileCases(options.FarPlane))
            {
                GeneratedShader shader = Direct(gxp, hints, options);
                Assert.Equal(ShaderGenerator.Generate(new GxpProgram(gxp, 0x81000000), hints, options).Glsl, shader.Glsl);
                if (shader.Spirv == null)
                {
                    refused.Add($"{profile}, {name}: {shader.GlslReason}");
                    continue;
                }

                if (validator != null && validated.Add(Convert.ToHexString(SHA256.HashData(shader.Spirv))))
                {
                    string error = Validate(validator, shader.Spirv);
                    Assert.True(error.Length == 0, $"{profile}, {name}: {error}\n{shader.Glsl}");
                }
            }
        }

        Assert.True(refused.Count == 0, $"{refused.Count} shaders need GLSL:\n{string.Join('\n', refused)}");
    }

    private const string ProfilesFamily = "profiles";
    private const string MaliClipScene = "clip planes, Mali", DiscardClipScene = "clip planes, far plane discard";
    private const string ScaledTargetScene = "scaled target read as bytes", PointScene = "texture at the point coordinate";
    private const string SwitchScene = "registers picked by a switch";

    /// <summary>A program that writes its own depth.</summary>
    private static byte[] OwnDepthGxp =>
        FlowGxp([s_colourIsCoordinate, UsseEncoding.Encode(DepthfPattern, ('a', 1)), Nmad(Multiply, PrimaryAttribute, 0, "0101", Temporary, Colour)]);

    /// <summary>The programs that read the scaled target, by how.</summary>
    private static readonly (string Name, byte[] Gxp)[] s_targetReaders =
    [
        ("instruction", Read(Smp())),
        ("input", Fragment([], halves: false, input: 0xF000)),
        ("input over w", Fragment([], halves: false, input: 0xF200)),
    ];

    private static readonly byte[] s_halvesGxp = RendererTextureTests.SamplingFragmentGxp(output: ParamType.F16);

    private static readonly byte[] s_pointFragmentGxp = Fragment([], halves: false, input: 0xF400);

    /// <summary>A vertex program whose point size is the x of its position.</summary>
    private static byte[] PointVertexGxp()
    {
        const uint PointSizeOutput = 0x100;
        return RendererRasterStateTests.ClipPlaneVertexGxp(PointSizeOutput);
    }

    private static string[] SwitchPrograms => [.. s_memoryPrograms.Keys.Where(name => name.StartsWith("index ", StringComparison.Ordinal))];

    /// <summary>The programs whose frozen modules are the family "profiles".</summary>
    internal static FrozenShaders.Case[] ProfilesCases =>
    [
        .. new[] { MaliClipScene, DiscardClipScene }.SelectMany(scene => s_planeSets
            .Select(planes => new FrozenShaders.Case(scene, $"planes {planes:X2}", RendererRasterStateTests.ClipPlaneVertexGxp(planes)))
            .Append(new(scene, "texture", RendererTextureTests.SamplingFragmentGxp()))
            .Append(new(scene, "own depth", OwnDepthGxp))
            .Append(new(scene, FrozenShaders.VertexCase, RendererTextureTests.VertexGxp()))),
        .. s_targetReaders.Select(reader => new FrozenShaders.Case(ScaledTargetScene, reader.Name, reader.Gxp)),
        new(ScaledTargetScene, "halves", s_halvesGxp),
        new(ScaledTargetScene, FrozenShaders.VertexCase, RendererTextureTests.VertexGxp()),
        new(PointScene, "points", PointVertexGxp()),
        new(PointScene, "texture", s_pointFragmentGxp),
        .. SwitchPrograms.Select(name => new FrozenShaders.Case(SwitchScene, name, s_memoryPrograms[name])),
        new(SwitchScene, FrozenShaders.VertexCase, RendererTextureTests.VertexGxp()),
    ];

    private static FrozenShaders.Scene ProfilesReference(string scene, in ShaderGenerator.DeviceOptions options) =>
        FrozenShaders.Load(ProfilesFamily).SceneOf(scene, ProfilesCases, options, FrozenShaders.RecordsNow ? FrozenShaders.Compile : null);

    /// <summary>The frames with the frozen modules and with the translator's own, both with the generator options of the
    /// modules; nothing is missing, left over or lacking on this GPU.</summary>
    /// <param name="shaders">the shaders each side takes from the translator, at least</param>
    private (List<byte[]> Frozen, List<byte[]> Direct) RenderFramesOfBoth(FrozenShaders.Scene scene, string[] names, int shaders,
        Action<HleHarness, RendererTextureTests.Workload, Gxm> draw, string gpuQuirks = "", string? gpuProfile = null, float resScale = 0)
    {
        List<byte[]> frozen = RenderFrames(true, out string frozenReport, gpuQuirks, names.Length, draw, scene.Pin, gpuProfile: gpuProfile, resScale: resScale, reference: scene);
        List<byte[]> direct = RenderFrames(true, out string report, gpuQuirks, names.Length, draw, scene.Pin, gpuProfile: gpuProfile, resScale: resScale);
        Assert.Empty(scene.Problems());
        AssertDirect(frozenReport, shaders);
        AssertDirect(report, shaders);
        AssertSamePixels(frozen, direct, names);
        return (frozen, direct);
    }

    private static void AssertSamePixels(List<byte[]> frozen, List<byte[]> direct, string[] names)
    {
        Assert.Equal(names.Length, frozen.Count);
        Assert.Equal(names.Length, direct.Count);
        string[] different = [.. names.Where((_, i) => !frozen[i].SequenceEqual(direct[i]))];
        Assert.True(different.Length == 0, $"other pixels: {string.Join(", ", different)}");
    }

    /// <summary>Scenes cut by each plane set and by the far plane of a program that writes its own depth.</summary>
    [SoftwareVulkanTheory]
    [InlineData("", "mali")]
    [InlineData("+FarPlaneDiscard", null)]
    [Trait("ShaderReference", ProfilesFamily)]
    public void ClippingWithoutClipDistancesDrawsThePixelsOfTheGlsl(string gpuQuirks, string? gpuProfile)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        ShaderGenerator.DeviceOptions options = gpuProfile == "mali"
            ? s_deviceProfiles.Single(profile => profile.Name == "Mali").Options
            : s_options with { FarPlane = ShaderGenerator.FarPlaneClip.Discard };
        string[] names = [.. s_planeSets.Select(planes => $"planes {planes:X2}"), "own depth across the far plane"];
        void Draw(HleHarness harness, RendererTextureTests.Workload workload, Gxm gxm)
        {
            uint texture = Texture(harness, gxm, TexBase.U8U8U8U8, cube: false);
            uint triangle = RendererNearPlaneTests.Triangle(harness, 0.5f, [1, 2, 3]), plain = workload.Vp;
            foreach (uint planes in s_planeSets)
            {
                workload.Vp = workload.CreateVertexProgram(RendererRasterStateTests.ClipPlaneVertexGxp(planes));
                RendererNearPlaneTests.Scene(harness, workload, gxm, (workload.Fp, triangle, texture));
            }

            workload.Vp = plain;
            uint across = RendererNearPlaneTests.Triangle(harness, 0.5f, [1, 0.2f, 1]);
            RendererNearPlaneTests.Scene(harness, workload, gxm, (workload.CreateFragmentProgram(OwnDepthGxp, 0), across, texture));
        }

        FrozenShaders.Scene scene = ProfilesReference(gpuProfile == "mali" ? MaliClipScene : DiscardClipScene, options);
        (List<byte[]> frozen, _) = RenderFramesOfBoth(scene, names, names.Length, Draw, gpuQuirks, gpuProfile);
        Assert.False(frozen[0].SequenceEqual(frozen[1]), "plane 0 cuts nothing");
        Assert.False(frozen[1].SequenceEqual(frozen[2]), "the second plane cuts nothing");
        scene.Keep();
    }

    /// <summary>A program that stores to memory, in a triangle a clip plane cuts whole and in one it leaves: only the second
    /// changes the word the next draw shows.</summary>
    [SoftwareVulkanFact]
    public void AFragmentAClipPlaneCutsStoresNothing()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        byte[] reader = BufferGxp([LoadWords(4), ShowBytes(Result)], MappedBytes);
        string[] names = ["nothing stored", "cut", "kept"];
        void Draw(HleHarness harness, RendererTextureTests.Workload workload, Gxm gxm)
        {
            uint plain = workload.Vp, planes = workload.CreateVertexProgram(RendererRasterStateTests.ClipPlaneVertexGxp(0x01));
            uint store = workload.CreateFragmentProgram(s_memoryPrograms["mapped store"], 0), show = workload.CreateFragmentProgram(reader, 0);
            uint whole = RendererNearPlaneTests.Triangle(harness, 0.5f, [1, 1, 1]);
            uint left = Vertices(harness, [-1, -1, 0.5f, 1, -0.1f, -1, 0.5f, 1, -1, 1, 0.5f, 1]);
            uint right = Vertices(harness, [0.1f, -1, 0.5f, 1, 1, -1, 0.5f, 1, 1, 1, 0.5f, 1]);
            foreach (uint stored in new[] { 0u, left, right })
            {
                uint buffer = harness.Alloc(MappedBytes);
                (uint, uint, uint)[] draws = stored == 0 ? [(plain, show, whole)] : [(planes, store, stored), (plain, show, whole)];
                BufferScene(harness, workload, gxm, buffer, draws);
            }
        }

        List<byte[]> spirv = RenderFrames(true, out string report, "", names.Length, Draw, WithStores, gpuProfile: "mali");
        AssertDirect(report, names.Length);
        Assert.True(spirv[0].SequenceEqual(spirv[1]), "a cut fragment stored its word");
        Assert.False(spirv[0].SequenceEqual(spirv[2]), "a fragment inside the plane stored nothing");
    }

    private static ShaderGenerator.DeviceOptions WithStores(ShaderGenerator.DeviceOptions options) => options with { FragmentStores = true };

    private static uint Vertices(HleHarness harness, float[] values)
    {
        uint vertices = harness.Alloc((uint)values.Length * sizeof(float));
        for (int i = 0; i < values.Length; i++)
        {
            GuestMemory.Write(vertices + (uint)i * sizeof(float), values[i]);
        }

        return vertices;
    }

    private const uint SceneSize = 64;

    /// <summary>One frame of draws over fragment uniform buffer 0.</summary>
    private static void BufferScene(HleHarness harness, RendererTextureTests.Workload workload, Gxm gxm, uint buffer, (uint Vertex, uint Fragment, uint Vertices)[] draws)
    {
        uint data = BeginScene(harness, workload, gxm);
        foreach ((uint vertex, uint fragment, uint vertices) in draws)
        {
            Invoke(gxm, "sceGxmSetVertexProgram", workload.Ctx, vertex);
            Invoke(gxm, "sceGxmSetFragmentProgram", workload.Ctx, fragment);
            Assert.Equal(0, Call(gxm, "sceGxmSetFragmentUniformBuffer", workload.Ctx, 0u, buffer));
            Assert.Equal(0, Call(gxm, "sceGxmSetVertexStream", workload.Ctx, 0u, vertices));
            Assert.Equal(0, Call(gxm, "sceGxmDraw", workload.Ctx, 0u, 0u, workload.Idx, 3u));
        }

        EndScene(workload, gxm);
        Present(harness, workload, gxm, data);
    }

    /// <summary>Begins a scene of a <see cref="SceneSize"/> surface, its memory allocated here.</summary>
    /// <returns>the surface's memory</returns>
    private static uint BeginScene(HleHarness harness, RendererTextureTests.Workload workload, Gxm gxm)
    {
        uint data = harness.Alloc(SceneSize * SceneSize * sizeof(uint));
        BeginScene(harness, workload, gxm, 0, data);
        return data;
    }

    private static void BeginScene(HleHarness harness, RendererTextureTests.Workload workload, Gxm gxm, uint colourFormat, uint data)
    {
        uint colour = harness.Alloc(0x40);
        Assert.Equal(0, Call(gxm, "sceGxmColorSurfaceInit", colour, colourFormat, 0u, 0u, 0u, SceneSize, SceneSize, SceneSize, data));
        Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, colour, 0u));
        Invoke(gxm, "sceGxmSetViewport", workload.Ctx, SceneSize / 2f, SceneSize / 2f, SceneSize / 2f, SceneSize / -2f, 0f, 1f);
        Invoke(gxm, "sceGxmSetFrontDepthFunc", workload.Ctx, 0x00E00000u);
        Invoke(gxm, "sceGxmSetCullMode", workload.Ctx, 0u);
    }

    private static void EndScene(RendererTextureTests.Workload workload, Gxm gxm) => Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));

    private static void Present(HleHarness harness, RendererTextureTests.Workload workload, Gxm gxm, uint data)
    {
        harness.Emu.Gpu.Submit(new PresentCommand { Frame = new DisplayFrame(data, (int)SceneSize, (int)SceneSize, (int)SceneSize, DisplayPixelFormat.A8B8G8R8) });
        Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
        harness.Emu.Gpu.WaitIdle();
    }

    private static void DrawTriangle(RendererTextureTests.Workload workload, Gxm gxm, uint fragment, uint vertices, uint texture, uint primitive = 0)
    {
        Invoke(gxm, "sceGxmSetVertexProgram", workload.Ctx, workload.Vp);
        Invoke(gxm, "sceGxmSetFragmentProgram", workload.Ctx, fragment);
        Assert.Equal(0, Call(gxm, "sceGxmSetVertexStream", workload.Ctx, 0u, vertices));
        Assert.Equal(0, Call(gxm, "sceGxmSetFragmentTexture", workload.Ctx, 3u, texture));
        Assert.Equal(0, Call(gxm, "sceGxmDraw", workload.Ctx, primitive, 0u, workload.Idx, 3u));
    }

    /// <summary>A half-float target read as bytes twice as wide, at 2x: by an instruction and by the fragment inputs.</summary>
    [SoftwareVulkanFact]
    [Trait("ShaderReference", ProfilesFamily)]
    public void AScaledTargetReadAsBytesDrawsThePixelsOfTheGlsl()
    {
        const uint HalfSurface = 0x01000000;
        using IDisposable driver = SoftwareVulkan.Use();
        string[] names = [.. s_targetReaders.Select(reader => reader.Name)];
        void Draw(HleHarness harness, RendererTextureTests.Workload workload, Gxm gxm)
        {
            uint source = Texture(harness, gxm, TexBase.U8U8U8U8, cube: false);
            uint triangle = RendererNearPlaneTests.Triangle(harness, 0.5f, [1, 1, 1]);
            uint writer = workload.CreateFragmentProgram(s_halvesGxp, 0);
            // video memory: the renderer looks for targets read in another format only there
            uint target = fx.Memory.Alloc(SceneSize * SceneSize * 8, "reinterpreted target", MemoryRegion.Cdram);
            foreach ((string _, byte[] reader) in s_targetReaders)
            {
                BeginScene(harness, workload, gxm, HalfSurface, target);
                DrawTriangle(workload, gxm, writer, triangle, source);
                EndScene(workload, gxm);
                uint alias = harness.Alloc(16);
                Assert.Equal(0, Call(gxm, "sceGxmTextureInitLinear", alias, target, (uint)TexBase.U8U8U8U8, SceneSize * 2, SceneSize, 1u));
                uint data = BeginScene(harness, workload, gxm);
                DrawTriangle(workload, gxm, workload.CreateFragmentProgram(reader, 0), triangle, alias);
                EndScene(workload, gxm);
                Present(harness, workload, gxm, data);
            }

            fx.Memory.Free(target);
        }

        FrozenShaders.Scene scene = ProfilesReference(ScaledTargetScene, s_options);
        (List<byte[]> frozen, _) = RenderFramesOfBoth(scene, names, names.Length, Draw, resScale: 2);
        Assert.All(frozen, image => Assert.True(image.Distinct().Count() > 3, "the target was not read"));
        scene.Keep();
    }

    /// <summary>Three points of 12, 16 and 24 pixels (the x of their clip position), each with the whole texture.</summary>
    [SoftwareVulkanFact]
    [Trait("ShaderReference", ProfilesFamily)]
    public void TheTextureAtThePointCoordinateDrawsThePixelsOfTheGlsl()
    {
        const uint Points = 0x08000000;
        using IDisposable driver = SoftwareVulkan.Use();
        byte[] vertexGxp = PointVertexGxp();
        Assert.True(new GxpProgram(vertexGxp, 0x81000000).WritesPointSize);
        string[] names = ["points", "nothing"];
        void Draw(HleHarness harness, RendererTextureTests.Workload workload, Gxm gxm)
        {
            uint texture = Texture(harness, gxm, TexBase.U8U8U8U8, cube: false);
            uint vertices = Vertices(harness, [12, -20, 20, 40, 16, 20, 20, 40, 24, 0, 50, 100]);
            uint fragment = workload.CreateFragmentProgram(s_pointFragmentGxp, 0);
            workload.Vp = workload.CreateVertexProgram(vertexGxp);
            foreach (bool draws in new[] { true, false })
            {
                uint data = BeginScene(harness, workload, gxm);
                if (draws)
                {
                    DrawTriangle(workload, gxm, fragment, vertices, texture, Points);
                }

                EndScene(workload, gxm);
                Present(harness, workload, gxm, data);
            }
        }

        FrozenShaders.Scene scene = ProfilesReference(PointScene, s_options);
        (List<byte[]> frozen, _) = RenderFramesOfBoth(scene, names, 2, Draw);
        int covered = Enumerable.Range(0, frozen[0].Length / 3).Count(pixel => !frozen[0].AsSpan(pixel * 3, 3).SequenceEqual(frozen[1].AsSpan(pixel * 3, 3)));
        Assert.InRange(covered, 300, 12 * 12 + 16 * 16 + 24 * 24);
        scene.Keep();
    }

    /// <summary>The programs that name registers through an index register, on the driver that gets a switch.</summary>
    [SoftwareVulkanFact]
    [Trait("ShaderReference", ProfilesFamily)]
    public void RegistersPickedByASwitchDrawThePixelsOfTheGlsl()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        string[] names = SwitchPrograms;
        FrozenShaders.Scene scene = ProfilesReference(SwitchScene, LoweredOptions);
        (List<byte[]> frozen, List<byte[]> direct) = RenderBoth([.. names.Select(name => Drawing.Of(s_memoryPrograms[name]))], scene);
        Assert.Empty(scene.Problems());
        AssertSamePixels(frozen, direct, names);
        Assert.True(frozen.Select(image => Convert.ToHexString(SHA256.HashData(image))).Distinct().Count() > 2, "the index registers pick nothing");
        scene.Keep();
    }

    private static ShaderGenerator.DeviceOptions LoweredOptions => s_options with { LowerDynamicIndexing = true };

    /// <summary>The comparison sees a module in the place of another: the two programs that swapped theirs, and only they,
    /// differ.</summary>
    [SoftwareVulkanFact]
    public void TheSwitchModuleOfAnotherCaseDrawsOtherPixels()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        string[] names = ["index 0x0: read", "index 0x1: read", "index 0x3: read"];
        var swapped = FrozenShaders.Load(ProfilesFamily);
        swapped.Swap(SwitchScene, names[0], names[1]);
        FrozenShaders.Case[] cases = [.. ProfilesCases.Where(one => one.Name == FrozenShaders.VertexCase || names.Contains(one.Name))];
        FrozenShaders.Scene scene = swapped.SceneOf(SwitchScene, cases, LoweredOptions, compile: null);
        (List<byte[]> frozen, List<byte[]> direct) = RenderBoth([.. names.Select(name => Drawing.Of(s_memoryPrograms[name]))], scene);
        Assert.DoesNotContain(scene.Problems(), problem => !problem.StartsWith("left over", StringComparison.Ordinal)); // the cases not drawn here
        Assert.Equal([names[0], names[1]], names.Where((_, i) => !frozen[i].SequenceEqual(direct[i])));
    }

    /// <summary>The GLSL of the dynR_/dynW_ helpers, and a module where a switch picks the component, never a computed
    /// index.</summary>
    [Fact]
    public void TheSwitchOperationNamesEveryComponentByAConstant()
    {
        const uint Constant = 43, AccessChain = 65, ExtractDynamic = 77, InsertDynamic = 78, Switch = 251;
        var emitter = new SpirvEmitter();
        emitter.ClearIndexRegisters();
        Val index = emitter.IndexRegister(1);
        emitter.AssignBySwitch(Bank.Temp, index, emitter.Constant("1.0", 'f', BitConverter.SingleToUInt32Bits(1f)));
        Val read = emitter.WordBySwitch(Bank.Temp, index);
        emitter.Assign(emitter.Output("out_color", 0), emitter.Splat(read, 4));

        Assert.Equal("dynR_r(idx[1])", read.E);
        Assert.Contains("dynW_r(idx[1], 1.0);", emitter.Body, StringComparison.Ordinal);
        byte[]? module = emitter.Build(vertex: false, new Dictionary<Bank, int> { [Bank.PrimAttr] = 8, [Bank.SecAttr] = 8, [Bank.Temp] = 64, [Bank.Output] = 8, [Bank.FpInternal] = 8 });
        Assert.True(module != null, emitter.Unsupported);
        Assert.Equal("", Validator() is { } validator ? Validate(validator, module) : "");
        Assert.Equal(2, Operands(module, Switch).Count);
        Assert.Empty(Operands(module, ExtractDynamic).Concat(Operands(module, InsertDynamic)));
        HashSet<uint> constants = [.. Operands(module, Constant).Select(operands => operands[1])];
        List<uint[]> components = Operands(module, AccessChain).FindAll(operands => operands.Length == 5);
        Assert.Equal(4, components.Count);
        Assert.All(components, operands => Assert.Contains(operands[4], constants));
    }
}
