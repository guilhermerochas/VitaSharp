using System.Globalization;
using System.Text;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Capture;

/// <summary>
/// Closes a "Gravar tudo" capture whose process died while it recorded (docs/notes/session-capture.md, "crash-safe
/// capture"), from outside that process, the way a crash handler of the Crashpad kind does: the launcher when it sees the
/// game process end with a failure, and the next start for the control files a dead process left
/// (<see cref="CaptureCrashSafety.FindOrphans"/>). From what is on disk it writes into the folder log.txt (the session
/// log from the start of the recording), crash.txt (how the process ended: the FATAL lines of its log, its crash record
/// native-crash.bin, its last log lines), a short session.txt that says the capture was salvaged after a crash, then the
/// analysis (report.txt, with a "Crash" section first), the privacy pass and the zip, and removes the control file.
/// frames.vsfr, gpu.vsgd and input.tsv are left as the crash cut them: their readers stop at the last whole record.
/// <para>Two steps, so the next start can take what only exists before its own session begins (the log file it moves
/// aside, the crash record it reuses) and leave the analysis to a background thread: <see cref="Collect"/> and
/// <see cref="Finish"/>. A claim (the control file renamed to <see cref="ClaimSuffix"/>) makes sure a capture is closed
/// once when the launcher and a new game process both find it.</para>
/// </summary>
public static class CaptureCrashSalvage
{
    /// <summary>The file with how the process ended, in the capture folder.</summary>
    public const string CrashFile = "crash.txt";

    /// <summary>The words session.txt and report.txt use for a capture closed by this class.</summary>
    public const string SalvagedWords = "salvaged after a crash";

    /// <summary>The control file while a salvage has it (<c>&lt;captures&gt;/&lt;folder&gt;.capture-salvaging</c>).</summary>
    public const string ClaimSuffix = ".capture-salvaging";

    /// <summary>How many of the log's last lines crash.txt and the report's "Crash" section show.</summary>
    public const int LastLogLines = 16;

    /// <summary>A capture taken from its control file, with what the first step wrote.</summary>
    public sealed class Claimed
    {
        internal Claimed(OpenCaptureRecord record, string claimFile, string closer, int? exitCode)
        {
            Record = record;
            ClaimFile = claimFile;
            Closer = closer;
            ExitCode = exitCode;
        }

        public OpenCaptureRecord Record { get; }

        /// <summary>The capture folder.</summary>
        public string Folder => Record.Folder;

        internal string ClaimFile { get; }

        /// <summary>Who closed it ("the launcher", "the next start").</summary>
        public string Closer { get; }

        /// <summary>The exit code of the process when the closer saw it end (null: found gone later).</summary>
        public int? ExitCode { get; }

        /// <summary>What went wrong while closing it (a file that could not be written); the rest went on.</summary>
        public List<string> Notes { get; } = [];

        /// <summary>The zip, once <see cref="Finish"/> wrote it.</summary>
        public string? Zip { get; internal set; }
    }

    /// <summary>
    /// The launcher, once the game process <paramref name="processId"/> ended with <paramref name="exitCode"/>: closes the
    /// capture it left open under <paramref name="root"/> (both steps). Null when it left none (it had no recording, or
    /// the recording was stopped in order, or another closer took it).
    /// </summary>
    public static Claimed? SalvageProcess(string root, int processId, int exitCode, string closer, CapturePrivacy? privacy = null, bool zip = true)
    {
        OpenCaptureRecord? record = CaptureCrashSafety.FindOpen(root).FirstOrDefault(r => r.Pid == processId);
        if (record == null || Claim(record, closer, exitCode) is not { } claimed)
        {
            return null;
        }

        Collect(claimed);
        Finish(claimed, privacy, zip);
        return claimed;
    }

    /// <summary>
    /// The next start, before its own session log and crash record replace the dead session's: takes every capture a
    /// dead process left open under <paramref name="root"/> and does the first step (log.txt, crash.txt, session.txt).
    /// <see cref="Finish"/> does the rest, later.
    /// </summary>
    public static List<Claimed> CollectOrphans(string root, string closer)
    {
        var list = new List<Claimed>();
        foreach (OpenCaptureRecord record in CaptureCrashSafety.FindOrphans(root))
        {
            if (Claim(record, closer, exitCode: null) is { } claimed)
            {
                Collect(claimed);
                list.Add(claimed);
            }
        }

        return list;
    }

    /// <summary>Both steps for every capture a dead process left open under <paramref name="root"/>.</summary>
    public static List<Claimed> SalvageOrphans(string root, string closer, CapturePrivacy? privacy = null, bool zip = true)
    {
        List<Claimed> list = CollectOrphans(root, closer);
        foreach (Claimed claimed in list)
        {
            Finish(claimed, privacy, zip);
        }

        return list;
    }

    /// <summary>Takes the capture of <paramref name="record"/> for this closer (null: another one took it first).</summary>
    internal static Claimed? Claim(OpenCaptureRecord record, string closer, int? exitCode)
    {
        string control = record.ControlFile ?? CaptureCrashSafety.ControlPath(record.Folder);
        string claim = Path.TrimEndingDirectorySeparator(record.Folder) + ClaimSuffix;
        try
        {
            // one rename: whoever loses finds no control file
            File.Move(control, claim, overwrite: false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        return new Claimed(record, claim, closer, exitCode);
    }

    /// <summary>
    /// The first step: log.txt (the session log from the length it had when the recording started), crash.txt and a
    /// short session.txt. A folder that is gone (deleted by the player) only drops the claim.
    /// </summary>
    public static void Collect(Claimed claimed)
    {
        string dir = claimed.Folder;
        if (!Directory.Exists(dir))
        {
            claimed.Notes.Add("the capture folder is gone");
            return;
        }

        string logCopy = Path.Combine(dir, "log.txt");
        Step(claimed, "log.txt", () => CopyLogFrom(claimed.Record.LogPath, claimed.Record.LogOffset, logCopy));
        byte[]? record = null;
        if (claimed.Record.LogPath is { } log && Path.GetDirectoryName(log) is { Length: > 0 } logDir)
        {
            record = NativeCrashRecord.RecordOf(logDir, claimed.Record.Pid);
        }

        Step(claimed, CrashFile, () => File.WriteAllLines(Path.Combine(dir, CrashFile), CrashLines(claimed, record, File.Exists(logCopy) ? logCopy : null)));
        Step(claimed, "session.txt", () => File.WriteAllText(Path.Combine(dir, "session.txt"), SessionText(claimed)));
    }

    /// <summary>
    /// The second step: the analysis (report.txt, its "Crash" section from crash.txt), nothing personal left in the
    /// folder, the zip, and the claim removed.
    /// </summary>
    public static void Finish(Claimed claimed, CapturePrivacy? privacy = null, bool zip = true)
    {
        string dir = claimed.Folder;
        if (Directory.Exists(dir))
        {
            // hook still to come: the WAVs of audio/ keep the header sizes of their opening (the process died before
            // closing them); most readers play them as they are, and their sizes from the file length go here
            Step(claimed, "report.txt (analysis)", () => CaptureAnalyzer.Analyze(dir, quiet: true));
            if (claimed.Notes.Count > 0)
            {
                // the steps that failed, after the analysis read session.txt
                Step(claimed, "session.txt notes", () => File.AppendAllLines(Path.Combine(dir, "session.txt"), claimed.Notes.Select(n => "note: " + n).ToList()));
            }

            // the data folder: the captures root's parent, as for a capture saved by its own process
            string? capturesRoot = Path.GetDirectoryName(Path.GetFullPath(Path.TrimEndingDirectorySeparator(dir)));
            CapturePrivacy redact = privacy ?? CapturePrivacy.ForThisComputer(capturesRoot != null ? Path.GetDirectoryName(capturesRoot) : null);
            Step(claimed, "privacy", () => redact.RedactFolder(dir));
            if (zip)
            {
                Step(claimed, "zip", () =>
                {
                    string file = Path.TrimEndingDirectorySeparator(dir) + ".zip";
                    SessionCapture.ZipFolder(dir, file);
                    claimed.Zip = file;
                });
            }

            Log.Info($"[capture] {SalvagedWords} by {claimed.Closer}: {claimed.Zip ?? dir}{(claimed.Notes.Count > 0 ? " (" + string.Join("; ", claimed.Notes) + ")" : "")}");
        }

        try
        {
            File.Delete(claimed.ClaimFile);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>The session log from <paramref name="offset"/> on (its whole lines; nothing personal is removed here: the
    /// privacy pass of <see cref="Finish"/> does it for the whole folder).</summary>
    internal static void CopyLogFrom(string? logPath, long offset, string destination)
    {
        if (logPath == null || !File.Exists(logPath))
        {
            File.WriteAllText(destination, "(the session log was not found: " + (logPath == null ? "none was recorded" : "it was moved or deleted") + ")" + Environment.NewLine);
            return;
        }

        using var source = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        // a log shorter than the offset was started again: all of it
        source.Position = offset <= source.Length ? Math.Max(0, offset) : 0;
        using var target = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.Read);
        source.CopyTo(target);
    }

    /// <summary>crash.txt: how the process ended, its crash record and FATAL lines, and its last log lines.</summary>
    internal static List<string> CrashLines(Claimed claimed, byte[]? record, string? logCopy)
    {
        string[] log = logCopy != null ? ReadLines(logCopy) : [];
        List<string> fatal = log.Where(l => l.Contains("FATAL", StringComparison.Ordinal)).ToList();
        List<string> recordLines = record != null ? NativeCrashRecord.PreviousSessionReport(record, out _) : [];
        var lines = new List<string>
        {
            $"VitaSharp crash: the game process died while recording; this capture was {SalvagedWords} by {claimed.Closer}",
            "exit: " + ExitText(claimed.ExitCode),
            "reason: " + Reason(fatal, recordLines, claimed.ExitCode),
        };
        if (Where(fatal) is { } where)
        {
            lines.Add("where: " + where);
        }

        if (recordLines.Count > 0)
        {
            lines.Add("crash record (native-crash.bin):");
            lines.AddRange(recordLines.Select(l => "  " + l));
        }
        else
        {
            lines.Add("crash record (native-crash.bin): none for this process (no record file, or a later session took it)");
        }

        if (fatal.Count > 0)
        {
            lines.Add("FATAL lines of the log:");
            lines.AddRange(fatal.Take(64).Select(l => "  " + l));
        }

        lines.Add($"last log lines ({Math.Min(LastLogLines, log.Length)}, oldest first):");
        lines.AddRange(log.Skip(Math.Max(0, log.Length - LastLogLines)).Select(l => "  " + l));
        return lines;
    }

    private static string ExitText(int? exitCode) => exitCode is { } code
        ? "exit code " + NativeCrashRecord.DescribeExitCode(code, NativeCrashRecord.HostOs, setContextDenied: false)
        : "exit code unknown (the process was found gone at a later start)";

    /// <summary>The first line that says why: the crash reporter's line, the launcher's end line, the record's, or the exit code.</summary>
    private static string Reason(List<string> fatal, List<string> recordLines, int? exitCode)
    {
        string? line = fatal.FirstOrDefault(l => l.Contains("native exception", StringComparison.Ordinal))
                       ?? fatal.FirstOrDefault(l => l.Contains("UNHANDLED", StringComparison.Ordinal))
                       ?? fatal.FirstOrDefault(l => l.Contains("ended without", StringComparison.Ordinal))
                       ?? fatal.FirstOrDefault()
                       ?? recordLines.FirstOrDefault();
        if (line == null)
        {
            return ExitText(exitCode) + ", nothing in the log or the crash record says more";
        }

        int fatalAt = line.IndexOf("FATAL ", StringComparison.Ordinal);
        return fatalAt >= 0 ? line[(fatalAt + "FATAL ".Length)..] : line;
    }

    /// <summary>The module and offset of the crash ("ntdll.dll+0x1E8A3") from the crash reporter's line, if it has one.</summary>
    private static string? Where(List<string> fatal)
    {
        foreach (string line in fatal.Where(l => l.Contains("native exception", StringComparison.Ordinal)))
        {
            int at = line.IndexOf(" at ", StringComparison.Ordinal);
            if (at < 0)
            {
                continue;
            }

            string rest = line[(at + 4)..];
            int end = rest.IndexOfAny([' ', ',', ':']);
            string where = end > 0 ? rest[..end] : rest;
            if (where.Contains("+0x", StringComparison.Ordinal) || where.StartsWith("0x", StringComparison.Ordinal))
            {
                return where;
            }
        }

        return null;
    }

    /// <summary>session.txt of a salvaged capture: what the files on disk say (the frames' span, the input events).</summary>
    internal static string SessionText(Claimed claimed)
    {
        string dir = claimed.Folder;
        OpenCaptureRecord record = claimed.Record;
        int frames = 0, preRoll = 0;
        long firstNs = 0, lastNs = 0, startNs = 0;
        string framesPath = Path.Combine(dir, "frames.vsfr");
        if (File.Exists(framesPath))
        {
            try
            {
                List<FramesFile.Frame> index = FramesFile.ReadIndex(framesPath);
                frames = index.Count;
                preRoll = index.Count(f => f.PreRoll);
                if (index.Count > 0)
                {
                    firstNs = index[0].Info.PresentNs;
                    lastNs = index[^1].Info.PresentNs;
                    startNs = index.FirstOrDefault(f => !f.PreRoll)?.Info.PresentNs ?? firstNs;
                }
            }
            catch (Exception e) when (e is IOException or InvalidDataException)
            {
                claimed.Notes.Add("frames.vsfr: " + e.Message);
            }
        }

        int inputEvents = 0;
        string input = Path.Combine(dir, "input.tsv");
        if (File.Exists(input))
        {
            inputEvents = ReadLines(input).Count(l => l.Length > 0 && !l.StartsWith('#'));
        }

        double seconds = frames > 1 ? (lastNs - startNs) / 1e9 : 0;
        var sb = new StringBuilder();
        sb.AppendLine(FormattableString.Invariant($"VitaSharp session capture ({SalvagedWords})"));
        sb.AppendLine($"title-id: {record.TitleId}");
        sb.AppendLine($"reason: {record.Reason}");
        sb.AppendLine(FormattableString.Invariant($"start: {record.StartedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss.fff}"));
        sb.AppendLine(FormattableString.Invariant($"recorded: {seconds:F1} s up to the last frame on disk"));
        if (startNs != 0)
        {
            sb.AppendLine(FormattableString.Invariant($"start-ns: {startNs}"));
        }

        sb.AppendLine($"salvaged: {SalvagedWords}: the game process died while recording; {claimed.Closer} closed the capture from the files on disk "
            + $"(frames and input up to the last flush, every {record.FlushIntervalMs} ms); {ExitText(claimed.ExitCode)}; how it ended: {CrashFile}");
        sb.AppendLine(FormattableString.Invariant($"frames: {frames} presented ({preRoll} from the pre-roll), read from frames.vsfr as the crash left it"));
        sb.AppendLine($"input: {inputEvents} events (input.tsv as appended while recording)");
        sb.AppendLine(File.Exists(Path.Combine(dir, "gpu" + Gpu.GpuDumpFormat.Extension))
            ? $"gpu-dump: gpu{Gpu.GpuDumpFormat.Extension} as the crash left it (its readers stop at the last whole chunk)"
            : "gpu-dump: none");
        sb.AppendLine("not written (they are written by the stop, which never ran): timeline.tsv, input_before.tsv, context.txt of the stop, threads_stop.txt, hle_errors.txt, io_failures.txt, shaders.tsv");
        sb.AppendLine();
        sb.AppendLine("Files:");
        sb.AppendLine("  crash.txt             how the game process ended: exit code, crash reporter line (module+offset), crash record, last log lines");
        sb.AppendLine("  report.txt            the analyzer's findings, the \"Crash\" section first");
        sb.AppendLine("  log.txt               the session log from the start of the recording to the end of the process");
        sb.AppendLine("  frames.vsfr, input.tsv, gpu.vsgd, state_*.vss  as recorded until the crash");
        sb.AppendLine("Analyze again: vitasharp-perf capture <this folder>");
        return sb.ToString();
    }

    private static string[] ReadLines(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd().Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToArray();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static void Step(Claimed claimed, string what, Action action)
    {
        try
        {
            action();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or ArgumentException)
        {
            claimed.Notes.Add($"{what} failed: {e.Message}");
            Log.Warn($"[capture] salvage: {what} failed: {e.Message}");
        }
    }
}
