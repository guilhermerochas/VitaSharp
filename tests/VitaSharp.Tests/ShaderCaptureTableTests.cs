using System.Buffers.Binary;
using VitaSharp.Core.Capture;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Desktop;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// The F8 capture's shaders.tsv (<see cref="SessionCapture.WriteShaders"/>): every distinct program the session
/// registered, in the table format of the shadercorpus command, so <c>shadercorpus compare &lt;corpus&gt;
/// shaders.tsv</c> works on it, and its "Shaders" section in report.txt. Every program is synthetic (instruction words
/// written for the test), never a game's.
/// </summary>
[Collection("guest")]
public sealed class ShaderCaptureTableTests : IDisposable
{
    /// <summary>The plain moves that write a vertex program's position (as in <see cref="ShaderCorpusTests"/>).</summary>
    private static readonly ulong[] s_position = [0x6081000460600003, 0x50C9000A20200180];
    /// <summary>A write to index register 5 (the bank has two): a degraded operand.</summary>
    private const ulong IndexWrite = 0x1A3B247670E1028A;
    /// <summary>An instruction of a reserved opcode group: the translator implements nothing for it.</summary>
    private const ulong IllegalOpcode = 0xB000000000000000;

    private static readonly Func<string, bool, string?> s_compiles = (_, _) => null;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vs_shadertsv_" + Guid.NewGuid().ToString("N"));

    public ShaderCaptureTableTests()
    {
        GxmProgramInfo.Clear();
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        GxmProgramInfo.Clear();
        Directory.Delete(_dir, true);
    }

    private static GxpProgram Program(ulong[] code, bool fragment, uint address)
    {
        byte[] d = new byte[0x100 + code.Length * 8];
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(0), 0x00505847);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(8), (uint)d.Length);
        if (fragment)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(0x14), GxpProgram.FlagFragment);
        }

        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(0x3C), (uint)code.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(0x40), 0x100 - 0x40);
        for (int i = 0; i < code.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(0x100 + i * 8), (uint)code[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(0x104 + i * 8), (uint)(code[i] >> 32));
        }

        return new GxpProgram(d, address);
    }

    /// <summary>Registers the session's programs: the vertex one twice (another address, as a streamed level part
    /// registers it again), a degraded fragment one and an unsupported fragment one.</summary>
    private static (GxpProgram Vertex, GxpProgram Warning, GxpProgram Unsupported) RegisterSession()
    {
        GxpProgram vertex = Program(s_position, false, 0x81000000);
        GxpProgram warning = Program([IndexWrite], true, 0x81001000);
        GxpProgram unsupported = Program([IllegalOpcode], true, 0x81002000);
        GxmProgramInfo.RegisterForTest(0x81000000, vertex);
        GxmProgramInfo.RegisterForTest(0x81003000, Program(s_position, false, 0x81003000));
        GxmProgramInfo.RegisterForTest(0x81001000, warning);
        GxmProgramInfo.RegisterForTest(0x81002000, unsupported);
        return (vertex, warning, unsupported);
    }

    [Fact]
    public void DistinctProgramsListEachContentOnceByHash()
    {
        (GxpProgram vertex, GxpProgram warning, GxpProgram unsupported) = RegisterSession();

        List<GxpProgram> programs = GxmProgramInfo.DistinctPrograms();

        Assert.Equal(3, programs.Count);
        Assert.Equal(new[] { vertex.Hash, warning.Hash, unsupported.Hash }.Order(), programs.Select(p => p.Hash));
    }

    [Fact]
    public void CaptureWritesTheSessionProgramsInTheCorpusTableFormat()
    {
        (GxpProgram vertex, GxpProgram warning, GxpProgram unsupported) = RegisterSession();
        string path = Path.Combine(_dir, SessionCapture.ShadersFile);

        string summary = SessionCapture.WriteShaders(path, "TEST00001", s_compiles, CancellationToken.None);

        List<ShaderCorpusEntry> entries = ShaderCorpusTable.Read(path);
        Assert.Equal(3, entries.Count);
        Assert.All(entries, e => Assert.Equal("TEST00001", e.Title));
        Assert.Equal(ShaderVerdict.Ok, entries.Single(e => e.Hash == vertex.Hash).Verdict);
        Assert.Equal("vert", entries.Single(e => e.Hash == vertex.Hash).Stage);
        Assert.Equal(ShaderVerdict.TranslatorWarning, entries.Single(e => e.Hash == warning.Hash).Verdict);
        Assert.Equal(ShaderVerdict.UnsupportedInstruction, entries.Single(e => e.Hash == unsupported.Hash).Verdict);
        Assert.StartsWith("shaders.tsv 3 distinct programs (ok 1, warning 1, unsupported-instruction 1), SPIR-V checked", summary);
        Assert.DoesNotContain("cut short", summary);
    }

    [Fact]
    public void ProgramWhoseGlslFailsIsInvalidSpirvAndWithoutCompilerTheCheckIsSaid()
    {
        RegisterSession();
        string path = Path.Combine(_dir, SessionCapture.ShadersFile);

        SessionCapture.WriteShaders(path, "TEST00001", (_, vertex) => vertex ? "ERROR: shader.vert:1: 'x' : undeclared identifier\nmore" : null, CancellationToken.None);
        ShaderCorpusEntry failed = ShaderCorpusTable.Read(path).Single(e => e.Stage == "vert");
        Assert.Equal(ShaderVerdict.InvalidSpirv, failed.Verdict);
        Assert.Equal("ERROR: shader.vert:1: 'x' : undeclared identifier", failed.Detail);

        string uncheckedSummary = SessionCapture.WriteShaders(path, "", null, CancellationToken.None);
        Assert.Contains("SPIR-V not checked", uncheckedSummary);
        Assert.All(ShaderCorpusTable.Read(path), e => Assert.Equal("NOTITLE", e.Title));
    }

    [Fact]
    public void ClosingWindowCutsTheTableShortAndSaysSo()
    {
        RegisterSession();
        string path = Path.Combine(_dir, SessionCapture.ShadersFile);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        string summary = SessionCapture.WriteShaders(path, "TEST00001", s_compiles, cancelled.Token);

        Assert.Empty(ShaderCorpusTable.Read(path));
        Assert.Contains("cut short at 0 of 3", summary);
    }

    /// <summary>The capture's check compiler (the renderer's shaderc) accepts the translation, and its compilations stay
    /// out of the process counters the input-wait monitor reads as "the game is loading shaders".</summary>
    [ShadercFact]
    public void RealCheckCompilerAcceptsTheTranslationAndIsNotCounted()
    {
        RegisterSession();
        string path = Path.Combine(_dir, SessionCapture.ShadersFile);
        using ShaderCompiler compiler = ShaderCompiler.ForChecks();

        SessionCapture.WriteShaders(path, "TEST00001", compiler.CompileError, CancellationToken.None);

        Assert.Equal(ShaderVerdict.Ok, ShaderCorpusTable.Read(path).Single(e => e.Stage == "vert").Verdict);
        Assert.False(compiler.CountsCompilations);
        using var renderers = new ShaderCompiler(null);
        Assert.True(renderers.CountsCompilations);
    }

    /// <summary>The capture's table compares directly with a corpus of the same title: what got worse, by program.</summary>
    [Fact]
    public void CaptureTableComparesWithACorpusTable()
    {
        (GxpProgram vertex, GxpProgram warning, GxpProgram unsupported) = RegisterSession();
        string capture = Path.Combine(_dir, SessionCapture.ShadersFile);
        SessionCapture.WriteShaders(capture, "TEST00001", s_compiles, CancellationToken.None);
        string corpus = Path.Combine(_dir, "corpus.tsv");
        ShaderCorpusTable.Write(corpus,
        [
            new ShaderCorpusEntry("TEST00001", vertex.Hash, "vert", ShaderVerdict.TranslatorWarning, "old warning"),
            new ShaderCorpusEntry("TEST00001", unsupported.Hash, "frag", ShaderVerdict.Ok, ""),
            new ShaderCorpusEntry("TEST00001", 0x1234, "frag", ShaderVerdict.Ok, ""),
            new ShaderCorpusEntry("TEST00002", warning.Hash, "frag", ShaderVerdict.Ok, ""),
        ]);

        ShaderCorpusTable.Comparison diff = ShaderCorpusTable.Compare(ShaderCorpusTable.Read(corpus), ShaderCorpusTable.Read(capture));

        Assert.Equal(unsupported.Hash, Assert.Single(diff.Worse).After.Hash);
        Assert.Equal(vertex.Hash, Assert.Single(diff.Better).After.Hash);
        Assert.Equal(warning.Hash, Assert.Single(diff.Added).Hash);
        Assert.Equal(2, diff.Removed.Count);
        // the command itself: exit 2 when anything got worse
        Assert.Equal(2, ShaderCorpus.Run(["compare", corpus, capture]));
    }

    [Fact]
    public void ReportHasAShadersSectionWithTheProgramsThatAreNotOk()
    {
        (_, GxpProgram warning, GxpProgram unsupported) = RegisterSession();
        SessionCapture.WriteShaders(Path.Combine(_dir, SessionCapture.ShadersFile), "TEST00001", s_compiles, CancellationToken.None);

        string report = CaptureAnalyzer.Analyze(_dir, quiet: true);

        Assert.Contains("Shaders (shaders.tsv): 3 distinct programs: ok 1, warning 1, unsupported-instruction 1", report);
        Assert.Contains($"  unsupported-instruction frag {unsupported.Hash:x16}: ", report);
        Assert.Contains($"  warning frag {warning.Hash:x16}: ", report);
        Assert.Contains("shadercorpus compare <corpus.tsv> shaders.tsv", report);
        // the worst verdict first
        Assert.True(report.IndexOf("  unsupported-instruction frag", StringComparison.Ordinal) < report.IndexOf("  warning frag", StringComparison.Ordinal));
    }

    [Fact]
    public void ReportListsAtMostTheLimitPerVerdictAndSaysTheRest()
    {
        string table = Path.Combine(_dir, SessionCapture.ShadersFile);
        var entries = new List<ShaderCorpusEntry>();
        for (int i = 0; i < ShaderCorpusTable.ReportListMax + 3; i++)
        {
            entries.Add(new ShaderCorpusEntry("TEST00001", (ulong)i + 1, "frag", ShaderVerdict.TranslatorWarning, "w"));
        }

        ShaderCorpusTable.Write(table, entries);

        List<string> lines = ShaderCorpusTable.ReportSection(table);

        Assert.Equal(ShaderCorpusTable.ReportListMax, lines.Count(l => l.StartsWith("  warning frag", StringComparison.Ordinal)));
        Assert.Contains("  ... 3 more warning programs in the table", lines);
    }

    [Fact]
    public void ReportWithoutTableHasNoSectionAndABrokenTableIsSaidUnreadable()
    {
        string table = Path.Combine(_dir, SessionCapture.ShadersFile);
        Assert.Empty(ShaderCorpusTable.ReportSection(table));

        File.WriteAllText(table, "not a table\n");
        Assert.StartsWith("Shaders (shaders.tsv): unreadable: ", Assert.Single(ShaderCorpusTable.ReportSection(table)));
    }
}
