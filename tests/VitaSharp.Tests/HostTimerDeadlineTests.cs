using System.Diagnostics;
using VitaSharp.Core.Util;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// The timer thread of <see cref="HostTimeoutTimer"/> on a simulated host: the clock, the timer object and the spin are
/// the test's, so nothing here depends on the host's timer or speed. The simulated timer fires like Windows' high-resolution
/// waitable timer measured on Windows 11: about half a millisecond after any short expiry (500 us asked, 1030-1110 us
/// slept). On the Vita, threadmgr ends a sceKernelDelayThread(1000) on its microsecond timer; on that host timer alone it
/// lasted 1.5 ms of guest time, and the four 1 ms sleeps of a mixer round (pthread-embedded's sem_destroy, Dead Space)
/// took 2 ms more than on the console. A precise deadline (a guest delay) is spun to by the timer thread and pulsed on
/// time; a timeout keeps the plain timer; nothing spins where spinning is off (phones); nothing is ever pulsed early.
/// </summary>
public sealed class HostTimerDeadlineTests
{
    internal static long Us(long microseconds) => microseconds * Stopwatch.Frequency / 1_000_000;

    /// <summary>How late a precise deadline may end once the estimate has seen the timer's spread: the estimate falls a
    /// sixty-fourth of the way after an early wake-up, so the next late one can pass it by a few microseconds.</summary>
    private const double MaxLateUs = 5;

    /// <summary>A host whose timer fires the next of <see cref="LateUs"/> (in turn) after its expiry, as Windows' timer
    /// spreads over its tick, and whose spin takes 1 us.</summary>
    internal sealed class SimulatedHost : HostTimeoutTimer.IHost
    {
        public long NowTicks = Us(1_000_000);
        public long[] LateUs = { 450, 520, 560, 480 };
        public long Target = long.MaxValue;
        private int _wakes;
        public int Spins;
        public readonly List<(object Sync, long At)> Pulses = new();

        /// <summary>Runs inside the next spin (a thread arming while the timer thread spins).</summary>
        public Action? DuringSpin;

        public long Now() => NowTicks;

        public void SetTimer(long targetTicks) => Target = targetTicks;

        public void WaitTimer()
        {
            if (Target != long.MaxValue)
            {
                NowTicks = Math.Max(NowTicks, Target + Us(LateUs[_wakes % LateUs.Length]));
                _wakes++;
                Target = long.MaxValue;
            }
        }

        public void Spin()
        {
            Spins++;
            NowTicks += Us(1);
            if (DuringSpin is { } action)
            {
                DuringSpin = null;
                action();
            }
        }

        public bool Pulse(object sync)
        {
            Pulses.Add((sync, NowTicks));
            return true;
        }
    }

    private static HostTimeoutTimer.DeadlineQueue NewQueue(SimulatedHost host, bool spinAllowed = true)
        => new(host, Us(500), () => spinAllowed);

    /// <summary>Steps the timer thread until <paramref name="count"/> pulses happened (bounded: a lost deadline fails
    /// the test instead of hanging it).</summary>
    private static void StepUntilPulses(HostTimeoutTimer.DeadlineQueue queue, SimulatedHost host, int count)
    {
        for (int step = 0; step < 100_000 && host.Pulses.Count < count; step++)
        {
            queue.Step();
        }

        Assert.Equal(count, host.Pulses.Count);
    }

    /// <summary>One wait: arms <paramref name="microseconds"/> from now and returns how long after its start the
    /// pulse came (microseconds of the simulated clock).</summary>
    internal static double OneWait(HostTimeoutTimer.DeadlineQueue queue, SimulatedHost host, long microseconds, bool precise)
    {
        var entry = new HostTimeoutTimer.DeadlineQueue.Entry();
        object sync = new();
        long start = host.NowTicks;
        int before = host.Pulses.Count;
        queue.Arm(entry, sync, start + Us(microseconds), precise);
        StepUntilPulses(queue, host, before + 1);
        Assert.Same(sync, host.Pulses[^1].Sync);
        return (host.Pulses[^1].At - start) * 1e6 / Stopwatch.Frequency;
    }

    [Theory]
    [InlineData(500)]
    [InlineData(1000)]
    [InlineData(1500)]
    [InlineData(100)]
    public void A_precise_deadline_ends_on_time_on_a_timer_that_fires_half_a_millisecond_late(long microseconds)
    {
        var host = new SimulatedHost();
        HostTimeoutTimer.DeadlineQueue queue = NewQueue(host);
        for (int warmUp = 0; warmUp < 3; warmUp++)
        {
            OneWait(queue, host, microseconds, precise: true); // the estimate learns the timer's latest wake-up
        }

        for (int i = 0; i < 20; i++)
        {
            double elapsed = OneWait(queue, host, microseconds, precise: true);
            Assert.InRange(elapsed, microseconds, microseconds + MaxLateUs);
        }

        Assert.True(host.Spins > 0);
    }

    [Fact]
    public void The_first_precise_deadline_is_late_only_by_what_the_start_estimate_missed()
    {
        var host = new SimulatedHost { LateUs = new long[] { 520 } };
        HostTimeoutTimer.DeadlineQueue queue = NewQueue(host);

        double first = OneWait(queue, host, 1000, precise: true);

        Assert.InRange(first, 1000, 1000 + 20 + 1); // 500 us estimated, 520 us real
        Assert.Equal(Us(520), queue.OvershootTicks);
    }

    [Fact]
    public void A_timeout_keeps_the_plain_timer_and_never_spins()
    {
        var host = new SimulatedHost { LateUs = new long[] { 520 } };
        HostTimeoutTimer.DeadlineQueue queue = NewQueue(host);

        double elapsed = OneWait(queue, host, 500, precise: false);

        Assert.Equal(1020, elapsed, 0.5);
        Assert.Equal(0, host.Spins);
    }

    [Fact]
    public void Where_spinning_is_off_a_precise_deadline_sleeps_on_the_timer()
    {
        var host = new SimulatedHost { LateUs = new long[] { 520 } };
        HostTimeoutTimer.DeadlineQueue queue = NewQueue(host, spinAllowed: false);

        for (int i = 0; i < 5; i++)
        {
            double elapsed = OneWait(queue, host, 1000, precise: true);
            Assert.Equal(1520, elapsed, 0.5);
        }

        Assert.Equal(0, host.Spins);
    }

    [Fact]
    public void A_precise_timer_on_a_host_that_fires_on_time_does_not_spin_for_long()
    {
        var host = new SimulatedHost { LateUs = new long[] { 10 } };
        HostTimeoutTimer.DeadlineQueue queue = NewQueue(host);
        for (int i = 0; i < 400; i++)
        {
            OneWait(queue, host, 1000, precise: true); // the estimate falls from 500 us to what the timer does
        }

        int spinsBefore = host.Spins;
        double elapsed = OneWait(queue, host, 1000, precise: true);

        Assert.InRange(elapsed, 1000, 1002);
        Assert.True(host.Spins - spinsBefore <= 40, $"{host.Spins - spinsBefore} us spun for a timer 10 us late");
    }

    [Fact]
    public void Two_waiters_each_end_at_their_own_deadline_and_never_early()
    {
        var host = new SimulatedHost();
        HostTimeoutTimer.DeadlineQueue queue = NewQueue(host);
        for (int warmUp = 0; warmUp < 4; warmUp++)
        {
            OneWait(queue, host, 1000, precise: true);
        }

        var delayEntry = new HostTimeoutTimer.DeadlineQueue.Entry();
        var timeoutEntry = new HostTimeoutTimer.DeadlineQueue.Entry();
        object delay = new(), timeout = new();
        long start = host.NowTicks;

        queue.Arm(timeoutEntry, timeout, start + Us(700), precise: false);
        queue.Arm(delayEntry, delay, start + Us(1000), precise: true);
        StepUntilPulses(queue, host, 6);

        (object Sync, long At) timeoutPulse = host.Pulses.Find(pulse => pulse.Sync == timeout);
        (object Sync, long At) delayPulse = host.Pulses.Find(pulse => pulse.Sync == delay);
        Assert.NotNull(timeoutPulse.Sync);
        Assert.NotNull(delayPulse.Sync);
        Assert.True(timeoutPulse.At >= start + Us(700), "the timeout was pulsed early");
        Assert.InRange((delayPulse.At - start) * 1e6 / Stopwatch.Frequency, 1000, 1000 + MaxLateUs);
    }

    [Fact]
    public void A_deadline_armed_while_the_timer_thread_spins_is_still_on_time()
    {
        var host = new SimulatedHost { LateUs = new long[] { 450 } }; // the 500 us start estimate wakes 50 us early
        HostTimeoutTimer.DeadlineQueue queue = NewQueue(host);
        OneWait(queue, host, 1000, precise: true);
        var first = new HostTimeoutTimer.DeadlineQueue.Entry();
        var second = new HostTimeoutTimer.DeadlineQueue.Entry();
        object firstSync = new(), secondSync = new();
        long start = host.NowTicks;
        long secondDeadline = 0;
        host.DuringSpin = () =>
        {
            secondDeadline = host.NowTicks + Us(20); // inside the first one's spin window, before its deadline
            queue.Arm(second, secondSync, secondDeadline, precise: true);
        };

        queue.Arm(first, firstSync, start + Us(1000), precise: true);
        StepUntilPulses(queue, host, 3);

        Assert.Same(secondSync, host.Pulses[1].Sync);
        Assert.InRange(host.Pulses[1].At - secondDeadline, 0, Us(1));
        Assert.Same(firstSync, host.Pulses[2].Sync);
        Assert.InRange(host.Pulses[2].At - (start + Us(1000)), 0, Us(1));
    }

    [Fact]
    public void A_disarmed_deadline_is_not_pulsed()
    {
        var host = new SimulatedHost();
        HostTimeoutTimer.DeadlineQueue queue = NewQueue(host);
        var gone = new HostTimeoutTimer.DeadlineQueue.Entry();
        object goneSync = new();
        queue.Arm(gone, goneSync, host.NowTicks + Us(300), precise: true);
        queue.Disarm(gone);

        double elapsed = OneWait(queue, host, 1000, precise: true);

        Assert.Single(host.Pulses);
        Assert.True(elapsed >= 1000);
    }
}
