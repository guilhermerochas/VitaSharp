using System.Diagnostics.Tracing;
using System.Globalization;
using System.Text;

namespace VitaSharp.Core.Util;

/// <summary>
/// Who allocates on the threads no <see cref="AllocLedger"/> site covers, by thread and type, from the runtime's own
/// allocation samples (<see cref="EnvVars.AllocSamples"/>; on by default on the phone only): the GC raises
/// GCAllocationTick about every 100 KB a heap hands out, with the bytes since the previous one, whether they were large
/// objects (85 KB and up, the large object heap) and the type of the object that crossed the mark. The sample's OS thread
/// is named by <see cref="NativeThread.Names"/> (the PERF thread lines' names, <c>host#&lt;id&gt;</c> for an unnamed one),
/// so the "not attributed (other threads)" part of the PERF allocators line gets owners: in FIFA 13's match on the phone
/// (26/12/2026) it was 48.5 of 54 KB per frame, with 24 young GCs per 30 s and 430 MB of large objects, and the log
/// could not say which thread or type it was. The listener's own work: one small payload per sample, ~10-20 per second
/// at the phone's rate; Native AOT raises the samples only when built with EventSourceSupport (VitaSharp.Android.csproj).
/// </summary>
public static class AllocSamples
{
    /// <summary>One thread's samples in a window.</summary>
    internal sealed class ThreadSamples
    {
        public long Bytes;
        public long LargeBytes;
        public readonly Dictionary<string, long> Types = new(StringComparer.Ordinal);
    }

    private const string RuntimeSourceName = "Microsoft-Windows-DotNETRuntime";
    private const long GcKeyword = 0x1;
    private const int AllocationTickEventId = 10;

    /// <summary>The types kept per thread in a window: the busiest ones are seen first in a steady stream.</summary>
    private const int MaxTypesPerThread = 32;

    private static readonly object s_gate = new();
    private static Dictionary<string, ThreadSamples> s_window = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, long> s_totals = new(StringComparer.Ordinal);
    private static Listener? s_listener;
    private static long s_samples;

    /// <summary>The names kept in <see cref="BytesSeen"/>: unnamed threads come and go under new ids.</summary>
    private const int MaxTotals = 1024;

    /// <summary>Samples received since the start (tests, the line's "none came" note).</summary>
    public static long Samples => Interlocked.Read(ref s_samples);

    /// <summary>Whether the samples are being taken.</summary>
    public static bool Running => s_listener != null;

    /// <summary>Starts the listener when <see cref="EnvVars.AllocSamples"/> asks for it (or <paramref name="force"/>);
    /// once per process. Whether it runs.</summary>
    public static bool Start(bool force = false)
    {
        if (!force && !PhoneDefaults.On(EnvVars.AllocSamples))
        {
            return s_listener != null;
        }

        lock (s_gate)
        {
            s_listener ??= new Listener();
        }

        return true;
    }

    /// <summary>One sample (the listener; tests feed it directly). The thread is named when the sample comes, while it
    /// still runs: threads of the same name add up (an ended thread's id taken by a new one keeps no stale name).</summary>
    internal static void Add(int osThreadId, long bytes, bool large, string? typeName)
    {
        if (bytes <= 0)
        {
            return;
        }

        string thread = ThreadName(osThreadId);
        Interlocked.Increment(ref s_samples);
        lock (s_gate)
        {
            if (!s_window.TryGetValue(thread, out ThreadSamples? samples))
            {
                samples = new ThreadSamples();
                s_window[thread] = samples;
            }

            samples.Bytes += bytes;
            if (s_totals.TryGetValue(thread, out long seen) || s_totals.Count < MaxTotals)
            {
                s_totals[thread] = seen + bytes;
            }

            if (large)
            {
                samples.LargeBytes += bytes;
            }

            string type = string.IsNullOrEmpty(typeName) ? "?" : typeName;
            if (samples.Types.TryGetValue(type, out long typeBytes) || samples.Types.Count < MaxTypesPerThread)
            {
                samples.Types[type] = typeBytes + bytes;
            }
        }
    }

    /// <summary>The bytes sampled on the threads named <paramref name="thread"/> since the start (tests).</summary>
    internal static long BytesSeen(string thread)
    {
        lock (s_gate)
        {
            return s_totals.GetValueOrDefault(thread);
        }
    }

    /// <summary>The window since the previous call, emptied.</summary>
    internal static Dictionary<string, ThreadSamples> TakeWindow()
    {
        lock (s_gate)
        {
            Dictionary<string, ThreadSamples> window = s_window;
            s_window = new Dictionary<string, ThreadSamples>(StringComparer.Ordinal);
            return window;
        }
    }

    /// <summary>The name of an OS thread as the PERF thread lines write it.</summary>
    internal static string ThreadName(int osThreadId) =>
        NativeThread.Names.TryGetValue(osThreadId, out string? name) ? name : "host#" + osThreadId.ToString(CultureInfo.InvariantCulture);

    /// <summary>The part of the PERF allocators line since the previous call: empty while the samples are off.</summary>
    internal static string Detail(long frames)
    {
        if (s_listener == null)
        {
            return "";
        }

        Dictionary<string, ThreadSamples> window = TakeWindow();
        if (Samples == 0)
        {
            return $"; by thread: no GC allocation sample from the runtime ({EnvVars.AllocSamples}; a Native AOT build without EventSourceSupport raises none)";
        }

        return Format(frames, window);
    }

    /// <summary>The busiest threads (pure, unit-tested): KB per frame, the large objects' share and the type with the
    /// most bytes.</summary>
    internal static string Format(long frames, IReadOnlyDictionary<string, ThreadSamples> window, int top = 6)
    {
        if (frames <= 0 || window.Count == 0)
        {
            return "";
        }

        long total = 0;
        long totalLarge = 0;
        foreach (KeyValuePair<string, ThreadSamples> entry in window)
        {
            total += entry.Value.Bytes;
            totalLarge += entry.Value.LargeBytes;
        }

        var ordered = new List<KeyValuePair<string, ThreadSamples>>(window);
        ordered.Sort(static (a, b) => b.Value.Bytes != a.Value.Bytes ? b.Value.Bytes.CompareTo(a.Value.Bytes) : string.CompareOrdinal(a.Key, b.Key));
        CultureInfo inv = CultureInfo.InvariantCulture;
        var line = new StringBuilder();
        line.Append(inv, $"; by thread (GC allocation samples, ~100 KB each; {Percent(totalLarge, total)}% large objects):");
        for (int i = 0; i < ordered.Count && i < top; i++)
        {
            ThreadSamples samples = ordered[i].Value;
            line.Append(i == 0 ? " " : ", ");
            line.Append(inv, $"{ordered[i].Key} {samples.Bytes / 1024.0 / frames:F1}");
            line.Append(inv, $" ({Percent(samples.LargeBytes, samples.Bytes)}% large, mostly {BusiestType(samples.Types)})");
        }

        return line.ToString();
    }

    private static long Percent(long part, long whole) => whole > 0 ? (part * 100 + whole / 2) / whole : 0;

    private static string BusiestType(Dictionary<string, long> types)
    {
        string busiest = "?";
        long most = -1;
        foreach (KeyValuePair<string, long> type in types)
        {
            if (type.Value > most || (type.Value == most && string.CompareOrdinal(type.Key, busiest) < 0))
            {
                busiest = type.Key;
                most = type.Value;
            }
        }

        return busiest;
    }

    /// <summary>The listener on the runtime's allocation samples (keyword GC, level Verbose).</summary>
    private sealed class Listener : EventListener
    {
        private readonly bool _ready;

        public Listener()
        {
            _ready = true;
            // the base constructor already reported the sources that existed, before this field was set
            foreach (EventSource source in EventSource.GetSources())
            {
                Enable(source);
            }
        }

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (_ready)
            {
                Enable(eventSource);
            }
        }

        private void Enable(EventSource source)
        {
            if (source.Name == RuntimeSourceName)
            {
                EnableEvents(source, EventLevel.Verbose, (EventKeywords)GcKeyword);
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            if (eventData.EventId != AllocationTickEventId)
            {
                return;
            }

            IReadOnlyList<object?>? payload = eventData.Payload;
            IReadOnlyList<string>? names = eventData.PayloadNames;
            if (payload == null || names == null)
            {
                return;
            }

            long bytes = 0;
            long kind = 0;
            string? type = null;
            for (int i = 0; i < names.Count && i < payload.Count; i++)
            {
                switch (names[i])
                {
                    case "AllocationAmount64":
                        bytes = Number(payload[i]);
                        break;
                    case "AllocationAmount":
                        bytes = bytes == 0 ? Number(payload[i]) : bytes;
                        break;
                    case "AllocationKind":
                        kind = Number(payload[i]);
                        break;
                    case "TypeName":
                        type = payload[i] as string;
                        break;
                }
            }

            // AllocationKind: 0 small object heap, 1 large object heap, 2 pinned object heap
            Add((int)eventData.OSThreadId, bytes, kind == 1, type);
        }

        private static long Number(object? value) => value is IConvertible number ? number.ToInt64(CultureInfo.InvariantCulture) : 0;
    }
}
