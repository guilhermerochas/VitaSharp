using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace VitaSharp.Core.Util;

/// <summary>
/// The host thread recording the guest's GXM scenes: the one that called <c>sceGxmBeginScene</c> last. A game's job
/// system may record each frame's draws on a different job thread (Killzone Mercenary: the main thread submits a render
/// job and polls until the job thread that ran it clears its flag), so the thread the frame waits for moves. The
/// Android app listens to <see cref="Changed"/> to move that thread to the fast cores at once
/// (<c>VITASHARP_ANDROID_GXM_THREAD=big</c>, Mobile.Core Performance/ThreadPlacement.cs). With no listener a scene
/// costs one field read. The changes are counted and the last ones kept for the "PERF scene recorder" line of the log
/// and of the F8 capture (<see cref="ReportWindow"/>): each one may cost sched_setaffinity calls, and no other line
/// tells a game that changes recorder at every scene from one that never does.
/// </summary>
public static class GpuSubmitterThread
{
    /// <summary>How many of the last changes the line lists.</summary>
    internal const int KeptChanges = 8;

    private readonly record struct Change(long Timestamp, int Tid, string? Name, int Previous, string? PreviousName);

    /// <summary>Guards the counts and the kept changes; taken only by a change and by a report.</summary>
    private static readonly object s_lock = new();
    private static readonly Change[] s_last = new Change[KeptChanges];
    private static long s_changes, s_refused, s_session;
    private static long s_moves, s_moveTicks, s_latePlans;
    private static long s_sessionStart = Stopwatch.GetTimestamp();

    private static int s_current;

    /// <summary>When the session of the counts began: the last <see cref="Reset"/>.</summary>
    internal static long SessionStart
    {
        get
        {
            lock (s_lock)
            {
                return s_sessionStart;
            }
        }
    }

    /// <summary>Raised on the guest thread that began a scene when it is not the one that began the previous scene:
    /// (new host thread id, previous host thread id or 0).</summary>
    public static Action<int, int>? Changed;

    /// <summary>The host thread id of the last scene's recorder (0: none yet).</summary>
    public static int Current => Volatile.Read(ref s_current);

    /// <summary>A scene began on the host thread <paramref name="hostTid"/>.</summary>
    public static void SceneBegan(int hostTid)
    {
        Action<int, int>? changed = Changed;
        if (changed == null || hostTid == 0)
        {
            return;
        }

        int previous = Interlocked.Exchange(ref s_current, hostTid);
        if (previous != hostTid)
        {
            Note(hostTid, previous);
            changed(hostTid, previous);
        }
    }

    /// <summary>Keeps a change for the report; the names are taken now, while both threads have theirs. No allocation:
    /// it runs on the guest's thread.</summary>
    private static void Note(int tid, int previous)
    {
        NativeThread.Names.TryGetValue(tid, out string? name);
        NativeThread.Names.TryGetValue(previous, out string? previousName);
        long now = Stopwatch.GetTimestamp();
        lock (s_lock)
        {
            s_last[s_changes % KeptChanges] = new Change(now, tid, name, previous, previousName);
            s_changes++;
        }
    }

    /// <summary>The system refused to move the new recorder to the fast cores: the key has no effect on that thread.</summary>
    public static void MoveRefused()
    {
        lock (s_lock)
        {
            s_refused++;
        }
    }

    /// <summary>A change of recorder made the system call that sets a thread's cores: how long it took. No allocation.</summary>
    public static void NoteMove(long ticks)
    {
        lock (s_lock)
        {
            s_moves++;
            s_moveTicks += ticks;
        }
    }

    /// <summary>A placement step had worked out its plan for the recorder before the current one.</summary>
    public static void NoteLatePlan()
    {
        lock (s_lock)
        {
            s_latePlans++;
        }
    }

    /// <summary>Forgets the recorder and the counts (a new session, which may be in the same process; tests).</summary>
    public static void Reset()
    {
        Volatile.Write(ref s_current, 0);
        lock (s_lock)
        {
            Array.Clear(s_last);
            s_changes = 0;
            s_refused = 0;
            s_moves = 0;
            s_moveTicks = 0;
            s_latePlans = 0;
            s_session++;
            s_sessionStart = Stopwatch.GetTimestamp();
        }
    }

    /// <summary>One reader of the changes: the periodic summary and the F8 capture each have their own, so neither
    /// shortens the other's window.</summary>
    internal sealed class ReportWindow
    {
        private long _session = -1;
        private long _changes;
        private long _start;

        /// <summary>"PERF scene recorder": the changes since this window's previous line (or since the session began) up
        /// to <paramref name="now"/> (a Stopwatch timestamp), and the last ones of the session with the thread that was
        /// and the one that became the recorder. Null while nobody listens and nothing changed (the key is off).</summary>
        public string? Line(long now)
        {
            lock (s_lock)
            {
                if (_session != s_session)
                {
                    _session = s_session;
                    _changes = 0;
                    _start = s_sessionStart;
                }

                if (Changed == null && s_changes == 0)
                {
                    return null;
                }

                long changes = s_changes - _changes;
                double seconds = Math.Max(0.001, Stopwatch.GetElapsedTime(_start, now).TotalSeconds);
                _changes = s_changes;
                _start = now;
                var line = new StringBuilder();
                line.Append(CultureInfo.InvariantCulture, $"PERF scene recorder ({EnvVars.AndroidGxmThread}): {changes} changes of thread in the last {seconds:F1} s ({changes / seconds:F1}/s), {s_changes} in the session");
                if (s_refused > 0)
                {
                    line.Append(CultureInfo.InvariantCulture, $", {s_refused} refused by the system");
                }

                if (s_moves > 0 || s_latePlans > 0)
                {
                    double microseconds = s_moveTicks * 1e6 / Stopwatch.Frequency / Math.Max(1, s_moves);
                    line.Append(CultureInfo.InvariantCulture, $"; cores set by {s_moves} calls in the session ({microseconds:F1} us each), {s_latePlans} plans came late");
                }

                long kept = Math.Min(s_changes, KeptChanges);
                for (long i = 0; i < kept; i++)
                {
                    Change change = s_last[(s_changes - 1 - i) % KeptChanges];
                    double ago = Math.Max(0, Stopwatch.GetElapsedTime(change.Timestamp, now).TotalSeconds);
                    line.Append(i == 0 ? "; latest first: " : "; ");
                    AppendThread(line, change.Previous, change.PreviousName);
                    line.Append(" -> ");
                    AppendThread(line, change.Tid, change.Name);
                    line.Append(CultureInfo.InvariantCulture, $" {ago:F1} s ago");
                }

                return line.ToString();
            }
        }

        private static void AppendThread(StringBuilder line, int tid, string? name)
        {
            if (tid == 0)
            {
                line.Append("none");
            }
            else if (name == null)
            {
                line.Append(CultureInfo.InvariantCulture, $"thread {tid}");
            }
            else
            {
                line.Append(CultureInfo.InvariantCulture, $"'{name}' ({tid})");
            }
        }
    }
}
