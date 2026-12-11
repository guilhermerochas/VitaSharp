using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace VitaSharp.Core.Capture;

/// <summary>
/// One "capture in progress" control file: the recording process (its id and start time), the capture folder, the
/// session log and its length when the recording began, written at the start of a recording and removed at the end of
/// its stop. A control file whose process is gone is a capture the process never closed (it crashed, was killed or
/// the machine went down): whoever finds it (the launcher when the game process ends, the next start) closes the
/// folder from what is on disk (docs/notes/session-capture.md, "crash-safe capture").
/// </summary>
public sealed record OpenCaptureRecord(
    int Pid,
    DateTime? ProcessStartUtc,
    string Folder,
    string? LogPath,
    long LogOffset,
    DateTime StartedUtc,
    string TitleId,
    string Reason,
    int FlushIntervalMs)
{
    /// <summary>The control file this record was read from (null for one not read from disk).</summary>
    public string? ControlFile { get; init; }
}

/// <summary>
/// The crash-safe side of "Gravar tudo": the control file of a recording in progress and the flush interval of its
/// files. While a recording runs, frames.vsfr and gpu.vsgd reach the operating system every
/// <see cref="FlushIntervalMs"/> and input.tsv is appended as often, so a process that dies keeps its folder readable up
/// to the last flush (the readers stop at the last complete record). The control file is local only (it sits next to
/// the folder in the captures root, never in the folder or its zip: it holds the paths of this computer).
/// </summary>
public static class CaptureCrashSafety
{
    /// <summary>The control file's suffix: <c>&lt;captures&gt;/&lt;folder name&gt;.capture-open</c>.</summary>
    public const string ControlSuffix = ".capture-open";

    /// <summary>The longest time the recorded files stay in the process' buffers (frames.vsfr, gpu.vsgd, input.tsv).</summary>
    public const int FlushIntervalMs = 1000;

    private const string FirstLine = "VitaSharp capture in progress";

    /// <summary>The control file of the capture folder <paramref name="folder"/>.</summary>
    public static string ControlPath(string folder) => Path.TrimEndingDirectorySeparator(folder) + ControlSuffix;

    /// <summary>The record of a recording that starts now in this process.</summary>
    public static OpenCaptureRecord ForThisProcess(string folder, string? logPath, string titleId, string reason)
    {
        long offset = 0;
        try
        {
            if (logPath != null && File.Exists(logPath))
            {
                offset = new FileInfo(logPath).Length;
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return new OpenCaptureRecord(Environment.ProcessId, ProcessStartUtc(Process.GetCurrentProcess()), folder, logPath, offset,
            DateTime.UtcNow, titleId, reason, FlushIntervalMs);
    }

    /// <summary>
    /// Writes the control file and makes it durable (written to a temporary file, flushed to the disk, then moved in
    /// place, so a reader never sees half of it). Returns its path.
    /// </summary>
    public static string WriteControl(OpenCaptureRecord record)
    {
        string path = ControlPath(record.Folder);
        string temp = path + ".tmp";
        var sb = new StringBuilder();
        sb.Append(FirstLine).Append('\n');
        Line(sb, "pid", record.Pid.ToString(CultureInfo.InvariantCulture));
        Line(sb, "process-start", record.ProcessStartUtc?.ToString("O", CultureInfo.InvariantCulture) ?? "unknown");
        Line(sb, "folder", record.Folder);
        Line(sb, "log", record.LogPath ?? "none");
        Line(sb, "log-offset", record.LogOffset.ToString(CultureInfo.InvariantCulture));
        Line(sb, "started", record.StartedUtc.ToString("O", CultureInfo.InvariantCulture));
        Line(sb, "title-id", record.TitleId);
        Line(sb, "reason", record.Reason);
        Line(sb, "flush-interval-ms", record.FlushIntervalMs.ToString(CultureInfo.InvariantCulture));
        byte[] bytes = Encoding.UTF8.GetBytes(sb.ToString());
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(bytes);
            // fsync / FlushFileBuffers: the file outlives a power loss too, not only the process
            stream.Flush(flushToDisk: true);
        }

        File.Move(temp, path, overwrite: true);
        return path;
    }

    /// <summary>Removes the control file of <paramref name="folder"/> (the recording was closed); false when it could not.</summary>
    public static bool RemoveControl(string folder)
    {
        try
        {
            File.Delete(ControlPath(folder));
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Reads a control file; null when it is not one (or is unreadable).</summary>
    public static OpenCaptureRecord? ReadControl(string path)
    {
        string[] lines;
        try
        {
            lines = File.ReadAllLines(path);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }

        if (lines.Length == 0 || lines[0] != FirstLine)
        {
            return null;
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string line in lines.Skip(1))
        {
            int colon = line.IndexOf(": ", StringComparison.Ordinal);
            if (colon > 0)
            {
                values[line[..colon]] = line[(colon + 2)..];
            }
        }

        if (!values.TryGetValue("pid", out string? pidText) || !int.TryParse(pidText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid)
            || !values.TryGetValue("folder", out string? folder))
        {
            return null;
        }

        return new OpenCaptureRecord(
            pid,
            Date(values.GetValueOrDefault("process-start")),
            folder,
            values.GetValueOrDefault("log") is { } log && log != "none" ? log : null,
            long.TryParse(values.GetValueOrDefault("log-offset"), NumberStyles.Integer, CultureInfo.InvariantCulture, out long offset) ? offset : 0,
            Date(values.GetValueOrDefault("started")) ?? DateTime.MinValue,
            values.GetValueOrDefault("title-id") ?? "",
            values.GetValueOrDefault("reason") ?? "",
            int.TryParse(values.GetValueOrDefault("flush-interval-ms"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int interval) ? interval : 0)
        {
            ControlFile = path,
        };
    }

    /// <summary>The control files under <paramref name="root"/> (the captures root), read.</summary>
    public static List<OpenCaptureRecord> FindOpen(string root)
    {
        var list = new List<OpenCaptureRecord>();
        if (!Directory.Exists(root))
        {
            return list;
        }

        foreach (string file in Directory.EnumerateFiles(root, "*" + ControlSuffix))
        {
            if (ReadControl(file) is { } record)
            {
                list.Add(record);
            }
        }

        return list;
    }

    /// <summary>
    /// True when the process that wrote <paramref name="record"/> is gone: no process with its id, or one that started
    /// at another time (the id was given to a new process). This process' own recordings are never orphans.
    /// </summary>
    public static bool IsOrphan(OpenCaptureRecord record)
    {
        if (record.Pid == Environment.ProcessId)
        {
            return false;
        }

        try
        {
            using var process = Process.GetProcessById(record.Pid);
            if (process.HasExited)
            {
                return true;
            }

            DateTime? started = ProcessStartUtc(process);
            return record.ProcessStartUtc is { } recorded && started is { } now && Math.Abs((recorded - now).TotalSeconds) > 1;
        }
        catch (ArgumentException)
        {
            return true; // no process with that id
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    /// <summary>The orphaned control files under <paramref name="root"/>: the captures a dead process left open (the
    /// launcher and the next start close them).</summary>
    public static List<OpenCaptureRecord> FindOrphans(string root) => FindOpen(root).Where(IsOrphan).ToList();

    private static DateTime? ProcessStartUtc(Process process)
    {
        try
        {
            return process.StartTime.ToUniversalTime();
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    private static DateTime? Date(string? text) =>
        DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime value) ? value.ToUniversalTime() : null;

    private static void Line(StringBuilder sb, string key, string value)
    {
        // one line per value: a line break in a title or a path would start another key
        sb.Append(key).Append(": ").Append(value.Replace('\n', ' ').Replace('\r', ' ')).Append('\n');
    }
}
