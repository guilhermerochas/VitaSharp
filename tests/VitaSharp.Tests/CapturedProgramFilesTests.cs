using System.Globalization;
using System.Runtime.CompilerServices;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Util;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// The F8 capture and the first-use lines explain each shader: every program drawn has its .gxp, its USSE
/// instructions with the origin of the module, and the SPIR-V its draws ran.
/// </summary>
[Collection("guest")]
public sealed class CapturedProgramFilesTests(GuestMemoryFixture fx)
{
    /// <summary>With and without a shader pack, in the session that translates the shaders and in the next one.</summary>
    [SoftwareVulkanTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheCaptureExplainsAShaderWithoutGlsl(bool pack)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        using var h = new HleHarness(fx, "vkcapnoglsl");
        var workload = new RendererTextureTests.Workload(h);
        string? cache = pack ? Path.Combine(h.Root, "shadercache") : null;
        try
        {
            CheckSession("first", fromPack: false);
            CheckSession("second", fromPack: pack);
        }
        finally
        {
            workload.Terminate();
        }

        void CheckSession(string session, bool fromPack)
        {
            string dir = Path.Combine(h.Root, session);
            List<string> lines = LogCapture.Lines(LogLevel.Info, () => Capture(h, workload, dir, cache));
            string word = fromPack ? "from the shader pack" : "translated";
            foreach (string stage in new[] { "vertex", "fragment" })
            {
                string[] firstUse = [.. lines.Where(line => line.Contains($"new {stage} shader", StringComparison.Ordinal))];
                Assert.NotEmpty(firstUse);
                Assert.All(firstUse, line => Assert.EndsWith(word, line));
            }

            string[] files = Directory.GetFiles(Path.Combine(dir, "shaders"));
            Assert.DoesNotContain(files, file => Path.GetExtension(file) is ".vert" or ".frag"); // the GLSL's names
            string[] programs = [.. files.Where(file => file.EndsWith(".gxp", StringComparison.Ordinal)).Select(file => file[..^".gxp".Length])];
            Assert.True(programs.Length > 1, $"{programs.Length} programs");
            string origin = fromPack ? word : word + ", SPIR-V written directly";
            Assert.All(programs, file => CheckProgram(file, origin));
        }
    }

    /// <summary>A --trace-draws run writes the same files to the trace folder of the shader cache. It reads no shader pack,
    /// so the second session translates its shaders again.</summary>
    [SoftwareVulkanFact]
    public void ADrawTraceOfARunHasItsPrograms()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        using var h = new HleHarness(fx, "vktraceprograms");
        var workload = new RendererTextureTests.Workload(h);
        string cache = Path.Combine(h.Root, "shadercache");
        string trace = Path.Combine(cache, "trace");
        try
        {
            for (int session = 0; session < 2; session++)
            {
                if (Directory.Exists(trace))
                {
                    Directory.Delete(trace, recursive: true);
                }

                WithRenderer(h, new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false, ShaderCacheDir = cache, TraceDrawsFrame = 1 }, renderer =>
                {
                    renderer.BeginTitle("TEST00002");
                    workload.Run(4);
                });
                string[] programs = [.. Directory.GetFiles(trace, "*.gxp").Select(file => file[..^".gxp".Length])];
                Assert.True(programs.Length > 1, $"session {session}: {programs.Length} programs");
                Assert.All(programs, file => CheckProgram(file, "translated, SPIR-V written directly"));
            }
        }
        finally
        {
            workload.Terminate();
        }
    }

    /// <summary>The files cost nothing outside a capture: none is written before it, and once it ended the steady draws
    /// allocate nothing on the GPU worker again.</summary>
    [SoftwareVulkanFact]
    public void OutsideACaptureTheDrawsWriteAndAllocateNothing()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        using var h = new HleHarness(fx, "vkcapcost");
        StrongBox<long> drawSite = AllocLedger.Site("GPU worker DrawCommand");
        WithRenderer(h, FlashScene.Options(), renderer =>
        {
            var scene = new FlashScene(h);
            Frames(12);
            Assert.Empty(Directory.EnumerateFiles(h.Root, "*.gxp", SearchOption.AllDirectories));
            Assert.Empty(Directory.EnumerateFiles(h.Root, "*.usse.txt", SearchOption.AllDirectories));
            Trace(h, renderer, Path.Combine(h.Root, "capture"), () => Frames(2));
            Frames(12);
            long allocated = ThreadAllocations.OfAnotherThread(() =>
            {
                long before = Interlocked.Read(ref drawSite.Value);
                Frames(30);
                return Interlocked.Read(ref drawSite.Value) - before;
            });
            Assert.True(allocated == 0, $"30 steady frames after a capture allocated {allocated} bytes executing their draws");
            scene.Workload.Terminate();

            void Frames(int count)
            {
                for (int i = 0; i < count; i++)
                {
                    scene.Frame();
                }

                h.Emu.Gpu.WaitIdle();
            }
        });
    }

    private static void Capture(HleHarness h, RendererTextureTests.Workload workload, string dir, string? cache)
    {
        if (Directory.Exists(dir))
        {
            Directory.Delete(dir, recursive: true); // the log capture may repeat the run
        }

        bool wasOn = DebugMode.Enabled;
        (uint vertex, uint fragment) = (workload.Vp, workload.Fp);
        try
        {
            WithRenderer(h, new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false, CompileOnProgramLoad = false, ShaderCacheDir = cache }, renderer =>
            {
                renderer.BeginTitle("TEST00001");
                workload.Run(4);
                h.Emu.Gpu.WaitIdle();
                // the same programs in new objects: their first use finds the modules above
                workload.Vp = workload.CreateVertexProgram(RendererTextureTests.VertexGxp());
                workload.Fp = workload.CreateFragmentProgram(RendererTextureTests.SamplingFragmentGxp(), 0);
                DebugMode.Enable();
                Trace(h, renderer, dir, () => workload.Run(4));
            });
        }
        finally
        {
            (workload.Vp, workload.Fp) = (vertex, fragment);
            if (!wasOn)
            {
                DebugMode.Disable();
            }
        }
    }

    /// <summary>The .gxp is the program of the file's name, the text has its origin and all its instructions, and the .spv
    /// is a module.</summary>
    private static void CheckProgram(string file, string origin)
    {
        Assert.True(File.Exists(file + ".gxp"), $"{Path.GetFileName(file)}: no .gxp");
        var program = new GxpProgram(File.ReadAllBytes(file + ".gxp"), 0);
        Assert.StartsWith(program.Hash.ToString("x16", CultureInfo.InvariantCulture), Path.GetFileName(file));
        Assert.Equal(program.IsVertex ? ".vert" : ".frag", Path.GetExtension(file));
        string[] text = File.ReadAllLines(file + ".usse.txt");
        Assert.Contains("origin: " + origin, text);
        // the workload's fragment programs have no instructions: their texture is read by an input, before the program
        Assert.True(program.IsVertex ? program.PrimaryInstrCount > 0 : text.Any(line => line.StartsWith("input: ", StringComparison.Ordinal)));
        Assert.Contains($"primary program, {program.PrimaryInstrCount} instructions:", text);
        for (int i = 0; i < program.PrimaryInstrCount; i++)
        {
            ulong word = program.ReadInstruction(program.PrimaryProgramStart, i);
            string start = $"{i}: {UsseDecoder.Decode(word).Op} {word:X16}";
            Assert.Contains(text, line => line == start || line.StartsWith(start + " ", StringComparison.Ordinal));
        }

        Assert.Contains(text, line => line.StartsWith("module: the .spv", StringComparison.Ordinal));
        Assert.Equal(0x07230203u, BitConverter.ToUInt32(File.ReadAllBytes(file + ".spv")));
    }

    /// <summary>A shader with no module says so and why, in the capture and in the first-use line.</summary>
    [Fact]
    public void AShaderWithoutAModuleHasItsReason()
    {
        var refused = new GeneratedShader { IsVertex = false, Glsl = "", NoModuleReason = "a reason" };
        Assert.Equal(ShaderOrigin.None, ShaderOrigins.Of(refused));
        Assert.Equal("FAILED", ShaderOrigins.Word(failed: true, ShaderOrigin.None));
        Assert.Equal("FAILED, not translated (a reason)", ShaderOrigins.Describe(failed: true, ShaderOrigin.None, refused));
    }

    /// <summary>Whatever the translator makes of a program, the capture has either its module or the reason there is none.</summary>
    [Fact]
    public void EveryTranslationHasAModuleOrAReasonTheCaptureWrites()
    {
        int modules = 0, refused = 0;
        ShaderGenerator.DeviceOptions plain = ShaderGenerator.CaptureDeviceOptions() with { RelaxHalfPrecision = false };
        foreach (ShaderGenerator.DeviceOptions options in new[] { plain, plain with { RelaxHalfPrecision = true } })
        {
            foreach ((GxpProgram program, ShaderHints hints) in TextureReadPrograms.All())
            {
                GeneratedShader shader = ShaderGenerator.Generate(program, hints, options, spirvDirect: true);
                Assert.NotEqual(shader.Spirv == null, shader.NoModuleReason == null);
                bool failed = shader.Spirv == null;
                string origin = ShaderOrigins.Describe(failed, ShaderOrigins.Of(shader), shader);
                Assert.Contains(shader.NoModuleReason ?? "translated", origin, StringComparison.Ordinal);
                string listing = UsseListing.Write(program, hints.Key(), origin, !failed, shader.Warnings);
                Assert.Contains("origin: " + origin, listing, StringComparison.Ordinal);
                modules += failed ? 0 : 1;
                refused += failed ? 1 : 0;
            }
        }

        Assert.True(modules > 0 && refused > 0, $"{modules} modules, {refused} refused");
    }

    private static void Trace(HleHarness h, VulkanRenderer renderer, string dir, Action draw)
    {
        DiagnosticCaptureResult? trace = null;
        using var done = new ManualResetEventSlim();
        h.Emu.Gpu.Submit(new CallbackCommand
        {
            Action = () => renderer.BeginDrawTrace(dir, "test", renderer.PresentCount, result =>
            {
                trace = result;
                done.Set();
            }),
        });
        draw();
        h.Emu.Gpu.Submit(new CallbackCommand { Action = renderer.EndDrawTrace });
        h.Emu.Gpu.WaitIdle();
        Assert.True(done.Wait(60_000), "the trace did not complete");
        Assert.Null(trace!.Error);
        Assert.True(trace.Draws > 0);
    }

    private static void WithRenderer(HleHarness h, VulkanRendererOptions options, Action<VulkanRenderer> body)
    {
        var renderer = new VulkanRenderer(options);
        try
        {
            h.Emu.Gpu.Backend = renderer;
            body(renderer);
        }
        finally
        {
            h.Emu.Gpu.WaitIdle();
            h.Emu.Gpu.Backend = null;
            renderer.Dispose();
        }
    }
}
