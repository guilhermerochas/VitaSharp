using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>Reads the warnings a piece of code logs (the contract of a catch that reports instead of swallowing).</summary>
internal static class LogCapture
{
    /// <summary>The warnings logged while <paramref name="action"/> runs. The log sink is global: the capture forwards
    /// every line to the sink it found (a test of another class reading its own lines meanwhile still gets them), gives
    /// the sink back only if nobody replaced it, and repeats the run (up to 5 times) when another test swapped it.</summary>
    public static List<string> Warnings(Action action) => Lines(LogLevel.Warn, action);

    /// <summary>The lines of <paramref name="level"/> logged while <paramref name="action"/> runs (see
    /// <see cref="Warnings"/>).</summary>
    public static List<string> Lines(LogLevel level, Action action)
    {
        // the tests that capture through here take turns (two of them swapping the sink would void each other)
        lock (s_turn)
        {
            return LinesInTurn(level, action);
        }
    }

    private static readonly object s_turn = new();

    private static List<string> LinesInTurn(LogLevel level, Action action)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            ILogSink? saved = Log.Sink;
            var sink = new LevelSink(saved, level);
            Log.Sink = sink;
            bool kept;
            try
            {
                action();
            }
            finally
            {
                kept = ReferenceEquals(Log.Sink, sink);
                if (kept)
                {
                    Log.Sink = saved;
                }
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

    private sealed class LevelSink(ILogSink? next, LogLevel captured) : ILogSink
    {
        public readonly List<string> Lines = [];

        public void Write(LogLevel level, string thread, string message)
        {
            next?.Write(level, thread, message);
            if (level == captured)
            {
                lock (Lines)
                {
                    Lines.Add(message);
                }
            }
        }
    }
}
