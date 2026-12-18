using System.Diagnostics;
using System.Globalization;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Kernel;

/// <summary>
/// The longest wait of a low-priority thread (0x80 and up) from its signal to running again, in its three parts, for the
/// log and the F8 capture: from the signal to getting in line for a core (the host had not run the thread yet), in line
/// (the emulated cores were taken), and from the core given to it to running (the host again). Only the middle part is
/// the scheduler's: a file or sound thread that is late with a core free is the host's lateness. Kept after the thread
/// ended. Statistics only: nothing here decides who runs.
/// </summary>
public static partial class Scheduler
{
    private struct WaitParts
    {
        public string? Name;
        public int Uid;
        public int Priority;
        public bool Signalled;
        public long ToLine;
        public long InLine;
        public long ToRunning;
        public long EndedAt;

        public readonly long Total => ToLine + InLine + ToRunning;
    }

    private static WaitParts s_longestWait;

    /// <summary>
    /// The thread has its core: its wait is kept when it is the session's longest. The caller holds the pool's lock. The
    /// object's last signal counts, so a thread signalled again before the host ran it shows a shorter first part, never
    /// a longer one than it had.
    /// </summary>
    /// <param name="lineSince">When it got in line (0: it never had to wait there).</param>
    /// <param name="running">When that wait ended (0 with no such wait).</param>
    /// <param name="tookFreeCore">It found a free core itself and runs on it since then: no other clock reading.</param>
    private static void NoteWaitParts(GuestThread t, Pool pool, long lineSince, long running, bool tookFreeCore)
    {
        long signalled = t.ReadySince;
        t.ReadySince = 0;
        if (pool != s_app || t.Priority < LowPriority)
        {
            return;
        }

        long handed = t.CoreHandedAt;
        if (lineSince == 0)
        {
            // a free core at once, or one given to it on its way to the line (a preempted thread)
            lineSince = handed;
            running = tookFreeCore ? handed : GuestClock.HostNow();
        }

        long toLine = signalled != 0 ? Math.Max(0, lineSince - signalled) : 0;
        if (lineSince >= 0 || toLine + running - lineSince <= s_longestWait.Total) // not kept yet
        {
            return;
        }

        s_longestWait = new WaitParts
        {
            Name = t.Name,
            Uid = t.Uid,
            Priority = t.Priority,
            Signalled = signalled != 0,
            ToLine = toLine,
            InLine = handed - lineSince,
            ToRunning = running - handed,
            EndedAt = running,
        };
    }

    /// <summary>The line of the log and of the F8 capture about that wait, with the time of day it ended.</summary>
    internal static string LongestWaitLine()
    {
        WaitParts longest;
        lock (s_app.L)
        {
            longest = s_longestWait;
        }

        if (longest.Name == null)
        {
            return "PERF core wait: no low-priority thread waited";
        }

        DateTime ended = DateTime.Now - Stopwatch.GetElapsedTime(longest.EndedAt, GuestClock.HostNow());
        string toLine = longest.Signalled ? Milliseconds(longest.ToLine) : "unknown, no signal woke it";
        return string.Create(CultureInfo.InvariantCulture,
            $"PERF core wait: longest of a low-priority thread {Milliseconds(longest.Total)}, {longest.Name} 0x{longest.Uid:X} prio {longest.Priority}, ended {ended:HH:mm:ss.fff}; signal to line {toLine} (host), line to core {Milliseconds(longest.InLine)} (emulated cores), core to running {Milliseconds(longest.ToRunning)} (host)");
    }

    private static string Milliseconds(long ticks)
    {
        return string.Create(CultureInfo.InvariantCulture, $"{ticks * 1000.0 / Stopwatch.Frequency:F1} ms");
    }
}
