using System.Globalization;
using System.Text;

namespace VitaSharp.Core.Util;

// What only the launcher knows of a game process that died: its exit code. It goes into the process's record file, for
// the next start's report and the F8 capture, and into the log the process left, with the lines that say what it was doing.
public static unsafe partial class NativeCrashRecord
{
    /// <summary>Whether the exit code is known (1), the exit code, and the session's "Host process CET:" line (UTF-8, zeros
    /// after it).</summary>
    internal const int OffExitKnown = 232, OffExitCode = 236, OffMitigations = 240, MitigationsBytes = 96;

    /// <summary>The start of the last line of a session that exits in order.</summary>
    public const string OrderlyExit = "Process exit at guest frame";

    /// <summary>How much of each end of a log is read.</summary>
    private const int LogPartBytes = 16 << 10;

    /// <summary>
    /// The launcher, once the game process <paramref name="processId"/> ended with <paramref name="exitCode"/>: if it died
    /// (no orderly exit), appends to its log <paramref name="logPath"/> the exit code in words, its CET line and its last
    /// log lines. Returns the first two, or nothing when it exited in order.
    /// </summary>
    public static List<string> ReportProcessEnd(string logPath, int processId, int exitCode)
    {
        if (exitCode == 0)
        {
            return [];
        }

        List<string> lines;
        string[] lastLines;
        if (KeepExitCode(Path.GetDirectoryName(logPath)!, processId, exitCode) is { } file)
        {
            if (PreviousSessionReport(file, out _).Count == 0)
            {
                return [];
            }

            lines = EndLines(file);
            lastLines = RingLines(file, NativeCrashLog.RecentLinesReported);
        }
        else
        {
            // no record of that process (too many emulators at once, a folder without write access): its log file
            string[] end = ReadLogPart(logPath, fromEnd: true);
            if (end.Any(line => line.Contains(OrderlyExit, StringComparison.Ordinal)))
            {
                return [];
            }

            lines = ["exit code " + DescribeExitCode(exitCode, HostOs, setContextDenied: false)];
            string? mitigations = ReadLogPart(logPath, fromEnd: false).FirstOrDefault(line => line.Contains(HostProcessMitigations.Title, StringComparison.Ordinal));
            if (mitigations != null)
            {
                lines.Add(mitigations[mitigations.IndexOf(HostProcessMitigations.Title, StringComparison.Ordinal)..]);
            }

            lastLines = end[Math.Max(0, end.Length - NativeCrashLog.RecentLinesReported)..];
        }

        lines[0] = "FATAL the game process ended without \"Process exit\": " + lines[0];
        AppendToLog(logPath, [.. lines, NativeCrashLog.FormatRecentLines(lastLines, "FATAL last log lines before the end")]);
        return lines;
    }

    /// <summary>The exit code in words, and the CET line of the session, as far as its record has them.</summary>
    private static List<string> EndLines(ReadOnlySpan<byte> file)
    {
        List<string> lines = [];
        string mitigations = Encoding.UTF8.GetString(file.Slice(OffMitigations, MitigationsBytes)).TrimEnd('\0');
        if (U32(file, OffExitKnown) != 0)
        {
            // the exit code has no fast fail code: this one is known from the thread that was being resumed elsewhere
            bool setContextDenied = HostProcessMitigations.RefusesAddressChanges(mitigations) && file.Length >= FileBytes
                && Cpu.Native.HostFaultLedger.LastNeverWentOn(file.Slice(LedgerOffset, Cpu.Native.HostFaultLedger.Bytes));
            lines.Add("exit code " + DescribeExitCode((int)U32(file, OffExitCode), U32(file, OffOs), setContextDenied));
        }

        if (mitigations.Length > 0)
        {
            lines.Add(mitigations);
        }

        return lines;
    }

    internal static uint HostOs => OperatingSystem.IsWindows() ? OsWindows : OperatingSystem.IsAndroid() ? OsAndroid : OperatingSystem.IsMacOS() ? OsMac : OsLinux;

    /// <summary>An exit code in words: Windows' exception code, elsewhere the signal (.NET gives 128 + its number).</summary>
    internal static string DescribeExitCode(int exitCode, uint os, bool setContextDenied)
    {
        if (os != OsWindows)
        {
            int signal = exitCode - 128;
            return signal is > 0 and < 32 ? $"{exitCode} ({SignalName(signal, os)})" : exitCode.ToString(CultureInfo.InvariantCulture);
        }

        uint code = (uint)exitCode;
        string? meaning = code switch
        {
            0xC0000409 when setContextDenied => "fast fail, FAST_FAIL_SET_CONTEXT_DENIED",
            0xC0000409 => "fast fail",
            0xE0434352 => "unhandled .NET exception",
            0x80131623 => ".NET fail fast",
            0xC000013A => "Ctrl+C or the console closed",
            0xC0000135 => "a DLL was not found",
            0xFFFFFFFF => "ended by force",
            >= 0xC0000000 or 0x80000003 => NativeCrashLog.Describe(code),
            _ => null,
        };
        return meaning != null ? $"0x{code:X8} ({meaning})" : exitCode.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Writes the exit code into the record file of the process and returns the file; null when it has none.</summary>
    private static byte[]? KeepExitCode(string logDir, int processId, int exitCode)
    {
        for (int slot = 0; slot < MaxSessions; slot++)
        {
            string path = PathOf(logDir, slot);
            try
            {
                using FileStream? stream = File.Exists(path) ? Hold(path) : null;
                if (stream == null || stream.Length < FileBytes)
                {
                    continue; // none, or the one of a running emulator
                }

                byte[] file = new byte[FileBytes];
                stream.ReadExactly(file);
                if (U32(file, OffMagic) != RecordMagic || U32(file, OffVersion) != RecordVersion || U32(file, OffPid) != (uint)processId)
                {
                    continue;
                }

                BitConverter.TryWriteBytes(file.AsSpan(OffExitKnown), 1u);
                BitConverter.TryWriteBytes(file.AsSpan(OffExitCode), exitCode);
                stream.Position = OffExitKnown;
                stream.Write(file, OffExitKnown, 8);
                return file;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }

        return null;
    }

    /// <summary>
    /// The record file of the ended process <paramref name="processId"/> in <paramref name="logDir"/>, read (null: none,
    /// or it was already taken by a later session). Read only: whoever reads it (the capture salvage) leaves it for the
    /// next start's report.
    /// </summary>
    internal static byte[]? RecordOf(string logDir, int processId)
    {
        for (int slot = 0; slot < MaxSessions; slot++)
        {
            string path = PathOf(logDir, slot);
            try
            {
                if (!File.Exists(path))
                {
                    continue;
                }

                using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length < FileBytes)
                {
                    continue;
                }

                byte[] file = new byte[FileBytes];
                stream.ReadExactly(file);
                if (U32(file, OffMagic) == RecordMagic && U32(file, OffVersion) == RecordVersion && U32(file, OffPid) == (uint)processId)
                {
                    return file;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }

        return null;
    }

    /// <summary>The whole lines in the first or last <see cref="LogPartBytes"/> of a log, without personal names; none when it
    /// is missing, empty or not readable.</summary>
    internal static string[] ReadLogPart(string path, bool fromEnd)
    {
        try
        {
            using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long start = fromEnd ? Math.Max(0, stream.Length - LogPartBytes) : 0;
            stream.Position = start;
            byte[] bytes = new byte[LogPartBytes];
            int read = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            string[] lines = Encoding.UTF8.GetString(bytes, 0, read).Split('\n', StringSplitOptions.TrimEntries);
            // the first line of a later part is cut
            return [.. lines.Skip(start > 0 ? 1 : 0).Where(line => line.Length > 0).Select(WithoutPersonalNames)];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static void AppendToLog(string path, string[] lines)
    {
        try
        {
            using FileStream stream = new(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            // the process may have died in the middle of a line
            stream.Write(Encoding.UTF8.GetBytes(Environment.NewLine + string.Join(Environment.NewLine, lines) + Environment.NewLine));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"the end of the game process could not be written to its log: {WithoutPersonalNames(e.Message)}");
        }
    }
}
