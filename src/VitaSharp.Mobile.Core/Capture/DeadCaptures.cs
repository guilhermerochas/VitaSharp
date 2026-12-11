using VitaSharp.Core.Capture;

namespace VitaSharp.Mobile.Core.Capture;

/// <summary>
/// The phone's game start closes the "Gravar tudo" captures a dead game process left open (the app died with the game
/// inside it while recording: SIGSEGV, out of memory, the system's low-memory killer). The Android app runs the game in
/// its own process and has no launcher that outlives it, so the next game start is the closer, as the desktop's
/// Runner.CollectDeadCaptures and the libretro core's CoreCapture.SalvageDeadCaptures (docs/notes/session-capture.md,
/// "crash-safe capture"). A capture of this process (alive) is never touched.
/// </summary>
public static class DeadCaptures
{
    /// <summary>Who closed the capture, in its crash.txt, session.txt and report.txt.</summary>
    public const string Closer = "the next game start";

    /// <summary>
    /// The first step, before this session's log takes last.log's place: log.txt, crash.txt and session.txt of every
    /// capture a dead process left open under <paramref name="capturesRoot"/>. Empty when the folder cannot be read.
    /// </summary>
    public static List<CaptureCrashSalvage.Claimed> Collect(string capturesRoot)
    {
        try
        {
            return CaptureCrashSalvage.CollectOrphans(capturesRoot, Closer);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // the captures folder cannot be read (none yet, or no access to the shared storage): nothing to close, the
            // game starts as before
            return [];
        }
    }

    /// <summary>The rest of <see cref="Collect"/> (the analysis, the privacy pass and the zip), once the log is open.</summary>
    public static void Finish(List<CaptureCrashSalvage.Claimed> captures, CapturePrivacy? privacy = null, bool zip = true)
    {
        foreach (CaptureCrashSalvage.Claimed claimed in captures)
        {
            CaptureCrashSalvage.Finish(claimed, privacy, zip);
        }
    }

    /// <summary>The session log's line: how many dead captures this start collected (0 included).</summary>
    public static string Summary(int collected)
    {
        return $"[capture] dead captures collected: {collected}";
    }
}
