using System.Diagnostics;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Kernel;

/// <summary>
/// Timed waits that end by the work of the emulated machine, as the console's do (VITASHARP_GUEST_CLOCK=work, A/B).
/// <para>
/// On the Vita a thread made ready (a semaphore it waits on is signalled, a host I/O it waited for finished) runs as soon
/// as it is the highest-priority ready thread on a free core: its work after the signal takes place in the same process
/// time as everybody else's. The emulator's guest clock follows the host's real time (the lag clock leaves out the time
/// a thread holding a core falls behind its emulated CPU), but a thread made ready holds no core until its host thread
/// runs again, which on a loaded host takes milliseconds: during them guest time goes on without it, so a timed wait of
/// another thread can end before work the console would already have done. Dead Space's mixer hands its job to a worker
/// and the output thread's 11.6 ms sleep ends with the worker still unwoken on the host: the next grain's post finds the
/// mixer busy and the port's audio stops for good, more often the more loaded the host.
/// </para>
/// <para>
/// This is the rule the cycle-timed emulators use for their scheduled events (Dolphin's and PPSSPP's CoreTiming: an event
/// due at time D fires when the CPU's cycle count reaches D, so a slow host only makes everything slower together): a
/// timed wait whose deadline passed ends only once no thread made ready before that deadline (by more than the pacing
/// allowance) is still waiting for its host thread. A thread counts from its signal (or the end of its host block) until
/// it takes an emulated core; from then on the lag ledger accounts for it (<see cref="Cpu.CpuCore"/>). A thread is held
/// up for no more than <see cref="HoldCap"/> of host time past its signal (a host thread that never runs again does not
/// stop the machine): those cases are counted in the PERF line, which tells whether the cap is what ends the waits.
/// Vblank, the audio output and the clock the guest reads are not touched: they keep the device's rhythm.
/// </para>
/// </summary>
internal static class WorkClock
{
    /// <summary>VITASHARP_GUEST_CLOCK=work turns the rule on (default off until it is measured on the phone).</summary>
    internal static bool Enabled { get; set; } = Environment.GetEnvironmentVariable(EnvVars.GuestClock) == "work";

    /// <summary>Most host time a thread made ready holds the timed waits of the others (ticks).</summary>
    internal static long HoldCap => Stopwatch.Frequency / 20;

    /// <summary>How far behind a deadline a ready thread may be before it holds the wait (the lag clock's allowance:
    /// the pacing lets a thread run 1 ms ahead, the same margin behind is jitter).</summary>
    private static long Allowance => GuestClock.LagAllowanceTicks;

    /// <summary>The host time one held slice waits before it looks again (200 us).</summary>
    private static long HoldSliceTicks => Stopwatch.Frequency / 5000;

    /// <summary>
    /// What one guest thread looks like to the rule: in a kernel wait since <see cref="WaitSince"/> on
    /// <see cref="WaitSync"/> (made ready when that object is signalled after it), or made ready at
    /// <see cref="ReadySince"/> (its host block ended); cleared when it takes an emulated core.
    /// </summary>
    internal sealed class Mark
    {
        /// <summary>Guest ticks (<see cref="GuestClock.Ticks"/>) the thread went into its kernel wait; 0 = none.</summary>
        public long WaitSince;

        /// <summary>The object it waits on (the signal time is read from it).</summary>
        public volatile object? WaitSync;

        /// <summary>Guest ticks it was made ready without running (a host block ended); 0 = none.</summary>
        public long ReadySince;

        /// <summary>Host ticks of <see cref="ReadySince"/>.</summary>
        public long ReadyHost;

        /// <summary>In line for an emulated core with every core taken: the console would not run it either.</summary>
        public volatile bool InCoreLine;

        internal int Slot = -1;

        /// <summary>The thread goes to sleep in a kernel wait on <paramref name="sync"/>.</summary>
        public void BeginWait(object sync)
        {
            WaitSync = sync;
            Volatile.Write(ref WaitSince, GuestClock.Ticks);
        }

        /// <summary>The thread was made ready by the host (its blocking host call ended) and goes for a core.</summary>
        public void Ready()
        {
            Volatile.Write(ref ReadyHost, GuestClock.HostNow());
            Volatile.Write(ref ReadySince, GuestClock.Ticks);
        }

        /// <summary>A freed core was handed to the thread: from now on it would run on the console.</summary>
        public void Granted()
        {
            InCoreLine = false;
            if (Enabled)
            {
                Ready();
            }
        }

        /// <summary>The thread took an emulated core (or left its wait): the lag ledger takes over.</summary>
        public void TookCore()
        {
            InCoreLine = false;
            Volatile.Write(ref WaitSince, 0);
            Volatile.Write(ref ReadySince, 0);
            WaitSync = null;
        }

        /// <summary>Where the thread made ready is (guest ticks, 0 = not made ready) and since when on the host.</summary>
        public long ReadyAt(out long host)
        {
            if (InCoreLine)
            {
                host = 0;
                return 0;
            }

            long ready = Volatile.Read(ref ReadySince);
            if (ready != 0)
            {
                host = Volatile.Read(ref ReadyHost);
                return ready;
            }

            long since = Volatile.Read(ref WaitSince);
            if (since != 0 && WaitSync is KernelObject signalled)
            {
                long signal = signalled.SignalTicks;
                if (signal > since)
                {
                    host = signalled.SignalHostTicks;
                    return signal;
                }
            }

            host = 0;
            return 0;
        }
    }

    private static readonly Mark?[] s_marks = new Mark?[4096];
    private static int s_count;
    private static readonly Stack<int> s_free = new();
    private static readonly object s_lock = new();

    /// <summary>Statistics (PERF work clock): waits held, of them ended by the cap, scans and their host ticks, held
    /// slices and their host ticks.</summary>
    public static long Holds, CapHits, Scans, ScanTicks, HeldSlices, HeldTicks;

    /// <summary>Registers a guest thread's mark (its host thread started).</summary>
    internal static void Register(Mark mark)
    {
        lock (s_lock)
        {
            if (mark.Slot >= 0)
            {
                return;
            }

            int slot;
            if (s_free.Count > 0)
            {
                slot = s_free.Pop();
            }
            else if (s_count < s_marks.Length)
            {
                slot = s_count;
                Volatile.Write(ref s_count, s_count + 1);
            }
            else
            {
                return; // more threads than slots: this one is not looked at
            }

            mark.Slot = slot;
            Volatile.Write(ref s_marks[slot], mark);
        }
    }

    /// <summary>Unregisters a guest thread's mark (its host thread ends).</summary>
    internal static void Unregister(Mark mark)
    {
        lock (s_lock)
        {
            if (mark.Slot < 0)
            {
                return;
            }

            Volatile.Write(ref s_marks[mark.Slot], null);
            s_free.Push(mark.Slot);
            mark.Slot = -1;
        }
    }

    /// <summary>
    /// A timed wait reached <paramref name="deadline"/> (guest ticks as the waits measure them): true while a thread
    /// other than <paramref name="self"/> was made ready more than the allowance before it and has not run yet (and its
    /// cap did not pass), so the wait is not over yet. Allocates nothing.
    /// </summary>
    internal static bool HoldsBack(long deadline, Mark? self)
    {
        if (!Enabled || GuestClock.Turbo || GuestClock.Frozen)
        {
            return false;
        }

        long t0 = Stopwatch.GetTimestamp();
        long now = GuestClock.HostNow();
        bool held = false;
        int count = Volatile.Read(ref s_count);
        for (int i = 0; i < count; i++)
        {
            Mark? mark = Volatile.Read(ref s_marks[i]);
            if (mark == null || ReferenceEquals(mark, self))
            {
                continue;
            }

            long readyAt = mark.ReadyAt(out long host);
            if (readyAt == 0 || readyAt + Allowance >= deadline)
            {
                continue;
            }

            if (now - host >= HoldCap)
            {
                Interlocked.Increment(ref CapHits);
                continue;
            }

            held = true;
            break;
        }

        Interlocked.Increment(ref Scans);
        Interlocked.Add(ref ScanTicks, Stopwatch.GetTimestamp() - t0);
        if (held)
        {
            Interlocked.Increment(ref Holds);
        }

        return held;
    }

    /// <summary>A held wait gives the ready thread's host thread a moment (200 us on the thread's own lock, ended by the
    /// precise host timer) before it looks again.</summary>
    internal static void HoldSlice(GuestThread? self)
    {
        long t0 = Stopwatch.GetTimestamp();
        if (self == null)
        {
            Thread.Sleep(0);
        }
        else
        {
            lock (self.WaitLock)
            {
                bool armed = HostTimeoutTimer.Arm(self.WaitLock, Stopwatch.GetTimestamp() + HoldSliceTicks, precise: true);
                Monitor.Wait(self.WaitLock, armed ? 2 : 1);
                if (armed)
                {
                    HostTimeoutTimer.Disarm();
                }
            }
        }

        Interlocked.Increment(ref HeldSlices);
        Interlocked.Add(ref HeldTicks, Stopwatch.GetTimestamp() - t0);
    }

    /// <summary>The "PERF work clock" line (end of run, periodic summary, F8 context.txt).</summary>
    public static string Line()
    {
        double ms = 1000.0 / Stopwatch.Frequency;
        long scans = Interlocked.Read(ref Scans);
        double scanUs = scans == 0 ? 0 : Interlocked.Read(ref ScanTicks) * 1000.0 * ms / scans;
        string state = Enabled ? "on (VITASHARP_GUEST_CLOCK=work)" : "off";
        return $"PERF work clock: {state}; {Interlocked.Read(ref Holds)} timed-wait checks held by a thread made ready and not yet run, {Interlocked.Read(ref HeldSlices)} held slices ({Interlocked.Read(ref HeldTicks) * ms:F1} ms), {Interlocked.Read(ref CapHits)} ready threads past the {HoldCap * ms:F0} ms cap; {scans} scans, {scanUs:F2} us each";
    }

    /// <summary>Tests: clears the statistics and every registration.</summary>
    internal static void ResetForTest()
    {
        lock (s_lock)
        {
            Holds = 0;
            CapHits = 0;
            Scans = 0;
            ScanTicks = 0;
            HeldSlices = 0;
            HeldTicks = 0;
        }
    }
}
