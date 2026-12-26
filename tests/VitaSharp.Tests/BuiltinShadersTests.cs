using Silk.NET.Shaderc;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// The renderer's own shaders come as SPIR-V embedded in the assembly: each one found by its name and with the bytes shaderc makes of today's GLSL. A failure here after a change to a built-in shader's GLSL means
/// the files must be written again (docs/notes/builtin-shaders.md).
/// </summary>
public sealed class BuiltinShadersTests
{
    private const string WriteAgain = ": run build/builtin-shaders (.ps1 or .sh)";

    private static string Folder => BuiltinShaderModules.Folder;

    /// <summary>Every shader the renderer can ask for has its module, and the F8 report's line counts them.</summary>
    [Fact]
    public void EveryVariantHasItsModule()
    {
        IReadOnlyList<BuiltinShader> variants = [.. BuiltinShaders.Variants()];
        long embedded = BuiltinShaders.Embedded;
        foreach (BuiltinShader shader in variants)
        {
            Assert.Equal(0x07230203u, BitConverter.ToUInt32(BuiltinShaders.Load(shader)));
        }

        // the totals are the process's: other tests may add to them meanwhile
        Assert.InRange(BuiltinShaders.Embedded, embedded + variants.Count, long.MaxValue);
        Assert.Matches(@"^built-in shaders: \d+ from the embedded SPIR-V, \d+ missing$", BuiltinShaders.Describe());
    }

    /// <summary>A built-in shader is its name: an edited GLSL whose files were not written again gives the module all the same.
    /// Nothing is compiled at run time.</summary>
    [Fact]
    public void AnEditedSourceStillGivesTheEmbeddedModule()
    {
        foreach (BuiltinShader shader in BuiltinShaderModules.Sources())
        {
            byte[] module = BuiltinShaders.Load(shader);
            Assert.Equal(module, BuiltinShaders.Load(shader with { Glsl = shader.Glsl + "\n// edited\n" }));
        }
    }

    /// <summary>A name, or a stage, without a module is an error that names the file, and is counted.</summary>
    [Fact]
    public void ANameWithoutAModuleIsAnError()
    {
        BuiltinShader shader = BuiltinShaders.MsaaLoadVertex;
        long missing = BuiltinShaders.Missing;
        InvalidOperationException name = Assert.Throws<InvalidOperationException>(() => BuiltinShaders.Load(shader with { Name = "absent" }));
        Assert.Contains("absent.vert.o0.spv", name.Message, StringComparison.Ordinal);
        InvalidOperationException stage = Assert.Throws<InvalidOperationException>(() => BuiltinShaders.Load(shader with { Stage = BuiltinShaderStage.Fragment }));
        Assert.Contains("msaa-load.frag.o0.spv", stage.Message, StringComparison.Ordinal);
        Assert.InRange(BuiltinShaders.Missing, missing + 2, long.MaxValue);
    }

    /// <summary>Parameters that share a name have the same GLSL (a 2X depth pack in a 4-sample image is the one of a
    /// 2-sample image), so the one module is right for all of them.</summary>
    [Fact]
    public void ShadersWithTheSameNameAreTheSame()
    {
        foreach (IGrouping<string, BuiltinShader> sameName in BuiltinShaders.Variants().GroupBy(shader => BuiltinShaders.FileName(shader)))
        {
            Assert.True(sameName.Distinct().Count() == 1, sameName.Key + " stands for different shaders");
        }
    }

    /// <summary>Compiled again now, every variant gives the embedded bytes.</summary>
    [ShadercFact]
    public void TheEmbeddedSpirvIsWhatShadercMakes()
    {
        using var compiler = new GlslCompiler(OptimizationLevel.Zero);
        foreach (BuiltinShader shader in BuiltinShaderModules.Sources())
        {
            byte[] now = BuiltinShaderModules.Compile(compiler, shader);
            Assert.True(now.AsSpan().SequenceEqual(BuiltinShaders.Load(shader)), BuiltinShaders.FileName(shader) + " differs from what shaderc makes now" + WriteAgain);
        }
    }

    /// <summary>One module for each shader, without optimisation: another level is a file nothing uses.</summary>
    [Fact]
    public void EveryModuleIsOfTheOneLevelInUse()
    {
        const string Prefix = "builtin-shaders/";
        string[] embedded = [.. typeof(BuiltinShaders).Assembly.GetManifestResourceNames().Where(name => name.StartsWith(Prefix, StringComparison.Ordinal)).Select(name => name[Prefix.Length..])];
        Assert.All(embedded.Concat(Directory.GetFiles(Folder, "*.spv").Select(path => Path.GetFileName(path))), file => Assert.EndsWith(".o0.spv", file, StringComparison.Ordinal));
        Assert.Equal(BuiltinShaders.All().Count, embedded.Length);
    }

    /// <summary>The folder holds the modules and the GLSL of today's shaders and no others.</summary>
    [Fact]
    public void TheFolderHasNoLeftoverFile()
    {
        IReadOnlyList<BuiltinShader> shaders = BuiltinShaders.All();
        IEnumerable<string> texts = shaders.Where(shader => shader.Glsl == null).Select(BuiltinShaders.SourceFileName);
        IEnumerable<string> expected = [.. shaders.Select(BuiltinShaders.FileName), .. texts, nameof(DepthShaders) + ".cs", BuiltinShaders.SourcesFile];
        Assert.Equal(expected.Order(StringComparer.Ordinal), Directory.GetFiles(Folder).Select(path => Path.GetFileName(path)).Order(StringComparer.Ordinal));
    }

    /// <summary>The emulator's own shaders are in one folder: no module anywhere else in the repository, and no GLSL anywhere
    /// else in the emulator (the translator of the games' shaders and the tests' GLSL do not count).</summary>
    [Fact]
    public void EveryOwnShaderIsInTheOneFolder()
    {
        string root = TestRepoRoot.Get();
        IEnumerable<string> modules = new[] { "src", "tests", "tools", "build", "docs" }.SelectMany(top => FilesOf(Path.Combine(root, top))).Where(path => path.EndsWith(".spv", StringComparison.Ordinal));
        string translator = Path.Combine(root, "src", "VitaSharp.Gxm.Shader") + Path.DirectorySeparatorChar;
        IEnumerable<string> texts = FilesOf(Path.Combine(root, "src")).Where(path => !path.StartsWith(translator, StringComparison.Ordinal) && File.ReadAllBytes(path).AsSpan().IndexOf("#version "u8) >= 0);
        string[] own = [.. modules.Concat(texts)];
        Assert.NotEmpty(own);
        Assert.Empty(own.Where(path => Path.GetDirectoryName(path) != Folder).Select(path => Path.GetRelativePath(root, path)));
    }

    /// <summary>The files under a folder, without what a build writes.</summary>
    private static IEnumerable<string> FilesOf(string folder) => !Directory.Exists(folder) ? [] :
        Directory.EnumerateFiles(folder).Concat(Directory.EnumerateDirectories(folder).Where(path => Path.GetFileName(path) is not ("bin" or "obj")).SelectMany(FilesOf));

    /// <summary>The modules were written from today's GLSL: the hashes recorded next to them are the sources'.</summary>
    [Fact]
    public void TheModulesAreOfTodaysSources()
    {
        IReadOnlyList<string> stale = BuiltinShaders.StaleSources(File.ReadAllText(Path.Combine(Folder, BuiltinShaders.SourcesFile)), BuiltinShaderModules.Sources());
        Assert.True(stale.Count == 0, "the GLSL changed and the modules were not written again: " + string.Join(", ", stale) + WriteAgain);
    }

    /// <summary>An edited source, a new shader and a removed one are each named; other line ends are not a change.</summary>
    [Fact]
    public void AChangedSourceIsNamed()
    {
        IReadOnlyList<BuiltinShader> shaders = BuiltinShaderModules.Sources();
        string recorded = BuiltinShaders.DescribeSources(shaders);
        Assert.Empty(BuiltinShaders.StaleSources(recorded, shaders));
        Assert.Empty(BuiltinShaders.StaleSources(recorded.ReplaceLineEndings("\r\n"), shaders));
        Assert.Empty(BuiltinShaders.StaleSources(recorded, shaders.Select(shader => shader with { Glsl = shader.Glsl!.ReplaceLineEndings("\r\n") })));

        Assert.Equal(["nan-scan.comp"], BuiltinShaders.StaleSources(recorded, shaders.Select(shader => shader.Name == BuiltinShaders.NanScan.Name ? shader with { Glsl = shader.Glsl + " " } : shader)));
        Assert.Equal(["added.vert"], BuiltinShaders.StaleSources(recorded, [.. shaders, shaders[0] with { Name = "added", Stage = BuiltinShaderStage.Vertex }]));
        Assert.Equal(["ge-draw.frag"], BuiltinShaders.StaleSources(recorded, shaders.Where(shader => BuiltinShaders.SourceFileName(shader) != "ge-draw.frag")));
    }
}
