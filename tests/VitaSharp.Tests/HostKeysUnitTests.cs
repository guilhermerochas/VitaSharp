using System.Diagnostics;
using System.Text;
using VitaSharp.Core.Util;
using VitaSharp.Mobile.Core.Performance;

namespace VitaSharp.Tests;

/// <summary>The parts of the keys' and host threads' lines that only the program itself can reach: the recorder's
/// window over a given time, the present thread's place in PERF clusters, and what the placement makes of it.</summary>
[Collection("guest")]
public sealed class HostKeysUnitTests : IDisposable
{
    private const int JobA = 900_000_201, JobB = 900_000_202;

    public HostKeysUnitTests()
    {
        GpuSubmitterThread.Changed = static (_, _) => { };
        GpuSubmitterThread.Reset();
    }

    public void Dispose()
    {
        GpuSubmitterThread.Changed = null;
        GpuSubmitterThread.Reset();
    }

    private static void Alternate(int changes)
    {
        for (int i = 0; i < changes; i++)
        {
            GpuSubmitterThread.SceneBegan((i & 1) == 0 ? JobA : JobB);
        }
    }

    /// <summary>The rate is the changes over the window's own time, whatever the time other reports ended at.</summary>
    [Fact]
    public void TheRateIsOverEachReportsOwnWindow()
    {
        var log = new GpuSubmitterThread.ReportWindow();
        var capture = new GpuSubmitterThread.ReportWindow();
        long start = GpuSubmitterThread.SessionStart;
        Alternate(40);
        Assert.Contains(": 40 changes of thread in the last 4.0 s (10.0/s), 40 in the session", log.Line(start + (4 * Stopwatch.Frequency)));
        Alternate(10);
        Assert.Contains(": 10 changes of thread in the last 2.0 s (5.0/s), 50 in the session", log.Line(start + (6 * Stopwatch.Frequency)));
        Assert.Contains(": 50 changes of thread in the last 10.0 s (5.0/s), 50 in the session", capture.Line(start + (10 * Stopwatch.Frequency)));
        Assert.Contains(": 0 changes of thread in the last 1.0 s (0.0/s), 50 in the session", log.Line(start + (7 * Stopwatch.Frequency)));
    }

    [Fact]
    public void OnlyTheLastChangesAreListedAndAThreadWithoutANameShowsItsId()
    {
        Alternate(40);
        string line = new GpuSubmitterThread.ReportWindow().Line(Stopwatch.GetTimestamp())!;
        Assert.Equal(GpuSubmitterThread.KeptChanges, line.Split(" -> ").Length - 1);
        Assert.Contains($"latest first: thread {JobA} -> thread {JobB} ", line);
    }

    /// <summary>The host refused a move to the fast cores: the key is on and has no effect for that thread.</summary>
    [Fact]
    public void RefusedMovesAreCountedPerSession()
    {
        Alternate(2);
        GpuSubmitterThread.MoveRefused();
        var window = new GpuSubmitterThread.ReportWindow();
        Assert.Contains("2 in the session, 1 refused by the system; ", window.Line(Stopwatch.GetTimestamp()));
        GpuSubmitterThread.Reset();
        Alternate(1);
        Assert.DoesNotContain("refused", window.Line(Stopwatch.GetTimestamp()));
    }

    [Theory]
    [InlineData("123 2000 17\n", true, 2000, 17)]
    [InlineData("0 0 0\n", true, 0, 0)]
    [InlineData("123 2000 17", true, 2000, 17)]
    [InlineData("123 2000\n", false, -1, -1)]
    [InlineData("123\n", false, -1, -1)]
    [InlineData("", false, -1, -1)]
    [InlineData("123 a 17\n", false, -1, -1)]
    public void TheWaitFieldsAreReadOrAbsentTogether(string schedstat, bool present, long wait, long turns)
    {
        Assert.Equal(present, HostClusters.TryWait(Encoding.ASCII.GetBytes(schedstat), out long waitNs, out long got));
        Assert.Equal((wait, turns), (waitNs, got));
    }

    /// <summary>Six threads busier than the present thread: it is in the line all the same, and so is the thread that
    /// waited the longest; the others past the sixth are not.</summary>
    [Fact]
    public void ThePresentThreadAndTheLongestWaitAreAlwaysListed()
    {
        var window = new ClusterWindow();
        for (int i = 0; i < 8; i++)
        {
            window.Add($"busy{i}", 2_000_000, (100 - i) * 1_000_000L, 1_000_000);
        }

        window.Add("late", 2_000_000, 1_000_000, 1_000_000);
        window.AddWait("late", 90_000_000, 3);
        window.AddWait("busy7", 1_000_000, 3);
        window.Keep("present");
        string line = window.Line(1.0)!;
        Assert.Contains(" busy5 ", line);
        Assert.DoesNotContain(" busy6 ", line);
        Assert.DoesNotContain(" busy7 ", line);
        Assert.Contains(" late 0% [2000 MHz cores 100% at 1000/2000 MHz] ready without a core 90.0 ms, 3 turns;", line);
        Assert.EndsWith(" present 0%;", line);

        window.Clear();
        window.Keep("present");
        Assert.Null(window.Line(1.0)); // nothing ran: no line, as before
    }

    /// <summary>Its name and role give the present thread no cores: the system places it, as before it had them.</summary>
    [Fact]
    public void ThePlacementLeavesThePresentThreadAlone()
    {
        Assert.Equal(ThreadKind.Other, ThreadPlacementPlanner.Classify(NativeThread.Role.Present, "VitaSharp present"));
    }
}
