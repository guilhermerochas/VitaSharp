using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace VitaSharp.Core.Util;

/// <summary>
/// "PERF gc phases" (<see cref="EnvVars.GcTrace"/>=1, off by default): where the time of each blocking GC goes, per
/// generation, from the runtime's own GC events (an <see cref="EventListener"/> on the runtime's event source,
/// keyword GC, level Informational): the pause (GCSuspendEEBegin to GCRestartEEEnd), the suspension inside it
/// (GCSuspendEEBegin to GCSuspendEEEnd), the GC itself (GCStart to GCEnd), the marking split by root kind
/// (GCMarkWithType: stacks, finalization queue, handles, the older generations' cards; each is the time since the
/// previous GC event, as the runtime raises one when that kind is done), the bytes promoted (GCHeapStats) and the
/// thread that set the GC off (GCTriggered; a young GC runs on the thread that allocated, with its priority and core),
/// that thread's core and the core's maximum clock (Linux and Android: read when the GC's first event reaches the
/// listener, so a thread pinned to a cluster shows its cluster), and the GC time after the marking (plan, relocate,
/// compact). The same young GC took 10 or 85 ms on the phone with the same bytes promoted: the cores tell the GC's work
/// from the same work run on a slow core (fila-android 0big-gc).
/// The phone's FIFA stutters are young GCs of 30-200 ms (gen0 4 MB) whose cost the log could not split: the PERF
/// allocated line shows only the last young GC of every report. Native AOT raises these events only when the app is
/// built with EventSourceSupport (VitaSharp.Android.csproj); without it the line says no event came.
/// The listener's path keeps its state in a fixed array of structs: it allocates nothing of its own, apart from the
/// one small /proc read per GC for the core on Linux and Android.
/// The listener runs in every session (<see cref="StartupLines"/>): the PERF gc window line always carries the young
/// GCs' card scan and the time after the marking (<see cref="WindowPhases"/>; the phone's FIFA pauses are those two,
/// 7-18 and 10-25 ms, and without the trace the log could not tell them apart); the full PERF gc phases line only with
/// <see cref="EnvVars.GcTrace"/>=1.
/// </summary>
public static class GcPhaseTrace
{
    /// <summary>One traced blocking GC (times in <see cref="TimeSpan"/> ticks).</summary>
    internal record struct Record(int Generation, long PauseTicks, long SuspendTicks, long GcTicks, long MarkStackTicks, long MarkFinalizeTicks, long MarkHandlesTicks, long MarkOlderTicks, long PromotedBytes, int TriggerThreadId, int TriggerCore = -1);

    /// <summary>The runtime's event source (the same name on CoreCLR and Native AOT).</summary>
    private const string RuntimeSourceName = "Microsoft-Windows-DotNETRuntime";
    private const long GcKeyword = 0x1;

    private static readonly object s_gate = new();
    private static readonly Aggregator s_aggregator = new(1024, HostThreadPlacement.Core);
    private static Listener? s_listener;
    private static long s_windowStart;
    private static volatile bool s_fullLine;

    /// <summary>GCs traced since the start.</summary>
    public static int Traced => s_aggregator.Traced;

    /// <summary>Whether <see cref="EnvVars.GcTrace"/> asks for the trace.</summary>
    public static bool Requested => Environment.GetEnvironmentVariable(EnvVars.GcTrace) == "1";

    /// <summary>Starts the trace with its PERF gc phases line when <see cref="EnvVars.GcTrace"/>=1 (or
    /// <paramref name="force"/>); once per process. Whether that line runs.</summary>
    public static bool Start(bool force = false)
    {
        if (!force && !Requested)
        {
            return s_fullLine;
        }

        s_fullLine = true;
        Listen();
        return true;
    }

    /// <summary>Starts the listener without the PERF gc phases line: the young GCs' phases for the PERF gc window
    /// line (<see cref="WindowPhases"/>). Once per process.</summary>
    public static void Listen()
    {
        lock (s_gate)
        {
            if (s_listener == null)
            {
                s_windowStart = Stopwatch.GetTimestamp();
                s_listener = new Listener(s_aggregator);
            }
        }
    }

    /// <summary>The start of the log: the GC's configuration (GC.GetConfigurationVariables: gen0 budget, concurrent,
    /// server, heap limits...) and whether the trace runs; starts it when asked.</summary>
    public static IEnumerable<string> StartupLines()
    {
        bool on = Start();
        Listen();
        var config = new List<string>();
        IReadOnlyDictionary<string, object> variables = GC.GetConfigurationVariables();
        foreach (KeyValuePair<string, object> pair in variables)
        {
            config.Add(pair.Key + "=" + Convert.ToString(pair.Value, CultureInfo.InvariantCulture));
        }

        config.Sort(StringComparer.Ordinal);
        yield return "GC config: " + string.Join(", ", config);
        yield return Effective(variables, RuntimeFeature.IsDynamicCodeSupported);
        yield return AllocSamples.Start()
            ? $"PERF allocation samples: on ({EnvVars.AllocSamples}): the PERF allocators line names the threads and types that allocate"
            : $"PERF allocation samples: off ({EnvVars.AllocSamples}=1 turns it on)";
        yield return on
            ? $"PERF gc phases: on ({EnvVars.GcTrace}=1): every blocking GC's suspension, marking and promotion in the periodic reports"
            : $"PERF gc phases: off ({EnvVars.GcTrace}=1 turns it on)";
    }

    /// <summary>The effective GC (pure, unit-tested) from <see cref="GC.GetConfigurationVariables"/>: which GC runs
    /// (the runtime's own, or the standalone library GCName/GCPath names: the Android clrgc variant), server or
    /// workstation with its heap count, concurrent, the heap layout (regions: GCRegionRange set by the GC; a segments GC
    /// leaves it 0) and the write barrier's card marking (Native AOT: by the ephemeral range only; with regions that
    /// range is the whole heap after every GC, so every reference store dirties a card).</summary>
    internal static string Effective(IReadOnlyDictionary<string, object> variables, bool jit)
    {
        string name = Text(variables, "GCName");
        string path = Text(variables, "GCPath");
        string gc = path.Length > 0 ? path + " (standalone)" : name.Length > 0 ? name + " (standalone)" : "built-in";
        bool server = Flag(variables, "ServerGC");
        bool regions = Number(variables, "GCRegionRange") > 0;
        string barrier = jit ? "region-aware (JIT)" : regions ? "ephemeral range only (Native AOT): the whole heap with regions" : "ephemeral range only (Native AOT)";
        return string.Format(CultureInfo.InvariantCulture, "GC effective: GC {0}, {1} with {2} heap(s), concurrent {3}, heap {4}, write barrier cards {5}",
            gc, server ? "server" : "workstation", Math.Max(1, Number(variables, "HeapCount")), Flag(variables, "ConcurrentGC") ? "on" : "off",
            regions ? "regions" : "segments", barrier);
    }

    private static string Text(IReadOnlyDictionary<string, object> variables, string key) =>
        variables.TryGetValue(key, out object? value) ? Convert.ToString(value, CultureInfo.InvariantCulture) ?? "" : "";

    private static bool Flag(IReadOnlyDictionary<string, object> variables, string key) =>
        variables.TryGetValue(key, out object? value) && value is bool flag && flag;

    private static long Number(IReadOnlyDictionary<string, object> variables, string key) =>
        variables.TryGetValue(key, out object? value) && value is IConvertible number ? number.ToInt64(CultureInfo.InvariantCulture) : 0;

    /// <summary>For the PERF gc window line: the young GCs' phases since the previous call (always, whether
    /// <see cref="EnvVars.GcTrace"/> is set or not).</summary>
    public static string WindowPhases()
    {
        (int count, long older, long after) = s_aggregator.TakeYoung();
        return YoungPhases(s_listener != null, s_aggregator.Events, count, older, after);
    }

    /// <summary>The PERF gc window part (pure, unit-tested): the young (gen0/gen1) blocking GCs' mean card scan
    /// ("older (cards)") and time after the marking (plan, relocate, compact), or why there are none.</summary>
    internal static string YoungPhases(bool listening, long events, int count, long olderTicks, long afterTicks)
    {
        if (!listening)
        {
            return "; young GC phases: not traced (no GC event listener)";
        }

        if (events == 0)
        {
            return "; young GC phases: no GC event received from the runtime (a Native AOT build without EventSourceSupport raises none)";
        }

        if (count == 0)
        {
            return "; young GC phases: no young GC traced";
        }

        return string.Format(CultureInfo.InvariantCulture, "; young GC phases ({0} traced): cards {1:F1} ms, after marking {2:F1} ms per GC",
            count, Ms(olderTicks) / count, Ms(afterTicks) / count);
    }

    /// <summary>The line since the previous call; null while the trace's line is off (<see cref="Start"/>).</summary>
    public static string? Line()
    {
        if (s_listener == null || !s_fullLine)
        {
            return null;
        }

        long now = Stopwatch.GetTimestamp();
        double seconds = (now - Interlocked.Exchange(ref s_windowStart, now)) / (double)Stopwatch.Frequency;
        string line = s_aggregator.TakeWindow((records, lost) => Format(seconds, records, lost, ThreadLabel, HostThreadPlacement.MaxClockKhz));
        if (s_aggregator.Events == 0)
        {
            return line + "; no GC event received from the runtime (a Native AOT build without EventSourceSupport raises none)";
        }

        GCMemoryInfo young = GC.GetGCMemoryInfo(GCKind.Ephemeral);
        if (young.Index == 0)
        {
            return line;
        }

        ReadOnlySpan<TimeSpan> pauses = young.PauseDurations;
        return line + string.Format(CultureInfo.InvariantCulture, "; runtime's last young GC #{0} gen{1} promoted {2:F0} KB, paused {3:F1} ms",
            young.Index, young.Generation, young.PromotedBytes / 1024.0, pauses.Length > 0 ? pauses[0].TotalMilliseconds : 0);
    }

    /// <summary>The line from <paramref name="records"/> (pure, unit-tested): per generation the pause, suspension and
    /// GC times (p50/p90/max), the mean marking time by root kind and after it, the mean and largest promotion; the
    /// threads that set the GCs off, busiest first, with their cores; when any core is known, the GCs per core with the
    /// core's maximum clock (<paramref name="coreMaxKhz"/>, kHz; 0 = unknown).</summary>
    internal static string Format(double seconds, ReadOnlySpan<Record> records, int lost, Func<int, string> threadName, Func<int, long>? coreMaxKhz = null)
    {
        CultureInfo inv = CultureInfo.InvariantCulture;
        var line = new StringBuilder();
        line.Append(inv, $"PERF gc phases ({seconds:F1} s, {records.Length} GCs traced");
        if (lost > 0)
        {
            line.Append(inv, $", {lost} more not kept");
        }

        line.Append(')');
        if (records.Length == 0)
        {
            return line.ToString();
        }

        line.Append(": ");
        for (int gen = 0; gen <= 2; gen++)
        {
            if (gen > 0)
            {
                line.Append("; ");
            }

            AppendGeneration(line, gen, records);
        }

        var byThread = new Dictionary<int, (int Count, long PauseTicks)>();
        var threadCores = new Dictionary<int, SortedSet<int>>();
        var byCore = new SortedDictionary<int, (int Count, long PauseTicks)>();
        bool anyCore = false;
        foreach (Record r in records)
        {
            (int count, long pause) = byThread.GetValueOrDefault(r.TriggerThreadId);
            byThread[r.TriggerThreadId] = (count + 1, pause + r.PauseTicks);
            // unknown cores (-1) sort after the known ones
            int coreKey = r.TriggerCore >= 0 ? r.TriggerCore : int.MaxValue;
            (int coreCount, long corePause) = byCore.GetValueOrDefault(coreKey);
            byCore[coreKey] = (coreCount + 1, corePause + r.PauseTicks);
            if (r.TriggerCore < 0)
            {
                continue;
            }

            anyCore = true;
            if (!threadCores.TryGetValue(r.TriggerThreadId, out SortedSet<int>? cores))
            {
                cores = new SortedSet<int>();
                threadCores[r.TriggerThreadId] = cores;
            }

            cores.Add(r.TriggerCore);
        }

        line.Append("; triggered by ");
        int shown = 0;
        foreach (KeyValuePair<int, (int Count, long PauseTicks)> t in byThread.OrderByDescending(x => x.Value.Count).ThenBy(x => x.Key).Take(4))
        {
            if (shown++ > 0)
            {
                line.Append(", ");
            }

            line.Append(inv, $"'{threadName(t.Key)}' {t.Value.Count} GCs ({Ms(t.Value.PauseTicks) / t.Value.Count:F1} ms mean pause");
            if (threadCores.TryGetValue(t.Key, out SortedSet<int>? cores))
            {
                line.Append(", cores ").Append(string.Join(',', cores));
            }

            line.Append(')');
        }

        if (!anyCore)
        {
            return line.ToString();
        }

        line.Append("; by core ");
        shown = 0;
        foreach (KeyValuePair<int, (int Count, long PauseTicks)> c in byCore)
        {
            if (shown++ > 0)
            {
                line.Append(", ");
            }

            if (c.Key == int.MaxValue)
            {
                line.Append("unknown");
            }
            else
            {
                long khz = coreMaxKhz?.Invoke(c.Key) ?? 0;
                line.Append(inv, $"{c.Key}");
                if (khz > 0)
                {
                    line.Append(inv, $" (max {khz / 1000} MHz)");
                }
            }

            line.Append(inv, $" {c.Value.Count} GCs ({Ms(c.Value.PauseTicks) / c.Value.Count:F1} ms mean pause)");
        }

        return line.ToString();
    }

    private static void AppendGeneration(StringBuilder line, int gen, ReadOnlySpan<Record> records)
    {
        CultureInfo inv = CultureInfo.InvariantCulture;
        var pause = new List<double>();
        var suspend = new List<double>();
        var gc = new List<double>();
        double stack = 0;
        double finalize = 0;
        double handles = 0;
        double older = 0;
        double afterMarking = 0;
        long promoted = 0;
        long promotedMax = 0;
        foreach (Record r in records)
        {
            if (r.Generation != gen)
            {
                continue;
            }

            pause.Add(Ms(r.PauseTicks));
            suspend.Add(Ms(r.SuspendTicks));
            gc.Add(Ms(r.GcTicks));
            stack += Ms(r.MarkStackTicks);
            finalize += Ms(r.MarkFinalizeTicks);
            handles += Ms(r.MarkHandlesTicks);
            older += Ms(r.MarkOlderTicks);
            // the marking events end the mark phase; what follows is plan, relocate and compact (or sweep)
            afterMarking += Math.Max(0, Ms(r.GcTicks - r.MarkStackTicks - r.MarkFinalizeTicks - r.MarkHandlesTicks - r.MarkOlderTicks));
            promoted += r.PromotedBytes;
            promotedMax = Math.Max(promotedMax, r.PromotedBytes);
        }

        int n = pause.Count;
        line.Append(inv, $"gen{gen} {n}");
        if (n == 0)
        {
            return;
        }

        pause.Sort();
        suspend.Sort();
        gc.Sort();
        line.Append(inv, $": pause p50/p90/max {Percentile(pause, 0.5):F1}/{Percentile(pause, 0.9):F1}/{pause[^1]:F1} ms");
        line.Append(inv, $", suspend {Percentile(suspend, 0.5):F3}/{Percentile(suspend, 0.9):F3}/{suspend[^1]:F3} ms");
        line.Append(inv, $", GC {Percentile(gc, 0.5):F1}/{Percentile(gc, 0.9):F1}/{gc[^1]:F1} ms");
        line.Append(inv, $", mark mean stack {stack / n:F1} finalize {finalize / n:F1} handles {handles / n:F1} older (cards) {older / n:F1} ms");
        line.Append(inv, $", promoted mean {promoted / n / 1024} KB (max {promotedMax / 1024})");
        line.Append(inv, $", after marking (plan, relocate, compact) {afterMarking / n:F1} ms");
    }

    /// <summary>Nearest-rank percentile of sorted values.</summary>
    private static double Percentile(List<double> sorted, double p) =>
        sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Count) - 1, 0, sorted.Count - 1)];

    private static double Ms(long ticks) => ticks / (double)TimeSpan.TicksPerMillisecond;

    /// <summary>A thread's name for the line (the emulator's host thread names, by OS thread id) and, on Linux and
    /// Android, its nice value: a GC set off on a low-priority thread runs with that priority.</summary>
    private static string ThreadLabel(int osThreadId)
    {
        if (osThreadId == 0)
        {
            return "unknown thread";
        }

        string name = NativeThread.Names.TryGetValue(osThreadId, out string? known) ? known : "host#" + osThreadId.ToString(CultureInfo.InvariantCulture);
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsAndroid())
        {
            return name;
        }

        try
        {
            // /proc/self/task/<tid>/stat: "pid (comm) state ..." with nice the 19th field; comm may hold spaces
            string stat = File.ReadAllText("/proc/self/task/" + osThreadId.ToString(CultureInfo.InvariantCulture) + "/stat");
            string[] fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
            return fields.Length > 16 ? name + " (nice " + fields[16] + ")" : name;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // the thread ended since its GC
            return name;
        }
    }

    /// <summary>
    /// The GC event state machine and the window's records. <see cref="OnEvent"/> runs on the runtime's event
    /// dispatch thread, one event at a time; the records are handed over under a lock.
    /// </summary>
    internal sealed class Aggregator(int capacity, Func<int, int>? coreOf = null)
    {
        // event ids of the runtime's GC events (ClrEtwAll.man)
        internal const int GcStart = 1;
        internal const int GcEnd = 2;
        internal const int GcRestartEeEnd = 3;
        internal const int GcHeapStats = 4;
        internal const int GcSuspendEeEnd = 8;
        internal const int GcSuspendEeBegin = 9;
        internal const int GcTriggered = 35;
        internal const int GcMarkWithType = 202;

        private readonly Record[] _records = new Record[capacity];
        private readonly Record[] _window = new Record[capacity];
        private readonly object _gate = new();
        private int _count;
        private int _lost;
        private int _traced;
        private long _events;
        // the young GCs since the last TakeYoung (the PERF gc window line)
        private int _youngCount;
        private long _youngOlderTicks;
        private long _youngAfterTicks;

        // the GC in progress
        private bool _suspending;
        private bool _inGc;
        private bool _background;
        private long _gcNumber;
        private long _suspendBegin;
        private long _suspendEnd;
        private long _gcStart;
        private long _gcEnd;
        private long _lastMark;
        private Record _pending;
        private int _triggerThread;

        public int Traced => Volatile.Read(ref _traced);

        public long Events => Interlocked.Read(ref _events);

        /// <summary>One GC event: id, time stamp (ticks), the thread that raised it and its payload.</summary>
        public void OnEvent(int eventId, long ticks, long osThreadId, IReadOnlyList<object?>? payload)
        {
            Interlocked.Increment(ref _events);
            if (osThreadId == eventId)
            {
                osThreadId = 0; // Native AOT (10.0.9) hands the event id over as the thread id
            }

            switch (eventId)
            {
                case GcTriggered:
                    _triggerThread = (int)osThreadId;
                    break;
                case GcSuspendEeBegin:
                    _suspending = true;
                    _inGc = false;
                    _background = false;
                    _suspendBegin = ticks;
                    _suspendEnd = ticks;
                    _gcStart = 0;
                    _gcEnd = 0;
                    _pending = default;
                    // the suspension starts on the thread that will run the GC: the one that set it off, unless a
                    // GCTriggered named it just before
                    _pending.TriggerThreadId = _triggerThread != 0 ? _triggerThread : (int)osThreadId;
                    // where that thread runs now, right after its GC: the GC ran there (a pinned thread stays on its cluster)
                    _pending.TriggerCore = coreOf != null ? coreOf(_pending.TriggerThreadId) : -1;
                    _triggerThread = 0;
                    break;
                case GcSuspendEeEnd:
                    _suspendEnd = ticks;
                    break;
                case GcStart:
                    if (!_suspending)
                    {
                        break;
                    }

                    _gcNumber = Field(payload, 0);
                    _pending.Generation = (int)Field(payload, 1);
                    // type 1: a background GC, which runs mostly while the game runs; its pauses are not this line's
                    _background = Field(payload, 3) == 1;
                    _gcStart = ticks;
                    _lastMark = ticks;
                    _inGc = true;
                    break;
                case GcMarkWithType:
                    if (_inGc)
                    {
                        long took = ticks - _lastMark;
                        _lastMark = ticks;
                        switch (Field(payload, 2))
                        {
                            case 0:
                                _pending.MarkStackTicks += took;
                                break;
                            case 1:
                            case 7:
                                _pending.MarkFinalizeTicks += took;
                                break;
                            case 2:
                            case 6:
                                _pending.MarkHandlesTicks += took;
                                break;
                            case 3:
                                _pending.MarkOlderTicks += took;
                                break;
                        }
                    }

                    break;
                case GcEnd:
                    if (_inGc && Field(payload, 0) == _gcNumber)
                    {
                        _gcEnd = ticks;
                    }

                    break;
                case GcHeapStats:
                    if (_inGc)
                    {
                        // promoted out of each generation the GC collected (fields 1, 3, 5: gen0, gen1, gen2)
                        long promoted = 0;
                        for (int gen = 0; gen <= Math.Min(2, _pending.Generation); gen++)
                        {
                            promoted += Field(payload, 1 + 2 * gen);
                        }

                        _pending.PromotedBytes = promoted;
                    }

                    break;
                case GcRestartEeEnd:
                    if (_suspending && _inGc && !_background && _gcEnd != 0)
                    {
                        _pending.PauseTicks = ticks - _suspendBegin;
                        _pending.SuspendTicks = _suspendEnd - _suspendBegin;
                        _pending.GcTicks = _gcEnd - _gcStart;
                        Keep(_pending);
                    }

                    _suspending = false;
                    _inGc = false;
                    break;
            }
        }

        private void Keep(Record record)
        {
            lock (_gate)
            {
                if (_count < _records.Length)
                {
                    _records[_count++] = record;
                }
                else
                {
                    _lost++;
                }

                if (record.Generation <= 1)
                {
                    _youngCount++;
                    _youngOlderTicks += record.MarkOlderTicks;
                    _youngAfterTicks += Math.Max(0, record.GcTicks - record.MarkStackTicks - record.MarkFinalizeTicks - record.MarkHandlesTicks - record.MarkOlderTicks);
                }
            }

            Interlocked.Increment(ref _traced);
        }

        /// <summary>The young GCs' count, card scan and time after the marking since the previous call.</summary>
        public (int Count, long OlderTicks, long AfterTicks) TakeYoung()
        {
            lock (_gate)
            {
                (int, long, long) young = (_youngCount, _youngOlderTicks, _youngAfterTicks);
                _youngCount = 0;
                _youngOlderTicks = 0;
                _youngAfterTicks = 0;
                return young;
            }
        }

        /// <summary>The records since the previous call, handed to <paramref name="format"/> (with the count not
        /// kept), and a new window.</summary>
        public string TakeWindow(Func<Record[], int, string> format)
        {
            int count;
            int lost;
            lock (_gate)
            {
                count = _count;
                lost = _lost;
                Array.Copy(_records, _window, count);
                _count = 0;
                _lost = 0;
            }

            return format(_window[..count], lost);
        }

        private static long Field(IReadOnlyList<object?>? payload, int index) =>
            payload != null && index < payload.Count && payload[index] is IConvertible value ? value.ToInt64(CultureInfo.InvariantCulture) : 0;
    }

    /// <summary>The listener on the runtime's GC events.</summary>
    private sealed class Listener : EventListener
    {
        private readonly Aggregator? _aggregator;

        public Listener(Aggregator aggregator)
        {
            _aggregator = aggregator;
            // the base constructor already reported the sources that existed, before this field was set
            foreach (EventSource source in EventSource.GetSources())
            {
                Enable(source);
            }
        }

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (_aggregator != null)
            {
                Enable(eventSource);
            }
        }

        private void Enable(EventSource source)
        {
            if (source.Name == RuntimeSourceName)
            {
                EnableEvents(source, EventLevel.Informational, (EventKeywords)GcKeyword);
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            _aggregator?.OnEvent(eventData.EventId, eventData.TimeStamp.Ticks, eventData.OSThreadId, eventData.Payload);
        }
    }
}
