using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>Reads the warnings a piece of code logs (the contract of a catch that reports instead of swallowing).</summary>
internal static class LogCapture
{
    /// <summary>The warnings logged while <paramref name="action"/> runs. The log sink is global: the capture forwards
    /// every line to the sink it found (a test of another class reading its own lines meanwhile still gets them), gives
    /// the sink back only if nobody replaced it, and repeats the run (up to 5 times) when another test swapped the
    /// sink meanwhile, even one that gave ours back before the end (the lines it took never reached the capture).
    /// Five lost runs in a row throw, never an incomplete list.</summary>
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

    /// <summary>Runs <paramref name="action"/> with no capture of another thread under way, its own ones allowed: what
    /// it reads from <see cref="Log.Sink"/> is never the sink of a capture about to end.</summary>
    public static void InTurn(Action action)
    {
        lock (s_turn)
        {
            action();
        }
    }

    private static readonly object s_turn = new();

    private static List<string> LinesInTurn(LogLevel level, Action action)
    {
        const int Attempts = 5;
        for (int attempt = 0; attempt < Attempts; attempt++)
        {
            ILogSink? saved = Log.Sink;
            var sink = new LevelSink(saved, level);
            Log.Sink = sink;
            int changesAfterOurs = Log.SinkChanges;
            bool kept;
            try
            {
                action();
            }
            finally
            {
                // kept = still ours AND nobody assigned the sink since ours went in (a test that took ours, put its
                // own without forwarding and gave ours back before this point leaves the same sink and no lines)
                kept = ReferenceEquals(Log.Sink, sink) && Log.SinkChanges == changesAfterOurs;
                if (ReferenceEquals(Log.Sink, sink))
                {
                    Log.Sink = saved;
                }
            }
            if (kept)
            {
                lock (sink.Lines)
                {
                    return [.. sink.Lines];
                }
            }
        }
        throw new InvalidOperationException($"LogCapture: another test swapped the log sink during all {Attempts} runs, the captured lines would be incomplete");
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
