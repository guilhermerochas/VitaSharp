using System.Globalization;
using System.Text;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Io;
using VitaSharp.Core.Package;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Desktop;

/// <summary>What the translator made of one GXP program, from the best to the worst.</summary>
public enum ShaderVerdict
{
    /// <summary>Translated without a warning and the GLSL compiled to SPIR-V.</summary>
    Ok,
    /// <summary>Compiled, but the translator degraded something (an operand bank, a register, a sampler path).</summary>
    TranslatorWarning,
    /// <summary>Compiled, but an instruction (or an encoding of one) is not implemented: the program runs without it.</summary>
    UnsupportedInstruction,
    /// <summary>The GLSL the translator wrote does not compile to SPIR-V: the renderer cannot draw with it.</summary>
    InvalidSpirv,
    /// <summary>The translation threw: the draw is dropped.</summary>
    TranslateException,
}

/// <summary>One program of one title in the corpus table.</summary>
/// <param name="Title">the title folder the program was found in (title ID)</param>
/// <param name="Hash">the program hash (<see cref="GxpProgram.Hash"/>, the one the renderer and the F8 capture use)</param>
/// <param name="Stage">"vert" or "frag"</param>
/// <param name="Detail">the translator's warnings (sorted, "; "-joined) or the first error line</param>
public sealed record ShaderCorpusEntry(string Title, ulong Hash, string Stage, ShaderVerdict Verdict, string Detail);

/// <summary>
/// The shader corpus: every GXP program of every installed title, translated and given a static verdict
/// (<see cref="ShaderVerdict"/>), kept as a local table (title, hash, stage, verdict, detail) outside the repository:
/// the programs belong to the games' studios, so only hashes and verdicts are written, never the programs (unless
/// --keep-gxp, which keeps them in the same local folder). Two tables from two builds compare program by program:
/// what got worse between two versions of the translator, without playing.
/// </summary>
public static class ShaderCorpus
{
    /// <summary>The table's header line.</summary>
    public const string Header = "title\thash\tstage\tverdict\tdetail";

    /// <summary>The folders whose entries are titles with GXP programs: the firmware's, the installed and the game card's
    /// applications and their updates (an update's files replace the application's, programs included).</summary>
    public static readonly IReadOnlyList<FirmwareFolder> Sources =
    [
        .. FirmwareLayout.LaunchableApplications, FirmwareLayout.Patches, FirmwareLayout.GameCardPatches,
    ];

    /// <summary>The default folder of the tables: VitaSharpTools/shader-corpus under the user's local application data
    /// (Windows %LOCALAPPDATA%, Linux $XDG_DATA_HOME or ~/.local/share, macOS ~/Library/Application Support).</summary>
    public static string DefaultFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VitaSharpTools", "shader-corpus");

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
    /// (GLSL, is vertex) returns null when the GLSL compiled to SPIR-V, else the compiler's error.
    /// </summary>
    public static ShaderCorpusEntry Evaluate(string title, GxpProgram program, Func<string, bool, string?> compile)
    {
        string stage = program.IsVertex ? "vert" : "frag";
        GeneratedShader generated;
        try
        {
            generated = ShaderGenerator.Generate(program, new ShaderHints(Enumerable.Repeat(0x0C000000u, 16).ToArray(), [], 0));
        }
        catch (Exception ex)
        {
            return new ShaderCorpusEntry(title, program.Hash, stage, ShaderVerdict.TranslateException, Clean($"{ex.GetType().Name}: {ex.Message}"));
        }

        string warnings = Clean(string.Join("; ", generated.Warnings.Order(StringComparer.Ordinal)));
        string? error = compile(generated.Glsl, generated.IsVertex);
        if (error != null)
        {
            return new ShaderCorpusEntry(title, program.Hash, stage, ShaderVerdict.InvalidSpirv, Clean(FirstLine(error)));
        }

        ShaderVerdict verdict = generated.UnsupportedInstructions.Count > 0
            ? ShaderVerdict.UnsupportedInstruction
            : generated.Warnings.Count > 0 ? ShaderVerdict.TranslatorWarning : ShaderVerdict.Ok;
        return new ShaderCorpusEntry(title, program.Hash, stage, verdict, warnings);
    }

    /// <summary>
    /// Every program of every title under <paramref name="fsRoot"/> (the emulated file system's root), in title then
    /// file order, one entry per (title, program). <paramref name="keepGxpDir"/>: also keep each distinct program as
    /// &lt;hash&gt;.gxp there (local only). <paramref name="log"/> gets one line per title.
    /// </summary>
    public static List<ShaderCorpusEntry> Scan(string fsRoot, Func<string, bool, string?> compile, string? keepGxpDir, Action<string> log)
    {
        var entries = new List<ShaderCorpusEntry>();
        foreach (FirmwareFolder source in Sources)
        {
            string folder = source.Host(fsRoot);
            if (!Directory.Exists(folder))
            {
                continue;
            }

            string[] titles = Directory.GetDirectories(folder);
            Array.Sort(titles, StringComparer.Ordinal);
            foreach (string titleDir in titles)
            {
                string title = Path.GetFileName(titleDir);
                byte[]? klicensee = null;
                string work = Path.Combine(titleDir, "sce_sys", "package", "work.bin");
                if (File.Exists(work))
                {
                    klicensee = PkgInstaller.ReadKlicensee(work);
                }

                List<GxpProgram> programs = GxpScanner.ScanDirectory(titleDir, klicensee, out GxpScanner.Stats stats);
                foreach (GxpProgram program in programs)
                {
                    entries.Add(Evaluate(title, program, compile));
                    if (keepGxpDir != null)
                    {
                        Directory.CreateDirectory(keepGxpDir);
                        string file = Path.Combine(keepGxpDir, $"{program.Hash:x16}.gxp");
                        if (!File.Exists(file))
                        {
                            File.WriteAllBytes(file, program.Data);
                        }
                    }
                }

                log($"{source.Guest(title)}: {programs.Count} programs ({stats.Files} files, {stats.Invalid} invalid GXP blocks skipped)");
            }
        }

        return entries;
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
                .Append(e.Stage).Append('\t').Append(Name(e.Verdict)).Append('\t').Append(e.Detail).Append('\n');
        }

        File.WriteAllText(path, sb.ToString());
    }

    /// <summary>Reads a table written by <see cref="Write"/>.</summary>
    public static List<ShaderCorpusEntry> Read(string path)
    {
        var entries = new List<ShaderCorpusEntry>();
        string[] lines = File.ReadAllLines(path);
        if (lines.Length == 0 || lines[0] != Header)
        {
            throw new InvalidDataException($"{path}: not a shader corpus table (header '{Header}')");
        }

        for (int i = 1; i < lines.Length; i++)
        {
            if (lines[i].Length == 0)
            {
                continue;
            }

            string[] cols = lines[i].Split('\t');
            if (cols.Length != 5)
            {
                throw new InvalidDataException($"{path}:{i + 1}: {cols.Length} columns, expected 5");
            }

            entries.Add(new ShaderCorpusEntry(cols[0], ulong.Parse(cols[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                cols[2], Parse(cols[3]), cols[4]));
        }

        return entries;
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

    /// <summary>
    /// The command: <c>shadercorpus [--out=&lt;table.tsv&gt;] [--keep-gxp]</c> scans the installed titles of the data
    /// folder (--data / VITASHARP_DATA, read only) and writes the table and its summary;
    /// <c>shadercorpus compare &lt;old.tsv&gt; &lt;new.tsv&gt;</c> lists what got worse (exit 2 when anything did).
    /// </summary>
    public static int Run(string[] args)
    {
        if (args.Length >= 1 && args[0] == "compare")
        {
            if (args.Length < 3)
            {
                Console.Error.WriteLine("usage: shadercorpus compare <old.tsv> <new.tsv>");
                return 1;
            }

            return RunCompare(args[1], args[2]);
        }

        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        string table = args.FirstOrDefault(a => a.StartsWith("--out=", StringComparison.Ordinal))?["--out=".Length..]
            ?? Path.Combine(DefaultFolder, stamp + ".tsv");
        string? keepGxp = args.Contains("--keep-gxp") ? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(table))!, "gxp") : null;
        using var compiler = new ShaderCompiler(null);
        List<ShaderCorpusEntry> entries = Scan(Program.FsRoot, (glsl, vertex) => compiler.Compile(glsl, vertex, out string? error) == null ? error ?? "no SPIR-V" : null,
            keepGxp, Console.WriteLine);
        Write(table, entries);
        List<string> summary = Summary(entries);
        string summaryPath = Path.ChangeExtension(table, ".summary.tsv");
        File.WriteAllText(summaryPath, string.Join('\n', summary) + "\n");
        foreach (string line in summary)
        {
            Console.WriteLine(line);
        }

        Console.WriteLine($"table: {table}");
        Console.WriteLine($"summary: {summaryPath}");
        return 0;
    }

    private static int RunCompare(string oldPath, string newPath)
    {
        Comparison diff = Compare(Read(oldPath), Read(newPath));
        foreach ((ShaderCorpusEntry before, ShaderCorpusEntry after) in diff.Worse)
        {
            Console.WriteLine($"WORSE\t{after.Title}\t{after.Hash:x16}\t{after.Stage}\t{Name(before.Verdict)} -> {Name(after.Verdict)}\t{after.Detail}");
        }

        foreach ((ShaderCorpusEntry before, ShaderCorpusEntry after) in diff.Better)
        {
            Console.WriteLine($"better\t{after.Title}\t{after.Hash:x16}\t{after.Stage}\t{Name(before.Verdict)} -> {Name(after.Verdict)}");
        }

        Console.WriteLine($"worse {diff.Worse.Count}, better {diff.Better.Count}, new {diff.Added.Count}, gone {diff.Removed.Count}");
        return diff.Worse.Count > 0 ? 2 : 0;
    }

    private static string FirstLine(string text)
    {
        int end = text.IndexOf('\n');
        return (end < 0 ? text : text[..end]).TrimEnd('\r');
    }

    /// <summary>A detail fits one table cell: no tab or line break.</summary>
    private static string Clean(string text) => text.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
}
