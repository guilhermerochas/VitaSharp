using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>The capture of <see cref="LogCapture"/> must never hand back an incomplete list: a test of another class
/// that takes the sink, swaps its own in without forwarding and gives the capture's sink back before the capture ends
/// leaves the same sink in place, but the lines logged meanwhile went to the other sink.</summary>
public class LogCaptureTests
{
    [Fact]
    public void ARunWhoseLinesAnotherTestSwallowedIsRepeatedAndReturnsTheLine()
    {
        int runs = 0;
        List<string> lines = LogCapture.Warnings(() =>
        {
            runs++;
            if (runs == 1)
            {
                SwallowOneWarning("run " + runs);
            }
            else
            {
                Log.Warn("run " + runs);
            }
        });

        Assert.Equal(2, runs);
        Assert.Equal(["run 2"], lines);
    }

    [Fact]
    public void ARunNobodyInterruptedRunsOnce()
    {
        int runs = 0;
        List<string> lines = LogCapture.Warnings(() =>
        {
            runs++;
            Log.Warn("only run");
        });

        Assert.Equal(1, runs);
        Assert.Equal(["only run"], lines);
    }

    [Fact]
    public void FiveLostRunsFailWithAClearMessageInsteadOfAnIncompleteList()
    {
        int runs = 0;
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => LogCapture.Warnings(() =>
        {
            runs++;
            SwallowOneWarning("run " + runs);
        }));

        Assert.Equal(5, runs);
        Assert.Contains("5", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheSinkIsBackWhereItWasAfterTheCaptureEvenWhenItFails()
    {
        ILogSink? before = Log.Sink;
        Assert.Throws<InvalidOperationException>(() => LogCapture.Warnings(() => SwallowOneWarning("x")));
        Assert.Same(before, Log.Sink);
        LogCapture.Warnings(() => Log.Warn("y"));
        Assert.Same(before, Log.Sink);
    }

    /// <summary>What another test does: takes the current sink, puts one that does not forward, logs, gives the
    /// first one back.</summary>
    private static void SwallowOneWarning(string message)
    {
        ILogSink? ours = Log.Sink;
        Log.Sink = new SwallowingSink();
        try
        {
            Log.Warn(message);
        }
        finally
        {
            Log.Sink = ours;
        }
    }

    private sealed class SwallowingSink : ILogSink
    {
        public void Write(LogLevel level, string thread, string message)
        {
        }
    }
}
