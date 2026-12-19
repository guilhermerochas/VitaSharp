using System.Buffers.Binary;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Io;
using VitaSharp.Desktop;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// The shader corpus (<see cref="ShaderCorpus"/>, the <c>shadercorpus</c> command): the static verdict of each
/// program, the local table, the per-title summary and the comparison of two tables (what got worse between two
/// builds). Every program here is synthetic (instruction words written for the test), never a game's.
/// </summary>
[Collection("guest")]
public sealed class ShaderCorpusTests
{
    /// <summary>The plain moves that write a vertex program's position (as in <see cref="ShaderFuzzTests"/>).</summary>
    private static readonly ulong[] s_position = [0x6081000460600003, 0x50C9000A20200180];
    /// <summary>A write to index register 5 (the bank has two): a degraded operand, the program still runs.</summary>
    private const ulong IndexWrite = 0x1A3B247670E1028A;
    /// <summary>An instruction of a reserved opcode group (bits 59-63 = 10110): the translator implements nothing for it.</summary>
    private const ulong IllegalOpcode = 0xB000000000000000;
    private const string UnsupportedWarning = "unhandled USSE op Illegal (B000000000000000)";

    private static readonly Func<string, bool, string?> s_compiles = (_, _) => null;

    /// <summary>A well-formed program file ("GXP\0", its size, the stage flag, the primary program at 0x100).</summary>
    private static byte[] ProgramBytes(ulong[] code, bool fragment, int claimedInstructions = -1)
    {
        byte[] d = new byte[0x100 + code.Length * 8];
        void W32(int o, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(o), v);
        W32(0, 0x00505847);
        W32(8, (uint)d.Length);
        if (fragment)
        {
            W32(0x14, GxpProgram.FlagFragment);
        }

        W32(0x3C, claimedInstructions < 0 ? (uint)code.Length : (uint)claimedInstructions);
        W32(0x40, 0x100 - 0x40);
        for (int i = 0; i < code.Length; i++)
        {
            W32(0x100 + i * 8, (uint)code[i]);
            W32(0x104 + i * 8, (uint)(code[i] >> 32));
        }
        return d;
    }

    private static GxpProgram Program(ulong[] code, bool fragment, int claimedInstructions = -1) =>
        new(ProgramBytes(code, fragment, claimedInstructions), 0x81000000);

    [Fact]
    public void PlainProgramIsOk()
    {
        ShaderCorpusEntry e = ShaderCorpusTable.Evaluate("TEST00001", Program(s_position, false), s_compiles);
        Assert.Equal(ShaderVerdict.Ok, e.Verdict);
        Assert.Equal("vert", e.Stage);
        Assert.Equal("", e.Detail);
    }

    [Fact]
    public void DegradedOperandIsATranslatorWarning()
    {
        ShaderCorpusEntry e = ShaderCorpusTable.Evaluate("TEST00001", Program([IndexWrite], true), s_compiles);
        Assert.Equal(ShaderVerdict.TranslatorWarning, e.Verdict);
        Assert.Equal("frag", e.Stage);
        Assert.Contains("write to index register", e.Detail);
    }

    /// <summary>The translator keeps the instructions it does not implement apart from the other warnings.</summary>
    [Fact]
    public void MissingInstructionIsUnsupported()
    {
        GeneratedShader generated = ShaderGenerator.Generate(Program([IllegalOpcode], true), new ShaderHints([], [], 0x00000000, false, 0));
        Assert.Contains(UnsupportedWarning, generated.UnsupportedInstructions);
        Assert.Contains(UnsupportedWarning, generated.Warnings);
        Assert.Empty(ShaderGenerator.Generate(Program([IndexWrite], true), new ShaderHints([], [], 0x00000000, false, 0)).UnsupportedInstructions);

        ShaderCorpusEntry e = ShaderCorpusTable.Evaluate("TEST00001", Program([IllegalOpcode], true), s_compiles);
        Assert.Equal(ShaderVerdict.UnsupportedInstruction, e.Verdict);
        Assert.Contains(UnsupportedWarning, e.Detail);
    }

    [Fact]
    public void GlslThatDoesNotCompileIsInvalidSpirv()
    {
        ShaderCorpusEntry e = ShaderCorpusTable.Evaluate("TEST00001", Program([IllegalOpcode], true),
            (_, _) => "ERROR: 0:12: 'x' : undeclared identifier\r\nERROR: 1 compilation errors.");
        // a program that does not compile is worse than one with a missing instruction: the renderer cannot draw it
        Assert.Equal(ShaderVerdict.InvalidSpirv, e.Verdict);
        Assert.Equal("ERROR: 0:12: 'x' : undeclared identifier", e.Detail);
    }

    [Fact]
    public void TranslationThatThrowsIsAnException()
    {
        // the header claims 1000 instructions in a program with one: the translator refuses it
        ShaderCorpusEntry e = ShaderCorpusTable.Evaluate("TEST00001", Program(s_position, false, 1000), s_compiles);
        Assert.Equal(ShaderVerdict.TranslateException, e.Verdict);
        Assert.StartsWith("InvalidDataException", e.Detail);
    }

    [ShadercFact]
    public void RealCompilerAcceptsTheTranslation()
    {
        using var compiler = new ShaderCompiler(null);
        ShaderCorpusEntry e = ShaderCorpusTable.Evaluate("TEST00001", Program(s_position, false),
            (glsl, vertex) => compiler.Compile(glsl, vertex, out string? error) == null ? error ?? "no SPIR-V" : null);
        Assert.Equal(ShaderVerdict.Ok, e.Verdict);
    }

    [Fact]
    public void TableRoundTripsAndKeepsOneLinePerProgram()
    {
        string dir = Path.Combine(Path.GetTempPath(), "vitasharp-shadercorpus-" + Guid.NewGuid().ToString("N"));
        try
        {
            string path = Path.Combine(dir, "t.tsv");
            ShaderCorpusEntry[] entries =
            [
                new("TEST00001", 0x0123456789ABCDEF, "vert", ShaderVerdict.Ok, ""),
                new("TEST00002", 0xFEDCBA9876543210, "frag", ShaderVerdict.TranslatorWarning, "a; b"),
            ];
            ShaderCorpusTable.Write(path, entries);
            Assert.Equal(ShaderCorpusTable.Header, File.ReadAllLines(path)[0]);
            Assert.Equal(entries, ShaderCorpusTable.Read(path));
            File.WriteAllText(path, "not a table\n");
            Assert.Throws<InvalidDataException>(() => ShaderCorpusTable.Read(path));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    /// <summary>The table says which programs the direct path gives to the GLSL compiler, on which device and why. A
    /// program with an instruction nobody implements is written all the same: the instruction is left out. So is the read of
    /// three coordinates without symbols, which was given to the GLSL compiler: a cube read. The relaxed half precision
    /// still needs it.</summary>
    [Fact]
    public void TheTableSaysWhichProgramsNeedGlslAndWhy()
    {
        ShaderCorpusEntry plain = ShaderCorpusTable.Evaluate("TEST00001", Program(s_position, false), s_compiles, ShaderCorpusTable.DeviceProfiles);
        Assert.Equal("", plain.NeedsGlsl);
        Assert.Equal("", ShaderCorpusTable.Evaluate("TEST00001", Program([IllegalOpcode], true), s_compiles).NeedsGlsl);
        Assert.Equal(["PC", "Mali", "Qualcomm"], ShaderCorpusTable.DeviceProfiles.Select(profile => profile.Name));

        // three coordinates and no symbols: a cube, on every device
        GxpProgram cube = new(TextureReadPrograms.Fragment([TextureReadPrograms.Smp(dimensions: 3)], halves: false), 0x81000000);
        GeneratedShader written = ShaderGenerator.Generate(cube, new ShaderHints(Enumerable.Repeat(0x0C000000u, 16).ToArray(), [], 0), ShaderGenerator.CaptureDeviceOptions(), spirvDirect: true);
        Assert.NotNull(written.Spirv);
        Assert.Null(written.GlslReason);
        ShaderCorpusEntry own = ShaderCorpusTable.Evaluate("TEST00001", cube, s_compiles);
        Assert.Equal((ShaderVerdict.Ok, "", ""), (own.Verdict, own.Detail, own.NeedsGlsl));
        ShaderCorpusEntry everywhere = ShaderCorpusTable.Evaluate("TEST00001", cube, s_compiles, ShaderCorpusTable.DeviceProfiles);
        Assert.Equal((ShaderVerdict.Ok, "", ""), (everywhere.Verdict, everywhere.Detail, everywhere.NeedsGlsl));

        GxpProgram halves = new(TextureReadPrograms.Fragment([TextureReadPrograms.Smp()], halves: true), 0x81000000);
        (string Name, ShaderGenerator.DeviceOptions Options)[] relaxed = [.. ShaderCorpusTable.DeviceProfiles.Select(profile => (profile.Name, profile.Options with { RelaxHalfPrecision = true }))];
        Assert.Equal("PC: half precision; Mali: half precision; Qualcomm: half precision", ShaderCorpusTable.Evaluate("TEST00001", halves, s_compiles, relaxed).NeedsGlsl);
    }

    /// <summary>The column is counted in the summary and the report, and the tables written before it still read.</summary>
    [Fact]
    public void TheProgramsThatNeedGlslAreCountedAndOldTablesStillRead()
    {
        ShaderCorpusEntry[] entries =
        [
            new("TEST00001", 1, "vert", ShaderVerdict.Ok, ""),
            new("TEST00001", 2, "frag", ShaderVerdict.Ok, "", "a reason"),
            new("TEST00002", 3, "frag", ShaderVerdict.TranslatorWarning, "w", "another"),
            new("TEST00002", 2, "frag", ShaderVerdict.Ok, "", "a reason"),
        ];
        string expected = "need the GLSL compiler: 3 of 4 programs (a reason 2, another 1)";
        Assert.Equal(expected, ShaderCorpusTable.Summary(entries)[^1]);
        Assert.Equal("need the GLSL compiler: 0 of 1 programs", ShaderCorpusTable.Summary(entries[..1])[^1]);

        string path = Path.Combine(Path.GetTempPath(), "vitasharp-shadercorpus-" + Guid.NewGuid().ToString("N") + ".tsv");
        try
        {
            ShaderCorpusTable.Write(path, entries);
            Assert.Equal(entries, ShaderCorpusTable.Read(path));
            Assert.Contains("  " + expected, ShaderCorpusTable.ReportSection(path));

            File.WriteAllText(path, "title\thash\tstage\tverdict\tdetail\nTEST00001\t0000000000000001\tvert\tok\tb\n");
            Assert.Equal([new ShaderCorpusEntry("TEST00001", 1, "vert", ShaderVerdict.Ok, "b")], ShaderCorpusTable.Read(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void DetailWithTabsAndLineBreaksStaysInOneCell()
    {
        ShaderCorpusEntry e = ShaderCorpusTable.Evaluate("TEST00001", Program([IllegalOpcode], true), (_, _) => "a\tb\rc");
        Assert.Equal("a b c", e.Detail);
    }

    [Fact]
    public void SummaryCountsEachVerdictPerTitle()
    {
        ShaderCorpusEntry[] entries =
        [
            new("TEST00001", 1, "vert", ShaderVerdict.Ok, ""),
            new("TEST00001", 2, "frag", ShaderVerdict.InvalidSpirv, "e"),
            new("TEST00002", 1, "vert", ShaderVerdict.Ok, ""),
            new("TEST00002", 3, "frag", ShaderVerdict.UnsupportedInstruction, "u"),
        ];
        List<string> summary = ShaderCorpusTable.Summary(entries);
        Assert.Equal("title\tprograms\tok\twarning\tunsupported-instruction\tinvalid-spirv\ttranslate-exception", summary[0]);
        Assert.Equal("TEST00001\t2\t1\t0\t0\t1\t0", summary[1]);
        Assert.Equal("TEST00002\t2\t1\t0\t1\t0\t0", summary[2]);
        Assert.Equal("total\t4\t2\t0\t1\t1\t0", summary[3]);
        Assert.Equal("distinct programs: 3", summary[4]);
    }

    [Fact]
    public void CompareListsWhatGotWorseBetterNewAndGone()
    {
        ShaderCorpusEntry[] before =
        [
            new("TEST00001", 1, "vert", ShaderVerdict.Ok, ""),
            new("TEST00001", 2, "frag", ShaderVerdict.TranslatorWarning, "a"),
            new("TEST00001", 3, "frag", ShaderVerdict.InvalidSpirv, "e"),
            new("TEST00001", 4, "frag", ShaderVerdict.TranslatorWarning, "a; b"),
            new("TEST00001", 5, "frag", ShaderVerdict.Ok, ""),
            new("TEST00002", 1, "vert", ShaderVerdict.Ok, ""),
        ];
        ShaderCorpusEntry[] after =
        [
            new("TEST00001", 1, "vert", ShaderVerdict.UnsupportedInstruction, "u"), // worse verdict
            new("TEST00001", 2, "frag", ShaderVerdict.TranslatorWarning, "a; c"),   // same verdict, a new warning
            new("TEST00001", 3, "frag", ShaderVerdict.Ok, ""),                      // better
            new("TEST00001", 4, "frag", ShaderVerdict.TranslatorWarning, "a"),      // fewer warnings: not worse
            new("TEST00001", 6, "vert", ShaderVerdict.Ok, ""),                      // new
            new("TEST00002", 1, "vert", ShaderVerdict.Ok, ""),                      // same
        ];
        ShaderCorpusTable.Comparison diff = ShaderCorpusTable.Compare(before, after);
        Assert.Equal([1UL, 2UL], diff.Worse.Select(w => w.After.Hash).ToArray());
        Assert.Equal(ShaderVerdict.Ok, diff.Worse[0].Before.Verdict);
        Assert.Equal([3UL], diff.Better.Select(b => b.After.Hash).ToArray());
        Assert.Equal([6UL], diff.Added.Select(a => a.Hash).ToArray());
        Assert.Equal([5UL], diff.Removed.Select(r => r.Hash).ToArray());
    }

    /// <summary>The same program in two titles counts in both (a title's summary is complete); the program hash is the
    /// same key in both tables, so a build that changes one title's verdict shows under that title only.</summary>
    [Fact]
    public void CompareKeysByTitleAndHash()
    {
        ShaderCorpusEntry[] before = [new("TEST00001", 1, "vert", ShaderVerdict.Ok, ""), new("TEST00002", 1, "vert", ShaderVerdict.Ok, "")];
        ShaderCorpusEntry[] after = [new("TEST00001", 1, "vert", ShaderVerdict.Ok, ""), new("TEST00002", 1, "vert", ShaderVerdict.InvalidSpirv, "e")];
        ShaderCorpusTable.Comparison diff = ShaderCorpusTable.Compare(before, after);
        Assert.Single(diff.Worse);
        Assert.Equal("TEST00002", diff.Worse[0].After.Title);
    }

    /// <summary>The scan reads the titles of every application folder of the firmware's layout (installed, game card,
    /// system, updates) under the file system root, and keeps the programs only when asked, by hash.</summary>
    [Fact]
    public void ScanFindsEveryTitleFolderOfTheLayout()
    {
        string root = Path.Combine(Path.GetTempPath(), "vitasharp-shadercorpus-" + Guid.NewGuid().ToString("N"));
        try
        {
            byte[] vertex = ProgramBytes(s_position, false);
            byte[] unsupported = ProgramBytes([IllegalOpcode], true);
            string app = FirmwareLayout.Applications.Host(root, "TEST00001");
            Directory.CreateDirectory(Path.Combine(app, "shaders"));
            File.WriteAllBytes(Path.Combine(app, "shaders", "a.gxp"), vertex);
            File.WriteAllBytes(Path.Combine(app, "shaders", "b.gxp"), unsupported);
            string patch = FirmwareLayout.Patches.Host(root, "TEST00001");
            Directory.CreateDirectory(patch);
            File.WriteAllBytes(Path.Combine(patch, "c.gxp"), unsupported);
            string card = FirmwareLayout.GameCardApplications.Host(root, "TEST00002");
            Directory.CreateDirectory(card);
            File.WriteAllBytes(Path.Combine(card, "d.gxp"), vertex);
            string keep = Path.Combine(root, "kept");
            var log = new List<string>();

            List<ShaderCorpusEntry> entries = ShaderCorpus.Scan(root, s_compiles, keep, log.Add);

            Assert.Equal(4, entries.Count);
            Assert.Equal(3, entries.Count(e => e.Title == "TEST00001"));
            Assert.Equal(2, entries.Count(e => e.Verdict == ShaderVerdict.UnsupportedInstruction));
            Assert.Single(entries, e => e.Title == "TEST00002" && e.Verdict == ShaderVerdict.Ok);
            Assert.Equal(3, log.Count);
            Assert.Equal(2, Directory.GetFiles(keep, "*.gxp").Length);
            Assert.True(File.Exists(Path.Combine(keep, $"{new GxpProgram(vertex, 0).Hash:x16}.gxp")));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
