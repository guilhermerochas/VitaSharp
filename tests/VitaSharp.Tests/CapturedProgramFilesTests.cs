using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Util;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// The F8 capture and the first-use lines explain a shader without its GLSL: every program drawn has its .gxp, its USSE
/// instructions with the origin of the module, and the SPIR-V its draws ran. Before, an empty GLSL text was what said
/// "from the shader pack", and the GLSL was the only readable text of a program.
/// </summary>
[Collection("guest")]
public sealed class CapturedProgramFilesTests(GuestMemoryFixture fx)
{
    /// <summary>Both ways of making the SPIR-V, with and without a shader pack, in the session that translates the shaders
    /// and in the next one. The directly written shaders lose their GLSL text before they are captured, as they will have
    /// none once the translator stops writing it.</summary>
    [SoftwareVulkanTheory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void TheCaptureExplainsAShaderWithoutGlsl(bool direct, bool pack)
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
            List<string> lines = LogCapture.Lines(LogLevel.Info, () => Capture(h, workload, dir, cache, direct));
            string word = fromPack ? "from the shader pack" : "translated";
            foreach (string stage in new[] { "vertex", "fragment" })
            {
                string[] firstUse = [.. lines.Where(line => line.Contains($"new {stage} shader", StringComparison.Ordinal))];
                Assert.NotEmpty(firstUse);
                Assert.All(firstUse, line => Assert.EndsWith(word, line));
            }

            string[] programs = [.. Directory.GetFiles(Path.Combine(dir, "shaders")).Where(file => Path.GetExtension(file) is ".vert" or ".frag")];
            Assert.True(programs.Length > 1, $"{programs.Length} programs");
            string origin = fromPack ? word : direct ? word + ", SPIR-V written directly" : word + ", SPIR-V compiled from GLSL (direct SPIR-V off)";
            foreach (string file in programs)
            {
                Assert.True(new FileInfo(file).Length > 0, $"{file}: no GLSL");
                CheckProgram(file, origin, hasModule: direct || pack);
            }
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

                WithRenderer(h, new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false, ShaderCacheDir = cache, SpirvDirect = true, TraceDrawsFrame = 1 }, renderer =>
                {
                    renderer.BeginTitle("TEST00002");
                    workload.Run(4);
                });
                string[] programs = [.. Directory.GetFiles(trace, "*.gxp").Select(file => file[..^".gxp".Length])];
                Assert.True(programs.Length > 1, $"session {session}: {programs.Length} programs");
                Assert.All(programs, file => CheckProgram(file, "translated, SPIR-V written directly", hasModule: true));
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

    private static void Capture(HleHarness h, RendererTextureTests.Workload workload, string dir, string? cache, bool direct)
    {
        if (Directory.Exists(dir))
        {
            Directory.Delete(dir, recursive: true); // the log capture may repeat the run
        }

        bool wasOn = DebugMode.Enabled;
        (uint vertex, uint fragment) = (workload.Vp, workload.Fp);
        try
        {
            WithRenderer(h, new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false, CompileOnProgramLoad = false, ShaderCacheDir = cache, SpirvDirect = direct }, renderer =>
            {
                renderer.BeginTitle("TEST00001");
                workload.Run(4);
                h.Emu.Gpu.WaitIdle();
                if (direct)
                {
                    EraseGlsl(renderer);
                }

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
    private static void CheckProgram(string file, string origin, bool hasModule)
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

        Assert.Equal(hasModule, File.Exists(file + ".spv"));
        Assert.Contains(text, line => line.StartsWith(hasModule ? "module: the .spv" : "module: not kept", StringComparison.Ordinal));
        if (hasModule)
        {
            Assert.Equal(0x07230203u, BitConverter.ToUInt32(File.ReadAllBytes(file + ".spv")));
        }
    }

    private static void EraseGlsl(VulkanRenderer renderer)
    {
        var modules = (IEnumerable)typeof(VulkanRenderer).GetField("_modules", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(renderer)!;
        int erased = 0;
        foreach (object pair in modules)
        {
            object entry = pair.GetType().GetProperty("Value")!.GetValue(pair)!;
            var shader = (GeneratedShader)entry.GetType().GetProperty("Gen")!.GetValue(entry)!;
            typeof(GeneratedShader).GetProperty(nameof(GeneratedShader.Glsl))!.SetValue(shader, "");
            erased++;
        }

        Assert.True(erased > 1, $"{erased} shaders");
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
