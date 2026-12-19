using System.Buffers.Binary;
using VitaSharp.Core.Gxm.Shader;

namespace VitaSharp.Tests;

/// <summary>The frozen shader references (<see cref="FrozenShaders"/>): whole, of the programs the tests draw now, from
/// glslang, and only ever added to. None of it needs a GPU or a GLSL compiler.</summary>
public sealed class FrozenShadersTests : IDisposable
{
    private static readonly ShaderGenerator.DeviceOptions s_options = ShaderCorpusTable.DeviceProfiles[0].Options;

    /// <summary>Every family: the programs its tests draw and its active lines. The number only goes down with a line
    /// retired on purpose.</summary>
    private static readonly Dictionary<string, (FrozenShaders.Case[] Cases, int Active)> s_families = new(StringComparer.Ordinal)
    {
        ["flow"] = (SpirvDirectParityTests.FlowCases, 25),
        ["framebuffer"] = (SpirvDirectParityTests.FramebufferCases, 62),
        ["profiles"] = (SpirvDirectParityTests.ProfilesCases, 58),
        ["base"] = (SpirvDirectParityTests.BaseCases, 30),
        ["alu"] = (SpirvDirectParityTests.AluCases, 160),
        ["memory"] = (SpirvDirectParityTests.MemoryCases, 136),
        ["textures"] = (SpirvDirectParityTests.TextureCases, 67),
        ["colour"] = (SpirvDirectParityTests.ColourCases, 297),
        ["inputs"] = (SpirvDirectParityTests.InputCases, 15), // 13 attributes in five programs, and their fragment program
    };

    private static readonly byte[] s_gxp = RendererTextureTests.VertexGxp();
    private static readonly byte[] s_otherGxp = RendererTextureTests.SamplingFragmentGxp();
    private static readonly FrozenShaders.Case[] s_cases = [new("scene", "first", s_gxp), new("scene", "second", s_otherGxp)];
    private static readonly ShaderHints s_hints = new([], [], 0);

    private readonly string _folder = Directory.CreateTempSubdirectory("vitasharp-frozen-").FullName;

    public static TheoryData<string> Families => [.. s_families.Keys];

    private string Table => Path.Combine(_folder, "test.tsv");
    private string Pack => Path.Combine(_folder, "test.pack");

    public void Dispose() => TempFolder.DeleteQuietly(_folder);

    [Theory]
    [MemberData(nameof(Families))]
    public void TheFrozenModulesAreWholeAndOfTheProgramsOfToday(string family)
    {
        var frozen = FrozenShaders.Load(family);
        List<string> problems = frozen.Problems(s_families[family].Cases);
        Assert.True(problems.Count == 0, string.Join('\n', problems));
        Assert.Equal(s_families[family].Active, frozen.Rows.Count(row => row.State == FrozenShaders.Active));
    }

    [Fact]
    public void EveryFileBelongsToAFamily()
    {
        string[] expected = [.. s_families.Keys.SelectMany(family => new[] { family + ".pack", family + ".tsv" }).Concat(["base.programs.tsv", "alu.programs.tsv"]).Order(StringComparer.Ordinal)];
        string[] found = [.. Directory.GetFiles(FrozenShaders.Folder).Select(file => Path.GetFileName(file)).Order(StringComparer.Ordinal)];
        Assert.Equal(expected, found);
    }

    /// <summary>A SPIR-V header and one OpName, one OpNoLine and one OpCapability of <paramref name="capability"/>.</summary>
    private static byte[] Module(uint capability, uint generator = 0x000D000B)
    {
        uint[] words = [0x07230203, 0x00010000, generator, 2, 0, (3u << 16) | 5, 1, 0x61, (1u << 16) | 317, (2u << 16) | 17, capability];
        byte[] module = new byte[words.Length * sizeof(uint)];
        Buffer.BlockCopy(words, 0, module, 0, module.Length);
        return module;
    }

    private static GeneratedShader Shader(ulong optionsRead = 0) => new() { Glsl = "", IsVertex = false, OptionsRead = optionsRead };

    private static GxpProgram Program(byte[] gxp) => new(gxp, 0x81000000);

    /// <summary>Records <paramref name="cases"/> into the temporary folder; the scene is returned before it is kept.</summary>
    private FrozenShaders.Scene Record(FrozenShaders.Case[] cases, Func<GeneratedShader, byte[]> compile)
    {
        FrozenShaders.Scene scene = FrozenShaders.Load("test", _folder).SceneOf("scene", cases, s_options, compile);
        foreach (FrozenShaders.Case one in cases)
        {
            scene.Spirv(Program(one.Gxp), s_hints, Shader());
        }

        return scene;
    }

    private void RecordBoth()
    {
        uint capability = 1;
        Record(s_cases, _ => Module(capability++)).Keep();
        Assert.Empty(FrozenShaders.Load("test", _folder).Problems(s_cases));
    }

    private List<string> ProblemsAfter(Func<string[], IEnumerable<string>> edit)
    {
        RecordBoth();
        File.WriteAllLines(Table, edit(File.ReadAllLines(Table)));
        return FrozenShaders.Load("test", _folder).Problems(s_cases);
    }

    private static void AssertTold(string start, List<string> problems) =>
        Assert.Contains(problems, problem => problem.StartsWith(start, StringComparison.Ordinal));

    [Fact]
    public void AMissingModuleIsToldByItsCase()
    {
        List<string> problems = ProblemsAfter(lines => lines.Where(line => !line.Contains("\tsecond\t", StringComparison.Ordinal)));
        Assert.Contains("missing: scene / second", problems);
    }

    [Fact]
    public void AModuleNoTestDrawsIsToldAsLeftOver()
    {
        List<string> problems = ProblemsAfter(lines => lines.Select(line => line.Replace("\tsecond\t", "\tthird\t", StringComparison.Ordinal)));
        AssertTold("left over, no test draws it: scene / third", problems);
    }

    [Fact]
    public void AModuleOfAnOlderProgramIsTold()
    {
        RecordBoth();
        byte[] changed = [.. s_otherGxp];
        changed[^1] ^= 1;
        string problem = Assert.Single(FrozenShaders.Load("test", _folder).Problems([s_cases[0], s_cases[1] with { Gxp = changed }]));
        Assert.StartsWith("old, the program is ", problem, StringComparison.Ordinal);
    }

    [Fact]
    public void AModuleWithOtherBytesIsTold()
    {
        string sha = FrozenShaders.Sha(FrozenShaders.WithoutNames(Module(2)));
        List<string> problems = ProblemsAfter(lines => lines.Select(line => line.Replace(sha, new string('0', 64), StringComparison.Ordinal)));
        AssertTold("missing or corrupted, no module has its SHA-256: scene / second", problems);
        AssertTold("left over or corrupted, a module no line names", problems);
    }

    [Fact]
    public void ADamagedPackIsTold()
    {
        RecordBoth();
        byte[] bytes = File.ReadAllBytes(Pack);
        File.WriteAllBytes(Pack, bytes[..(bytes.Length / 2)]);
        List<string> problems = FrozenShaders.Load("test", _folder).Problems(s_cases);
        AssertTold("missing or corrupted, no module has its SHA-256", problems);
    }

    /// <summary>An origin or state nobody knows, and a retired line without its test.</summary>
    [Theory]
    [InlineData("glslang\tactive\t", "direct\tactive\t", "unknown origin")]
    [InlineData("glslang\tactive\t", "glslang\tdone\t", "unknown state")]
    [InlineData("glslang\tactive\t", "glslang\tretired\tgenerator 9; FrozenShadersTests.NoSuchTest: other rounding", "retired without")]
    public void ALineThatSaysNothingUsefulIsTold(string old, string changed, string expected)
    {
        AssertTold(expected, ProblemsAfter(lines => lines.Select(line => line.Replace(old, changed, StringComparison.Ordinal))));
    }

    [Fact]
    public void ALineTwiceIsTold() => AssertTold("repeated line", ProblemsAfter(lines => lines.Append(lines[^1])));

    /// <summary>A reference that came from the translator would be compared with itself: neither recorded nor accepted.</summary>
    [Fact]
    public void AModuleTheTranslatorWroteIsNoReference()
    {
        Assert.Contains("written by the translator, not by glslang: first", Record(s_cases, _ => Module(1, generator: 0)).Problems());
        Assert.Null(FrozenShaders.NotGlslang(Module(1)));
        GeneratedShader own = ShaderGenerator.Generate(Program(s_gxp), new ShaderHints([], [(0, 4, 9)], 0), s_options, spirvDirect: true);
        Assert.Equal("written by the translator, not by glslang", FrozenShaders.NotGlslang(own.Spirv!));
    }

    [Fact]
    public void TheRecorderOnlyAddsWhatIsMissing()
    {
        Record([s_cases[0]], _ => Module(1)).Keep();
        string first = File.ReadAllLines(Table)[1];
        Record(s_cases, _ => Module(1)).Keep(); // the same module for both: one copy in the pack
        Assert.Equal(first, File.ReadAllLines(Table)[1]);
        Assert.Empty(FrozenShaders.Load("test", _folder).Problems(s_cases));

        byte[] table = File.ReadAllBytes(Table);
        byte[] pack = File.ReadAllBytes(Pack);
        FrozenShaders.Scene changed = Record(s_cases, _ => Module(3));
        AssertTold("recorded with other bytes; a reference is never written again: scene / first", changed.Problems());
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(changed.Keep);
        Assert.Equal(table, File.ReadAllBytes(Table));
        Assert.Equal(pack, File.ReadAllBytes(Pack));
    }

    [Fact]
    public void TheCiNeverRecords()
    {
        Assert.False(FrozenShaders.Records(null, "true"));
        Assert.False(FrozenShaders.Records("", null));
        Assert.True(FrozenShaders.Records("record", null));
        Assert.Throws<InvalidOperationException>(() => FrozenShaders.Records("record", "true"));
        Assert.Throws<InvalidOperationException>(() => FrozenShaders.Records("all", null));
    }

    /// <summary>The renderer only logs what a translation throws, so the scene notes what it could not serve and what it was
    /// never asked for; options of another value ask for another module.</summary>
    [Fact]
    public void ASceneNotesWhatItCouldNotServeAndWhatNobodyAskedFor()
    {
        RecordBoth();
        FrozenShaders.Scene scene = FrozenShaders.Load("test", _folder).SceneOf("scene", s_cases, s_options, compile: null);
        Assert.NotNull(scene.Spirv(Program(s_gxp), s_hints, Shader()));
        Assert.Null(scene.Spirv(Program(s_gxp), s_hints, Shader(ShaderOptions.VertexStores)));
        Assert.Null(scene.Spirv(Program(RendererTextureTests.SamplingFragmentGxp(cube: true)), s_hints, Shader())); // no case of the scene
        List<string> problems = scene.Problems();
        Assert.Equal(3, problems.Count);
        AssertTold("missing: scene / first", problems);
        Assert.Contains("never served: scene / second", problems);
        AssertTold("left over, the scene did not ask for it: scene / second", problems);
    }

    /// <summary>The options are the references', and a feature they use that the GPU lacks is told instead of drawn wrong.</summary>
    [Fact]
    public void ASceneTellsWhatTheGpuLacks()
    {
        FrozenShaders.Scene scene = FrozenShaders.Load("test", _folder).SceneOf("scene", [s_cases[0]], s_options, _ => Module(1));
        Assert.Equal(s_options, scene.Pin(s_options with { VertexStores = false, FragmentStores = false }));
        scene.Spirv(Program(s_gxp), s_hints, Shader(ShaderOptions.VertexStores));
        Assert.Equal("the modules need VertexStores, which this GPU does not have", Assert.Single(scene.Problems()));
    }

    [Fact]
    public void TheNamesAreLeftOutAndNothingElse()
    {
        byte[] module = FrozenShaders.WithoutNames(Module(7));
        Assert.Equal(7 * sizeof(uint), module.Length);
        Assert.Equal(7u, BinaryPrimitives.ReadUInt32LittleEndian(module.AsSpan(6 * sizeof(uint))));
    }
}
