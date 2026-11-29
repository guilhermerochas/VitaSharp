using System.Runtime.CompilerServices;
using System.Text;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Kernel;

/// <summary>
/// The last operations on a semaphore, for thread dumps (watchdog, F8 capture, end of run): who signalled it and
/// whether a waiter was there, who took a unit at once (no sleep) or after sleeping, and the timed-out waits (repeats of
/// the same thread folded into one entry). A protocol that loses a wake-up for good shows in the waited semaphore's
/// history: Dead Space's audio stopped when the output thread's signal found no waiter (count 1) and the mixer later took
/// that unit at once, a round more than the output thread had asked for; the dump only had "count 0, last signalled by".
/// The entries live in the object (no allocation per operation) and are written under its lock.
/// </summary>
public sealed partial class Semaphore
{
    /// <summary>How many operations the history keeps.</summary>
    internal const int HistoryLength = 6;

    /// <summary>What an entry records.</summary>
    internal enum HistoryOp : byte
    {
        None = 0,
        /// <summary>sceKernelSignalSema; <see cref="HistoryEntry.Waiters"/> is the queue the signal found.</summary>
        Signal,
        /// <summary>A wait or poll that took its units without sleeping.</summary>
        TookAtOnce,
        /// <summary>A wait that slept and was given its units by a signal.</summary>
        Woken,
        /// <summary>A wait that ended by its timeout (WAIT_TIMEOUT).</summary>
        TimedOut,
    }

    /// <summary>One operation: when (guest ticks), by which thread, the count after it and the waiters a signal found.</summary>
    internal struct HistoryEntry
    {
        public long Ticks;
        public int ThreadUid;
        public int CountAfter;
        public HistoryOp Op;
        public byte Waiters;
        /// <summary>Further timed-out waits of the same thread folded into this entry.</summary>
        public ushort Repeats;
    }

    [InlineArray(HistoryLength)]
    internal struct HistoryRing
    {
        private HistoryEntry _first;
    }

    private HistoryRing _history;

    /// <summary>Entries written so far (the next one goes at this modulo <see cref="HistoryLength"/>).</summary>
    private int _historyCount;

    /// <summary>Records an operation (the caller holds the semaphore's lock).</summary>
    private void Record(HistoryOp op, int waitersFound = 0)
    {
        int threadUid = GuestThread.Current?.Uid ?? 0;
        if (op == HistoryOp.TimedOut && _historyCount > 0)
        {
            ref HistoryEntry last = ref _history[(_historyCount - 1) % HistoryLength];
            if (last.Op == HistoryOp.TimedOut && last.ThreadUid == threadUid)
            {
                if (last.Repeats < ushort.MaxValue)
                {
                    last.Repeats++;
                }

                last.Ticks = GuestClock.Ticks;
                last.CountAfter = Count;
                return;
            }
        }

        ref HistoryEntry entry = ref _history[_historyCount % HistoryLength];
        entry.Ticks = GuestClock.Ticks;
        entry.ThreadUid = threadUid;
        entry.CountAfter = Count;
        entry.Op = op;
        entry.Waiters = (byte)Math.Min(waitersFound, byte.MaxValue);
        entry.Repeats = 0;
        _historyCount++;
    }

    /// <summary>The history, oldest first (a copy taken under the lock).</summary>
    internal HistoryEntry[] History()
    {
        lock (this)
        {
            int n = Math.Min(_historyCount, HistoryLength);
            var entries = new HistoryEntry[n];
            for (int i = 0; i < n; i++)
            {
                entries[i] = _history[(_historyCount - n + i) % HistoryLength];
            }

            return entries;
        }
    }

    /// <summary>The history as the thread dump shows it, times relative to <paramref name="nowTicks"/>:
    /// <c>-12.1 ms signal by 0x4001033D found no waiter (count 1); -5.0 ms 0x4001032F took a unit at once (count 0)</c>.</summary>
    internal string DescribeHistory(long nowTicks)
    {
        HistoryEntry[] entries = History();
        if (entries.Length == 0)
        {
            return "";
        }

        var sb = new StringBuilder("; last ops:");
        for (int i = 0; i < entries.Length; i++)
        {
            HistoryEntry entry = entries[i];
            double agoMs = (nowTicks - entry.Ticks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            sb.Append(i == 0 ? " " : ", ").Append(FormattableString.Invariant($"-{agoMs:F1} ms "));
            string thread = $"0x{entry.ThreadUid:X}";
            switch (entry.Op)
            {
                case HistoryOp.Signal:
                    sb.Append("signal by ").Append(thread).Append(entry.Waiters == 0
                        ? $" found no waiter (count {entry.CountAfter})"
                        : $" found {entry.Waiters} waiting (count {entry.CountAfter})");
                    break;
                case HistoryOp.TookAtOnce:
                    sb.Append(thread).Append($" took units at once (count {entry.CountAfter})");
                    break;
                case HistoryOp.Woken:
                    sb.Append(thread).Append($" woken with its units (count {entry.CountAfter})");
                    break;
                case HistoryOp.TimedOut:
                    sb.Append(thread).Append(entry.Repeats > 0 ? $" timed out x{entry.Repeats + 1}" : " timed out");
                    break;
                default:
                    break;
            }
        }

        return sb.ToString();
    }
}
