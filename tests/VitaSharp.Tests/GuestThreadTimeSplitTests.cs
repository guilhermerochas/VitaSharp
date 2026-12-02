using VitaSharp.Core.Hle;
using VitaSharp.Core.Kernel;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// The time split of a guest thread (Kernel/GuestThread.TimeSplit.cs): every stretch of guest code between two HLE
/// calls, every call and every wait, however short, adds up by kind (count, host time, guest time, time the lag clock
/// left out), so a capture covers the stretches under the 300 µs of a GAPTRACE line (Dead Space's first mixer round on
/// the phone: ~11.5 ms of guest time, most of it in stretches no GAPTRACE line showed). Host time is virtual
/// (<see cref="VirtualHostTime"/>): nothing here depends on the host's speed.
/// </summary>
[Collection("guest")]
public sealed class GuestThreadTimeSplitTests(GuestMemoryFixture fixture) : IDisposable
{
    private const int Rounds = 1000;
    private readonly HleHarness _harness = new(fixture, "time-split");

    public void Dispose()
    {
        _harness.Dispose();
    }

    [Fact]
    public void EveryStretchAddsUpByKindHoweverShortAndNothingIsAllocated()
    {
        var call = new HleFunction { Nid = 0, Name = "sceTestCall", Library = "test", CostClass = HleCost.KernelEntry };
        var wait = new HleFunction { Nid = 1, Name = "sceTestWait", Library = "test", CostClass = HleCost.SchedulerWait };
        GuestThread.TimeSplit before = default;
        GuestThread.TimeSplit after = default;
        long allocated = -1;
        using var host = new VirtualHostTime(lagClock: false);
        _harness.OnGuest(thread =>
        {
            thread.SplitAtHleEntry(); // the first entry only starts the split
            thread.SplitAtHleReturn(call);
            before = thread.TimeSplitSoFar;
            long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < Rounds; i++)
            {
                host.Advance(30 * VirtualHostTime.Us); // guest code: far under a GAPTRACE line's 300 µs
                thread.SplitAtHleEntry();
                host.Advance(20 * VirtualHostTime.Us); // a call that does not wait
                thread.SplitAtHleReturn(call);
                host.Advance(10 * VirtualHostTime.Us);
                thread.SplitAtHleEntry();
                host.Advance(500 * VirtualHostTime.Us); // a 500 µs timed wait
                thread.SplitAtHleReturn(wait);
            }

            allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
            after = thread.TimeSplitSoFar;
        });

        GuestThread.TimeSplit split = after.Minus(before);
        Assert.Equal(2 * Rounds, split.Code.Count);
        Assert.Equal(Rounds, split.Calls.Count);
        Assert.Equal(Rounds, split.Waits.Count);
        Assert.Equal(Rounds * 40 * VirtualHostTime.Us, split.Code.HostTicks);
        Assert.Equal(Rounds * 20 * VirtualHostTime.Us, split.Calls.HostTicks);
        Assert.Equal(Rounds * 500 * VirtualHostTime.Us, split.Waits.HostTicks);
        // the clock kept real time (lag clock off): the guest time of each kind is its host time
        Assert.Equal(split.Code.HostTicks, split.Code.GuestTicks);
        Assert.Equal(split.Waits.HostTicks, split.Waits.GuestTicks);
        Assert.Equal(0, split.Code.LagTicks + split.Calls.LagTicks + split.Waits.LagTicks);
        Assert.Equal(0, allocated);
        Assert.Contains($"code {2 * Rounds} ", split.Format(), StringComparison.Ordinal);
    }

    /// <summary>A service call (an IPC request to a system service, <see cref="HleCost.ServiceCall"/>) is a wait and is
    /// counted apart, so the thread description (F8 report, GAPTRACE) tells a service's round trips from the thread's
    /// own waits.</summary>
    [Fact]
    public void ServiceCallsAreWaitsCountedApart()
    {
        var wait = new HleFunction { Nid = 1, Name = "sceTestWait", Library = "test", CostClass = HleCost.SchedulerWait };
        var service = new HleFunction { Nid = 2, Name = "sceTestService", Library = "test", CostClass = HleCost.ServiceCall };
        GuestThread.TimeSplit before = default;
        GuestThread.TimeSplit after = default;
        using var host = new VirtualHostTime(lagClock: false);
        _harness.OnGuest(thread =>
        {
            thread.SplitAtHleEntry();
            thread.SplitAtHleReturn(wait);
            before = thread.TimeSplitSoFar;
            thread.SplitAtHleEntry();
            thread.SplitAtHleReturn(wait);
            for (int i = 0; i < 3; i++)
            {
                thread.SplitAtHleEntry();
                thread.SplitAtHleReturn(service);
            }

            after = thread.TimeSplitSoFar;
        });

        GuestThread.TimeSplit split = after.Minus(before);
        Assert.Equal(4, split.Waits.Count);
        Assert.Equal(3, split.ServiceCalls);
        Assert.Contains("service calls 3", split.Format(), StringComparison.Ordinal);
    }

    [Fact]
    public void TheLagClockShareOfAStretchIsCountedInIt()
    {
        var call = new HleFunction { Nid = 0, Name = "sceTestCall", Library = "test", CostClass = HleCost.KernelEntry };
        GuestThread.TimeSplit before = default;
        GuestThread.TimeSplit after = default;
        using var host = new VirtualHostTime();
        _harness.OnGuest(thread =>
        {
            thread.SplitAtHleReturn(call);
            before = thread.TimeSplitSoFar;
            using Core.Cpu.CpuCore late = VirtualHostTime.RunningCore(); // another thread late on its core meanwhile
            host.Advance(20 * VirtualHostTime.Ms);
            Core.Cpu.CpuCore.SettleLagClock();
            thread.SplitAtHleEntry();
            after = thread.TimeSplitSoFar;
        });

        GuestThread.TimeSplit split = after.Minus(before);
        Assert.Equal(1, split.Code.Count);
        Assert.Equal(20 * VirtualHostTime.Ms, split.Code.HostTicks);
        Assert.Equal(20 * VirtualHostTime.Ms - Core.Util.GuestClock.LagAllowanceTicks, split.Code.LagTicks);
    }
}
