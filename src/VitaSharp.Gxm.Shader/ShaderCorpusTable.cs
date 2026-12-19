using System.Globalization;
using System.Text;

namespace VitaSharp.Core.Gxm.Shader;

/// <summary>What the translator made of one GXP program, from the best to the worst.</summary>
public enum ShaderVerdict
{
    /// <summary>Translated without a warning into a SPIR-V module.</summary>
    Ok,
    /// <summary>Compiled, but the translator degraded something (an operand bank, a register, a sampler path).</summary>
    TranslatorWarning,
    /// <summary>Compiled, but an instruction (or an encoding of one) is not implemented: the program runs without it.</summary>
    UnsupportedInstruction,
    /// <summary>The translator's module is not valid, or its GLSL does not compile to one: the renderer cannot draw with it.</summary>
    InvalidSpirv,
    /// <summary>The translation threw: the draw is dropped.</summary>
    TranslateException,
}

/// <summary>One program of one title in the corpus table.</summary>
/// <param name="Title">the title folder the program was found in (title ID)</param>
/// <param name="Hash">the program hash (<see cref="GxpProgram.Hash"/>, the one the renderer and the F8 capture use)</param>
/// <param name="Stage">"vert" or "frag"</param>
/// <param name="Detail">the translator's warnings (sorted, "; "-joined) or the first error line</param>
/// <param name="NeedsGlsl">why the direct path to SPIR-V gives the program to the GLSL compiler ("device: reason" of each
/// device that does, when several were asked); empty when it writes the program itself</param>
public sealed record ShaderCorpusEntry(string Title, ulong Hash, string Stage, ShaderVerdict Verdict, string Detail, string NeedsGlsl = "");

/// <summary>
/// The table of static shader verdicts (<see cref="ShaderVerdict"/>), one line per (title, program): written by the
/// <c>shadercorpus</c> command over the installed titles and by the F8 capture (<c>shaders.tsv</c>) over the programs
/// the session registered, so the two compare with <c>shadercorpus compare</c>. Only hashes, verdicts and the
/// translator's warnings go in, never a program.
/// </summary>
public static class ShaderCorpusTable
{
    /// <summary>The table's header line.</summary>
    public const string Header = OldHeader + "\tneeds-glsl";

    /// <summary>The header of the tables written before the last column.</summary>
    private const string OldHeader = "title\thash\tstage\tverdict\tdetail";

    /// <summary>The kinds of device whose shaders differ (<see cref="ShaderGenerator.DeviceOptions"/>): a program may need the
    /// GLSL compiler on one of them only.</summary>
    public static readonly IReadOnlyList<(string Name, ShaderGenerator.DeviceOptions Options)> DeviceProfiles =
    [
        ("PC", new(true, false, ShaderGenerator.FarPlaneClip.ClipDistance, true, true, false, false, false, false)),
        ("Mali", new(true, false, ShaderGenerator.FarPlaneClip.Hardware, true, true, false, true, true, true)),
        ("Qualcomm", new(true, true, ShaderGenerator.FarPlaneClip.ClipDistance, true, true, false, false, false, false)),
    ];

    /// <summary>The verdict's name in the table.</summary>
    public static string Name(ShaderVerdict verdict) => verdict switch
    {
        ShaderVerdict.Ok => "ok",
        ShaderVerdict.TranslatorWarning => "warning",
        ShaderVerdict.UnsupportedInstruction => "unsupported-instruction",
        ShaderVerdict.InvalidSpirv => "invalid-spirv",
        ShaderVerdict.TranslateException => "translate-exception",
        _ => throw new ArgumentOutOfRangeException(nameof(verdict)),
    };

    /// <summary>The verdict of a name written by <see cref="Name"/>.</summary>
    public static ShaderVerdict Parse(string name)
    {
        foreach (ShaderVerdict verdict in Enum.GetValues<ShaderVerdict>())
        {
            if (Name(verdict) == name)
            {
                return verdict;
            }
        }

        throw new InvalidDataException($"unknown shader verdict '{name}'");
    }

    /// <summary>
    /// Translates one program as the renderer does with neutral hints and gives its verdict. <paramref name="compile"/>
    /// (GLSL, is vertex) returns null when the GLSL compiled to SPIR-V, else the compiler's error; null: the SPIR-V is
    /// not checked (no compiler at hand), the verdict is the translator's alone. <paramref name="devices"/>: the devices
    /// asked whether the program needs the GLSL compiler; null: this process's own options. <paramref name="checkModule"/>
    /// (null when the module is valid, else the error) judges the translator's own module, and <paramref name="compile"/>
    /// then only gets the programs without one; null: <paramref name="compile"/> gets every program.
    /// </summary>
    public static ShaderCorpusEntry Evaluate(string title, GxpProgram program, Func<string, bool, string?>? compile,
        IReadOnlyList<(string Name, ShaderGenerator.DeviceOptions Options)>? devices = null, Func<byte[], string?>? checkModule = null)
    {
        string stage = program.IsVertex ? "vert" : "frag";
        var hints = new ShaderHints(Enumerable.Repeat(0x0C000000u, 16).ToArray(), [], 0);
        GeneratedShader generated;
        string needsGlsl;
        try
        {
            generated = ShaderGenerator.Generate(program, hints, ShaderGenerator.CaptureDeviceOptions(), spirvDirect: devices == null || checkModule != null);
            needsGlsl = Clean(devices == null ? generated.GlslReason ?? "" : NeedsGlslOn(devices, program, hints));
        }
        catch (Exception ex)
        {
            return new ShaderCorpusEntry(title, program.Hash, stage, ShaderVerdict.TranslateException, Clean($"{ex.GetType().Name}: {ex.Message}"));
        }

        string warnings = Clean(string.Join("; ", generated.Warnings.Order(StringComparer.Ordinal)));
        string? error = checkModule != null && generated.Spirv is { } module ? checkModule(module) : compile?.Invoke(generated.Glsl, generated.IsVertex);
        if (error != null)
        {
            return new ShaderCorpusEntry(title, program.Hash, stage, ShaderVerdict.InvalidSpirv, Clean(FirstLine(error)), needsGlsl);
        }

        ShaderVerdict verdict = generated.UnsupportedInstructions.Count > 0
            ? ShaderVerdict.UnsupportedInstruction
            : generated.Warnings.Count > 0 ? ShaderVerdict.TranslatorWarning : ShaderVerdict.Ok;
        return new ShaderCorpusEntry(title, program.Hash, stage, verdict, warnings, needsGlsl);
    }

    private static string NeedsGlslOn(IReadOnlyList<(string Name, ShaderGenerator.DeviceOptions Options)> devices, GxpProgram program, ShaderHints hints)
    {
        var reasons = new List<string>();
        foreach ((string name, ShaderGenerator.DeviceOptions options) in devices)
        {
            if (ShaderGenerator.Generate(program, hints, options, spirvDirect: true).GlslReason is { } reason)
            {
                reasons.Add($"{name}: {reason}");
            }
        }

        return string.Join("; ", reasons);
    }

    /// <summary>"need the GLSL compiler: 3 of 20 programs (reason 2, other 1)".</summary>
    private static string NeedsGlslLine(IReadOnlyCollection<ShaderCorpusEntry> entries)
    {
        var reasons = entries.Where(e => e.NeedsGlsl.Length > 0).GroupBy(e => e.NeedsGlsl)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).Select(g => (Reason: g.Key, Count: g.Count())).ToList();
        string list = reasons.Count == 0 ? "" : $" ({string.Join(", ", reasons.Select(r => FormattableString.Invariant($"{r.Reason} {r.Count}")))})";
        return FormattableString.Invariant($"need the GLSL compiler: {reasons.Sum(r => r.Count)} of {entries.Count} programs{list}");
    }

    /// <summary>The table: the header, then one line per entry.</summary>
    public static void Write(string path, IEnumerable<ShaderCorpusEntry> entries)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (dir != null)
        {
            Directory.CreateDirectory(dir);
        }

        var sb = new StringBuilder();
        sb.Append(Header).Append('\n');
        foreach (ShaderCorpusEntry e in entries)
        {
            sb.Append(e.Title).Append('\t').Append(e.Hash.ToString("x16", CultureInfo.InvariantCulture)).Append('\t')
                .Append(e.Stage).Append('\t').Append(Name(e.Verdict)).Append('\t').Append(e.Detail).Append('\t').Append(e.NeedsGlsl).Append('\n');
        }

        File.WriteAllText(path, sb.ToString());
    }

    /// <summary>Reads a table written by <see cref="Write"/>.</summary>
    public static List<ShaderCorpusEntry> Read(string path)
    {
        var entries = new List<ShaderCorpusEntry>();
        string[] lines = File.ReadAllLines(path);
        if (lines.Length == 0 || (lines[0] != Header && lines[0] != OldHeader))
        {
            throw new InvalidDataException($"{path}: not a shader corpus table (header '{Header}')");
        }

        int columns = lines[0].Split('\t').Length;
        for (int i = 1; i < lines.Length; i++)
        {
            if (lines[i].Length == 0)
            {
                continue;
            }

            string[] cols = lines[i].Split('\t');
            if (cols.Length != columns)
            {
                throw new InvalidDataException($"{path}:{i + 1}: {cols.Length} columns, expected {columns}");
            }

            entries.Add(new ShaderCorpusEntry(cols[0], ulong.Parse(cols[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                cols[2], Parse(cols[3]), cols[4], columns > 5 ? cols[5] : ""));
        }

        return entries;
    }

    /// <summary>How many programs got each verdict, the empty ones left out: "ok 12, warning 2".</summary>
    public static string Counts(IReadOnlyCollection<ShaderCorpusEntry> entries)
    {
        var parts = new List<string>();
        foreach (ShaderVerdict verdict in Enum.GetValues<ShaderVerdict>())
        {
            int count = entries.Count(e => e.Verdict == verdict);
            if (count > 0)
            {
                parts.Add(FormattableString.Invariant($"{Name(verdict)} {count}"));
            }
        }

        return parts.Count == 0 ? "none" : string.Join(", ", parts);
    }

    /// <summary>The most programs of a verdict the capture report lists one by one.</summary>
    public const int ReportListMax = 20;

    /// <summary>
    /// The "Shaders" section of a capture's report.txt from its shaders.tsv (<paramref name="table"/>): the count of
    /// each verdict, then the programs that are not ok, the worst first (up to <see cref="ReportListMax"/> per verdict),
    /// and how to compare the table with a corpus. Empty when the capture has no table.
    /// </summary>
    public static List<string> ReportSection(string table)
    {
        var lines = new List<string>();
        if (!File.Exists(table))
        {
            return lines;
        }

        List<ShaderCorpusEntry> entries;
        try
        {
            entries = Read(table);
        }
        catch (Exception e) when (e is InvalidDataException or FormatException or IOException)
        {
            lines.Add($"Shaders ({Path.GetFileName(table)}): unreadable: {e.Message}");
            return lines;
        }

        lines.Add(FormattableString.Invariant($"Shaders ({Path.GetFileName(table)}): {entries.Count} distinct programs: {Counts(entries)}"));
        lines.Add("  " + NeedsGlslLine(entries));
        ShaderVerdict[] verdicts = Enum.GetValues<ShaderVerdict>();
        for (int v = verdicts.Length - 1; v > 0; v--)
        {
            var bad = entries.Where(e => e.Verdict == verdicts[v]).ToList();
            for (int i = 0; i < bad.Count && i < ReportListMax; i++)
            {
                ShaderCorpusEntry e = bad[i];
                lines.Add(FormattableString.Invariant($"  {Name(e.Verdict)} {e.Stage} {e.Hash:x16}: {(e.Detail.Length > 0 ? e.Detail : "-")}"));
            }

            if (bad.Count > ReportListMax)
            {
                lines.Add(FormattableString.Invariant($"  ... {bad.Count - ReportListMax} more {Name(verdicts[v])} programs in the table"));
            }
        }

        lines.Add("  compare with a corpus: VitaSharp.Desktop shadercorpus compare <corpus.tsv> " + Path.GetFileName(table));
        return lines;
    }

    /// <summary>The per-title summary: the program count and the count of each verdict, then the total.</summary>
    public static List<string> Summary(IReadOnlyList<ShaderCorpusEntry> entries)
    {
        ShaderVerdict[] verdicts = Enum.GetValues<ShaderVerdict>();
        var lines = new List<string>
        {
            "title\tprograms\t" + string.Join('\t', verdicts.Select(Name)),
        };
        foreach (IGrouping<string, ShaderCorpusEntry> title in entries.GroupBy(e => e.Title).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            lines.Add(SummaryLine(title.Key, title.ToList(), verdicts));
        }

        lines.Add(SummaryLine("total", entries, verdicts));
        int distinct = entries.Select(e => e.Hash).Distinct().Count();
        lines.Add($"distinct programs: {distinct}");
        lines.Add(NeedsGlslLine(entries));
        return lines;
    }

    private static string SummaryLine(string name, IReadOnlyCollection<ShaderCorpusEntry> entries, ShaderVerdict[] verdicts)
    {
        var sb = new StringBuilder();
        sb.Append(name).Append('\t').Append(entries.Count);
        foreach (ShaderVerdict verdict in verdicts)
        {
            sb.Append('\t').Append(entries.Count(e => e.Verdict == verdict));
        }

        return sb.ToString();
    }

    /// <summary>The difference between two tables, program by program (title + hash).</summary>
    /// <param name="Worse">the verdict got worse, or it stayed the same but new warnings appeared: (before, after)</param>
    /// <param name="Better">the verdict got better: (before, after)</param>
    /// <param name="Added">programs only in the new table</param>
    /// <param name="Removed">programs only in the old table</param>
    public sealed record Comparison(
        List<(ShaderCorpusEntry Before, ShaderCorpusEntry After)> Worse,
        List<(ShaderCorpusEntry Before, ShaderCorpusEntry After)> Better,
        List<ShaderCorpusEntry> Added,
        List<ShaderCorpusEntry> Removed);

    /// <summary>Compares the table of an older build (<paramref name="before"/>) with a newer one (<paramref name="after"/>).</summary>
    public static Comparison Compare(IReadOnlyList<ShaderCorpusEntry> before, IReadOnlyList<ShaderCorpusEntry> after)
    {
        var old = new Dictionary<(string, ulong), ShaderCorpusEntry>();
        foreach (ShaderCorpusEntry e in before)
        {
            old[(e.Title, e.Hash)] = e;
        }

        var result = new Comparison([], [], [], []);
        var seen = new HashSet<(string, ulong)>();
        foreach (ShaderCorpusEntry now in after)
        {
            seen.Add((now.Title, now.Hash));
            if (!old.TryGetValue((now.Title, now.Hash), out ShaderCorpusEntry? was))
            {
                result.Added.Add(now);
                continue;
            }

            if (now.Verdict > was.Verdict || (now.Verdict == was.Verdict && NewWarnings(was, now)))
            {
                result.Worse.Add((was, now));
            }
            else if (now.Verdict < was.Verdict)
            {
                result.Better.Add((was, now));
            }
        }

        foreach (ShaderCorpusEntry e in before)
        {
            if (!seen.Contains((e.Title, e.Hash)))
            {
                result.Removed.Add(e);
            }
        }

        return result;
    }

    /// <summary>A program with the same warning verdict now has a warning it did not have (another degraded operand).</summary>
    private static bool NewWarnings(ShaderCorpusEntry was, ShaderCorpusEntry now)
    {
        if (now.Verdict is not (ShaderVerdict.TranslatorWarning or ShaderVerdict.UnsupportedInstruction))
        {
            return false;
        }

        var previous = new HashSet<string>(was.Detail.Split("; ", StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
        foreach (string w in now.Detail.Split("; ", StringSplitOptions.RemoveEmptyEntries))
        {
            if (!previous.Contains(w))
            {
                return true;
            }
        }

        return false;
    }

    private static string FirstLine(string text)
    {
        int end = text.IndexOf('\n');
        return (end < 0 ? text : text[..end]).TrimEnd('\r');
    }

    /// <summary>A detail fits one table cell: no tab or line break.</summary>
    private static string Clean(string text) => text.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
}
