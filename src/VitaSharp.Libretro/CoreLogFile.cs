using System.Globalization;
using System.Text;
using VitaSharp.Core.Util;

namespace VitaSharp.Libretro;

/// <summary>
/// The core's own log, in its folder of the frontend's system directory: RetroArch writes none unless the player turns it on. Its
/// sessions follow each other; a file that got long is kept once more as the previous one. Without personal data.
/// </summary>
internal static class CoreLogFile
{
    public const string FileName = "vitasharp.log", PreviousFileName = "vitasharp-previous.log";

    /// <summary>A session starts a new file after this much, and writes no more than <see cref="MaxBytes"/> into one (warnings and
    /// errors: a quarter more).</summary>
    internal const long LongBytes = 1 << 20, MaxBytes = 8 << 20;

    private static readonly Lock s_lock = new();
    private static StreamWriter? s_file;
    private static Timer? s_flush;
    private static long s_written;
    private static string? s_path;

    /// <param name="folder">The core's folder; null: the frontend has no system directory.</param>
    public static void Open(string? folder)
    {
        Close();
        if (folder == null)
        {
            return;
        }

        try
        {
            string path = Path.Combine(folder, FileName);
            Directory.CreateDirectory(folder);
            if (File.Exists(path) && new FileInfo(path).Length > LongBytes)
            {
                File.Move(path, Path.Combine(folder, PreviousFileName), overwrite: true);
            }

            lock (s_lock)
            {
                var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                s_written = stream.Length;
                s_file = new StreamWriter(stream, new UTF8Encoding(false));
                s_flush = new Timer(static _ => Flush(), null, 500, 500);
                s_path = path;
            }
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"libretro: no log file: {failure.Message}");
        }
    }

    public static void Write(LogLevel level, string thread, string message)
    {
        lock (s_lock)
        {
            bool isProblem = level >= LogLevel.Warn;
            if (s_file == null || s_written > (isProblem ? MaxBytes + MaxBytes / 4 : MaxBytes))
            {
                return;
            }

            string line = string.Create(CultureInfo.InvariantCulture,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level,-5}] [{thread}] {NativeCrashRecord.WithoutPersonalNames(message)}");
            s_written += Encoding.UTF8.GetByteCount(line) + 1;
            Try(file =>
            {
                file.WriteLine(line);
                if (isProblem)
                {
                    file.Flush();
                }
            });
        }
    }

    public static void Close()
    {
        lock (s_lock)
        {
            s_flush?.Dispose();
            s_flush = null;
            Try(static file => file.Dispose());
            s_file = null;
            s_path = null;
        }
    }

    /// <summary>The open log's path with every line written so far in it (the capture's log.txt); null without one.</summary>
    public static string? FlushedPath()
    {
        lock (s_lock)
        {
            Try(static file => file.Flush());
            return s_file != null ? s_path : null;
        }
    }

    private static void Flush()
    {
        lock (s_lock)
        {
            Try(static file => file.Flush());
        }
    }

    /// <summary>A full disk must not end the frontend.</summary>
    private static void Try(Action<StreamWriter> action)
    {
        try
        {
            if (s_file is { } file)
            {
                action(file);
            }
        }
        catch (IOException)
        {
            s_file = null;
        }
    }
}
