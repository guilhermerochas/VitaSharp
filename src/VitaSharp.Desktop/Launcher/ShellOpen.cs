using System.Diagnostics;
using VitaSharp.Core.Util;

namespace VitaSharp.Desktop.Launcher;

/// <summary>
/// Hands a folder, file or link to the system (the file manager, the browser). A refusal (no handler, no desktop
/// session, the target gone) leaves the launcher as it was and goes to the log: a click that did nothing used to
/// leave no trace.
/// </summary>
internal static class ShellOpen
{
    /// <summary>Opens <paramref name="target"/> with the system's handler; false (logged) when the system refused.</summary>
    /// <param name="target">The path or URL.</param>
    /// <param name="what">What it is, for the log line ("the data folder", "a link"; no path in the log).</param>
    public static bool Open(string target, string what)
    {
        return Start(new ProcessStartInfo(target) { UseShellExecute = true }, what, static info => Process.Start(info));
    }

    /// <summary>Runs <paramref name="info"/> through <paramref name="start"/> (Process.Start; a test passes its own).</summary>
    internal static bool Start(ProcessStartInfo info, string what, Func<ProcessStartInfo, Process?> start)
    {
        try
        {
            using Process? started = start(info);
            return true;
        }
        catch (Exception e)
        {
            // any refusal of the system (Win32Exception, no shell on this desktop, ...) must not take the launcher down
            Log.Warn($"Launcher: the system could not open {what}: {e.GetType().Name}: {e.Message}");
            return false;
        }
    }
}
