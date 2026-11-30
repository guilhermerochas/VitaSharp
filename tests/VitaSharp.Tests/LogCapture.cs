using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>Reads the warnings a piece of code logs (the contract of a catch that reports instead of swallowing).</summary>
internal static class LogCapture
{
    /// <summary>The warnings logged while <paramref name="action"/> runs. The log sink is global: a test of another class
    /// may swap it meanwhile, so the run repeats (up to 5 times) until the sink stayed in place.</summary>
    public static List<string> Warnings(Action action)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            var sink = new WarnSink();
            ILogSink? saved = Log.Sink;
            Log.Sink = sink;
            bool kept;
            try
            {
                action();
            }
            finally
            {
                kept = ReferenceEquals(Log.Sink, sink);
                Log.Sink = saved;
            }
            if (kept || attempt == 4)
            {
                lock (sink.Lines)
                {
                    return [.. sink.Lines];
                }
            }
        }
        throw new InvalidOperationException("unreachable");
    }

    private sealed class WarnSink : ILogSink
    {
        public readonly List<string> Lines = [];

        public void Write(LogLevel level, string thread, string message)
        {
            if (level == LogLevel.Warn)
            {
                lock (Lines)
                {
                    Lines.Add(message);
                }
            }
        }
    }
}
