using System.Diagnostics;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>The frames after a save state's load (<see cref="StateLoadFrames"/>), with the test's own clock: what decides
/// whether translating the state's blocks during the load is worth it, so both sides of the key have the numbers.</summary>
[Collection("guest")]
public sealed class StateLoadFramesTests : IDisposable
{
    private const long Start = 1_000_000;

    public StateLoadFramesTests()
    {
        StateWarmup.ForgetReport();
        StateLoadFrames.Reset();
    }

    public void Dispose()
    {
        StateWarmup.ForgetReport();
        StateLoadFrames.Reset();
    }

    private static long At(double milliseconds) => Start + (long)(milliseconds * Stopwatch.Frequency / 1000);

    [Fact]
    public void TheLongestGapAndTheLateFramesOfTheWindowAreCounted()
    {
        Assert.Null(StateLoadFrames.Text(At(0)));
        Assert.False(StateLoadFrames.Present(At(0))); // no load yet: nothing is measured
        StateLoadFrames.Begin(At(0));
        Assert.False(StateLoadFrames.Present(At(120))); // the first frame counts from the end of the load
        Assert.False(StateLoadFrames.Present(At(170))); // 50 ms: not over it
        Assert.False(StateLoadFrames.Present(At(221)));
        Assert.Equal("longest gap between frames 120 ms and 2 of 3 frames over 50 ms in the 0 s so far after", StateLoadFrames.Text(At(230)));

        // a game that stopped shows before its next frame
        Assert.Equal("longest gap between frames 2000 ms and 2 of 3 frames over 50 ms in the 2 s so far after", StateLoadFrames.Text(At(2221)));
        Assert.False(StateLoadFrames.Present(At(2300)));
        Assert.True(StateLoadFrames.Present(At(15_000)));
        const string End = "longest gap between frames 12700 ms and 4 of 5 frames over 50 ms in the 15 s after";
        Assert.Equal(End, StateLoadFrames.Text(At(15_000)));

        // the window is over: later frames and the time that passes change nothing
        Assert.False(StateLoadFrames.Present(At(60_000)));
        Assert.Equal(End, StateLoadFrames.Text(At(90_000)));

        StateLoadFrames.Begin(At(90_000)); // another load starts again
        Assert.False(StateLoadFrames.Present(At(90_020)));
        Assert.Equal("longest gap between frames 20 ms and 0 of 1 frames over 50 ms in the 0 s so far after", StateLoadFrames.Text(At(90_021)));
    }

    /// <summary>The game's presents reach the measurement, with the key off too, and cost no allocation.</summary>
    [Fact]
    public void ThePresentsOfTheGameAreMeasuredWithTheKeyOff()
    {
        StateLoadFrames.Begin(Core.EmulationPause.ActiveHostTicks);
        FrameLedger.OnPresent(1);
        FrameLedger.OnPresent(2);
        Assert.Matches("^PERF load state: nothing translated during the load; longest gap between frames [0-9]+ ms and [0-9]+ of 2 frames over 50 ms in the [0-9]+ s", StateWarmup.Line);

        StateLoadFrames.Begin(At(0));
        StateLoadFrames.Present(At(1));
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 2; i < 500; i++)
        {
            StateLoadFrames.Present(At(i));
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }
}
