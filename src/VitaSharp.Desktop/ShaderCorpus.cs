using System.Globalization;
using System.Text;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Io;
using VitaSharp.Core.Package;
using VitaSharp.Renderer.Vulkan;
using static VitaSharp.Core.Gxm.Shader.ShaderCorpusTable;

namespace VitaSharp.Desktop;

/// <summary>
/// The shader corpus: every GXP program of every installed title, translated and given a static verdict
/// (<see cref="ShaderVerdict"/>), kept as a local table (title, hash, stage, verdict, detail) outside the repository:
/// the programs belong to the games' studios, so only hashes and verdicts are written, never the programs (unless
/// --keep-gxp, which keeps them in the same local folder). Two tables from two builds compare program by program:
/// what got worse between two versions of the translator, without playing.
/// </summary>
public static class ShaderCorpus
{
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

    /// <summary>
    /// Every program of every title under <paramref name="fsRoot"/> (the emulated file system's root), in title then
    /// file order, one entry per (title, program). <paramref name="keepGxpDir"/>: also keep each distinct program as
    /// &lt;hash&gt;.gxp there (local only). <paramref name="log"/> gets one line per title. <paramref name="checkModule"/>:
    /// the check of the translator's modules (null: taken as they are); <paramref name="compile"/> only gets the programs
    /// without one.
    /// </summary>
    public static List<ShaderCorpusEntry> Scan(string fsRoot, Func<string, bool, string?> compile, string? keepGxpDir, Action<string> log,
        Func<byte[], string?>? checkModule = null)
    {
        checkModule ??= _ => null;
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
                    entries.Add(Evaluate(title, program, compile, DeviceProfiles, checkModule));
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
        using ShaderCompiler compiler = ShaderCompiler.ForChecks();
        Func<byte[], string?>? validate = SpirvValidator.Check();
        List<ShaderCorpusEntry> entries = Scan(Program.FsRoot, compiler.CompileError, keepGxp, Console.WriteLine, validate);
        Write(table, entries);
        List<string> summary = Summary(entries);
        string summaryPath = Path.ChangeExtension(table, ".summary.tsv");
        File.WriteAllText(summaryPath, string.Join('\n', summary) + "\n");
        foreach (string line in summary)
        {
            Console.WriteLine(line);
        }

        Console.WriteLine(SpirvValidator.Describe(validate != null));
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
}
