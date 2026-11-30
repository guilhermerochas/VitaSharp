using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>The log sink the Android app hands to logcat (Mobile.Core). In the "guest" collection with every other test
/// that swaps the global <see cref="Log.Sink"/> (LogCapture users included): two of them in parallel took each
/// other's lines.</summary>
[Collection("guest")]
public sealed class AndroidLogSinkTests
{
    private sealed class ListSink : ILogSink
    {
        public readonly List<(LogLevel, string, string)> Lines = new();
        public void Write(LogLevel level, string thread, string message)
        {
            lock (Lines)
            {
                Lines.Add((level, thread, message));
            }
        }
    }

    [Fact]
    public void LogSinkReceivesWrittenLines()
    {
        var sink = new ListSink();
        LogLevel prevLevel = Log.Level;
        Log.Sink = sink;
        try
        {
            Log.Level = LogLevel.Info;
            Log.Debug("filtered out");
            Log.Warn("android-sink-test warning");
            // the periodic session report goes to the log file only, not to logcat
            Log.InfoFileOnly("android-sink-test file only");
            // other tests running in parallel log through the same global sink: read a snapshot under the sink's lock
            (LogLevel, string, string)[] lines;
            lock (sink.Lines)
            {
                lines = sink.Lines.ToArray();
            }

            Assert.Contains(lines, l => l.Item1 == LogLevel.Warn && l.Item3 == "android-sink-test warning");
            Assert.DoesNotContain(lines, l => l.Item3 == "filtered out");
            Assert.DoesNotContain(lines, l => l.Item3 == "android-sink-test file only");
        }
        finally
        {
            Log.Sink = null;
            Log.Level = prevLevel;
        }
    }
}
