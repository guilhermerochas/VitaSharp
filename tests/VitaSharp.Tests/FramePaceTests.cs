using System.Diagnostics;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Util;
using VitaSharp.Libretro;

namespace VitaSharp.Tests;

/// <summary>
/// The libretro frame pace (Libretro/FramePace.cs) charges the time the frontend did not ask for a frame, beyond a
/// vblank period, to <see cref="FrameLedger.Cat.FrontendAway"/>: the present after the frontend's menu (or a dragged
/// window) is not a hitch of the game. Call of Duty: Declassified's log read "[hitch] ~280 ms; guestGpuWait 22 ms"
/// after every frontend pause, as if the game had dropped frames. The host clock is the test's: no host timing.
/// </summary>
[Collection("guest")]
public sealed class FramePaceTests
{
    private static long Ms(double ms) => (long)(ms * Stopwatch.Frequency / 1000);

    private static long PeriodTicks => (long)(VBlank.PeriodSeconds * Stopwatch.Frequency);

    [Fact]
    public void TheFrontendAwayBeyondAPeriodIsChargedToFrontendAway()
    {
        long now = Ms(1000);
        using var pace = new FramePace(() => now, Timeout.InfiniteTimeSpan);
        pace.Enter();
        pace.Leave();
        now += Ms(300);
        long before = FrameLedger.Total(FrameLedger.Cat.FrontendAway);

        pace.Enter();

        Assert.Equal(Ms(300) - PeriodTicks, pace.LastFrontendAwayTicks);
        Assert.True(FrameLedger.Total(FrameLedger.Cat.FrontendAway) - before >= Ms(300) - PeriodTicks,
            "the ledger has the frontend's absence, so the [hitch] line names it as not the game's");
    }

    /// <summary>The neighbour that must not change: a frontend that calls within a vblank period charges nothing.</summary>
    [Fact]
    public void AFrontendThatCallsEveryPeriodChargesNothing()
    {
        long now = Ms(1000);
        using var pace = new FramePace(() => now, Timeout.InfiniteTimeSpan);
        pace.Enter();
        pace.Leave();
        now += PeriodTicks - Ms(1);

        pace.Enter();

        Assert.Equal(0, pace.LastFrontendAwayTicks);
    }

    /// <summary>The first call has no call before it: nothing to charge.</summary>
    [Fact]
    public void TheFirstCallChargesNothing()
    {
        long now = Ms(5000);
        using var pace = new FramePace(() => now, Timeout.InfiniteTimeSpan);

        pace.Enter();

        Assert.Equal(0, pace.LastFrontendAwayTicks);
    }
}
