using System.Text;
using VitaSharp.Core.Util;

namespace VitaSharp.Libretro;

/// <summary>The emulator's log lines in the core's own file (<see cref="CoreLogFile"/>) and in the frontend's log, instead of its
/// console.</summary>
internal sealed unsafe class RetroLog : ILogSink
{
    private static bool s_installed;
    private static bool s_consoleBefore;
    private static ILogSink? s_sinkBefore;

    /// <summary>retro_log_printf_t without its variable arguments: the line itself is the format. Null: the frontend has no log.</summary>
    private readonly delegate* unmanaged[Cdecl]<int, byte*, void> _print;

    private RetroLog(delegate* unmanaged[Cdecl]<int, byte*, void> print)
    {
        _print = print;
    }

    /// <summary>Sends the log to the frontend too when it has a log interface (else the console keeps it).</summary>
    public static void Install(delegate* unmanaged[Cdecl]<uint, void*, byte> environment)
    {
        // struct retro_log_callback: one function pointer
        delegate* unmanaged[Cdecl]<int, byte*, void> print = null;
        if (s_installed)
        {
            return;
        }

        if (environment == null || environment(RetroApi.EnvironmentGetLogInterface, &print) == 0)
        {
            print = null;
        }

        s_installed = true;
        s_consoleBefore = Log.ConsoleEnabled;
        s_sinkBefore = Log.Sink;
        Log.ConsoleEnabled &= print == null;
        Log.Sink = new RetroLog(print);
    }

    public static void Remove()
    {
        if (s_installed)
        {
            s_installed = false;
            Log.Sink = s_sinkBefore;
            Log.ConsoleEnabled = s_consoleBefore;
        }
    }

    public void Write(LogLevel level, string thread, string message)
    {
        CoreLogFile.Write(level, thread, message);
        if (_print == null)
        {
            return;
        }

        // RETRO_LOG_DEBUG 0, INFO 1, WARN 2, ERROR 3
        int retroLevel = Math.Max((int)level - (int)LogLevel.Debug, 0);
        fixed (byte* line = Encoding.UTF8.GetBytes(message.Replace("%", "%%") + "\n\0"))
        {
            _print(retroLevel, line);
        }
    }
}
