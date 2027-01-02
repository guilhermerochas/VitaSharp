using System.Collections.Concurrent;

namespace VitaSharp.Core.Util;

public enum LogLevel
{
    Trace, Debug, Info, Warn, Error
}

/// <summary>
/// An extra destination for log lines (the Android front-end's logcat). <see cref="Write"/> is called under the log
/// lock, in order, for every line that passes <see cref="Log.Level"/>; it must be fast and must not throw.
/// </summary>
public interface ILogSink
{
    void Write(LogLevel level, string thread, string message);
}

/// <summary>Lightweight thread-safe logger writing to the console, an optional file and an optional sink.</summary>
public static class Log
{
    public static LogLevel Level { get; set; } = LogLevel.Info;

    private static ILogSink? s_sink;
    private static int s_sinkChanges;

    /// <summary>Extra destination (Android: logcat). Null on the desktop.</summary>
    public static ILogSink? Sink
    {
        get => s_sink;
        set
        {
            s_sink = value;
            Interlocked.Increment(ref s_sinkChanges);
        }
    }

    /// <summary>How many times <see cref="Sink"/> was assigned (any value, also the same one). A test that
    /// captures lines reads it to know whether another test swapped the sink meanwhile, even when the sink was given
    /// back before the end. Only the assignment pays for it: a log line does not.</summary>
    public static int SinkChanges => Volatile.Read(ref s_sinkChanges);

    /// <summary>False stops the console copy (Android, where the sink already reaches logcat and stdout would
    /// duplicate every line under another tag).</summary>
    public static bool ConsoleEnabled { get; set; } = true;

    /// <summary>True sends the console copy to stderr: commands whose stdout is data (a table redirected to a file)
    /// keep the log out of it.</summary>
    public static bool ConsoleToStandardError { get; set; }
    private static StreamWriter? s_file;
    private static readonly object s_lock = new();
    private static readonly ConcurrentDictionary<string, int> s_once = new();

    /// <summary>Path of the open log file (null when logging to the console only).</summary>
    public static string? FilePath { get; private set; }

    /// <summary>
    /// Debug mode: warnings are deduplicated by their text with numbers masked; the first three of a kind are written,
    /// then only the 10th, 100th, ... occurrence with its count (<see cref="WarningSummary"/> lists them all).
    /// </summary>
    public static bool DedupeWarnings { get; set; }

    /// <summary>Above this many characters written, Info/Debug lines are dropped (warnings and errors still go out),
    /// so a runaway log cannot fill the disk.</summary>
    public static long MaxFileChars { get; set; } = 256L << 20;
    private static long s_written;
    private static bool s_capNoted;
    private static readonly ConcurrentDictionary<string, int> s_warnCounts = new();

    public static void OpenFile(string path)
    {
        lock (s_lock)
        {
            s_file?.Dispose();
            FilePath = Path.GetFullPath(path);
            s_written = 0;
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            // buffered: a flush per line costs a syscall on every message; warnings/errors flush immediately and a
            // timer flushes the rest so a crash loses at most a quarter second of log. FileShare.ReadWrite: diagnostic
            // captures copy the file while it is open
            s_file = new StreamWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite), System.Text.Encoding.UTF8, 1 << 16);
            s_flushTimer ??= new Timer(_ => Flush(), null, 250, 250);
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Flush();
        }
    }

    private static Timer? s_flushTimer;

    public static void Flush()
    {
        lock (s_lock)
        {
            try
            {
                s_file?.Flush();
            }
            catch (ObjectDisposedException) { }
        }
    }

    /// <summary>How many of the last lines <see cref="CopyRecentLines"/> can return (a power of two).</summary>
    public const int RecentLineCount = 64;

    /// <summary>The log ring in the crash record file (<see cref="NativeCrashRecord"/>, mapped shared, so the system
    /// keeps the last lines when the process dies); null: none.</summary>
    internal static unsafe byte* NativeRing { get; set; }

    private static readonly string?[] s_recent = new string?[RecentLineCount];
    private static int s_recentWritten;

    /// <summary>
    /// The last lines written (those that passed <see cref="Level"/>), oldest first, into <paramref name="destination"/>
    /// (at most its length and <see cref="RecentLineCount"/>); returns how many. Read without the log lock: a crash
    /// reporter calls it while the crashing thread may hold that lock, so a line being written at that moment can be
    /// the older one of its slot.
    /// </summary>
    public static int CopyRecentLines(Span<string?> destination)
    {
        int written = Volatile.Read(ref s_recentWritten);
        int count = Math.Min(Math.Min(written, destination.Length), RecentLineCount);
        for (int i = 0; i < count; i++)
        {
            destination[i] = Volatile.Read(ref s_recent[(written - count + i) & (RecentLineCount - 1)]);
        }

        return count;
    }

    public static void Write(LogLevel level, string msg) => Write(level, msg, toSink: true);

    /// <summary>An Info line for the log file (and the console) only, kept out of <see cref="Sink"/> (Android: logcat):
    /// periodic statistics that only the file needs.</summary>
    public static void InfoFileOnly(string m) => Write(LogLevel.Info, m, toSink: false);

    private static unsafe void Write(LogLevel level, string msg, bool toSink)
    {
        if (level < Level)
        {
            return;
        }

        if (level == LogLevel.Warn && DedupeWarnings)
        {
            int n = s_warnCounts.AddOrUpdate(MaskNumbers(msg), 1, (_, c) => c + 1);
            if (n > 3 && n is not (10 or 100 or 1000 or 10000 or 100000 or 1000000))
            {
                return;
            }

            if (n > 3)
            {
                msg += $" (repeated {n} times)";
            }
        }
        // while an F8 capture runs (it turns the detailed log on): every line's cost, for its "PERF capture" line
        long costBegin = VitaSharp.Core.Capture.CaptureCost.Begin();
        string thread = Thread.CurrentThread.Name ?? Environment.CurrentManagedThreadId.ToString();
        string line = $"[{DateTime.Now:HH:mm:ss.fff}] [{level,-5}] [{thread}] {msg}";
        lock (s_lock)
        {
            // the ring of the last lines (a crash report quotes them): one reference store, the line already exists
            int written = s_recentWritten;
            s_recent[written & (RecentLineCount - 1)] = line;
            Volatile.Write(ref s_recentWritten, written + 1);
            if (NativeRing != null)
            {
                NativeCrashRecord.AppendRingLine(NativeRing, NativeCrashRecord.WithoutPersonalNames(line));
            }

            if (ConsoleEnabled)
            {
                if (level >= LogLevel.Warn)
                {
                    Console.ForegroundColor = level == LogLevel.Error ? ConsoleColor.Red : ConsoleColor.Yellow;
                }

                if (ConsoleToStandardError)
                {
                    Console.Error.WriteLine(line);
                }
                else
                {
                    Console.WriteLine(line);
                }

                if (level >= LogLevel.Warn)
                {
                    Console.ResetColor();
                }
            }
            if (toSink)
            {
                Sink?.Write(level, thread, msg);
            }

            if (s_file != null)
            {
                s_written += line.Length + 2;
                if (s_written <= MaxFileChars || level >= LogLevel.Warn)
                {
                    s_file.WriteLine(line);
                }
                else if (!s_capNoted)
                {
                    s_capNoted = true;
                    s_file.WriteLine($"[log] {MaxFileChars >> 20} M characters written: info/debug lines are dropped from now on");
                }
                if (level >= LogLevel.Warn)
                {
                    s_file.Flush();
                }
            }
        }

        VitaSharp.Core.Capture.CaptureCost.End(VitaSharp.Core.Capture.CaptureCost.Part.Log, costBegin, line.Length + 2);
    }

    /// <summary>Warnings with their numbers masked (# = any number), most frequent first (debug mode).</summary>
    public static IEnumerable<string> WarningSummary(int max = 60) =>
        s_warnCounts.OrderByDescending(k => k.Value).Take(max).Select(k => $"[dbg] WARN x{k.Value}: {k.Key}");

    /// <summary>Message text with numbers (decimal, or hexadecimal runs containing a digit) replaced by '#': the dedup
    /// key of a warning.</summary>
    private static string MaskNumbers(string m)
    {
        var sb = new System.Text.StringBuilder(m.Length);
        int i = 0;
        while (i < m.Length)
        {
            if (char.IsAsciiHexDigit(m[i]) && (i == 0 || !char.IsAsciiLetterOrDigit(m[i - 1]) || m[i - 1] == 'x' && i >= 2 && char.IsAsciiDigit(m[i - 2])))
            {
                int j = i;
                bool digit = false;
                while (j < m.Length && char.IsAsciiHexDigit(m[j]))
                {
                    digit |= char.IsAsciiDigit(m[j]);
                    j++;
                }
                if (digit && (j >= m.Length || !char.IsAsciiLetter(m[j]) || m[j] == 'x'))
                {
                    sb.Append('#');
                    i = j;
                    continue;
                }
                sb.Append(m, i, j - i);
                i = j;
                continue;
            }
            sb.Append(m[i++]);
        }
        return sb.ToString();
    }

    public static void Debug(string m)
    {
        if (Level <= LogLevel.Debug)
        {
            Write(LogLevel.Debug, m);
        }
    }
    /// <summary>Interpolated messages are only formatted when the level is enabled (no allocation otherwise).</summary>
    public static void Trace(ref TraceLogHandler traceLogHandler)
    {
        if (Level <= LogLevel.Trace)
        {
            Write(LogLevel.Trace, traceLogHandler.ToStringAndClear());
        }
    }
    public static void Debug(ref DebugLogHandler debugLogHandler)
    {
        if (Level <= LogLevel.Debug)
        {
            Write(LogLevel.Debug, debugLogHandler.ToStringAndClear());
        }
    }
    public static void Info(string m) => Write(LogLevel.Info, m);
    public static void Warn(string m) => Write(LogLevel.Warn, m);
    public static void Error(string m) => Write(LogLevel.Error, m);

    /// <summary>Logs a message only the first time a given key is seen.</summary>
    public static void WarnOnce(string key, string m)
    {
        if (s_once.TryAdd(key, 0))
        {
            Warn(m);
        }
    }

    /// <summary>Info-level message logged only the first time a given key is seen (a firmware default answered
    /// without the device or service it needs).</summary>
    public static void InfoOnce(string key, string m)
    {
        if (Level <= LogLevel.Info && s_once.TryAdd(key, 0))
        {
            Info(m);
        }
    }

    /// <summary><see cref="WarnOnce(string, string)"/> for interpolated keys: a key seen before costs no allocation and the
    /// message is only formatted the first time.</summary>
    public static void WarnOnce(ref OnceKeyHandler key, [System.Runtime.CompilerServices.InterpolatedStringHandlerArgument("key")] ref OnceMessageHandler onceMessageHandler)
    {
        if (onceMessageHandler._enabled)
        {
            Warn(onceMessageHandler.ToStringAndClear());
        }
    }

    /// <summary><see cref="WarnOnce(string, string)"/> with an interpolated message: a key seen before costs no
    /// allocation (the message is only formatted the first time).</summary>
    public static void WarnOnce(string key, [System.Runtime.CompilerServices.InterpolatedStringHandlerArgument("key")] ref OnceMessageHandler onceMessageHandler)
    {
        if (onceMessageHandler._enabled)
        {
            Warn(onceMessageHandler.ToStringAndClear());
        }
    }

    /// <summary><see cref="InfoOnce(string, string)"/> for interpolated keys: a key seen before (or info logging off)
    /// costs no allocation and the message is only formatted the first time.</summary>
    public static void InfoOnce(ref OnceKeyHandler key, [System.Runtime.CompilerServices.InterpolatedStringHandlerArgument("key")] ref InfoOnceMessageHandler infoOnceMessageHandler)
    {
        if (infoOnceMessageHandler._enabled)
        {
            Info(infoOnceMessageHandler.ToStringAndClear());
        }
    }

    /// <summary><see cref="InfoOnce(string, string)"/> with an interpolated message, formatted only the first time.</summary>
    public static void InfoOnce(string key, [System.Runtime.CompilerServices.InterpolatedStringHandlerArgument("key")] ref InfoOnceMessageHandler infoOnceMessageHandler)
    {
        if (infoOnceMessageHandler._enabled)
        {
            Info(infoOnceMessageHandler.ToStringAndClear());
        }
    }

    private static readonly ConcurrentDictionary<string, int>.AlternateLookup<ReadOnlySpan<char>> s_onceBySpan = s_once.GetAlternateLookup<ReadOnlySpan<char>>();

    /// <summary>True the first time <paramref name="key"/> is seen (shared with the string-keyed WarnOnce).</summary>
    internal static bool TryAddOnce(ReadOnlySpan<char> key) => !s_onceBySpan.ContainsKey(key) && s_onceBySpan.TryAdd(key, 0);

    /// <summary>True the first time <paramref name="key"/> is seen.</summary>
    internal static bool TryAddOnce(string key) => !s_once.ContainsKey(key) && s_once.TryAdd(key, 0);

    /// <summary>Debug-level message logged only the first time a given key is seen.</summary>
    public static void DebugOnce(string key, string m)
    {
        if (Level <= LogLevel.Debug && s_once.TryAdd(key, 0))
        {
            Debug(m);
        }
    }

    /// <summary><see cref="DebugOnce(string, string)"/> whose key and message are only formatted when debug logging is on.</summary>
    public static void DebugOnce(ref DebugLogHandler key, ref DebugLogHandler m)
    {
        if (Level <= LogLevel.Debug && s_once.TryAdd(key.ToStringAndClear(), 0))
        {
            Debug(m.ToStringAndClear());
        }
    }

    public static void DebugOnce(string key, ref DebugLogHandler m)
    {
        if (Level <= LogLevel.Debug && s_once.TryAdd(key, 0))
        {
            Debug(m.ToStringAndClear());
        }
    }
}
