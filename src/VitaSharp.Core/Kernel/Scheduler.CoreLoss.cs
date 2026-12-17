using System.Globalization;
using System.Text;

namespace VitaSharp.Core.Kernel;

/// <summary>
/// The last cores low-priority threads (a game's file and loader threads) lost to another thread, with how long they
/// then waited for one: a stream whose reader stops between two writes goes wrong for good in some games, long after
/// the wait itself is over (FIFA 13's commentary). In the session report and the F8 capture.
/// </summary>
public static partial class Scheduler
{
    private const int CoreLossesKept = 512; // a stuck voice shows seconds after the wait that broke it
    private const int CoreLossesShown = 64;
    private const int LowPriority = 0x80;
    private const int CoreLossMicroseconds = 1000;

    /// <summary>What <see cref="CoreLossesAround"/> covers, in seconds: a voice plays what its ring still holds (up to a
    /// few seconds) before it reaches the bytes that were not refilled.</summary>
    private const int CoreLossSecondsBefore = 4, CoreLossSecondsAfter = 1;

    private struct CoreLoss
    {
        public DateTime At;
        public string Name;
        public int Uid;
        public int TakenBy;
        public long Microseconds;
        public long RunCycles;
    }

    private static readonly CoreLoss[] s_coreLosses = new CoreLoss[CoreLossesKept];
    private static long s_coreLossCount;

    /// <summary>Notes who runs on the core a low-priority thread just left against its will. The caller holds the
    /// pool's lock.</summary>
    private static void MarkCoreLoss(Pool pool, GuestThread t, int core)
    {
        if (pool == s_app && t.Priority >= LowPriority && core >= 0 && core < MaxCores && !t.CoreGranted)
        {
            t.CoreLostTo = pool.Owners[core]?.Uid ?? 0;
            t.CoreLostAfterCycles = TurnCycles(t);
        }
    }

    /// <summary>The wait after a lost core ended: kept when it was a long one. The caller holds the pool's lock.</summary>
    private static void NoteCoreLoss(GuestThread t, long microseconds)
    {
        int takenBy = t.CoreLostTo;
        t.CoreLostTo = 0;
        if (microseconds < CoreLossMicroseconds)
        {
            return;
        }

        s_coreLosses[s_coreLossCount % CoreLossesKept] = new CoreLoss
        {
            At = DateTime.Now,
            Name = t.Name,
            Uid = t.Uid,
            TakenBy = takenBy,
            Microseconds = microseconds,
            RunCycles = t.CoreLostAfterCycles,
        };
        s_coreLossCount++;
    }

    /// <summary>The report's line: how many such waits there were and the last <paramref name="shown"/> of them.</summary>
    internal static string CoreLossLine(int shown = CoreLossesShown)
    {
        return CoreLossText(shown, DateTime.MinValue, DateTime.MaxValue);
    }

    /// <summary>The same line with every wait still kept that ended from <see cref="CoreLossSecondsBefore"/> s before
    /// <paramref name="moment"/> to <see cref="CoreLossSecondsAfter"/> s after it: the ones that can be behind a stream
    /// that went wrong then, however many came later.</summary>
    internal static string CoreLossesAround(DateTime moment)
    {
        return CoreLossText(CoreLossesKept, moment.AddSeconds(-CoreLossSecondsBefore), moment.AddSeconds(CoreLossSecondsAfter));
    }

    private static string CoreLossText(int shown, DateTime from, DateTime to)
    {
        var losses = new CoreLoss[CoreLossesKept];
        long count;
        lock (s_app.L)
        {
            s_coreLosses.CopyTo(losses, 0);
            count = s_coreLossCount;
        }

        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"PERF core losses: {count} waits over {CoreLossMicroseconds / 1000} ms after a low-priority thread lost its core");
        long kept = Math.Min(Math.Min(count, CoreLossesKept), shown);
        for (long i = count - kept; i < count; i++)
        {
            ref CoreLoss loss = ref losses[i % CoreLossesKept];
            if (loss.At < from || loss.At > to)
            {
                continue;
            }

            text.Append(CultureInfo.InvariantCulture, $"; {loss.At:HH:mm:ss.fff} {loss.Name} 0x{loss.Uid:X} to 0x{loss.TakenBy:X} {loss.Microseconds / 1000.0:F1} ms ({loss.RunCycles / 1000} k cycles into its turn)");
        }

        return text.ToString();
    }

    /// <summary>A new session starts without the last one's losses.</summary>
    private static void ForgetCoreLosses()
    {
        lock (s_app.L)
        {
            Array.Clear(s_coreLosses);
            s_coreLossCount = 0;
        }
    }
}
