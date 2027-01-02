using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace VitaSharp.Core.Capture;

/// <summary>
/// What the F8 capture ("Gravar tudo") costs while it runs, part by part: host milliseconds per frame, the thread each
/// part runs on, bytes per second, and the queues of the frame encoder and of the GPU dump's compressors. The
/// "PERF capture" line of the log (one per window while a capture records or keeps its pre-roll) and of session.txt
/// (the whole recording). Only measures: fixed-size counters, nothing allocated per frame or per call, and the timers
/// read the clock only while a capture runs (<see cref="Active"/>), so nothing is counted without one.
/// </summary>
public static class CaptureCost
{
    /// <summary>The parts of a capture, in the line's order.</summary>
    public enum Part
    {
        /// <summary>The presented picture copied into the encoder's queue (the thread that hands the tap its picture).</summary>
        FrameCopy,

        /// <summary>The picture encoded (QOI key picture or delta) and written to frames.vsfr.</summary>
        FrameEncode,

        /// <summary>The pre-roll's save states: taken, serialized and kept.</summary>
        States,

        /// <summary>The game's threads stopped for those save states.</summary>
        StatesHeld,

        /// <summary>Input events recorded and appended to input.tsv.</summary>
        Input,

        /// <summary>The audio ports and NGS voices written as WAVs.</summary>
        Audio,

        /// <summary>Every log line written while the capture runs (the capture turns the detailed log on).</summary>
        Log,

        /// <summary>The GPU dump's recorder on the GPU worker (commands, guest memory compared and copied).</summary>
        DumpRecord,

        /// <summary>The GPU worker waiting to hand a GPU dump chunk over (the queue to the writer was full).</summary>
        DumpWait,

        /// <summary>The GPU dump's chunks compressed.</summary>
        DumpCompress,

        /// <summary>The GPU dump writer: chunks written to the file, and compressed there when the compressors were behind.</summary>
        DumpWrite,
    }

    internal const int PartCount = (int)Part.DumpWrite + 1;

    private static readonly string[] s_names =
    [
        "frames copy", "frames encode+write", "pre-roll states", "game held for the states", "input", "audio WAVs", "log",
        "GPU dump record", "GPU dump worker waiting (chunk queue full)", "GPU dump compress", "GPU dump write",
    ];

    /// <summary>Parts spread over several threads: a fixed description (the others name the thread that ran them last).</summary>
    private static readonly string?[] s_fixedThreads =
    [
        null, null, null, "game threads (stopped)", "input threads and capture encoder", "audio threads", "every thread that logs",
        null, null, "thread pool", null,
    ];

    private static readonly long[] s_ticks = new long[PartCount];
    private static readonly long[] s_bytes = new long[PartCount];
    private static readonly long[] s_calls = new long[PartCount];
    private static readonly string?[] s_threads = new string?[PartCount];
    private static int s_active;
    private static long s_droppedPictures;
    private static int s_frameQueueWindowMax, s_frameQueueRecordingMax, s_dumpQueueWindowMax, s_dumpQueueRecordingMax;

    /// <summary>A capture records or keeps its pre-roll: the timers read the clock.</summary>
    public static bool Active => Volatile.Read(ref s_active) > 0;

    /// <summary>A capture began running (armed or recording).</summary>
    internal static void Started() => Interlocked.Increment(ref s_active);

    /// <summary>A capture stopped running.</summary>
    internal static void Stopped()
    {
        if (Interlocked.Decrement(ref s_active) < 0)
        {
            Interlocked.Exchange(ref s_active, 0);
        }
    }

    /// <summary>The start of a timed section: 0 while no capture runs (<see cref="End"/> then counts nothing).</summary>
    public static long Begin() => Active ? Stopwatch.GetTimestamp() : 0;

    /// <summary>The end of a section begun with <see cref="Begin"/>.</summary>
    public static void End(Part part, long begin, long bytes = 0)
    {
        if (begin != 0)
        {
            Add(part, Stopwatch.GetTimestamp() - begin, bytes);
        }
    }

    /// <summary><paramref name="ticks"/> (Stopwatch), <paramref name="bytes"/> and <paramref name="calls"/> (events,
    /// pictures, lines...) of <paramref name="part"/>, on the calling thread.</summary>
    public static void Add(Part part, long ticks, long bytes, long calls = 1)
    {
        int i = (int)part;
        Interlocked.Add(ref s_ticks[i], ticks);
        Interlocked.Add(ref s_bytes[i], bytes);
        Interlocked.Add(ref s_calls[i], calls);
        if (s_fixedThreads[i] == null)
        {
            s_threads[i] = Thread.CurrentThread.Name ?? "an unnamed thread";
        }
    }

    /// <summary>The frame encoder's queue when a picture was handed over.</summary>
    public static void FrameQueue(int depth)
    {
        Max(ref s_frameQueueWindowMax, depth);
        Max(ref s_frameQueueRecordingMax, depth);
    }

    /// <summary>A picture left out: the frame encoder was behind (its timing is kept).</summary>
    public static void DroppedPicture() => Interlocked.Increment(ref s_droppedPictures);

    /// <summary>The GPU dump's chunks waiting for the compressors and the writer after one was handed over.</summary>
    public static void DumpQueue(int depth)
    {
        Max(ref s_dumpQueueWindowMax, depth);
        Max(ref s_dumpQueueRecordingMax, depth);
    }

    private static void Max(ref int field, int value)
    {
        int seen = Volatile.Read(ref field);
        while (value > seen)
        {
            int was = Interlocked.CompareExchange(ref field, value, seen);
            if (was == seen)
            {
                return;
            }

            seen = was;
        }
    }

    /// <summary>The counters at one moment (a window's or a recording's start).</summary>
    public sealed class Snapshot
    {
        internal long[] Ticks { get; } = new long[PartCount];

        internal long[] Bytes { get; } = new long[PartCount];

        internal long[] Calls { get; } = new long[PartCount];

        internal long Dropped { get; set; }

        /// <summary>When it was taken (Stopwatch).</summary>
        internal long Timestamp { get; set; }

        internal long Frames { get; set; }
    }

    /// <summary>The counters now, with <paramref name="frames"/> presented so far. <paramref name="recordingStart"/>:
    /// the queues' recording maximum starts again (the window maximum starts again at every window line).</summary>
    public static Snapshot Take(long frames, bool recordingStart = false)
    {
        var snapshot = new Snapshot { Timestamp = Stopwatch.GetTimestamp(), Frames = frames, Dropped = Interlocked.Read(ref s_droppedPictures) };
        for (int i = 0; i < PartCount; i++)
        {
            snapshot.Ticks[i] = Interlocked.Read(ref s_ticks[i]);
            snapshot.Bytes[i] = Interlocked.Read(ref s_bytes[i]);
            snapshot.Calls[i] = Interlocked.Read(ref s_calls[i]);
        }

        if (recordingStart)
        {
            Interlocked.Exchange(ref s_frameQueueRecordingMax, 0);
            Interlocked.Exchange(ref s_dumpQueueRecordingMax, 0);
        }

        return snapshot;
    }

    /// <summary>
    /// The "PERF capture" line from <paramref name="from"/> to <paramref name="to"/>: the total host milliseconds per
    /// frame (the sum of the parts), then each part that ran with its ms per frame, thread and bytes (or events) per
    /// second, then the queues. Null when no part ran in between (no capture: no cost). <paramref name="window"/>: the
    /// queues' window maximum (and it starts again), else the recording's.
    /// </summary>
    public static string? Line(string span, Snapshot from, Snapshot to, bool window, int frameQueueCapacity, int dumpQueueCapacity)
    {
        double seconds = Math.Max(1e-6, (to.Timestamp - from.Timestamp) / (double)Stopwatch.Frequency);
        long frames = to.Frames - from.Frames;
        double perFrame = 1000.0 / Stopwatch.Frequency / Math.Max(1, frames);
        long allTicks = 0;
        bool ran = false;
        for (int i = 0; i < PartCount; i++)
        {
            allTicks += to.Ticks[i] - from.Ticks[i];
            ran |= to.Calls[i] != from.Calls[i] || to.Ticks[i] != from.Ticks[i];
        }

        int frameQueueMax = window ? Interlocked.Exchange(ref s_frameQueueWindowMax, 0) : Volatile.Read(ref s_frameQueueRecordingMax);
        int dumpQueueMax = window ? Interlocked.Exchange(ref s_dumpQueueWindowMax, 0) : Volatile.Read(ref s_dumpQueueRecordingMax);
        if (!ran)
        {
            return null;
        }

        var text = new StringBuilder("PERF capture (");
        text.Append(CultureInfo.InvariantCulture, $"{span}, {seconds:F1} s, {frames} frames): {allTicks * perFrame:F2} host ms/frame in all (the parts below summed)");
        string separator = " = ";
        for (int i = 0; i < PartCount; i++)
        {
            long calls = to.Calls[i] - from.Calls[i];
            long ticks = to.Ticks[i] - from.Ticks[i];
            if (calls == 0 && ticks == 0)
            {
                continue;
            }

            long bytes = to.Bytes[i] - from.Bytes[i];
            string thread = s_fixedThreads[i] ?? s_threads[i] ?? "?";
            text.Append(separator);
            separator = ", ";
            text.Append(CultureInfo.InvariantCulture, $"{s_names[i]} {ticks * perFrame:F2} on {thread} (");
            if (bytes > 0)
            {
                text.Append(CultureInfo.InvariantCulture, $"{bytes / seconds / 1024:F0} KB/s)");
            }
            else
            {
                text.Append(CultureInfo.InvariantCulture, $"{calls / seconds:F1}/s)");
            }
        }

        text.Append(CultureInfo.InvariantCulture, $"; frame encoder queue max {frameQueueMax} of {frameQueueCapacity}, {to.Dropped - from.Dropped} pictures dropped");
        text.Append(CultureInfo.InvariantCulture, $"; GPU dump chunks waiting max {dumpQueueMax} of {dumpQueueCapacity}");
        return text.ToString();
    }

    /// <summary>Back to zero (tests).</summary>
    internal static void Reset()
    {
        Array.Clear(s_ticks);
        Array.Clear(s_bytes);
        Array.Clear(s_calls);
        Array.Clear(s_threads);
        s_droppedPictures = 0;
        s_frameQueueWindowMax = s_frameQueueRecordingMax = s_dumpQueueWindowMax = s_dumpQueueRecordingMax = 0;
    }
}
