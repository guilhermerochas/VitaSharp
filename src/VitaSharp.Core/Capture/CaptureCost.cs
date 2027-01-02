namespace VitaSharp.Core.Capture;

/// <summary>
/// What the F8 capture ("Gravar tudo") costs while it runs, part by part (the "PERF capture" line). Not measured yet:
/// the old behaviour, nothing counted and no line.
/// </summary>
public static class CaptureCost
{
    /// <summary>The parts of a capture, in the line's order.</summary>
    public enum Part
    {
        FrameCopy,
        FrameEncode,
        States,
        StatesHeld,
        Input,
        Audio,
        Log,
        DumpRecord,
        DumpWait,
        DumpCompress,
        DumpWrite,
    }

    internal const int PartCount = (int)Part.DumpWrite + 1;

    /// <summary>A capture records or keeps its pre-roll.</summary>
    public static bool Active => false;

    internal static void Started()
    {
    }

    internal static void Stopped()
    {
    }

    /// <summary>The start of a timed section.</summary>
    public static long Begin() => 0;

    /// <summary>The end of a section begun with <see cref="Begin"/>.</summary>
    public static void End(Part part, long begin, long bytes = 0)
    {
    }

    /// <summary>Time, bytes and calls of a part.</summary>
    public static void Add(Part part, long ticks, long bytes, long calls = 1)
    {
    }

    /// <summary>The frame encoder's queue when a picture was handed over.</summary>
    public static void FrameQueue(int depth)
    {
    }

    /// <summary>A picture left out.</summary>
    public static void DroppedPicture()
    {
    }

    /// <summary>The GPU dump's chunks waiting.</summary>
    public static void DumpQueue(int depth)
    {
    }

    /// <summary>The counters at one moment.</summary>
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

    /// <summary>The counters now.</summary>
    public static Snapshot Take(long frames, bool recordingStart = false) => new() { Frames = frames };

    /// <summary>The "PERF capture" line: none yet.</summary>
    public static string? Line(string span, Snapshot from, Snapshot to, bool window, int frameQueueCapacity, int dumpQueueCapacity) => null;
}
