using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>The guest clock after a save state's load reads the saved time, whatever the session before it left.</summary>
[Collection("guest")]
public sealed class GuestClockRestoreTests
{
    /// <summary>The clock once stood still for a thread behind its emulated CPU; the state is from before that.</summary>
    [Fact]
    public void AReadingHeldForALateThreadDoesNotOutliveALoad()
    {
        using var host = new VirtualHostTime();
        long saved = 10_000_000;
        Load(saved);
        host.Advance(5000 * VirtualHostTime.Ms);
        GuestClock.LagBudget budget = default;
        Assert.NotEqual(0, GuestClock.LeaveOutLag(50 * VirtualHostTime.Ms, ref budget, out _));
        Load(saved);
        Assert.InRange(GuestClock.Microseconds, saved - 1, saved);
    }

    /// <summary>A front-end's limit moves with the load: the clock stands at the saved time until it gets more.</summary>
    [Theory]
    [InlineData(-3000)]
    [InlineData(3000)]
    public void TheLimitIsTheSavedTime(int milliseconds)
    {
        using var host = new VirtualHostTime();
        try
        {
            Load(10_000_000);
            GuestClock.RunUntil(GuestClock.Ticks);
            long saved = 10_000_000 + milliseconds * 1000L;
            Load(saved);
            host.Advance(7000 * VirtualHostTime.Ms);
            Assert.InRange(GuestClock.Microseconds, saved - 1, saved);
            GuestClock.RunUntil(GuestClock.Ticks + 10 * VirtualHostTime.Ms);
            host.Advance(20 * VirtualHostTime.Ms);
            Assert.InRange(GuestClock.Microseconds, saved + 9_999, saved + 10_000);
        }
        finally
        {
            GuestClock.RunFreely();
        }
    }

    private static void Load(long microseconds)
    {
        GuestClock.Freeze();
        GuestClock.RestoreMicroseconds(microseconds);
        GuestClock.Thaw();
    }
}
