using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Desktop;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// The developer tools that look at a shader's module (vitasharp-perf mali-cost and bench, the shadertest and shadercorpus
/// commands) take the one the translator wrote, which the emulator draws with, and not another compiled from the GLSL; a
/// program without one still goes through the GLSL compiler, and the tool says why.
/// </summary>
[Collection("guest")]
public sealed class ShaderToolModuleTests(GuestMemoryFixture fx)
{
    private const string WrittenByTheTranslator = "the tool has no module of the translator";

    private static readonly ShaderHints s_neutral = new(Enumerable.Repeat(0x0C000000u, 16).ToArray(), [], 0);

    private static GxpProgram Sampling() => new(RendererTextureTests.SamplingFragmentGxp(), 0x81000000);

    /// <summary>A sampler of a 2D texture read with three coordinates: the translator writes no module for it.</summary>
    private static GxpProgram Refused() => new(TextureReadPrograms.Fragment([TextureReadPrograms.Smp(dimensions: 3)], halves: false), 0x81000000);

    private static byte[] TranslatorsModule(GxpProgram program) =>
        ShaderGenerator.Generate(program, s_neutral, ShaderGenerator.CaptureDeviceOptions(), spirvDirect: true).Spirv!;

    /// <summary>shadertest: the translator's module, and shaderc is not even asked.</summary>
    [Fact]
    public void TheToolsUseTheModuleOfTheTranslator()
    {
        GxpProgram program = Sampling();
        using var compiler = new ShaderCompiler(null);
        byte[]? validated = null;

        ShaderTest.Outcome outcome = ShaderTest.Check(ShaderTest.Translate(program), compiler, module =>
        {
            validated = module;
            return null;
        });

        Assert.True(outcome.Shader.Spirv != null, WrittenByTheTranslator);
        Assert.Equal(TranslatorsModule(program), outcome.Module!);
        Assert.Same(outcome.Module, validated);
        Assert.Null(outcome.Error);
        Assert.False(compiler.UsedShaderc);
    }

    /// <summary>shadertest: what the validator says of the module is the program's error.</summary>
    [Fact]
    public void AModuleTheValidatorRefusesIsAFailure()
    {
        using var compiler = new ShaderCompiler(null);
        ShaderTest.Outcome outcome = ShaderTest.Check(ShaderTest.Translate(Sampling()), compiler, _ => "bad module");
        Assert.Equal("bad module", outcome.Error);
        Assert.NotNull(outcome.Module);
    }

    /// <summary>shadertest: a program without a module goes to the GLSL compiler as before, with the translator's reason.</summary>
    [ShadercFact]
    public void AProgramWithoutAModuleGoesToTheGlslCompilerWithItsReason()
    {
        using var compiler = new ShaderCompiler(null);
        ShaderTest.Outcome outcome = ShaderTest.Check(ShaderTest.Translate(Refused()), compiler, null);
        Assert.Null(outcome.Shader.Spirv);
        Assert.False(string.IsNullOrEmpty(outcome.Shader.GlslReason), "no reason given");
        Assert.True(compiler.UsedShaderc);
        Assert.Equal(outcome.Module == null, outcome.Error != null);
    }

    [Fact]
    public void TheModulesAreCountedByWhoWroteThem()
    {
        Assert.Equal("modules: 5 by the translator, 0 by the GLSL compiler", ShaderTest.ModulesLine(5, new Dictionary<string, int>()));
        Assert.Equal("modules: 17 by the translator, 3 by the GLSL compiler (b 2, a 1)", ShaderTest.ModulesLine(17, new Dictionary<string, int> { ["a"] = 1, ["b"] = 2 }));
    }

    /// <summary>shadercorpus: the verdict is the module's; the GLSL is compiled only for a program without one. Without a
    /// check of the modules (the F8 capture) every program's GLSL still is.</summary>
    [Fact]
    public void TheCorpusJudgesTheModuleOfTheTranslator()
    {
        int compiled = 0;
        string? Compile(string glsl, bool vertex)
        {
            compiled++;
            return "compiled";
        }

        GxpProgram program = Sampling();
        byte[]? judged = null;
        ShaderCorpusEntry valid = ShaderCorpusTable.Evaluate("TEST00001", program, Compile, ShaderCorpusTable.DeviceProfiles, module =>
        {
            judged = module;
            return null;
        });
        Assert.True(judged != null, WrittenByTheTranslator);
        Assert.Equal(TranslatorsModule(program), judged!);
        Assert.Equal(ShaderVerdict.Ok, valid.Verdict);
        Assert.Equal(0, compiled);

        ShaderCorpusEntry invalid = ShaderCorpusTable.Evaluate("TEST00001", program, Compile, ShaderCorpusTable.DeviceProfiles, _ => "bad\nmodule");
        Assert.Equal(ShaderVerdict.InvalidSpirv, invalid.Verdict);
        Assert.Equal("bad", invalid.Detail);
        Assert.Equal(0, compiled);

        Assert.Equal("compiled", ShaderCorpusTable.Evaluate("TEST00001", Refused(), Compile, ShaderCorpusTable.DeviceProfiles, _ => null).Detail);
        Assert.Equal("compiled", ShaderCorpusTable.Evaluate("TEST00001", program, Compile).Detail);
        Assert.Equal(2, compiled);
    }

    /// <summary>mali-cost and bench: the file is the module, named as malioc and the bench know a SPIR-V file; GLSL otherwise.</summary>
    [Fact]
    public void TheFileOfAShaderIsItsModule()
    {
        GxpProgram program = Sampling();
        var module = ToolShader.Of(ShaderGenerator.Generate(program, s_neutral, ShaderGenerator.CaptureDeviceOptions(), spirvDirect: true));
        Assert.True(module.Spirv != null, WrittenByTheTranslator);
        Assert.Equal("a.frag.spv", module.FileName("a"));
        Assert.Equal(TranslatorsModule(program), module.Content);
        Assert.True(module.MaliocTakesTheModule(editsText: false));
        Assert.False(module.MaliocTakesTheModule(editsText: true));

        GeneratedShader text = ShaderGenerator.Generate(program, s_neutral);
        ToolShader glsl = ToolShader.OfTranslated(text)!;
        Assert.Equal("a.frag", glsl.FileName("a"));
        Assert.Equal(System.Text.Encoding.UTF8.GetBytes(text.Glsl), glsl.Content);
        Assert.False(glsl.MaliocTakesTheModule(editsText: false));

        // a shader of the pack has neither
        Assert.Null(ToolShader.OfTranslated(new GeneratedShader { IsVertex = false, Glsl = "" }));
        Assert.Null(ToolShader.OfTranslated(null));
    }

    /// <summary>mali-cost: malioc crashes on clip distances, which are taken out of the text: such a module is not given to it.
    /// A vertex shader of the Mali profile writes none.</summary>
    [Fact]
    public void AModuleWithClipDistancesIsNotForMalioc()
    {
        var program = new GxpProgram(TextureReadPrograms.Vertex(), 0x81000000);
        ShaderHints hints = TextureReadPrograms.Hints(0x0C000000);
        Dictionary<string, ToolShader> shaders = ShaderCorpusTable.DeviceProfiles.ToDictionary(profile => profile.Name,
            profile => ToolShader.Of(ShaderGenerator.Generate(program, hints, profile.Options, spirvDirect: true)));
        Assert.All(shaders.Values, shader => Assert.True(shader.Spirv != null, WrittenByTheTranslator));
        Assert.True(shaders["PC"].WritesClipDistance);
        Assert.False(shaders["PC"].MaliocTakesTheModule(editsText: false));
        Assert.False(shaders["Mali"].WritesClipDistance);
        Assert.True(shaders["Mali"].MaliocTakesTheModule(editsText: false));
        Assert.Equal("a.vert.spv", shaders["Mali"].FileName("a"));
    }

    /// <summary>mali-cost: the renderer hands over the shaders of its draws with the module they were drawn with, also when a
    /// shader pack had them; with the direct path off they are GLSL, as they were drawn.</summary>
    [SoftwareVulkanTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheCostProbeKeepsTheModulesOfTheDraws(bool direct)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        string cache = Path.Combine(Path.GetTempPath(), "vitasharp-toolshader-" + Guid.NewGuid().ToString("N"));
        try
        {
            foreach (string run in new[] { "translated", "from the pack" })
            {
                List<ToolShader> shaders = DrawWithCosts(cache, direct);
                Assert.Equal(2, shaders.Count);
                Assert.Single(shaders, shader => shader.IsVertex);
                foreach (ToolShader shader in shaders)
                {
                    Assert.NotEqual("", shader.Glsl);
                    Assert.True(shader.Spirv != null == direct, $"{run}, direct {direct}: {(direct ? WrittenByTheTranslator : "a module nobody drew with")}");
                }
            }
        }
        finally
        {
            TempFolder.DeleteQuietly(cache);
        }
    }

    /// <summary>One draw with the cost probe on; returns the shaders it kept.</summary>
    private List<ToolShader> DrawWithCosts(string cache, bool direct)
    {
        using var h = new HleHarness(fx, "toolshader");
        var renderer = new VulkanRenderer(new VulkanRendererOptions
        {
            VSync = false,
            AsyncShaders = false,
            AsyncPipelines = false,
            CompileOnProgramLoad = false,
            SpirvDirect = direct,
            ShaderCacheDir = cache,
            DrawCostSink = _ => { },
        });
        try
        {
            h.Emu.Gpu.Backend = renderer;
            renderer.BeginTitle("PCSA00083");
            var workload = new RendererTextureTests.Workload(h);
            workload.RunWith(workload.Fp, workload.Textures[0]);
            h.Emu.Gpu.WaitIdle();
            List<ToolShader> shaders = [.. renderer.DrawCostShaders.Values];
            workload.Terminate();
            return shaders;
        }
        finally
        {
            h.Emu.Gpu.WaitIdle();
            h.Emu.Gpu.Backend = null;
            renderer.Dispose();
        }
    }

    /// <summary>spirv-val is found in VULKAN_SDK before the PATH, and nowhere else.</summary>
    [Fact]
    public void TheValidatorIsFoundInTheSdkOrOnThePath()
    {
        string root = Path.Combine(Path.GetTempPath(), "vitasharp-validator-" + Guid.NewGuid().ToString("N"));
        string name = OperatingSystem.IsWindows() ? "spirv-val.exe" : "spirv-val";
        string sdk = Path.Combine(root, "sdk"), folder = Path.Combine(root, "path");
        Directory.CreateDirectory(Path.Combine(sdk, "bin"));
        Directory.CreateDirectory(folder);
        try
        {
            string path = root + Path.PathSeparator + folder;
            Assert.Null(SpirvValidator.Find(sdk, path));
            File.WriteAllText(Path.Combine(folder, name), "");
            Assert.Equal(Path.Combine(folder, name), SpirvValidator.Find(sdk, path));
            Assert.Equal(Path.Combine(folder, name), SpirvValidator.Find("", path));
            File.WriteAllText(Path.Combine(sdk, "bin", name), "");
            Assert.Equal(Path.Combine(sdk, "bin", name), SpirvValidator.Find(sdk, path));
        }
        finally
        {
            TempFolder.DeleteQuietly(root);
        }
    }

    /// <summary>The installed spirv-val accepts the translator's module and says what is wrong with a cut one.</summary>
    [SpirvValidatorFact]
    public void TheInstalledValidatorTellsAValidModuleFromACutOne()
    {
        Func<byte[], string?> check = SpirvValidator.Check()!;
        byte[] module = TranslatorsModule(Sampling());
        Assert.Null(check(module));
        string? error = check(module[..(module.Length / 8 * 4)]);
        Assert.StartsWith("spirv-val: ", error);
    }
}

/// <summary>[Fact] skipped when spirv-val (SPIRV-Tools) is not installed.</summary>
public sealed class SpirvValidatorFactAttribute : FactAttribute
{
    public SpirvValidatorFactAttribute()
    {
        if (SpirvValidator.Find() == null)
        {
            Skip = "spirv-val not found (Windows: the Vulkan SDK; Linux: apt install spirv-tools; macOS: brew install spirv-tools)";
        }
    }
}
