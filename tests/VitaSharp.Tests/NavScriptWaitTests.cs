using VitaSharp.Desktop;

namespace VitaSharp.Tests;

/// <summary>
/// The --nav frame waits ("wait FRAMES" and every action's release): the limit is a stall with no new frame, not a
/// total time, so a long wait on a slow machine (a loading screen at a few fps) runs to its frame; a guest that stops
/// presenting still ends the wait. The clock is a fake one advanced by the pause: nothing depends on the host clock.
/// </summary>
public sealed class NavScriptWaitTests
{
    private static readonly DateTime s_start = new(2026, 11, 29, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>Runs a wait where every pause is <paramref name="pauseSeconds"/> of fake time and the guest presents one
    /// frame every <paramref name="pausesPerFrame"/> pauses (0 = it never presents).</summary>
    private static (long Result, double Seconds) Wait(long target, double pauseSeconds, int pausesPerFrame, int stopPresentingAt = int.MaxValue)
    {
        long frames = 0;
        int pauses = 0;
        DateTime now = s_start;
        long result = NavScript.WaitFramesUntil(target, () => frames, () => false, TimeSpan.FromSeconds(NavScript.FrameStallSeconds), () => now, () =>
        {
            pauses++;
            now += TimeSpan.FromSeconds(pauseSeconds);
            if (pausesPerFrame > 0 && pauses % pausesPerFrame == 0 && frames < stopPresentingAt)
            {
                frames++;
            }
        });
        return (result, (now - s_start).TotalSeconds);
    }

    [Fact]
    public void ALongWaitOnASlowGuestRunsToItsFrame()
    {
        // 3000 frames at 5 fps: 600 s, five times the stall limit, and no frame gap near it
        (long result, double seconds) = Wait(3000, 0.1, 2);
        Assert.Equal(-1, result);
        Assert.InRange(seconds, 599, 601);
    }

    [Fact]
    public void AGuestThatStopsPresentingEndsTheWaitAfterTheStall()
    {
        // presents 100 frames, then nothing: the wait gives up 120 s after the last frame, at that frame
        (long result, double seconds) = Wait(3000, 0.1, 2, stopPresentingAt: 100);
        Assert.Equal(100, result);
        Assert.InRange(seconds, 20 + NavScript.FrameStallSeconds - 1, 20 + NavScript.FrameStallSeconds + 1);
        (long never, _) = Wait(10, 1, 0);
        Assert.Equal(0, never);
    }

    [Fact]
    public void AReachedTargetOrAQuitReturnsAtOnce()
    {
        long frames = 50;
        Assert.Equal(-1, NavScript.WaitFramesUntil(40, () => frames, () => false, TimeSpan.FromSeconds(1), () => s_start, () => throw new InvalidOperationException("no pause needed")));
        Assert.Equal(-1, NavScript.WaitFramesUntil(400, () => frames, () => true, TimeSpan.FromSeconds(1), () => s_start, () => throw new InvalidOperationException("no pause needed")));
    }
}
