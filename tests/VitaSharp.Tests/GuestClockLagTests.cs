using System.Diagnostics;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Util;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// The guest clock leaves out the time a guest thread holding an emulated core falls behind its emulated CPU
/// (Util/GuestClock.Lag.cs, Cpu/CpuCore.LagLedger.cs). On the console the clock and the CPU's work move together: a
/// mixer worker running 35K instructions takes ~0.1 ms of process time, so the 11 ms sleep of Dead Space's audio thread
/// always ends after the mixer's round. On the host that burst took 28 ms (cold code), and with the clock in real time
/// the sleep ended in the middle of the round and the port's audio stopped for good. The host timestamp and the pause
/// total are the clock's test seams: nothing here depends on the host's speed.
/// </summary>
[Collection("guest")]
public sealed unsafe class GuestClockLagTests : IDisposable
{
    private static long Ms => VirtualHostTime.Ms;
    private readonly VirtualHostTime _host = new();

    public void Dispose()
    {
        _host.Dispose();
    }

    private void Advance(long ticks)
    {
        _host.Advance(ticks);
    }

    /// <summary>Most guest time a train of <paramref name="console"/> ticks may take: the allowance (one thread's jitter),
    /// what the clock gave back of the time it left out (a tenth of the real time that passed) and a tick per step.</summary>
    private static long MostFor(long console, long realElapsed, int steps)
    {
        return console + GuestClock.LagAllowanceTicks + realElapsed / GuestClock.LagRepayDivisor + steps * VirtualHostTime.Us;
    }

    /// <summary>A core taken and running guest code (out of host work), as after Scheduler.Acquire and Run.</summary>
    private static CpuCore RunningCore()
    {
        return VirtualHostTime.RunningCore();
    }

    [Fact]
    public void ATimedWaitDoesNotEndInTheMiddleOfAnotherThreadsLateBurst()
    {
        using CpuCore worker = RunningCore();
        long waitStart = GuestClock.Ticks;
        Advance(28 * Ms); // the cold job: 28 ms of host time on its core for 35K instructions
        worker.ChargeInstructions(35_000);
        CpuCore.SettleLagClock(); // what the sleeper does when its 11 ms deadline comes

        long waited = GuestClock.WaitTicks - waitStart;
        long expected = 35_000 * Stopwatch.Frequency / CpuCore.DefaultClockHz + GuestClock.LagAllowanceTicks;
        Assert.InRange(waited, expected - 2, expected + 2);
        Assert.False(VitaSharp.Core.Kernel.Wait.Expired(waitStart, 11_000), "an 11 ms wait ended inside a 0.1 ms burst");
        Assert.True(GuestClock.Ticks >= waitStart + 28 * Ms - GuestClock.LagTicks, "the clock went back");
    }

    /// <summary>The lag line names each late thread with its UID: an so_loader port's threads are all "pthread", and
    /// the line has to tell the mixer's worker from the loader whose asks the budget cut.</summary>
    [Fact]
    public void TheLagLineNamesTheLateThreadsByUid()
    {
        Assert.Equal("pthread 0x400102F9 12.5 ms (3 cut)", CpuCore.LagEntry("pthread", 0x400102F9, 12.5, 3).Replace(',', '.'));
        Assert.Equal("main 1.0 ms (0 cut)", CpuCore.LagEntry("main", 0, 1.0, 0).Replace(',', '.')); // no UID yet: the name
    }

    [Fact]
    public void WithTheLagClockOffTheWaitEndsInsideTheBurst()
    {
        GuestClock.LagClockEnabled = false;
        using CpuCore worker = RunningCore();
        long waitStart = GuestClock.Ticks;
        Advance(28 * Ms);
        worker.ChargeInstructions(35_000);
        CpuCore.SettleLagClock();
        Assert.True(VitaSharp.Core.Kernel.Wait.Expired(waitStart, 11_000));
    }

    [Fact]
    public void ReadingsNeverGoBackWhenTimeIsLeftOut()
    {
        using CpuCore worker = RunningCore();
        Advance(10 * Ms);
        long before = GuestClock.Ticks;
        CpuCore.SettleLagClock();
        Assert.True(GuestClock.LagTicks > 0);
        Assert.Equal(before, GuestClock.Ticks); // stands at the reading it had
        Assert.True(GuestClock.WaitTicks < before);
        long leftOut = GuestClock.LagTicks;
        Advance(leftOut + Ms);
        // real time caught up (and gave a tenth of itself back): it goes on from there
        Assert.Equal(before + Ms + (leftOut + Ms) / GuestClock.LagRepayDivisor, GuestClock.Ticks);
    }

    [Fact]
    public void HostWorkOnTheCoreIsNotLateness()
    {
        using CpuCore worker = RunningCore();
        worker.EnterHostWork(); // an HLE call that waits on the host for 40 ms while holding the core
        Advance(40 * Ms);
        worker.LeaveHostWork();
        CpuCore.SettleLagClock();
        Assert.Equal(0, GuestClock.LagTicks);

        worker.EnterHostWork(); // and one still in progress when another thread looks
        Advance(40 * Ms);
        CpuCore.SettleLagClock();
        Assert.Equal(0, GuestClock.LagTicks);
    }

    [Fact]
    public void AThreadWithoutACoreIsNotLate()
    {
        using CpuCore blocked = RunningCore();
        blocked.SettleThrottle(0); // gives the core away (a blocking wait)
        Advance(500 * Ms);
        CpuCore.SettleLagClock();
        Assert.Equal(0, GuestClock.LagTicks);
    }

    [Fact]
    public void ThreadsLateOverTheSameStretchLeaveItOutOnce()
    {
        using CpuCore first = RunningCore();
        using CpuCore second = RunningCore();
        Advance(20 * Ms);
        CpuCore.SettleLagClock();
        Assert.Equal(20 * Ms - GuestClock.LagAllowanceTicks, GuestClock.LagTicks);
    }

    [Fact]
    public void TheBudgetIsABurstThatRefillsAtAFractionOfRealTime()
    {
        using CpuCore worker = RunningCore();
        Advance(500 * Ms); // a thread 500 ms behind: only the burst is left out
        CpuCore.SettleLagClock();
        Assert.Equal(GuestClock.LagBurstTicks, GuestClock.LagTicks);
        Assert.True(GuestClock.LagRefusals > 0);

        long leftOut = GuestClock.LagTotalTicks;
        Advance(100 * Ms); // 100 ms more behind: a hundredth of it came back to the budget
        CpuCore.SettleLagClock();
        Assert.Equal(leftOut + 100 * Ms / GuestClock.LagRefillDivisor, GuestClock.LagTotalTicks);
    }

    /// <summary>The time left out comes back at a tenth of real time once nobody is late: over a run the clock keeps
    /// real time (the audio a game paces by its sleeps comes out at the device's rate), and while it gives time back it
    /// runs no faster than 110%.</summary>
    [Fact]
    public void TimeLeftOutIsGivenBackOnceNobodyIsLate()
    {
        long start = GuestClock.Ticks;
        using (CpuCore worker = RunningCore())
        {
            Advance(20 * Ms);
            CpuCore.SettleLagClock();
            worker.SettleThrottle(0); // the late burst ends: the thread blocks
        }

        Assert.Equal(19 * Ms, GuestClock.LagTicks);
        long waitStart = GuestClock.WaitTicks;
        Advance(100 * Ms);
        Assert.Equal(110 * Ms, GuestClock.WaitTicks - waitStart); // at most 110% while giving back
        Advance(200 * Ms);
        Assert.Equal(0, GuestClock.LagTicks);
        Assert.Equal(320 * Ms, GuestClock.Ticks - start); // all of it given back: real time again
        Assert.Equal(19 * Ms, GuestClock.LagTotalTicks);
    }

    /// <summary>
    /// Two threads, one late throughout (a loader whose host thread is slower than its emulated CPU for seconds) and one
    /// with a short cold burst (the mixer worker's first job, 28 ms of host time for 35K instructions). Each thread
    /// spends its own budget: the loader's lateness, which used every refill of a budget shared by the whole machine,
    /// must leave the worker's burst to be left out whole, so an 11 ms wait that started with the burst does not end
    /// inside it (Dead Space: the audio thread's sleep ended in the mixer's first round and the port stopped for good).
    /// </summary>
    [Fact]
    public void AShortBurstIsLeftOutWhileAnotherThreadIsLateThroughout()
    {
        using CpuCore loader = RunningCore();
        for (int i = 0; i < 300; i++)
        {
            Advance(10 * Ms); // 3 s of host time on its core with no guest instruction: late throughout
            CpuCore.SettleLagClock();
        }

        Assert.True(GuestClock.LagRefusals > 0, "the loader was not cut by its budget");
        using CpuCore worker = RunningCore();
        long waitStart = GuestClock.WaitTicks;
        for (int i = 0; i < 28; i++)
        {
            Advance(Ms); // the cold job, looked at by the other threads' waits every millisecond
            worker.ChargeInstructions(35_000 / 28);
            CpuCore.SettleLagClock();
        }

        Assert.False(VitaSharp.Core.Kernel.Wait.Expired(waitStart, 11_000), "an 11 ms wait ended inside the worker's 0.1 ms job");
    }

    /// <summary>The neighbour contract: a thread late throughout (its budget spent) keeps the clock at real time once
    /// what its burst left out came back: after it, only a hundredth of real time is left out and given back again, so
    /// the audio a game paces by its sleeps keeps the device's rate, however many short bursts other threads had
    /// before (Devious Dungeon's main thread on the phone: 6 s asked in 2 min).</summary>
    [Fact]
    public void AThreadLateThroughoutKeepsTheClockAtRealTime()
    {
        using (CpuCore earlier = RunningCore())
        {
            Advance(30 * Ms); // another thread's short burst, left out from its own budget
            CpuCore.SettleLagClock();
            earlier.SettleThrottle(0);
        }

        using CpuCore loader = RunningCore();
        for (int i = 0; i < 300; i++)
        {
            Advance(10 * Ms); // 3 s late throughout: the burst, then what refills
            CpuCore.SettleLagClock();
        }

        long before = GuestClock.WaitTicks;
        for (int i = 0; i < 100; i++)
        {
            Advance(10 * Ms);
            CpuCore.SettleLagClock();
        }

        long moved = GuestClock.WaitTicks - before;
        Assert.InRange(moved, 990 * Ms, 1010 * Ms); // the last second: real time within 1%
        Assert.True(GuestClock.LagTicks <= 10 * Ms, "the burst was never given back");
    }

    /// <summary>The ceiling: many threads late at once leave out no more than three threads' budgets.</summary>
    [Fact]
    public void ManyLateThreadsLeaveOutNoMoreThanTheCeiling()
    {
        for (int i = 0; i < 6; i++)
        {
            using CpuCore late = RunningCore(); // six threads, each late for 100 ms on its own stretch
            Advance(100 * Ms);
            CpuCore.SettleLagClock();
            late.SettleThrottle(0);
        }

        long ceiling = GuestClock.LagBurstTicks * GuestClock.LagCeilingThreads + 600 * Ms * GuestClock.LagCeilingThreads / GuestClock.LagRefillDivisor;
        // at most 300 ms of bursts and what refilled over the 600 ms; each thread alone would have had ~100 ms (600 in all)
        Assert.InRange(GuestClock.LagTotalTicks, GuestClock.LagBurstTicks * GuestClock.LagCeilingThreads, ceiling);
    }

    [Fact]
    public void LatenessWithinTheAllowanceIsNotLeftOut()
    {
        using CpuCore worker = RunningCore();
        Advance(GuestClock.LagAllowanceTicks);
        CpuCore.SettleLagClock();
        Assert.Equal(0, GuestClock.LagTicks);
    }

    [Fact]
    public void AThreadKeepingUpWithItsEmulatedCpuIsNotLate()
    {
        using CpuCore worker = RunningCore();
        Advance(10 * Ms);
        worker.ChargeInstructions(CpuCore.DefaultClockHz / 100); // 10 ms of instructions in 10 ms
        CpuCore.SettleLagClock();
        Assert.Equal(0, GuestClock.LagTicks);
    }

    /// <summary>
    /// A thread that holds its core in many short stretches, each late by less than the allowance (the pthread-embedded
    /// sem_wait of a so_loader port: PollEventFlag, a 500 µs timed WaitSema, GetProcessTimeLow, over and over; on the
    /// phone each stretch between two calls took 0.3-1 ms of host time for a few hundred instructions). The allowance
    /// is for the jitter of one thread, not a gift per core holding: twenty holdings 0.6 ms late each must not add 12
    /// ms of guest time (Dead Space's first mixer round on the phone: ~11.5 ms of guest time against an 11.6 ms grain,
    /// lag 0 in most stretches). On the console the train takes its waits plus its instructions.
    /// </summary>
    [Fact]
    public void ShortHoldingsEachLateUnderTheAllowanceDoNotAddUpAsGuestTime()
    {
        using CpuCore worker = RunningCore();
        worker.SettleThrottle(0);
        const int Holdings = 20;
        long start = GuestClock.WaitTicks;
        long hostStart = _host.Now;
        for (int i = 0; i < Holdings; i++)
        {
            worker.ResetThrottle(); // the wait ended: the thread takes its core
            worker.LeaveHostWork();
            Advance(600 * VirtualHostTime.Us); // 200 instructions in 0.6 ms of host time
            worker.ChargeInstructions(200);
            worker.SettleThrottle(0); // the next 500 µs timed wait: the core is given away
            Advance(500 * VirtualHostTime.Us);
        }

        long moved = GuestClock.WaitTicks - start;
        long console = Holdings * (500 * VirtualHostTime.Us + 200 * Stopwatch.Frequency / CpuCore.DefaultClockHz);
        Assert.InRange(moved, console, MostFor(console, _host.Now - hostStart, Holdings));
    }

    /// <summary>The neighbour contract: short holdings that keep up with their emulated CPU (their host time is their
    /// instructions' time) count in full, however many there are, and so do the waits between them.</summary>
    [Fact]
    public void ShortHoldingsThatKeepUpCountInFull()
    {
        using CpuCore worker = RunningCore();
        worker.SettleThrottle(0);
        const int Holdings = 20;
        long start = GuestClock.WaitTicks;
        for (int i = 0; i < Holdings; i++)
        {
            worker.ResetThrottle();
            worker.LeaveHostWork();
            Advance(600 * VirtualHostTime.Us);
            worker.ChargeInstructions(CpuCore.DefaultClockHz * 6 / 10_000); // 0.6 ms of instructions in 0.6 ms
            worker.SettleThrottle(0);
            Advance(500 * VirtualHostTime.Us);
        }

        Assert.Equal(0, GuestClock.LagTotalTicks);
        Assert.Equal(Holdings * 1100 * VirtualHostTime.Us, GuestClock.WaitTicks - start);
    }

    /// <summary>The neighbour contract: host work on the core (an HLE call blocked in the host) in short holdings is
    /// still not lateness, however many holdings there are.</summary>
    [Fact]
    public void HostWorkInShortHoldingsIsNotLateness()
    {
        using CpuCore worker = RunningCore();
        worker.SettleThrottle(0);
        for (int i = 0; i < 20; i++)
        {
            worker.ResetThrottle();
            worker.LeaveHostWork();
            worker.EnterHostWork();
            Advance(600 * VirtualHostTime.Us);
            worker.LeaveHostWork();
            worker.SettleThrottle(0);
            Advance(500 * VirtualHostTime.Us);
        }

        Assert.Equal(0, GuestClock.LagTotalTicks);
    }

    /// <summary>
    /// A delay or a timeout resumes at its deadline on the console (threadmgr arms a microsecond timer), however late the
    /// host thread wakes: the host time from the deadline until the thread holds its core again is lateness the clock
    /// leaves out (<see cref="CpuCore.WokeAt"/> starts the next holding's ledger at the deadline). Dead Space's first
    /// mixer round on the phone: DelayThread(1000) took 1.0-1.9 ms and WaitSema(500 µs) 0.7-1.5 ms of guest time.
    /// </summary>
    [Theory]
    [InlineData(1000)] // sceKernelDelayThread(1000)
    [InlineData(500)] // a 500 µs timeout of the pthread-embedded sem_wait
    public void ATimedWaitResumesAtItsDeadlineHoweverLateTheHostWakes(int waitUs)
    {
        using CpuCore worker = RunningCore();
        worker.SettleThrottle(0);
        const int Waits = 10;
        long start = GuestClock.WaitTicks;
        long hostStart = _host.Now;
        for (int i = 0; i < Waits; i++)
        {
            long deadline = GuestClock.WaitTicks + waitUs * VirtualHostTime.Us;
            Advance(waitUs * VirtualHostTime.Us + VirtualHostTime.Ms); // the host thread wakes 1 ms after the deadline
            worker.WokeAt(deadline);
            worker.ResetThrottle();
            worker.LeaveHostWork();
            worker.ChargeInstructions(200);
            worker.SettleThrottle(0);
        }

        long moved = GuestClock.WaitTicks - start;
        long console = Waits * (waitUs * VirtualHostTime.Us + 200 * Stopwatch.Frequency / CpuCore.DefaultClockHz);
        Assert.True(moved >= console && moved <= MostFor(console, _host.Now - hostStart, Waits),
            $"moved {moved}, console {console}, left out {GuestClock.LagTotalTicks}, cut {GuestClock.LagRefusals}, lag now {GuestClock.LagTicks}");
    }

    /// <summary>The neighbour contract: a wait that ends by a signal before its deadline resumes at the signal, and
    /// counts only until it (<see cref="CpuCore.SignalledAt"/>); one the host ends on time counts in full.</summary>
    [Fact]
    public void ASignalledWaitResumesAtTheSignal()
    {
        using CpuCore worker = RunningCore();
        worker.SettleThrottle(0);
        const int Waits = 10;
        long start = GuestClock.WaitTicks;
        long hostStart = _host.Now;
        for (int i = 0; i < Waits; i++)
        {
            Advance(200 * VirtualHostTime.Us);
            long signal = GuestClock.WaitTicks; // another thread signals 200 µs into a 500 µs timed wait
            Advance(VirtualHostTime.Ms); // the woken host thread runs 1 ms later
            worker.SignalledAt(signal);
            worker.ResetThrottle();
            worker.LeaveHostWork();
            worker.SettleThrottle(0);
        }

        long moved = GuestClock.WaitTicks - start;
        Assert.InRange(moved, Waits * 200 * VirtualHostTime.Us, MostFor(Waits * 200 * VirtualHostTime.Us, _host.Now - hostStart, Waits));
    }

    [Fact]
    public void ATimedWaitTheHostEndsOnTimeCountsInFull()
    {
        using CpuCore worker = RunningCore();
        worker.SettleThrottle(0);
        long start = GuestClock.WaitTicks;
        for (int i = 0; i < 10; i++)
        {
            long deadline = GuestClock.WaitTicks + VirtualHostTime.Ms;
            Advance(VirtualHostTime.Ms);
            worker.WokeAt(deadline);
            worker.ResetThrottle();
            worker.LeaveHostWork();
            worker.SettleThrottle(0);
        }

        Assert.Equal(0, GuestClock.LagTotalTicks);
        Assert.Equal(10 * VirtualHostTime.Ms, GuestClock.WaitTicks - start);
    }
}
