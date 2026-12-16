using System.Collections;
using System.Reflection;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;
using VitaSharp.Renderer.Vulkan;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// Half-float output registers on an 8-bit surface (VulkanRenderer.HalfTile.cs). On the PS Vita the tile buffer keeps
/// the registers of every pixel for the whole scene: programs created with HALF4 that read the colour back and write it
/// again accumulate in half floats, and only the tile's store rounds and clamps to the surface's bytes. The renderer
/// stored 8 bits at every draw: eight draws adding 1/1024 left 0 instead of 2/255, and 2.0 times 0.25 gave 0.25
/// (Killzone Mercenary's light passes showed rings).
/// <para>The neighbours render as before and make no half-float image: programs that keep packed bytes, the other
/// output register formats, MSAA in its three paths, surface gamma, other surface formats, and the store at the end of
/// each scene.</para>
/// </summary>
[Collection("guest")]
public sealed partial class RendererHalfTileTests(GuestMemoryFixture fx)
{
    private const int W = 64, H = 64;

    // SCE_GXM_OUTPUT_REGISTER_FORMAT_*
    private const uint Declared = 0, Uchar4 = 1, Half4 = 5;

    // halves: 1/1024, 0.25, 2.0
    private const uint Tiny = 0x1400, Quarter = 0x3400, Two = 0x4000;

    private const string NmadPattern = "00010pppsrrydcbawwwwneeeemmoiittkkllffffffzzzzzzzggghhhhhhjjjjjj";
    private const string LimmPattern = "11111100sn10deiiiiiipppmmmmm--tt----uuuuuuuvvvvvvvvvvvvvvvvvvvvv";

    /// <summary>LIMM r[<paramref name="word"/>] = the half <paramref name="half"/> twice.</summary>
    private static ulong TwoHalves(uint word, uint half)
    {
        uint value = half | (half << 16);
        return UsseEncoding.Encode(LimmPattern, ('u', word), ('i', value >> 26), ('m', (value >> 21) & 0x1F), ('v', value & 0x1FFFFF));
    }

    /// <summary>V16NMAD o0.xyzw = o0.xyzw (op) r2.xyzw: <paramref name="op"/> 0 multiplies, 1 adds.</summary>
    private static ulong OutputWithTemp(uint op) => UsseEncoding.Encode(NmadPattern,
        ('s', 1), ('g', op), ('e', 0xF), ('t', 1 /* output */), ('k', 1 /* output */), ('l', 0 /* temporary */), ('j', 1 /* r2 */),
        ('w', 4 /* XYZW */), ('z', 0x08), ('i', 1), ('c', 1), ('r', 1) /* XYZW */);

    /// <summary>A native-colour program that reads the pixel (o0 starts as its registers) and adds the half
    /// <paramref name="half"/> to every component.</summary>
    internal static byte[] AddGxp(uint half) => NativeHalfGxp([TwoHalves(2, half), TwoHalves(3, half), OutputWithTemp(1)]);

    /// <summary>The same, multiplying every component.</summary>
    internal static byte[] MultiplyGxp(uint half) => NativeHalfGxp([TwoHalves(2, half), TwoHalves(3, half), OutputWithTemp(0)]);

    private static byte[] NativeHalfGxp(ulong[] code, ParamType declared = ParamType.F16)
    {
        byte[] gxp = RendererTileWordTests.NativeColourGxp(code, fragColor: true);
        gxp[0x60 + 10] = (byte)declared;
        return gxp;
    }

    /// <summary>What a test draws with: the workload, its programs and the renderer.</summary>
    private sealed class Stage(HleHarness harness, Gxm gxm, RendererTextureTests.Workload workload, VulkanRenderer renderer)
    {
        public RendererTextureTests.Workload Workload => workload;
        public Gxm Gxm => gxm;
        public HleHarness Harness => harness;
        public VulkanRenderer Renderer => renderer;

        public uint Program(byte[] gxp, uint outputFormat = Half4, uint? blendInfo = null) => workload.CreateFragmentProgram(gxp, outputFormat, blendInfo);

        /// <summary>One scene; <paramref name="draws"/> records its draws.</summary>
        /// <param name="depthStencil">its SceGxmDepthStencilSurface, 0 for none</param>
        public void Scene(Action draws, uint depthStencil = 0)
        {
            Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, workload.Color, depthStencil));
            Invoke(gxm, "sceGxmSetVertexProgram", workload.Ctx, workload.Vp);
            Invoke(gxm, "sceGxmSetFrontDepthFunc", workload.Ctx, 0x00E00000u); // ALWAYS
            Invoke(gxm, "sceGxmSetCullMode", workload.Ctx, 0u);
            Invoke(gxm, "sceGxmSetFrontFragmentProgramEnable", workload.Ctx, 0u);
            Assert.Equal(0, Call(gxm, "sceGxmSetVertexStream", workload.Ctx, 0u, workload.Verts));
            draws();
            Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
        }

        /// <summary>The whole surface drawn <paramref name="times"/> times, one draw each.</summary>
        public void Draw(uint program, int times = 1)
        {
            Invoke(gxm, "sceGxmSetFragmentProgram", workload.Ctx, program);
            for (int i = 0; i < times; i++)
            {
                Assert.Equal(0, Call(gxm, "sceGxmDraw", workload.Ctx, 0u, 0u, workload.Idx, 3u));
            }
        }

        /// <summary>A draw that writes no colour (its fragment program is disabled) and samples a texture this session
        /// has not uploaded: the upload lands between the draws around it.</summary>
        public void DrawWithoutColour(uint texture)
        {
            Invoke(gxm, "sceGxmSetFrontFragmentProgramEnable", workload.Ctx, 0x00200000u); // SCE_GXM_FRAGMENT_PROGRAM_DISABLED
            Assert.Equal(0, Call(gxm, "sceGxmSetFragmentTexture", workload.Ctx, 3u, texture));
            Draw(workload.Fp);
            Invoke(gxm, "sceGxmSetFrontFragmentProgramEnable", workload.Ctx, 0u);
        }

        public void Present()
        {
            harness.Emu.Gpu.Submit(new PresentCommand { Frame = new DisplayFrame(workload.Data, W, W, H, DisplayPixelFormat.A8B8G8R8) });
        }

        public void Finish()
        {
            Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
            harness.Emu.Gpu.WaitIdle();
        }
    }

    /// <param name="GpuQuirks">null: the device's; "+TileBased", "-RasterizationOrderColor"...</param>
    /// <param name="Scale">internal resolution</param>
    /// <param name="Enabled">false: VITASHARP_HALF_TILE=0</param>
    /// <param name="Async">shaders and pipelines built ahead by the workers, as in a game</param>
    private sealed record Setup(string? GpuQuirks = null, float Scale = 1f, bool Enabled = true, string Msaa = "off", ushort Multisample = 0, uint ColorFormat = 0,
        uint StartWord = 0, bool Async = false, uint RegisterSize = 1);

    /// <param name="Red">the red byte of every pixel of the presented frame</param>
    /// <param name="Words">the surface in guest memory after the last scene</param>
    private sealed record Outcome(byte[] Red, uint[] Words, long Runs, long Images)
    {
        public byte Single()
        {
            Assert.True(Red.Distinct().Count() == 1, $"the surface is not one colour: {string.Join(", ", Red.Distinct().Order().Take(8))}");
            return Red[0];
        }
    }

    private static FieldInfo? Field(string name) => typeof(VulkanRenderer).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);

    /// <summary>Runs begun so far (-1: the renderer has no such counter).</summary>
    private static long Runs(VulkanRenderer renderer) => Field("_statHalfTileRuns")?.GetValue(renderer) is long runs ? runs : -1;

    private static long Images(VulkanRenderer renderer) => Field("_halfTileImages")?.GetValue(renderer) is ICollection images ? images.Count : 0;

    /// <summary>The messages of the Vulkan validation layer (VITASHARP_VK_VALIDATION=sync, with the driver behind a loader
    /// in VK_DRIVER_FILES): a run on it fails with them.</summary>
    private sealed class ValidationMessages : ILogSink
    {
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Lines = new();

        public void Write(LogLevel level, string thread, string message)
        {
            if (message.StartsWith("[Vulkan]", StringComparison.Ordinal) || message.Contains("WITHOUT validation", StringComparison.Ordinal))
            {
                Lines.Enqueue(message);
            }
        }
    }

    private Outcome Run(string tag, Setup setup, Action<Stage> body)
    {
        ILogSink? sink = Log.Sink;
        var validation = new ValidationMessages();
        Log.Sink = validation;
        try
        {
            Outcome outcome = RunScenes(tag, setup, body);
            Assert.Empty(validation.Lines);
            return outcome;
        }
        finally
        {
            Log.Sink = sink;
        }
    }

    private Outcome RunScenes(string tag, Setup setup, Action<Stage> body)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        string frames = Path.Combine(Path.GetTempPath(), "vitasharp-halftile-" + Guid.NewGuid().ToString("N"));
        try
        {
            VulkanRenderer renderer = new(new VulkanRendererOptions
            {
                VSync = false,
                AsyncShaders = setup.Async,
                AsyncPipelines = setup.Async,
                Msaa = setup.Msaa,
                GpuQuirks = setup.GpuQuirks,
                ResScale = setup.Scale,
                DumpFramesDir = frames,
                DumpEvery = 1,
            });
            Field("_halfTileOn")?.SetValue(renderer, setup.Enabled);
            uint[] words = new uint[W * H];
            long runs, images;
            using (HleHarness harness = new(fx, tag))
            {
                try
                {
                    harness.Emu.Gpu.Backend = renderer;
                    RendererTextureTests.Workload workload = new(harness, setup.Multisample, setup.ColorFormat, setup.Multisample != 0 ? 1u : 0u, setup.RegisterSize);
                    try
                    {
                        for (uint i = 0; i < W * H; i++)
                        {
                            GuestMemory.W32(workload.Data + i * 4, setup.StartWord);
                        }

                        Stage stage = new(harness, harness.Module<Gxm>(), workload, renderer);
                        body(stage);
                        stage.Present();
                        stage.Finish();
                        for (uint i = 0; i < W * H; i++)
                        {
                            words[i] = GuestMemory.R32(workload.Data + i * 4);
                        }

                        (runs, images) = (Runs(renderer), Images(renderer));
                    }
                    finally
                    {
                        workload.Terminate();
                    }
                }
                finally
                {
                    harness.Emu.Gpu.WaitIdle();
                    harness.Emu.Gpu.Backend = null;
                    renderer.Dispose();
                }
            }

            using var bitmap = SkiaSharp.SKBitmap.Decode(Directory.GetFiles(frames, "frame_*.png").Order().Last());
            byte[] red = new byte[bitmap.Width * bitmap.Height];
            for (int i = 0; i < red.Length; i++)
            {
                red[i] = bitmap.GetPixel(i % bitmap.Width, i / bitmap.Width).Red;
            }

            return new Outcome(red, words, runs, images);
        }
        finally
        {
            try
            {
                Directory.Delete(frames, true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    [Fact]
    public void TheTestProgramsReadHalvesAndLeaveHalves()
    {
        var hints = new ShaderHints([], [], 0, OutputRegisterFormat: Half4);
        foreach (byte[] gxp in new[] { AddGxp(Tiny), MultiplyGxp(Quarter) })
        {
            var module = PixelModule.Of(new GxpProgram(gxp, 0x81000000), hints);
            GeneratedShader shader = module.Shader;
            Assert.True(shader.UsesFragColor);
            Assert.True(module.Uses(GlslStd450.PackHalf2x16));
            Assert.Equal(0, shader.RawColorBits);
            Assert.Empty(shader.UnsupportedInstructions);
        }
    }

    /// <summary>The generator says which programs accumulate in halves: not those that declare packed bytes
    /// (LittleBigPlanet), were created with another register format, or do not read the colour.</summary>
    [Fact]
    public void OnlyHalf4ProgramsThatReadAndLeaveHalvesKeepAHalfColour()
    {
        PropertyInfo? halfColour = typeof(GeneratedShader).GetProperty("HalfColour");
        Assert.True(halfColour != null, "GeneratedShader does not say whether the colour stays in halves");
        bool Keeps(byte[] gxp, uint format) =>
            halfColour.GetValue(ShaderGenerator.Generate(new GxpProgram(gxp, 0x81000000), new ShaderHints([], [], 0, OutputRegisterFormat: format))) is true;
        Assert.True(Keeps(AddGxp(Tiny), Half4));
        Assert.True(Keeps(MultiplyGxp(Quarter), Half4));
        Assert.False(Keeps(AddGxp(Tiny), Declared));
        Assert.False(Keeps(AddGxp(Tiny), Uchar4));
        Assert.False(Keeps(NativeHalfGxp([], ParamType.U8), Half4));
        Assert.False(Keeps(RendererTileWordTests.WriterGxp(), Half4));
        Assert.False(Keeps(RendererTextureTests.SamplingFragmentGxp(fragColor: true), Half4));
    }

    /// <summary>Eight draws each add 1/1024 to the colour they read: 8/1024 is 1.99/255. Stored in 8 bits at every draw,
    /// each sum rounded back to 0.</summary>
    [SoftwareVulkanTheory]
    [InlineData(null, 1f)]
    [InlineData("-RasterizationOrderColor", 1f)]
    [InlineData("+TileBased", 1f)]
    [InlineData(null, 0.75f)]
    [InlineData("+TileBased", 0.75f)]
    [InlineData(null, 2f)]
    public void SmallSumsReadBackInOneSceneAreNotLost(string? gpuQuirks, float scale)
    {
        Outcome outcome = Run("halfadd", new Setup(gpuQuirks, scale), stage =>
        {
            uint add = stage.Program(AddGxp(Tiny));
            stage.Scene(() => stage.Draw(add, 8));
        });
        Assert.Equal(2, outcome.Single());
        Assert.Equal(1, outcome.Runs);
    }

    /// <summary>A colour above 1 is read back as written: 2.0 times 0.25 is 0.5, not the 0.25 of a clamped 1.0.</summary>
    [SoftwareVulkanTheory]
    [InlineData(null)]
    [InlineData("-RasterizationOrderColor")]
    [InlineData("+TileBased")]
    public void AColourAboveOneIsReadBackUnclamped(string? gpuQuirks)
    {
        Outcome outcome = Run("halfclamp", new Setup(gpuQuirks), stage =>
        {
            uint add = stage.Program(AddGxp(Two)), multiply = stage.Program(MultiplyGxp(Quarter));
            stage.Scene(() =>
            {
                stage.Draw(add);
                stage.Draw(multiply);
            });
        });
        Assert.InRange((int)outcome.Single(), 127, 128);
    }

    /// <summary>A texture upload between two of the draws changes nothing: when it lands must not show.</summary>
    [SoftwareVulkanTheory]
    [InlineData(null)]
    [InlineData("+TileBased")]
    public void ATextureUploadBetweenTheDrawsChangesNothing(string? gpuQuirks)
    {
        Outcome outcome = Run("halfupload", new Setup(gpuQuirks), stage =>
        {
            uint add = stage.Program(AddGxp(Tiny));
            uint texture = stage.Workload.Textures[stage.Workload.TextureFormats.IndexOf(TexBase.U8U8U8U8)];
            stage.Scene(() =>
            {
                stage.Draw(add, 4);
                stage.DrawWithoutColour(texture);
                stage.Draw(add, 4);
            });
        });
        Assert.Equal(2, outcome.Single());
        Assert.Equal(1, outcome.Runs);
    }

    /// <summary>A draw that keeps packed bytes in the registers (an identity program created with UCHAR4) ends the run:
    /// 3/1024 is stored as 1/255, and 1/255 + 3/1024 as 2/255. One run over all six would give 1.</summary>
    [SoftwareVulkanFact]
    public void ADrawOfAnotherKindStoresTheRun()
    {
        Outcome outcome = Run("halfbreak", new Setup(), stage =>
        {
            uint add = stage.Program(AddGxp(Tiny)), bytes = stage.Program(NativeHalfGxp([], ParamType.U8), Uchar4);
            stage.Scene(() =>
            {
                stage.Draw(add, 3);
                stage.Draw(bytes);
                stage.Draw(add, 3);
            });
        });
        Assert.Equal(2, outcome.Single());
        Assert.Equal(2, outcome.Runs);
    }

    /// <summary>The store at the end of a scene rounds, on the console too: a scene that goes on from another loads the
    /// surface's bytes. Eight scenes of one draw each leave 0.</summary>
    [SoftwareVulkanTheory]
    [InlineData(null)]
    [InlineData("+TileBased")]
    public void EachSceneStoresEightBits(string? gpuQuirks)
    {
        Outcome outcome = Run("halfscenes", new Setup(gpuQuirks), stage =>
        {
            uint add = stage.Program(AddGxp(Tiny));
            for (int i = 0; i < 8; i++)
            {
                stage.Scene(() => stage.Draw(add));
            }
        });
        Assert.Equal(0, outcome.Single());
    }

    /// <summary>What must not change: each scene renders the same bytes with the half-float runs on and off, begins no
    /// run and makes no image.</summary>
    [SoftwareVulkanTheory]
    [InlineData("uchar4 output created with HALF4")]
    [InlineData("half4 output created with UCHAR4")]
    [InlineData("half4 output, declared format")]
    [InlineData("second word of the tile")]
    [InlineData("no colour read")]
    [InlineData("F16F16F16F16 surface")]
    [InlineData("surface gamma")]
    [InlineData("MSAA emulated with one sample")]
    [InlineData("real MSAA")]
    [InlineData("32-bit output registers")]
    [InlineData("supersampled MSAA")]
    public void EveryOtherSceneMakesNoHalfFloatImage(string scene)
    {
        (Setup setup, byte[] gxp, uint format) = scene switch
        {
            "uchar4 output created with HALF4" => (new Setup(), NativeHalfGxp([], ParamType.U8), Half4),
            "half4 output created with UCHAR4" => (new Setup(), NativeHalfGxp([]), Uchar4),
            "half4 output, declared format" => (new Setup(), AddGxp(Tiny), Declared),
            "second word of the tile" => (new Setup(), RendererTileWordTests.ReaderGxp(), Uchar4),
            "no colour read" => (new Setup(), RendererTextureTests.SamplingFragmentGxp(), Declared),
            "F16F16F16F16 surface" => (new Setup(ColorFormat: 0x01000000), AddGxp(Tiny), Half4),
            "MSAA emulated with one sample" => (new Setup(Msaa: "off", Multisample: 2), AddGxp(Tiny), Half4),
            "32-bit output registers" => (new Setup(RegisterSize: 0), AddGxp(Tiny), Half4),
            "real MSAA" => (new Setup(Msaa: "native", Multisample: 2), AddGxp(Tiny), Half4),
            "supersampled MSAA" => (new Setup(Msaa: "ss", Multisample: 2), AddGxp(Tiny), Half4),
            _ => (new Setup(), AddGxp(Tiny), Half4),
        };
        Outcome Draw(bool enabled) => Run("halfother", setup with { Enabled = enabled, StartWord = 0xFF405060 }, stage =>
        {
            if (scene == "surface gamma")
            {
                Invoke(stage.Gxm, "sceGxmColorSurfaceSetGammaMode", stage.Workload.Color, 0x00001000u); // SCE_GXM_COLOR_SURFACE_GAMMA_R
            }

            uint program = stage.Program(gxp, format), writer = stage.Program(RendererTileWordTests.WriterGxp(), Uchar4);
            Assert.Equal(0, Call(stage.Gxm, "sceGxmSetFragmentTexture", stage.Workload.Ctx, 3u, stage.Workload.Textures[0]));
            stage.Scene(() =>
            {
                if (scene == "second word of the tile")
                {
                    stage.Draw(writer);
                }

                stage.Draw(program, 2);
            });
        });

        Outcome on = Draw(enabled: true), off = Draw(enabled: false);
        Assert.Equal(off.Red, on.Red);
        Assert.True(on.Runs <= 0, $"{on.Runs} half-float runs");
        Assert.Equal(0, on.Images);
    }

    /// <summary>VITASHARP_HALF_TILE=0 blends in the surface's 8 bits: the two ways can be compared.</summary>
    [SoftwareVulkanFact]
    public void TheSwitchTurnsItOff()
    {
        Outcome outcome = Run("halfoff", new Setup(Enabled: false), stage =>
        {
            uint add = stage.Program(AddGxp(Tiny));
            stage.Scene(() => stage.Draw(add, 8));
        });
        Assert.Equal(0, outcome.Single());
        Assert.Equal(0, outcome.Images);
    }
}
