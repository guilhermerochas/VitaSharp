using VitaSharp.Core.Cpu;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Util;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// The work clock's rule (Kernel/WorkClock.cs, VITASHARP_GUEST_CLOCK=work) on virtual host time: which threads hold a
/// timed wait whose deadline passed, and for how long. No game, no host clock.
/// </summary>
[Collection("guest")]
public sealed class WorkClockTests : IDisposable
{
    private readonly VirtualHostTime _host = new();
    private readonly bool _was = WorkClock.Enabled;
    private readonly WorkClock.Mark _other = new();
    private readonly WorkClock.Mark _self = new();

    public WorkClockTests()
    {
        WorkClock.Enabled = true;
        WorkClock.ResetForTest();
        WorkClock.Register(_other);
        WorkClock.Register(_self);
    }

    public void Dispose()
    {
        WorkClock.Unregister(_other);
        WorkClock.Unregister(_self);
        WorkClock.Enabled = _was;
        _host.Dispose();
    }

    /// <summary>An object whose signal the test makes (the kernel objects' RecordSignal).</summary>
    private sealed class Signalled : KernelObject
    {
        public void Signal()
        {
            RecordSignal();
        }
    }

    private long DeadlineAfter(long ms)
    {
        _host.Advance(ms * VirtualHostTime.Ms);
        return GuestClock.WaitTicks;
    }

    [Fact]
    public void AThreadMadeReadyBeforeTheDeadlineHoldsTheWaitUntilItTakesItsCore()
    {
        _other.Ready();
        long deadline = DeadlineAfter(5);
        Assert.True(WorkClock.HoldsBack(deadline, _self));
        _other.TookCore();
        Assert.False(WorkClock.HoldsBack(deadline, _self));
    }

    [Fact]
    public void AThreadMadeReadyWithinTheAllowanceDoesNotHold()
    {
        _host.Advance(10 * VirtualHostTime.Ms);
        long deadline = GuestClock.WaitTicks;
        _host.Advance(VirtualHostTime.Ms / 2);
        _other.Ready(); // half a millisecond after the deadline's moment: as good as on time
        Assert.False(WorkClock.HoldsBack(deadline, _self));
    }

    [Fact]
    public void TheWaitingThreadItselfNeverHolds()
    {
        _self.Ready();
        long deadline = DeadlineAfter(5);
        Assert.False(WorkClock.HoldsBack(deadline, _self));
    }

    [Fact]
    public void AThreadInLineForACoreWithEveryCoreTakenDoesNotHold()
    {
        _other.Ready();
        _other.InCoreLine = true; // the console would not run it either
        long deadline = DeadlineAfter(5);
        Assert.False(WorkClock.HoldsBack(deadline, _self));
        _other.Granted(); // a core freed and handed to it: from now on it counts, from the hand-over
        long later = DeadlineAfter(5);
        Assert.True(WorkClock.HoldsBack(later, _self));
    }

    [Fact]
    public void AWaiterCountsOnceItsObjectIsSignalledAfterItWentToSleep()
    {
        var sync = new Signalled();
        _other.BeginWait(sync);
        long deadline = DeadlineAfter(5);
        Assert.False(WorkClock.HoldsBack(deadline, _self)); // asleep, not signalled: blocked as on the console
        var earlier = new Signalled();
        earlier.Signal();
        _host.Advance(VirtualHostTime.Ms);
        _other.BeginWait(earlier); // a signal from before the wait began does not wake it
        Assert.False(WorkClock.HoldsBack(DeadlineAfter(5), _self));
        _other.BeginWait(sync);
        _host.Advance(VirtualHostTime.Ms);
        sync.Signal();
        Assert.True(WorkClock.HoldsBack(DeadlineAfter(5), _self));
        _other.BeginWait(sync); // its host thread ran and found nothing for it (a PulseAll): back to sleep
        Assert.False(WorkClock.HoldsBack(DeadlineAfter(5), _self));
    }

    [Fact]
    public void OffTheRuleHoldsNothing()
    {
        WorkClock.Enabled = false;
        _other.Ready();
        Assert.False(WorkClock.HoldsBack(DeadlineAfter(5), _self));
    }

    [Fact]
    public void TheCapEndsTheHoldAndIsCounted()
    {
        _other.Ready();
        long deadline = DeadlineAfter(5);
        _host.Advance(WorkClock.HoldCap);
        Assert.False(WorkClock.HoldsBack(deadline, _self));
        Assert.Equal(1, WorkClock.CapHits);
        Assert.Contains("1 ready threads past the 50 ms cap", WorkClock.Line());
    }

    /// <summary>The check runs at every timed wait's end: it allocates nothing.</summary>
    [Fact]
    public void TheCheckAllocatesNothing()
    {
        _other.Ready();
        long deadline = DeadlineAfter(5);
        WorkClock.HoldsBack(deadline, _self);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            WorkClock.HoldsBack(deadline, _self);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    /// <summary>A thread made ready that takes its core late starts its lag ledger where it was made ready: the host
    /// time it waited to run is its lateness, and the lag clock leaves it out (so the other waits stay behind it).</summary>
    [Fact]
    public void TheLedgerOfAThreadMadeReadyStartsAtItsReadyTime()
    {
        using CpuCore core = VirtualHostTime.RunningCore();
        core.SettleThrottle(0);
        _other.Ready();
        _host.Advance(15 * VirtualHostTime.Ms);
        core.LagReadyAt = _other.ReadyAt(out _);
        core.ResetThrottle();
        core.LeaveHostWork();
        _other.TookCore();
        long before = GuestClock.LagTotalTicks;
        CpuCore.SettleLagClock();
        long leftOutMs = (GuestClock.LagTotalTicks - before) / VirtualHostTime.Ms;
        Assert.InRange(leftOutMs, 13, 15); // 15 ms minus the 1 ms allowance
    }

    [Fact]
    public void WithoutAReadyTimeTheLedgerStartsNow()
    {
        using CpuCore core = VirtualHostTime.RunningCore();
        core.SettleThrottle(0);
        _host.Advance(15 * VirtualHostTime.Ms);
        core.ResetThrottle();
        core.LeaveHostWork();
        long before = GuestClock.LagTotalTicks;
        CpuCore.SettleLagClock();
        Assert.Equal(before, GuestClock.LagTotalTicks);
    }
}
