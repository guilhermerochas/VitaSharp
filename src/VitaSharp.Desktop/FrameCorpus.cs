using System.Diagnostics;
using System.Globalization;
using System.IO.Hashing;
using System.Text;
using VitaSharp.Core.Capture;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Util;

namespace VitaSharp.Desktop;

/// <summary>
/// <c>framecorpus</c>: the local GPU-dump regression run (Dolphin's FifoCI, locally). Every GPU dump of the corpus
/// (the F8 captures' gpu.vsgd and any other .vsgd in the folders given) is replayed by <c>replay-gpu</c> in a child
/// process on a software Vulkan device (SwiftShader on Windows, lavapipe on Linux: the same pixels on every run);
/// each replayed frame's hash (<see cref="FrameHash"/>) goes into a table outside the repository
/// (%LOCALAPPDATA%\VitaSharpTools\frame-corpus\&lt;time&gt;.tsv: title, dump, dump hash, frame, hash), which is set
/// against the previous table: the frames whose picture changed are listed and the exit code is 1. Frames are
/// written to a temporary folder and deleted; only the hashes are kept. Each dump is replayed <c>--runs</c> times
/// (default 2): a frame whose hash differs between the runs of the same build is "unstable" and left out of the
/// comparison (shown apart). Docs: docs/notes/frame-corpus.md.
/// </summary>
internal static class FrameCorpus
{
    public const string TableHeader = "title\tdump\tdump_xxh3\tframe\thash\tstable\tas_recorded";

    public static void PrintUsage()
    {
        Console.WriteLine("  framecorpus [--corpus=<dir>]... [--baseline=<tsv>] [--out=<dir>] [--runs=N] [--env=K=V]... [--gpu=software|host] [--timeout=S]");
        Console.WriteLine("                                       replay every GPU dump (*.vsgd, default <data>/captures) on a software Vulkan device, hash each");
        Console.WriteLine("                                       frame into <out>/<time>.tsv (default %LOCALAPPDATA%/VitaSharpTools/frame-corpus) and list the");
        Console.WriteLine("                                       frames that differ from the previous table (exit 1 when any did); frames unstable across --runs");
        Console.WriteLine("                                       (default 2) are left out of the comparison");
        Console.WriteLine("  framecorpus compare <old.tsv> <new.tsv>  the same comparison of two tables");
    }

    private static string? Opt(string[] options, string name) => options.FirstOrDefault(a => a.StartsWith(name + "=", StringComparison.Ordinal))?[(name.Length + 1)..];

    /// <summary>The default table folder: outside the repository and the data folder (the hashes are of the user's games).</summary>
    public static string DefaultOut => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VitaSharpTools", "frame-corpus");

    public static int Run(string[] args)
    {
        if (args.Length >= 1 && args[0] == "compare")
        {
            if (args.Length < 3)
            {
                Console.Error.WriteLine("framecorpus compare <old.tsv> <new.tsv>");
                return 2;
            }

            Comparison tables = Compare(Table.Read(args[1]), Table.Read(args[2]));
            Console.Write(tables.Describe(args[1]));
            return tables.Changed ? 1 : 0;
        }

        string outDir = Path.GetFullPath(Opt(args, "--out") ?? DefaultOut);
        List<string> roots = args.Where(a => a.StartsWith("--corpus=", StringComparison.Ordinal)).Select(a => Path.GetFullPath(a["--corpus=".Length..])).ToList();
        if (roots.Count == 0)
        {
            roots.Add(SessionCaptureControl.Root);
        }

        int runs = int.TryParse(Opt(args, "--runs"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int r) && r >= 1 ? r : 2;
        int timeoutSeconds = int.TryParse(Opt(args, "--timeout"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int t) && t > 0 ? t : 900;
        List<string> passEnv = args.Where(a => a.StartsWith("--env=", StringComparison.Ordinal)).ToList();
        bool hostGpu = Opt(args, "--gpu") == "host";
        Dictionary<string, string> childEnv = [];
        string driver;
        if (hostGpu)
        {
            driver = "host (not deterministic across machines)";
        }
        else if (SoftwareDevice(childEnv) is { } d)
        {
            driver = d;
        }
        else
        {
            Console.Error.WriteLine("framecorpus: no software Vulkan device: " + SoftwareDeviceMissing() + " (or --gpu=host for the machine's GPU)");
            return 2;
        }

        List<(string Root, string Dump)> dumps = FindDumps(roots);
        Console.WriteLine($"framecorpus: {dumps.Count} GPU dumps in {string.Join(", ", roots)}; device {driver}; {runs} runs each");
        string? baseline = Opt(args, "--baseline") ?? LatestTable(outDir);
        Directory.CreateDirectory(outDir);
        string work = Path.Combine(Path.GetTempPath(), "vitasharp-framecorpus-" + Guid.NewGuid().ToString("N"));
        var table = new Table
        {
            Comment = $"framecorpus {DateTime.Now:yyyy-MM-dd HH:mm:ss}; device {driver}; runs {runs}{(passEnv.Count > 0 ? "; " + string.Join(' ', passEnv) : "")}",
        };
        try
        {
            int index = 0;
            foreach ((string root, string dump) in dumps)
            {
                index++;
                table.Rows.AddRange(ReplayDump(root, dump, Path.Combine(work, index.ToString(CultureInfo.InvariantCulture)), runs, passEnv, childEnv, timeoutSeconds));
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(work))
                {
                    Directory.Delete(work, true);
                }
            }
            catch (IOException e)
            {
                Console.Error.WriteLine($"framecorpus: temporary frames {work} not deleted: {e.Message}");
            }
        }

        string tablePath = Path.Combine(outDir, DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".tsv");
        for (int i = 2; File.Exists(tablePath); i++)
        {
            tablePath = Path.Combine(outDir, DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + $"_{i}.tsv");
        }

        table.Write(tablePath);
        int frames = table.Rows.Count(e => e.Frame >= 0);
        int unstable = table.Rows.Count(e => e.Frame >= 0 && !e.Stable);
        int failed = table.Rows.Count(e => e.Frame < 0);
        Console.WriteLine($"framecorpus: {dumps.Count} dumps, {frames} frames ({frames - unstable} stable, {unstable} unstable across {runs} runs), {failed} replays failed -> {tablePath}");
        if (baseline == null)
        {
            Console.WriteLine("framecorpus: no previous table: this one is the baseline");
            return failed > 0 ? 1 : 0;
        }

        Comparison result = Compare(Table.Read(baseline), table);
        Console.Write(result.Describe(baseline));
        return result.Changed || failed > 0 ? 1 : 0;
    }

    /// <summary>The newest table in <paramref name="dir"/> (names sort by time), or null.</summary>
    internal static string? LatestTable(string dir) => Directory.Exists(dir) ? Directory.GetFiles(dir, "*.tsv").Order(StringComparer.Ordinal).LastOrDefault() : null;

    /// <summary>The GPU dumps under each root: *.vsgd in the root and in its sub-folders (a capture folder each),
    /// two levels deep; sorted, so the table's order is stable.</summary>
    internal static List<(string Root, string Dump)> FindDumps(IEnumerable<string> roots)
    {
        var found = new List<(string, string)>();
        foreach (string root in roots)
        {
            if (File.Exists(root))
            {
                found.Add((Path.GetDirectoryName(root)!, root));
                continue;
            }

            if (!Directory.Exists(root))
            {
                Console.Error.WriteLine($"framecorpus: {root} does not exist");
                continue;
            }

            var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (string dump in Directory.EnumerateFiles(root, "*" + GpuDumpFormat.Extension, options).Order(StringComparer.Ordinal))
            {
                found.Add((root, dump));
            }
        }

        return found;
    }

    /// <summary>Replays one dump <paramref name="runs"/> times and returns its table rows (one per frame; a failed
    /// replay is one row with frame -1).</summary>
    private static List<Entry> ReplayDump(string root, string dump, string work, int runs, List<string> passEnv, Dictionary<string, string> childEnv, int timeoutSeconds)
    {
        string name = Path.GetRelativePath(root, dump).Replace('\\', '/');
        string title;
        using (var reader = new GpuDumpReader(dump))
        {
            title = reader.Header["title-id"] is { Length: > 0 } id ? id : "-";
        }

        string dumpHash = FileHash(dump);
        Dictionary<long, (int Width, int Height, ulong Hash)> recorded = FrameHash.Read(Path.Combine(Path.GetDirectoryName(dump)!, FrameHash.FileName));
        var perRun = new List<SortedDictionary<long, (int Width, int Height, ulong Hash)>>();
        for (int run = 0; run < runs; run++)
        {
            string outDir = Path.Combine(work, "run" + run.ToString(CultureInfo.InvariantCulture));
            var stopwatch = Stopwatch.StartNew();
            (int code, string tail) = ReplayProcess(dump, outDir, passEnv, childEnv, timeoutSeconds);
            if (code != 0)
            {
                Console.WriteLine($"  {name}: replay failed (exit {code}): {tail}");
                return [new Entry(title, name, dumpHash, -1, "replay-failed", true, "-")];
            }

            perRun.Add(HashFrames(outDir));
            Directory.Delete(outDir, true);
            Console.WriteLine($"  {name} ({title}) run {run + 1}: {perRun[^1].Count} frames, {stopwatch.Elapsed.TotalSeconds:F1} s");
        }

        var rows = new List<Entry>();
        foreach ((long frame, (int width, int height, ulong hash)) in perRun[0])
        {
            bool stable = perRun.All(p => p.TryGetValue(frame, out (int Width, int Height, ulong Hash) other) && other.Hash == hash);
            rows.Add(new Entry(title, name, dumpHash, frame, FrameHash.Format(hash), stable, AsRecorded(recorded, frame, width, height, hash)));
        }

        return rows;
    }

    /// <summary>The as_recorded column: "yes" / "no" when the capture's frames.tsv has the frame at the replay's size
    /// (the picture the player saw), "size" when the recording kept it at another size (frames.vsfr is downscaled to
    /// fit 480x272), "-" when it has no such frame.</summary>
    internal static string AsRecorded(Dictionary<long, (int Width, int Height, ulong Hash)> recorded, long frame, int width, int height, ulong hash)
    {
        if (!recorded.TryGetValue(frame, out (int Width, int Height, ulong Hash) seen))
        {
            return "-";
        }

        if (seen.Width != width || seen.Height != height)
        {
            return "size";
        }

        return seen.Hash == hash ? "yes" : "no";
    }

    /// <summary>The size and hash of each frame_N.png a replay wrote, by N (the recording's present number).</summary>
    internal static SortedDictionary<long, (int Width, int Height, ulong Hash)> HashFrames(string dir)
    {
        var hashes = new SortedDictionary<long, (int Width, int Height, ulong Hash)>();
        foreach (string png in Directory.GetFiles(dir, "frame_*.png"))
        {
            string stem = Path.GetFileNameWithoutExtension(png)["frame_".Length..];
            if (!long.TryParse(stem, NumberStyles.Integer, CultureInfo.InvariantCulture, out long frame))
            {
                continue;
            }

            (byte[] rgba, int w, int h) = PngReader.Read(png);
            hashes[frame] = (w, h, FrameHash.Of(rgba, w, h));
        }

        return hashes;
    }

    private static string FileHash(string path)
    {
        using FileStream stream = File.OpenRead(path);
        var hash = new XxHash3();
        hash.Append(stream);
        return FrameHash.Format(hash.GetCurrentHashAsUInt64());
    }

    /// <summary>replay-gpu in a child process (a renderer per dump, nothing kept between dumps); the exit code and the
    /// last lines of its output.</summary>
    private static (int Code, string Tail) ReplayProcess(string dump, string outDir, List<string> passEnv, Dictionary<string, string> childEnv, int timeoutSeconds)
    {
        string self = Environment.ProcessPath!;
        var psi = new ProcessStartInfo(self)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (Path.GetFileNameWithoutExtension(self).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            psi.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "VitaSharp.Desktop.dll"));
        }

        psi.ArgumentList.Add("replay-gpu");
        psi.ArgumentList.Add(dump);
        psi.ArgumentList.Add("--out=" + outDir);
        foreach (string e in passEnv)
        {
            psi.ArgumentList.Add(e);
        }

        foreach ((string key, string value) in childEnv)
        {
            psi.Environment[key] = value;
        }

        using var process = Process.Start(psi)!;
        var output = new StringBuilder();
        process.OutputDataReceived += (_, e) => Append(output, e.Data);
        process.ErrorDataReceived += (_, e) => Append(output, e.Data);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        if (!process.WaitForExit(timeoutSeconds * 1000))
        {
            process.Kill(true);
            return (-1, $"timed out after {timeoutSeconds} s");
        }

        process.WaitForExit();
        string[] lines;
        lock (output)
        {
            lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }

        return (process.ExitCode, string.Join(" | ", lines.TakeLast(3)));
    }

    private static void Append(StringBuilder output, string? line)
    {
        if (line == null)
        {
            return;
        }

        lock (output)
        {
            output.AppendLine(line);
        }
    }

    /// <summary>Puts into <paramref name="env"/> what a child needs for the software Vulkan device and returns its name:
    /// a device already given (VK_DRIVER_FILES / VK_ICD_FILENAMES / VITASHARP_VULKAN_LIB) as it is; on Windows,
    /// SwiftShader as Microsoft Edge or Google Chrome ship it (vk_swiftshader.dll, loaded directly), else Mesa lavapipe
    /// unpacked in %LOCALAPPDATA%\VitaSharpTools\mesa\&lt;version&gt;\x64; on Linux, lavapipe (mesa-vulkan-drivers).
    /// Null when there is none.</summary>
    internal static string? SoftwareDevice(Dictionary<string, string> env)
    {
        foreach (string given in new[] { "VK_DRIVER_FILES", "VK_ICD_FILENAMES", EnvVars.VulkanLib })
        {
            if (Environment.GetEnvironmentVariable(given) is { Length: > 0 } value)
            {
                return $"{Path.GetFileName(value.Split(Path.PathSeparator)[0])} (from {given})";
            }
        }

        if (OperatingSystem.IsWindows())
        {
            string? swiftShader = WindowsSwiftShader();
            if (swiftShader != null)
            {
                env[EnvVars.VulkanLib] = swiftShader;
                return "SwiftShader (vk_swiftshader.dll)";
            }

            string mesa = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VitaSharpTools", "mesa");
            if (Directory.Exists(mesa))
            {
                string? manifest = Directory.EnumerateDirectories(mesa).OrderByDescending(d => Version.TryParse(Path.GetFileName(d), out Version? v) ? v : new Version(0, 0))
                    .Select(d => Path.Combine(d, "x64")).Where(Directory.Exists)
                    .Select(d => Directory.EnumerateFiles(d, "lvp_icd*.json").FirstOrDefault()).FirstOrDefault(m => m != null);
                if (manifest != null)
                {
                    env["VK_DRIVER_FILES"] = manifest;
                    env["VK_ICD_FILENAMES"] = manifest;
                    return "Mesa lavapipe (" + Path.GetFileName(manifest) + ")";
                }
            }
        }
        else if (OperatingSystem.IsLinux())
        {
            foreach (string dir in new[] { "/usr/share/vulkan/icd.d", "/etc/vulkan/icd.d", "/usr/local/share/vulkan/icd.d" })
            {
                if (Directory.Exists(dir) && Directory.EnumerateFiles(dir, "lvp_icd*.json").FirstOrDefault() is { } manifest)
                {
                    env["VK_DRIVER_FILES"] = manifest;
                    env["VK_ICD_FILENAMES"] = manifest;
                    return "Mesa lavapipe (" + Path.GetFileName(manifest) + ")";
                }
            }
        }

        return null;
    }

    /// <summary>What to install for <see cref="SoftwareDevice"/> on this OS.</summary>
    private static string SoftwareDeviceMissing() => OperatingSystem.IsWindows()
        ? "install Microsoft Edge or Google Chrome (they ship SwiftShader), unpack Mesa lavapipe into %LOCALAPPDATA%\\VitaSharpTools\\mesa\\<version>\\x64, or set VK_DRIVER_FILES"
        : OperatingSystem.IsLinux()
            ? "install Mesa lavapipe (Debian/Ubuntu: sudo apt install mesa-vulkan-drivers libvulkan1)"
            : "set VK_DRIVER_FILES to a SwiftShader or lavapipe ICD manifest (VITASHARP_VULKAN_LIB to the Vulkan loader if it is not on the library path)";

    private static string? WindowsSwiftShader()
    {
        foreach (string root in new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) + @"\Microsoft\Edge\Application",
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) + @"\Microsoft\Edge\Application",
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) + @"\Google\Chrome\Application",
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) + @"\Google\Chrome\Application",
        })
        {
            if (!Directory.Exists(root))
            {
                continue;
            }

            string? dll = Directory.EnumerateDirectories(root).Select(d => Path.Combine(d, "vk_swiftshader.dll")).Where(File.Exists)
                .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
            if (dll != null)
            {
                return dll;
            }
        }

        return null;
    }

    // =========================================================== table and comparison

    /// <summary>One frame of one dump in a table (frame -1: the replay failed).</summary>
    internal sealed record Entry(string Title, string Dump, string DumpHash, long Frame, string Hash, bool Stable, string AsRecorded)
    {
        public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Title}\t{Dump}\t{DumpHash}\t{Frame}\t{Hash}\t{(Stable ? 1 : 0)}\t{AsRecorded}");
    }

    internal sealed class Table
    {
        public string Comment = "";
        public readonly List<Entry> Rows = [];

        public void Write(string path)
        {
            using var w = new StreamWriter(path);
            w.WriteLine("# " + Comment);
            w.WriteLine(TableHeader);
            foreach (Entry e in Rows)
            {
                w.WriteLine(e.ToString());
            }
        }

        public static Table Read(string path)
        {
            var table = new Table();
            foreach (string line in File.ReadLines(path))
            {
                if (line.StartsWith('#'))
                {
                    table.Comment = line[1..].Trim();
                    continue;
                }

                string[] c = line.Split('\t');
                if (c.Length < 7 || c[0] == "title" || !long.TryParse(c[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out long frame))
                {
                    continue;
                }

                table.Rows.Add(new Entry(c[0], c[1], c[2], frame, c[4], c[5] == "1", c[6]));
            }

            return table;
        }
    }

    internal sealed class Comparison
    {
        /// <summary>Frames of the same dump, stable in both tables, whose picture changed.</summary>
        public readonly List<(Entry Old, Entry New)> ChangedFrames = [];
        /// <summary>Frames the old table had and the new one has not (or the reverse), of a dump in both.</summary>
        public readonly List<Entry> MissingFrames = [], NewFrames = [];
        /// <summary>Frames left out because they were unstable in either table.</summary>
        public int Unstable;
        public int Same;
        /// <summary>Dumps only in one table, and dumps whose file changed (their frames are not compared).</summary>
        public readonly List<string> NewDumps = [], RemovedDumps = [], ReplacedDumps = [];
        public string? DeviceNote;

        public bool Changed => ChangedFrames.Count > 0 || MissingFrames.Count > 0 || NewFrames.Count > 0;

        public string Describe(string baseline)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"COMPARE against {baseline}: {Same} frames the same, {ChangedFrames.Count} changed, {MissingFrames.Count} missing, {NewFrames.Count} new, {Unstable} unstable (not compared)"
                + (Changed ? " -> CHANGED" : " -> same"));
            if (DeviceNote != null)
            {
                sb.AppendLine("  note: " + DeviceNote);
            }

            foreach ((Entry o, Entry n) in ChangedFrames)
            {
                sb.AppendLine($"  changed {n.Title} {n.Dump} frame {n.Frame}: {o.Hash} -> {n.Hash}");
            }

            foreach (Entry e in MissingFrames)
            {
                sb.AppendLine($"  missing {e.Title} {e.Dump} frame {e.Frame}" + (e.Frame < 0 ? " (the replay failed)" : ""));
            }

            foreach (Entry e in NewFrames)
            {
                sb.AppendLine($"  new {e.Title} {e.Dump} frame {e.Frame}" + (e.Frame < 0 ? " (the replay failed)" : ""));
            }

            foreach (string d in NewDumps)
            {
                sb.AppendLine($"  new dump (no baseline yet): {d}");
            }

            foreach (string d in RemovedDumps)
            {
                sb.AppendLine($"  dump no longer in the corpus: {d}");
            }

            foreach (string d in ReplacedDumps)
            {
                sb.AppendLine($"  dump file changed (frames not compared): {d}");
            }

            return sb.ToString();
        }
    }

    /// <summary>Sets a table against the previous one, frame by frame of each dump (by its path in the corpus).</summary>
    internal static Comparison Compare(Table old, Table current)
    {
        var result = new Comparison();
        string oldDevice = DeviceOf(old.Comment), newDevice = DeviceOf(current.Comment);
        if (oldDevice != newDevice)
        {
            result.DeviceNote = $"the tables come from different devices ({oldDevice} / {newDevice}): differences may be the device's";
        }

        Dictionary<string, List<Entry>> oldByDump = old.Rows.GroupBy(e => e.Dump).ToDictionary(g => g.Key, g => g.ToList());
        Dictionary<string, List<Entry>> newByDump = current.Rows.GroupBy(e => e.Dump).ToDictionary(g => g.Key, g => g.ToList());
        foreach ((string dump, List<Entry> newRows) in newByDump.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (!oldByDump.TryGetValue(dump, out List<Entry>? oldRows))
            {
                result.NewDumps.Add(dump);
                continue;
            }

            if (oldRows[0].DumpHash != newRows[0].DumpHash)
            {
                result.ReplacedDumps.Add(dump);
                continue;
            }

            Dictionary<long, Entry> oldFrames = oldRows.ToDictionary(e => e.Frame);
            foreach (Entry n in newRows)
            {
                if (!oldFrames.Remove(n.Frame, out Entry? o))
                {
                    result.NewFrames.Add(n);
                }
                else if (!o.Stable || !n.Stable)
                {
                    result.Unstable++;
                }
                else if (o.Hash != n.Hash)
                {
                    result.ChangedFrames.Add((o, n));
                }
                else
                {
                    result.Same++;
                }
            }

            result.MissingFrames.AddRange(oldFrames.Values.OrderBy(e => e.Frame));
        }

        foreach (string dump in oldByDump.Keys.Where(d => !newByDump.ContainsKey(d)).Order(StringComparer.Ordinal))
        {
            result.RemovedDumps.Add(dump);
        }

        return result;
    }

    private static string DeviceOf(string comment)
    {
        foreach (string part in comment.Split(';', StringSplitOptions.TrimEntries))
        {
            if (part.StartsWith("device ", StringComparison.Ordinal))
            {
                return part["device ".Length..];
            }
        }

        return "?";
    }
}
