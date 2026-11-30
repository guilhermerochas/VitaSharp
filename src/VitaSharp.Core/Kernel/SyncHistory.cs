using System.Runtime.CompilerServices;
using System.Text;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Kernel;

/// <summary>What a <see cref="SyncHistoryEntry"/> records (the object kind is implied by the op).</summary>
internal enum SyncOp : byte
{
    None = 0,

    /// <summary>sceKernelSignalSema. Arg: units; After: count; Extra: the waiters it found.</summary>
    SemaSignal,
    /// <summary>A sema wait or poll that took its units without sleeping. After: count.</summary>
    SemaTookAtOnce,
    /// <summary>A sema wait that slept and was given its units. After: count.</summary>
    SemaWoken,

    /// <summary>A wait that ended by its timeout (WAIT_TIMEOUT); repeats of the same thread are folded.</summary>
    TimedOut,
    /// <summary>A cancel: every waiter released with WAIT_CANCEL. After: the new count or pattern; Extra: waiters.</summary>
    Cancelled,

    /// <summary>sceKernelSetEventFlag. Arg: bits; Before/After: the pattern (after: what the woken waiters left);
    /// Extra: the waiters it satisfied.</summary>
    FlagSet,
    /// <summary>sceKernelClearEventFlag (pattern AND Arg). Before/After: the pattern.</summary>
    FlagClear,
    /// <summary>A flag wait or poll satisfied at once. Arg: bits; Extra: mode; Before/After: the pattern.</summary>
    FlagTookAtOnce,
    /// <summary>A flag wait that goes to sleep. Arg: bits; Extra: mode; After: the pattern it found.</summary>
    FlagWaits,
    /// <summary>A flag wait satisfied by a set while it slept. Arg: bits; Extra: mode; After: the pattern it got.</summary>
    FlagWoken,
    /// <summary>A flag poll whose condition did not hold (EVF_COND). Arg: bits; Extra: mode; After: the pattern.</summary>
    FlagPollFailed,
    /// <summary>A flag wait that ended by its timeout. Arg: bits; Extra: mode; After: the pattern.</summary>
    FlagTimedOut,

    /// <summary>A mutex lock or try-lock that took it at once. After: the lock count.</summary>
    MutexLocked,
    /// <summary>A mutex lock that goes to sleep. Arg: the owner's UID.</summary>
    MutexWaits,
    /// <summary>A lock that slept and was handed the mutex. After: the lock count.</summary>
    MutexWoken,
    /// <summary>A try-lock refused (held). Arg: the owner's UID.</summary>
    MutexTryFailed,
    /// <summary>The unlock that freed it. Arg: the thread it was handed to (0: none); Extra: the waiters it found.</summary>
    MutexUnlock,

    /// <summary>sceKernelWaitCond: its mutex unlocked, it sleeps. Arg: the mutex UID; Extra: waiters before it.</summary>
    CondWaits,
    /// <summary>A cond wait released by a signal (it now takes its mutex back).</summary>
    CondWoken,
    /// <summary>sceKernelSignalCond. Arg: the thread it released (0: no waiter, the signal is lost).</summary>
    CondSignal,
    /// <summary>sceKernelSignalCondAll. Extra: the waiters it released.</summary>
    CondSignalAll,
    /// <summary>sceKernelSignalCondTo. Arg: the target; Extra: 1 when the target was waiting.</summary>
    CondSignalTo,

    /// <summary>A send that moved its bytes without sleeping. Arg: bytes asked; After: bytes in the buffer.</summary>
    PipeSent,
    /// <summary>A receive that got its bytes without sleeping. Arg: bytes asked; After: bytes in the buffer.</summary>
    PipeReceived,
    /// <summary>A send that goes to sleep (buffer full or senders ahead). Arg: bytes asked; After: bytes in the buffer.</summary>
    PipeSendWaits,
    /// <summary>A receive that goes to sleep. Arg: bytes asked; After: bytes in the buffer.</summary>
    PipeReceiveWaits,
    /// <summary>A send that slept and was served. Arg: bytes asked; After: bytes in the buffer.</summary>
    PipeSendWoken,
    /// <summary>A receive that slept and was served. Arg: bytes asked; After: bytes in the buffer.</summary>
    PipeReceiveWoken,
    /// <summary>A Try send refused (MPP_FULL). Arg: bytes asked; After: bytes in the buffer.</summary>
    PipeSendFailed,
    /// <summary>A Try receive refused (MPP_EMPTY). Arg: bytes asked; After: bytes in the buffer.</summary>
    PipeReceiveFailed,
}

/// <summary>One operation on a sync object: when (guest clock ticks), the calling thread and its guest cycles at that
/// moment, the op's argument and the object's state before and after it. 40 bytes.</summary>
internal struct SyncHistoryEntry
{
    public long Ticks;
    public long Cycles;
    public int ThreadUid;
    public uint Arg;
    public uint Before;
    public uint After;
    public SyncOp Op;
    /// <summary>Waiters found or released, or an event flag wait's mode.</summary>
    public byte Extra;
    /// <summary>Further identical refusals (timeout, failed poll) of the same thread folded into this entry.</summary>
    public ushort Repeats;
}

[InlineArray(SyncHistory.Length)]
internal struct SyncHistoryRing
{
    private SyncHistoryEntry _first;
}

/// <summary>
/// The last operations on a sync object (semaphore, event flag, mutex, cond, message pipe), for the thread dumps
/// (watchdog STALL, F8 capture report, end of run), shown for the objects a thread waits on. A protocol that loses a
/// wake-up shows there: Dead Space's audio stopped when the output thread's signal found no waiter; a cond signal that
/// finds nobody waiting, a flag set of bits the waiter does not wait for, a mutex handed to someone else are the same
/// kind of evidence. A fixed ring inside the object (no allocation per operation), written under the object's lock by
/// the operation that already holds it; the text is built only when a dump asks for it. Not part of save states: it
/// starts empty after a load.
/// </summary>
internal struct SyncHistory
{
    /// <summary>How many operations the history keeps.</summary>
    public const int Length = 6;

    /// <summary>How long a dump waits for the object's lock before it reads the ring without it: a host thread stuck
    /// holding the lock must not hang the watchdog too (RPCS3's thread dump uses a bounded try-lock the same way).</summary>
    internal static int LockWaitMs = 50;

    private SyncHistoryRing _ring;

    /// <summary>Entries written so far (the next one goes at this modulo <see cref="Length"/>).</summary>
    private int _count;

    /// <summary>Entries of the ring that hold an operation (at most <see cref="Length"/>).</summary>
    private int _valid;

    /// <summary>Records an operation by the calling guest thread (the caller holds the object's lock).</summary>
    public void Record(SyncOp op, uint arg = 0, uint before = 0, uint after = 0, int extra = 0)
    {
        GuestThread? thread = GuestThread.Current;
        int threadUid = thread?.Uid ?? 0;
        long cycles = thread?.OwnCycles ?? 0;
        long ticks = GuestClock.Ticks;
        if ((op is SyncOp.TimedOut or SyncOp.FlagTimedOut) && _valid > 0)
        {
            ref SyncHistoryEntry wait = ref _ring[(_count - 1) % Length];
            if (wait.ThreadUid == threadUid && Sleeps(wait.Op))
            {
                // the wait this thread started ended by its timeout: one entry, so a polling loop folds below
                _count--;
                _valid--;
            }
        }

        if (Folds(op) && _valid > 0)
        {
            ref SyncHistoryEntry last = ref _ring[(_count - 1) % Length];
            if (last.Op == op && last.ThreadUid == threadUid && last.Arg == arg)
            {
                if (last.Repeats < ushort.MaxValue)
                {
                    last.Repeats++;
                }

                last.Ticks = ticks;
                last.Cycles = cycles;
                last.Before = before;
                last.After = after;
                return;
            }
        }

        ref SyncHistoryEntry entry = ref _ring[_count % Length];
        entry.Ticks = ticks;
        entry.Cycles = cycles;
        entry.ThreadUid = threadUid;
        entry.Arg = arg;
        entry.Before = before;
        entry.After = after;
        entry.Op = op;
        entry.Extra = (byte)Math.Clamp(extra, 0, byte.MaxValue);
        entry.Repeats = 0;
        _count++;
        _valid = Math.Min(_valid + 1, Length);
    }

    /// <summary>The entry a thread writes when it goes to sleep; its timeout replaces it.</summary>
    private static bool Sleeps(SyncOp op) => op is SyncOp.FlagWaits or SyncOp.MutexWaits or SyncOp.CondWaits
        or SyncOp.PipeSendWaits or SyncOp.PipeReceiveWaits;

    /// <summary>Refusals a thread repeats in a loop (a timed wait, a poll): one entry with a count.</summary>
    private static bool Folds(SyncOp op) => op is SyncOp.TimedOut or SyncOp.FlagTimedOut or SyncOp.FlagPollFailed
        or SyncOp.MutexTryFailed or SyncOp.PipeSendFailed or SyncOp.PipeReceiveFailed;

    /// <summary>The entries, oldest first, copied into <paramref name="destination"/> (at least <see cref="Length"/>
    /// long); returns how many.</summary>
    public readonly int CopyTo(Span<SyncHistoryEntry> destination)
    {
        int n = _valid;
        for (int i = 0; i < n; i++)
        {
            destination[i] = _ring[(_count - n + i) % Length];
        }

        return n;
    }

    /// <summary>
    /// The history as the thread dumps show it, times relative to <paramref name="nowTicks"/>:
    /// <c>last ops: -12.1 ms [cycle 81234] set 0x2 by 0x40010040 (0x0 -&gt; 0x2, woke 0), ...</c>. Read under
    /// <paramref name="gate"/> (the object's lock) when it can be taken within <see cref="LockWaitMs"/>; otherwise read
    /// as it is and marked so.
    /// </summary>
    public static string Describe(object gate, ref SyncHistory history, long nowTicks)
    {
        Span<SyncHistoryEntry> entries = stackalloc SyncHistoryEntry[Length];
        bool locked = Monitor.TryEnter(gate, LockWaitMs);
        int n;
        try
        {
            n = history.CopyTo(entries);
        }
        finally
        {
            if (locked)
            {
                Monitor.Exit(gate);
            }
        }

        if (n == 0)
        {
            return locked ? "" : "last ops: none (read without the lock)";
        }

        var sb = new StringBuilder("last ops:");
        for (int i = 0; i < n; i++)
        {
            sb.Append(i == 0 ? " " : ", ");
            Append(sb, entries[i], nowTicks);
        }

        if (!locked)
        {
            sb.Append(" (read without the lock)");
        }

        return sb.ToString();
    }

    private static void Append(StringBuilder sb, in SyncHistoryEntry entry, long nowTicks)
    {
        double agoMs = (nowTicks - entry.Ticks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        sb.Append(FormattableString.Invariant($"-{agoMs:F1} ms [cycle {entry.Cycles}] "));
        string thread = Uid(entry.ThreadUid);
        string repeats = entry.Repeats > 0 ? FormattableString.Invariant($" x{entry.Repeats + 1}") : "";
        switch (entry.Op)
        {
            case SyncOp.SemaSignal:
                sb.Append("signal by ").Append(thread).Append(entry.Extra == 0
                    ? $" found no waiter (count {(int)entry.After})"
                    : $" found {entry.Extra} waiting (count {(int)entry.After})");
                break;
            case SyncOp.SemaTookAtOnce:
                sb.Append(thread).Append($" took units at once (count {(int)entry.After})");
                break;
            case SyncOp.SemaWoken:
                sb.Append(thread).Append($" woken with its units (count {(int)entry.After})");
                break;
            case SyncOp.TimedOut:
                sb.Append(thread).Append(" timed out").Append(repeats);
                break;
            case SyncOp.Cancelled:
                sb.Append("cancel by ").Append(thread).Append($" (now 0x{entry.After:X}, released {entry.Extra})");
                break;
            case SyncOp.FlagSet:
                sb.Append($"set 0x{entry.Arg:X} by ").Append(thread)
                    .Append($" (0x{entry.Before:X} -> 0x{entry.After:X}, woke {entry.Extra})");
                break;
            case SyncOp.FlagClear:
                sb.Append($"clear to &0x{entry.Arg:X} by ").Append(thread).Append($" (0x{entry.Before:X} -> 0x{entry.After:X})");
                break;
            case SyncOp.FlagTookAtOnce:
                sb.Append(thread).Append($" took 0x{entry.Arg:X} {FlagMode(entry.Extra)} at once (0x{entry.Before:X} -> 0x{entry.After:X})");
                break;
            case SyncOp.FlagWaits:
                sb.Append(thread).Append($" waits 0x{entry.Arg:X} {FlagMode(entry.Extra)} (pattern 0x{entry.After:X})");
                break;
            case SyncOp.FlagWoken:
                sb.Append(thread).Append($" woken for 0x{entry.Arg:X} {FlagMode(entry.Extra)} (got 0x{entry.After:X})");
                break;
            case SyncOp.FlagPollFailed:
                sb.Append(thread).Append($" polled 0x{entry.Arg:X} {FlagMode(entry.Extra)}, not set (pattern 0x{entry.After:X})").Append(repeats);
                break;
            case SyncOp.FlagTimedOut:
                sb.Append(thread).Append($" timed out waiting 0x{entry.Arg:X} {FlagMode(entry.Extra)} (pattern 0x{entry.After:X})").Append(repeats);
                break;
            case SyncOp.MutexLocked:
                sb.Append(thread).Append($" locked at once (count {(int)entry.After})");
                break;
            case SyncOp.MutexWaits:
                sb.Append(thread).Append(" waits (held by ").Append(Uid((int)entry.Arg)).Append(')');
                break;
            case SyncOp.MutexWoken:
                sb.Append(thread).Append($" got it after waiting (count {(int)entry.After})");
                break;
            case SyncOp.MutexTryFailed:
                sb.Append(thread).Append(" try-lock refused (held by ").Append(Uid((int)entry.Arg)).Append(')').Append(repeats);
                break;
            case SyncOp.MutexUnlock:
                sb.Append("unlock by ").Append(thread).Append(entry.Arg == 0
                    ? " (free, no waiter)"
                    : $" handed to {Uid((int)entry.Arg)} ({entry.Extra} waiting)");
                break;
            case SyncOp.CondWaits:
                sb.Append(thread).Append(" waits (mutex ").Append(Uid((int)entry.Arg)).Append($" unlocked, {entry.Extra} ahead)");
                break;
            case SyncOp.CondWoken:
                sb.Append(thread).Append(" woken by a signal");
                break;
            case SyncOp.CondSignal:
                sb.Append("signal by ").Append(thread).Append(entry.Arg == 0 ? " found no waiter" : $" woke {Uid((int)entry.Arg)}");
                break;
            case SyncOp.CondSignalAll:
                sb.Append("signal all by ").Append(thread).Append(entry.Extra == 0 ? " found no waiter" : $" woke {entry.Extra}");
                break;
            case SyncOp.CondSignalTo:
                sb.Append("signal to ").Append(Uid((int)entry.Arg)).Append(" by ").Append(thread)
                    .Append(entry.Extra == 0 ? ": not waiting" : ": woke it");
                break;
            case SyncOp.PipeSent:
                sb.Append(thread).Append($" sent {entry.Arg} bytes at once (buffer {entry.After})");
                break;
            case SyncOp.PipeReceived:
                sb.Append(thread).Append($" received {entry.Arg} bytes at once (buffer {entry.After})");
                break;
            case SyncOp.PipeSendWaits:
                sb.Append(thread).Append($" waits to send {entry.Arg} bytes (buffer {entry.After})");
                break;
            case SyncOp.PipeReceiveWaits:
                sb.Append(thread).Append($" waits to receive {entry.Arg} bytes (buffer {entry.After})");
                break;
            case SyncOp.PipeSendWoken:
                sb.Append(thread).Append($" sent {entry.Arg} bytes after waiting (buffer {entry.After})");
                break;
            case SyncOp.PipeReceiveWoken:
                sb.Append(thread).Append($" received {entry.Arg} bytes after waiting (buffer {entry.After})");
                break;
            case SyncOp.PipeSendFailed:
                sb.Append(thread).Append($" try-send {entry.Arg} bytes refused, full (buffer {entry.After})").Append(repeats);
                break;
            case SyncOp.PipeReceiveFailed:
                sb.Append(thread).Append($" try-receive {entry.Arg} bytes refused, empty (buffer {entry.After})").Append(repeats);
                break;
            default:
                sb.Append(entry.Op.ToString());
                break;
        }
    }

    private static string Uid(int uid) => uid == 0 ? "host" : $"0x{uid:X}";

    private static string FlagMode(byte mode)
    {
        string kind = (mode & EventFlag.WaitOr) != 0 ? "OR" : "AND";
        if ((mode & EventFlag.WaitClear) != 0)
        {
            return kind + "|CLEAR";
        }

        return (mode & EventFlag.WaitClearPat) != 0 ? kind + "|CLEARPAT" : kind;
    }
}
