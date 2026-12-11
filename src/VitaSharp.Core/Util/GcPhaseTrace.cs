namespace VitaSharp.Core.Util;

/// <summary>"PERF gc phases": not traced yet (the test commit's stand-in; the trace comes with the next commit).</summary>
public static class GcPhaseTrace
{
    /// <summary>One traced blocking GC.</summary>
    internal record struct Record(int Generation, long PauseTicks, long SuspendTicks, long GcTicks, long MarkStackTicks, long MarkFinalizeTicks, long MarkHandlesTicks, long MarkOlderTicks, long PromotedBytes, int TriggerThreadId);

    /// <summary>GCs traced since the start.</summary>
    public static int Traced => 0;

    /// <summary>Starts the trace (no trace yet).</summary>
    public static bool Start(bool force = false) => false;

    /// <summary>The line since the previous call (none yet).</summary>
    public static string? Line() => null;

    /// <summary>The line from records (none yet).</summary>
    internal static string Format(double seconds, ReadOnlySpan<Record> records, int lost, Func<int, string> threadName) => "";

    /// <summary>The GC event state machine (none yet: every event is ignored).</summary>
    internal sealed class Aggregator(int capacity)
    {
        internal const int GcStart = 1;
        internal const int GcEnd = 2;
        internal const int GcRestartEeEnd = 3;
        internal const int GcHeapStats = 4;
        internal const int GcSuspendEeEnd = 8;
        internal const int GcSuspendEeBegin = 9;
        internal const int GcTriggered = 35;
        internal const int GcMarkWithType = 202;

        public int Capacity => capacity;

        public int Traced => 0;

        public void OnEvent(int eventId, long ticks, long osThreadId, IReadOnlyList<object?>? payload)
        {
        }

        public string TakeWindow(Func<Record[], int, string> format) => format([], 0);
    }
}
