using System.Collections.Concurrent;
using System.Diagnostics;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Cpu;

/// <summary>
/// The lag ledger of a guest thread (see <see cref="GuestClock.LeaveOutLag"/>): from the moment the thread takes an
/// emulated core (<see cref="ResetThrottle"/>) to the moment it gives it away (<see cref="SettleThrottle"/>), its host
/// time on that core (without the host's GC pauses) against the time its instructions and charged HLE cycles take on
/// the emulated CPU. A thread whose host time is ahead by more than the allowance asks the clock to stand still for the
/// difference. A blocked thread holds no core and has no ledger, so only the threads the console would be running
/// count; the threads that wait for a host core or translate cold code while holding an emulated one are the late ones.
/// </summary>
public sealed unsafe partial class CpuCore
{
    /// <summary>Host timestamp when the thread took its core; 0 while it holds none (read by other threads).</summary>
    private long _lagStart;
    /// <summary>The guest clock as waits measure it (<see cref="GuestClock.WaitTicks"/>) when the thread took its core.</summary>
    private long _lagGuestStart;

    /// <summary>Instructions and charged cycles since the thread took its core (the pacing ledger restarts on its own
    /// rules; this one only at the core).</summary>
    private long _lagInstructions;

    /// <summary>Host ticks of the ledger spent in host work: HLE calls and the time outside <see cref="Run"/> (the
    /// caller's own SVC handling, callbacks set up): on the console that is firmware code with its own cost, which the
    /// ledger already charges in cycles (<see cref="HleCallCost"/>); its host time is not the guest CPU falling behind.</summary>
    private long _lagHostWork;

    /// <summary>Host timestamp the current host work began (0 = running guest code).</summary>
    private long _lagHostWorkSince;

    private int _lagSlot = -1;

    /// <summary>Whether the core is in the ledgers the waiters look at (tests: only while its guest thread runs).</summary>
    internal bool InLagLedger => _lagSlot >= 0;

    /// <summary>Time the clock left out at this thread's ask, ticks, and its asks the budget cut short (diagnostics:
    /// the threads named in the PERF lag clock line).</summary>
    private long _lagLeftOut;
    private long _lagCutAsks;

    /// <summary>This thread's budget of time left out (asks from other threads, through
    /// <see cref="SettleLagClock"/>, also spend it: they ask for this thread's lateness).</summary>
    private GuestClock.LagBudget _lagBudget;

    private static readonly CpuCore?[] s_lagLedgers = new CpuCore?[4096];
    private static int s_lagLedgerCount;
    private static readonly ConcurrentStack<int> s_freeLagSlots = new();

    /// <summary>The core joins the ledgers the waiters look at (<see cref="SettleLagClock"/>, <see cref="LagTop"/>); a
    /// second call does nothing. The table is process-wide: a core left in it held its guest thread and with it the
    /// whole emulated system after the session ended (a host that runs one session after another kept every one whose
    /// threads ran), and once its 4096 slots were taken the cores of a new session were no longer looked at.</summary>
    internal void EnterLagLedger()
    {
        if (_lagSlot >= 0)
        {
            return;
        }

        if (!s_freeLagSlots.TryPop(out int slot))
        {
            slot = Interlocked.Increment(ref s_lagLedgerCount) - 1;
            if (slot >= s_lagLedgers.Length)
            {
                return; // more cores than slots: this one still reports itself, it is only not looked at by the waiters
            }
        }

        _lagSlot = slot;
        Volatile.Write(ref s_lagLedgers[slot], this);
    }

    /// <summary>The core leaves the ledgers (its guest thread's host thread ended, or the core is disposed); its slot
    /// goes back for the next core.</summary>
    internal void LeaveLagLedger()
    {
        if (_lagSlot < 0)
        {
            return;
        }

        Volatile.Write(ref s_lagLedgers[_lagSlot], null);
        s_freeLagSlots.Push(_lagSlot);
        _lagSlot = -1;
    }

    /// <summary>Guest ticks the thread was made ready before it took its core (0 = now): set by the scheduler under
    /// VITASHARP_GUEST_CLOCK=work (<see cref="Kernel.WorkClock"/>). On the console the thread runs from that moment, so
    /// its ledger starts there and the host time it waited to run counts as lateness.</summary>
    public long LagReadyAt;

    /// <summary>Guest ticks (<see cref="GuestClock.Ticks"/>) where the thread's last wait ended on the console, when the
    /// wait knows it (0 = now): the deadline of a delay or of a timeout that expired (<see cref="WokeAt"/>), the signal
    /// of an object that ended the wait (<see cref="SignalledAt"/>). The ledger of the next core holding starts there,
    /// so the host time from that moment until the thread runs again (its host thread waking late, a host core taken)
    /// is lateness the clock leaves out, not guest time: on the Vita a 1 ms delay or a 500 µs timeout resumes after 1 ms
    /// or 500 µs (Dead Space's first mixer round on the phone: DelayThread(1000) 1.0-1.9 ms and WaitSema(500 µs)
    /// 0.7-1.5 ms of guest time).</summary>
    private long _lagResumeAt;

    /// <summary>Lateness of the thread's earlier core holdings within the allowance (ticks, 0 to
    /// <see cref="GuestClock.LagAllowanceTicks"/>): it carries into the next holding, so the allowance is the jitter of
    /// one thread, not one per holding. A thread that holds its core in many short stretches between waits (a so_loader
    /// port's sem_wait: PollEventFlag, a 500 µs timed WaitSema, GetProcessTimeLow, over and over) was late by up to
    /// 1 ms in each of them without the clock ever leaving any of it out.</summary>
    private long _lagCarry;

    /// <summary>The guest clock as waits measure it when the thread last gave its core away (the earliest a wait that
    /// followed can end).</summary>
    private long _lagEndedAt;

    /// <summary>A wait of this thread ended because the object was signalled at <paramref name="signalTicks"/> (guest
    /// ticks): the thread resumes there on the console.</summary>
    public void SignalledAt(long signalTicks)
    {
        _lagResumeAt = signalTicks;
    }

    private void BeginLagLedger()
    {
        _lagInstructions = 0;
        _lagHostWork = 0;
        long now = GuestClock.WaitTicks;
        long readyAt = LagReadyAt;
        if (readyAt == 0 && _lagResumeAt != 0)
        {
            // never before the thread gave its core away (a reading taken at the clock's floor, right after time was
            // left out, is a little late: the lateness counted is then a little short, never too long)
            readyAt = Math.Max(_lagResumeAt, _lagEndedAt);
        }

        LagReadyAt = 0;
        _lagResumeAt = 0;
        _lagGuestStart = readyAt != 0 && readyAt < now ? Math.Max(readyAt, now - GuestClock.LagBurstTicks) : now;
        Volatile.Write(ref _lagStart, GuestClock.HostNow());
    }

    private void EndLagLedger(long pendingInstructions)
    {
        ReportLag(pendingInstructions);
        if (Volatile.Read(ref _lagStart) != 0 && GuestClock.LagClockEnabled && InstructionsPerSecond > 0)
        {
            // what is left of the lateness (within the allowance, or past a budget that cut the ask) carries over
            _lagCarry = Math.Clamp(LagRaw(pendingInstructions, InstructionsPerSecond), 0, GuestClock.LagAllowanceTicks);
        }

        Volatile.Write(ref _lagStart, 0);
        _lagEndedAt = GuestClock.WaitTicks;
        _lagResumeAt = 0; // set again by the wait that follows, when it knows where it ends
    }

    /// <summary>The thread leaves guest code for host work (an HLE call, the end of <see cref="Run"/>).</summary>
    internal void EnterHostWork()
    {
        PaySlowdown(stillInGuest: false); // the stretch of guest code ends: a slow core takes longer over it
        Volatile.Write(ref _lagHostWorkSince, GuestClock.HostNow());
    }

    /// <summary>The thread is back in guest code: the host work since <see cref="EnterHostWork"/> (from the ledger's
    /// start, when the core was taken inside it) leaves the ledger's host time.</summary>
    internal void LeaveHostWork()
    {
        ResumeSlowdown();
        long since = Volatile.Read(ref _lagHostWorkSince);
        if (since == 0)
        {
            return;
        }

        long start = Volatile.Read(ref _lagStart);
        if (start != 0)
        {
            _lagHostWork += GuestClock.HostNow() - Math.Max(since, start);
        }

        Volatile.Write(ref _lagHostWorkSince, 0);
    }

    /// <summary>Asks the clock to leave out this thread's lateness so far (<paramref name="pendingInstructions"/>: the
    /// ones executed since the last ledger check, when the caller knows them).</summary>
    private void ReportLag(long pendingInstructions)
    {
        long start = Volatile.Read(ref _lagStart);
        long rate = InstructionsPerSecond;
        if (start == 0 || rate <= 0 || !GuestClock.LagClockEnabled)
        {
            return;
        }

        long late = LagRaw(pendingInstructions, rate) - GuestClock.LagAllowanceTicks;
        if (late > 0)
        {
            long grown = GuestClock.LeaveOutLag(GuestClock.LagTicks + late, ref _lagBudget, out bool cut);
            if (grown > 0)
            {
                Interlocked.Add(ref _lagLeftOut, grown);
            }

            if (cut)
            {
                Interlocked.Increment(ref _lagCutAsks);
            }
        }
    }

    /// <summary>How far the thread is behind its emulated CPU (guest clock ticks, before the allowance; negative =
    /// ahead): the guest time since it took its core, as the waits see it, without its host work, plus the lateness its
    /// earlier holdings carried (<see cref="_lagCarry"/>), against the time of its instructions at
    /// <paramref name="rate"/>.</summary>
    private long LagRaw(long pendingInstructions, long rate)
    {
        // guest time since the core was taken, as the waits see it: the time already left out (for this thread or
        // another one) and the GC pauses are not in it, so a stall never feeds itself (a thread that slept off its
        // pacing while the clock stood still is not late for it), and threads late over the same stretch ask once
        long start = Volatile.Read(ref _lagStart);
        long now = GuestClock.HostNow();
        long since = Volatile.Read(ref _lagHostWorkSince);
        long hostWork = _lagHostWork + (since != 0 ? now - Math.Max(since, start) : 0);
        double speed = GuestClock.Speed;
        long guestTicks = GuestClock.WaitTicks - _lagGuestStart - (speed == 1.0 ? hostWork : (long)(hostWork * speed));
        return LagBeyondAllowance(guestTicks + _lagCarry, _lagInstructions + pendingInstructions, rate) + GuestClock.LagAllowanceTicks;
    }

    /// <summary>How far <paramref name="guestTicks"/> on a core are ahead of the emulated time of
    /// <paramref name="instructions"/> at <paramref name="rate"/> instructions per second, beyond the allowance (guest
    /// clock ticks; zero or less = not late).</summary>
    internal static long LagBeyondAllowance(long guestTicks, long instructions, long rate)
    {
        long emulatedTicks = instructions * Stopwatch.Frequency / rate;
        return guestTicks - emulatedTicks - GuestClock.LagAllowanceTicks;
    }

    /// <summary>The threads the clock left the most time out for (" by: name ms (cut asks), ..."), the live ones; empty
    /// when none. A thread that keeps asking while it runs no guest code is a ledger bug to fix, not a late
    /// thread.</summary>
    internal static string LagTop()
    {
        int count = Math.Min(Volatile.Read(ref s_lagLedgerCount), s_lagLedgers.Length);
        var top = new List<(long LeftOut, long Cut, string Name, int Uid)>();
        for (int i = 0; i < count; i++)
        {
            CpuCore? core = Volatile.Read(ref s_lagLedgers[i]);
            if (core != null && (core._lagLeftOut > 0 || core._lagCutAsks > 0))
            {
                top.Add((core._lagLeftOut, core._lagCutAsks, core.Phases.ThreadName ?? "?", core.Phases.ThreadUid));
            }
        }

        if (top.Count == 0)
        {
            return "";
        }

        top.Sort((a, b) => b.LeftOut.CompareTo(a.LeftOut));
        double ms = 1000.0 / Stopwatch.Frequency;
        var sb = new System.Text.StringBuilder("; by:");
        for (int i = 0; i < Math.Min(8, top.Count); i++)
        {
            sb.Append(' ').Append(LagEntry(top[i].Name, top[i].Uid, top[i].LeftOut * ms, top[i].Cut));
        }

        return sb.ToString();
    }

    /// <summary>One thread of the lag line: name, UID (a game's threads often share one name: every thread of an
    /// so_loader port is "pthread"), the time it had left out and its asks cut by the budget.</summary>
    internal static string LagEntry(string name, int uid, double leftOutMs, long cut)
    {
        string id = uid != 0 ? $" 0x{uid:X}" : "";
        return $"{name}{id} {leftOutMs:F1} ms ({cut} cut)";
    }

    /// <summary>
    /// A thread about to end a timed wait looks at the threads holding a core first: one may be late in the middle of
    /// a burst that has not reached its next ledger check (a cold 35K-instruction job runs 28 ms without one), and on
    /// the console the wait would only end after that burst. Their instructions since their last check are not known
    /// here and count as zero, which overstates their lateness by at most one pacing window (~0.25 ms).
    /// </summary>
    public static void SettleLagClock()
    {
        if (!GuestClock.LagClockEnabled || InstructionsPerSecond <= 0 || GuestClock.Turbo)
        {
            return;
        }

        int count = Math.Min(Volatile.Read(ref s_lagLedgerCount), s_lagLedgers.Length);
        for (int i = 0; i < count; i++)
        {
            Volatile.Read(ref s_lagLedgers[i])?.ReportLag(0);
        }
    }
}
