using System.Globalization;
using System.Text;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Input;

/// <summary>
/// The time from a finger or button to the picture, in parts, for the periodic log and the F8 capture: host event to
/// the app, age of the newest event when the game first reads it, the game's read to the present request, and the
/// request to the screen where the device reports it. Times are microseconds of the host's monotonic clock
/// (<see cref="NowUs"/>; on Android also the clock of the input events and of the display's reports). Only counters of
/// fixed size: nothing is allocated per event, read or frame.
/// </summary>
public static class InputLatency
{
    /// <summary>Where a host event came from.</summary>
    public enum Source
    {
        Touch, Controller,
    }

    /// <summary>Milliseconds counted one by one; longer times are in the last bucket.</summary>
    internal const int LongestMs = 250;

    /// <summary>Times in buckets of a millisecond, and what they were when the last window closed.</summary>
    private sealed class Times(string name)
    {
        private readonly long[] _counts = new long[LongestMs + 1];
        private readonly long[] _closed = new long[LongestMs + 1];

        public void Add(long us) => Interlocked.Increment(ref _counts[Math.Clamp(us / 1000, 0, LongestMs)]);

        public void Append(StringBuilder text, bool closeWindow)
        {
            Span<long> window = stackalloc long[LongestMs + 1];
            long total = 0;
            for (int ms = 0; ms <= LongestMs; ms++)
            {
                long count = Interlocked.Read(ref _counts[ms]);
                window[ms] = count - _closed[ms];
                total += window[ms];
                if (closeWindow)
                {
                    _closed[ms] = count;
                }
            }

            text.Append(CultureInfo.InvariantCulture, $"; {name} ");
            if (total == 0)
            {
                text.Append("none");
                return;
            }

            text.Append(CultureInfo.InvariantCulture, $"{Percentile(window, total, 50)}/{Percentile(window, total, 95)} ms ({total})");
        }

        public void Clear()
        {
            Array.Clear(_counts);
            Array.Clear(_closed);
        }

        private static int Percentile(ReadOnlySpan<long> counts, long total, int percent)
        {
            long wanted = (total * percent + 99) / 100;
            long seen = 0;
            for (int ms = 0; ms < counts.Length; ms++)
            {
                seen += counts[ms];
                if (seen >= wanted)
                {
                    return ms;
                }
            }

            return LongestMs;
        }
    }

    /// <summary>One way a process reads the controller: the function and the samples it asks for.</summary>
    private sealed class ControllerReads(int pid, string title, string function, uint samples)
    {
        private long _count, _closed;

        public bool Is(int otherPid, string otherFunction, uint otherSamples) =>
            pid == otherPid && samples == otherSamples && function == otherFunction;

        public void Add() => Interlocked.Increment(ref _count);

        public void Append(StringBuilder text, bool closeWindow)
        {
            long count = Interlocked.Read(ref _count);
            text.Append(CultureInfo.InvariantCulture, $" {title} (pid 0x{pid:X}) {function} n={samples} x{count - _closed} (total {count}),");
            if (closeWindow)
            {
                _closed = count;
            }
        }
    }

    /// <summary>A count since the start, and what it was when the last window closed.</summary>
    private sealed class WindowCount
    {
        private long _count, _closed;

        public void Add() => Interlocked.Increment(ref _count);

        public long Take(bool closeWindow)
        {
            long count = Interlocked.Read(ref _count);
            long window = count - _closed;
            if (closeWindow)
            {
                _closed = count;
            }

            return window;
        }

        public void Clear()
        {
            _count = 0;
            _closed = 0;
        }
    }

    /// <summary>Ways of reading the controller kept apart; the reads of any further one are not listed.</summary>
    internal const int MostControllerReads = 64;

    private static readonly ControllerReads?[] s_controllerReads = new ControllerReads?[MostControllerReads];
    private static readonly Times s_touchDelivery = new("touch event->app");
    private static readonly Times s_controllerDelivery = new("controller event->app");
    private static readonly Times s_ageAtRead = new("newest event's age at the game's read");
    private static readonly Times s_readToPresent = new("read->present");
    private static readonly Times s_presentToScreen = new("present->screen");
    private static readonly Times s_readToScreen = new("read->screen");
    private static readonly Times s_late = new("shown later than it could be");
    private static readonly Times[] s_all = [s_touchDelivery, s_controllerDelivery, s_ageAtRead, s_readToPresent, s_presentToScreen, s_readToScreen, s_late];
    /// <summary>The window's host input: fingers put down, touch events (each batched point of a move) and controller
    /// events. A window without any has no sample of the touch or button side of the times.</summary>
    private static readonly WindowCount s_touches = new(), s_touchEvents = new(), s_controllerEvents = new();
    private static readonly object s_lineLock = new();
    private static long s_newestEventUs, s_lastReadUs, s_refreshUs;
    private static int s_unread;
    private static volatile string s_input = "batched", s_images = "no window", s_display = "not asked";

    /// <summary>Now, microseconds of the host's monotonic clock.</summary>
    public static long NowUs => TouchSampler.StopwatchMicroseconds();

    /// <summary>When the game last read the controller or a touch panel; 0: not yet.</summary>
    public static long LastReadUs => Volatile.Read(ref s_lastReadUs);

    /// <summary>How the app gets its input events: what is in effect, next to the key in the line.</summary>
    public static string InputInEffect
    {
        get => s_input;
        set => s_input = value;
    }

    /// <summary>The window's present mode and images in effect.</summary>
    public static string ImagesInEffect
    {
        get => s_images;
        set => s_images = value;
    }

    /// <summary>The refresh rate asked of the display.</summary>
    public static string DisplayInEffect
    {
        get => s_display;
        set => s_display = value;
    }

    /// <summary>The app has put an event that happened at <paramref name="eventUs"/> into the controller's or the
    /// panel's state. The batched points of a move count one by one, each with its own time.</summary>
    public static void HostEvent(Source source, long eventUs, long nowUs)
    {
        (source == Source.Touch ? s_touchDelivery : s_controllerDelivery).Add(nowUs - eventUs);
        (source == Source.Touch ? s_touchEvents : s_controllerEvents).Add();
        Volatile.Write(ref s_newestEventUs, eventUs);
        Volatile.Write(ref s_unread, 1);
    }

    /// <summary>A finger went down on the screen (a touch begins; its moves are events of <see cref="HostEvent"/>).</summary>
    public static void TouchDown() => s_touches.Add();

    /// <summary>The game in front read the controller or a touch panel.</summary>
    public static void GuestRead(long nowUs)
    {
        Volatile.Write(ref s_lastReadUs, nowUs);
        if (Volatile.Read(ref s_unread) != 0 && Interlocked.Exchange(ref s_unread, 0) != 0)
        {
            s_ageAtRead.Add(nowUs - Volatile.Read(ref s_newestEventUs));
        }
    }

    /// <summary>The process <paramref name="pid"/> called <paramref name="function"/> for <paramref name="samples"/>
    /// samples of the controller. Only the first call of each kind allocates.</summary>
    public static void ControllerRead(int pid, string title, string function, uint samples)
    {
        if (FindControllerReads(pid, function, samples) is { } known)
        {
            known.Add();
            return;
        }

        lock (s_lineLock)
        {
            ControllerReads? reads = FindControllerReads(pid, function, samples);
            int free = Array.IndexOf(s_controllerReads, null);
            if (reads == null && free >= 0)
            {
                reads = new ControllerReads(pid, title.Length > 0 ? title : "process", function, samples);
                Volatile.Write(ref s_controllerReads[free], reads);
            }

            reads?.Add();
        }
    }

    private static ControllerReads? FindControllerReads(int pid, string function, uint samples)
    {
        for (int i = 0; i < MostControllerReads; i++)
        {
            ControllerReads? reads = Volatile.Read(ref s_controllerReads[i]);
            if (reads == null)
            {
                return null;
            }

            if (reads.Is(pid, function, samples))
            {
                return reads;
            }
        }

        return null;
    }

    /// <summary>A frame goes to the window; <paramref name="readUs"/> is the last read before the game queued it (0:
    /// none). A game that reads for the next frame before it queues this one makes the time look shorter, never longer.</summary>
    public static void Presented(long readUs, long nowUs)
    {
        if (readUs > 0)
        {
            s_readToPresent.Add(nowUs - readUs);
        }
    }

    /// <summary>The display reported when a frame was shown, and the earliest it could have been: the difference is
    /// the time it waited behind another image.</summary>
    public static void Shown(long readUs, long presentUs, long shownUs, long earliestUs)
    {
        s_presentToScreen.Add(shownUs - presentUs);
        s_late.Add(shownUs - earliestUs);
        if (readUs > 0)
        {
            s_readToScreen.Add(shownUs - readUs);
        }
    }

    /// <summary>The display's refresh period, as it reports it.</summary>
    public static void Refresh(long periodUs) => Volatile.Write(ref s_refreshUs, periodUs);

    /// <summary>The line: median/95th percentile and how many, since the last window closed. The periodic log closes
    /// it; the F8 capture only reads it.</summary>
    public static string Line(bool closeWindow)
    {
        string? asked = Environment.GetEnvironmentVariable(EnvVars.LowLatency)?.Trim();
        var text = new StringBuilder("input latency, median/p95: ");
        text.Append(CultureInfo.InvariantCulture, $"{EnvVars.LowLatency} {(string.IsNullOrEmpty(asked) ? "off" : asked)} (input {s_input}, images {s_images}, display {s_display}");
        long refresh = Volatile.Read(ref s_refreshUs);
        if (refresh > 0)
        {
            text.Append(CultureInfo.InvariantCulture, $", refresh {refresh / 1000.0:F1} ms");
        }

        text.Append(')');
        lock (s_lineLock)
        {
            // how many samples the window had: without touches or events the event-side times have none
            text.Append(CultureInfo.InvariantCulture, $"; host input in the window: {s_touches.Take(closeWindow)} touches (fingers put down), {s_touchEvents.Take(closeWindow)} touch events, {s_controllerEvents.Take(closeWindow)} controller events");
            foreach (Times times in s_all)
            {
                times.Append(text, closeWindow);
            }

            text.Append("; controller reads");
            if (s_controllerReads[0] == null)
            {
                text.Append(" none");
            }

            foreach (ControllerReads? reads in s_controllerReads)
            {
                reads?.Append(text, closeWindow);
            }
        }

        return text.ToString().TrimEnd(',');
    }

    /// <summary>Back to zero (tests).</summary>
    internal static void Reset()
    {
        lock (s_lineLock)
        {
            foreach (Times times in s_all)
            {
                times.Clear();
            }

            Array.Clear(s_controllerReads);
            s_touches.Clear();
            s_touchEvents.Clear();
            s_controllerEvents.Clear();
        }

        s_newestEventUs = 0;
        s_lastReadUs = 0;
        s_refreshUs = 0;
        s_unread = 0;
    }
}
