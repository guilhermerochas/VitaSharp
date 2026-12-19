using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>The capture of <see cref="LogCapture"/> must never hand back an incomplete list: a test of another class
/// that takes the sink, swaps its own in without forwarding and gives the capture's sink back before the capture ends
/// leaves the same sink in place, but the lines logged meanwhile went to the other sink.</summary>
[Collection("guest")] // SwallowOneWarning assigns the sink itself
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
        LogCapture.InTurn(() =>
        {
            ILogSink? before = Log.Sink;
            Assert.Throws<InvalidOperationException>(() => LogCapture.Warnings(() => SwallowOneWarning("x")));
            Assert.Same(before, Log.Sink);
            LogCapture.Warnings(() => Log.Warn("y"));
            Assert.Same(before, Log.Sink);
        });
    }

    /// <summary>The order that failed beside other classes, forced: a capture is under way on another thread when the
    /// test above starts, and ends only once that test waits for its turn.</summary>
    [Fact]
    public void TheSinkCheckHoldsWhileAnotherCaptureIsUnderWay()
    {
        Exception? failure = null;
        var check = new Thread(() => failure = Record.Exception(TheSinkIsBackWhereItWasAfterTheCaptureEvenWhenItFails))
        {
            IsBackground = true,
            Name = "sink check",
        };
        bool waited = false;
        LogCapture.Warnings(() =>
        {
            if ((check.ThreadState & ThreadState.Unstarted) != 0)
            {
                check.Start();
            }

            // the bound is against a hang only: the thread's state ends the wait
            waited = SpinWait.SpinUntil(() => !check.IsAlive || (check.ThreadState & ThreadState.WaitSleepJoin) != 0, TimeSpan.FromMinutes(2));
        });
        check.Join();

        Assert.True(waited, "the check neither waited for the capture's turn nor ended");
        Assert.Null(failure);
    }

    /// <summary>A class that assigns the sink itself does not take the captures' turn: two of them side by side take
    /// each other's lines and sinks, so they all run one at a time ("guest") or beside nothing ("launcher").</summary>
    [Fact]
    public void EveryClassThatAssignsTheSinkRunsInACollectionWithTheOthers()
    {
        string folder = TestsFolder();
        Assert.True(File.Exists(Path.Combine(folder, "LogCapture.cs")), $"the tests' sources are not at {folder}");
        var assigning = new List<string>();
        var outside = new List<string>();
        foreach (string file in Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories))
        {
            string text = File.ReadAllText(file);
            if (Path.GetFileName(file) == "LogCapture.cs" || !s_assignsTheSink.IsMatch(text))
            {
                continue;
            }

            assigning.Add(Path.GetFileName(file));
            if (!s_serialCollection.IsMatch(text))
            {
                outside.Add(Path.GetRelativePath(folder, file));
            }
        }

        Assert.Contains("AndroidLogSinkTests.cs", assigning);
        Assert.Empty(outside);
    }

    private static readonly Regex s_assignsTheSink = new(@"(?<!\w)Log\.Sink\s*=(?!=)", RegexOptions.Compiled);

    private static readonly Regex s_serialCollection = new(@"^\[Collection\((""guest""|""launcher""|LauncherCollection\.Name)\)\]", RegexOptions.Compiled | RegexOptions.Multiline);

    private static string TestsFolder([CallerFilePath] string source = "")
    {
        return Path.GetDirectoryName(source) ?? "";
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
