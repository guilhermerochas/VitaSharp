using System.Diagnostics;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// Virtual host time for timing tests: the host timestamp the guest clock and the lag ledgers read
/// (<see cref="GuestClock.HostTimestampForTest"/>) and the host pause total (<see cref="GuestClock.HostPauseForTest"/>)
/// move only when the test says so, so a test expresses "this guest thread ran 20 ms of host time for 1 ms of its
/// instructions" or "the host paused 9 ms here" without the host's speed deciding anything. It also turns the lag
/// clock on at the console's 333 MHz CPU rate and starts its accounting over; <see cref="Dispose"/> puts everything
/// back. Tests using it belong to the "guest" collection (the clock is process-wide).
/// <para>
/// It only moves the clock's readings: a test that waits on the host (Monitor.Wait, PreciseSleep) still sleeps in real
/// time. Drive guest threads as <see cref="RunningCore"/> ledgers and decide expiry with the clock (Wait.Expired),
/// as <see cref="DeadSpaceMixerProtocolTests"/> does.
/// </para>
/// </summary>
internal sealed unsafe class VirtualHostTime : IDisposable
{
    private long _timestamp = 1_000_000_000;
    private long _pause;
    private readonly bool _wasEnabled = GuestClock.LagClockEnabled;
    private readonly long _rate = CpuCore.InstructionsPerSecond;

    public VirtualHostTime(bool lagClock = true)
    {
        GuestClock.HostTimestampForTest = () => Volatile.Read(ref _timestamp);
        GuestClock.HostPauseForTest = () => Volatile.Read(ref _pause);
        GuestClock.LagClockEnabled = lagClock;
        CpuCore.InstructionsPerSecond = CpuCore.DefaultClockHz;
        GuestClock.ResetLagForTest();
    }

    /// <summary>One millisecond of host time, in Stopwatch ticks.</summary>
    public static long Ms => Stopwatch.Frequency / 1000;

    /// <summary>One microsecond of host time, in Stopwatch ticks (rounded down).</summary>
    public static long Us => Stopwatch.Frequency / 1_000_000;

    /// <summary>The virtual host timestamp now.</summary>
    public long Now => Volatile.Read(ref _timestamp);

    /// <summary>Host time passes (every thread is assumed to be running or waiting through it).</summary>
    public void Advance(long ticks)
    {
        Volatile.Write(ref _timestamp, _timestamp + ticks);
    }

    /// <summary>The host stops the world for <paramref name="ticks"/> (a GC pause): the timestamp and the pause total
    /// both move, so the guest clock does not.</summary>
    public void Pause(long ticks)
    {
        Volatile.Write(ref _pause, _pause + ticks);
        Advance(ticks);
    }

    /// <summary>A guest thread that took an emulated core and is running guest code (after Scheduler.Acquire and
    /// Run): its lag ledger is open.</summary>
    public static CpuCore RunningCore()
    {
        var core = new CpuCore(new BlockCache());
        core.ResetThrottle();
        core.LeaveHostWork();
        return core;
    }

    public void Dispose()
    {
        GuestClock.ResetLagForTest();
        GuestClock.LagClockEnabled = _wasEnabled;
        CpuCore.InstructionsPerSecond = _rate;
        GuestClock.HostTimestampForTest = null;
        GuestClock.HostPauseForTest = null;
    }
}
