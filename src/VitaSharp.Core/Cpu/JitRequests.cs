using System.Diagnostics;
using System.Globalization;
using System.Numerics;

namespace VitaSharp.Core.Cpu;

/// <summary>
/// The blocks the game asked the JIT workers for (<see cref="Jit.Request"/>): how long each waited from the request to its
/// code (what the game interprets meanwhile), and the ones that got none. The "PERF jit requests" line of the log and of
/// the F8 report. Always on: two clock reads and a few interlocked operations per request (under 0.3 us, next to the
/// ~285 us a block takes to translate on a phone), nothing on the managed heap.
/// </summary>
public sealed class JitRequests
{
    /// <summary>Delays are counted in classes of a quarter of a power of two of microseconds (at most 25% wide).</summary>
    private const int Classes = 160;

    private readonly long[] _ready = new long[Classes];
    private readonly long[] _readyAtReport = new long[Classes];
    private readonly long[] _window = new long[Classes];
    private long _asked;
    private long _refused;
    private long _askedAtReport;
    private long _refusedAtReport;
    private long _worstInWindow;
    private long _worst;

    /// <summary>The requests of the process.</summary>
    public static JitRequests Shared { get; } = new();

    /// <summary>Requests so far.</summary>
    public long Asked => Interlocked.Read(ref _asked);

    /// <summary>Requests that ended without code so far: no backend takes the block, or no room even without guesses.</summary>
    public long Refused => Interlocked.Read(ref _refused);

    /// <summary>A block was asked for.</summary>
    internal void Ask()
    {
        Interlocked.Increment(ref _asked);
    }

    /// <summary>A request ended after <paramref name="ticks"/> host ticks; <paramref name="ready"/>: the block has code.</summary>
    internal void End(long ticks, bool ready)
    {
        if (!ready)
        {
            Interlocked.Increment(ref _refused);
            return;
        }

        long microseconds = Math.Max(0, (long)(ticks * 1e6 / Stopwatch.Frequency));
        Interlocked.Increment(ref _ready[ClassOf(microseconds)]);
        Raise(ref _worstInWindow, microseconds);
        Raise(ref _worst, microseconds);
    }

    private static void Raise(ref long worst, long value)
    {
        long seen = Volatile.Read(ref worst);
        while (value > seen)
        {
            long before = Interlocked.CompareExchange(ref worst, value, seen);
            if (before == seen)
            {
                return;
            }

            seen = before;
        }
    }

    /// <summary>The class of a delay: 0 to 3 us one each, then four per power of two.</summary>
    internal static int ClassOf(long microseconds)
    {
        if (microseconds < 4)
        {
            return (int)microseconds;
        }

        int power = BitOperations.Log2((ulong)microseconds);
        int index = 4 * (power - 1) + (int)((microseconds >> (power - 2)) & 3);
        return Math.Min(index, Classes - 1);
    }

    /// <summary>The longest delay of a class, in microseconds.</summary>
    internal static long LongestOf(int index)
    {
        if (index < 4)
        {
            return index;
        }

        int power = index / 4 + 1;
        return ((4L + index % 4 + 1) << (power - 2)) - 1;
    }

    /// <summary>The delay that <paramref name="percent"/>% of the counted requests did not pass (the end of its class).</summary>
    internal static long Percentile(ReadOnlySpan<long> counts, int percent)
    {
        long total = 0;
        foreach (long count in counts)
        {
            total += count;
        }

        long rank = (total * percent + 99) / 100;
        long seen = 0;
        for (int i = 0; i < counts.Length; i++)
        {
            seen += counts[i];
            if (seen >= rank && seen > 0)
            {
                return LongestOf(i);
            }
        }

        return 0;
    }

    private static string Milliseconds(long microseconds) => (microseconds / 1000.0).ToString("F2", CultureInfo.InvariantCulture);

    /// <summary>The report line: the requests since the previous call and over the run; <paramref name="waiting"/>: the
    /// ones in the queue now.</summary>
    public string Line(int waiting)
    {
        lock (_window)
        {
            long asked = Asked;
            long refused = Refused;
            long ready = 0;
            long readyInAll = 0;
            for (int i = 0; i < Classes; i++)
            {
                long now = Interlocked.Read(ref _ready[i]);
                _window[i] = now - _readyAtReport[i];
                _readyAtReport[i] = now;
                ready += _window[i];
                readyInAll += now;
            }

            long worst = Interlocked.Exchange(ref _worstInWindow, 0);
            long worstInAll = Interlocked.Read(ref _worst);
            string line = $"PERF jit requests: since the last report {asked - _askedAtReport} blocks asked for by the game, {ready} got code, "
                + $"delay p50 {Milliseconds(Math.Min(Percentile(_window, 50), worst))} ms, p95 {Milliseconds(Math.Min(Percentile(_window, 95), worst))} ms, "
                + $"worst {Milliseconds(worst)} ms, {refused - _refusedAtReport} refused; {waiting} waiting now; "
                + $"over the run {asked} asked, {readyInAll} got code, p50 {Milliseconds(Math.Min(Percentile(_readyAtReport, 50), worstInAll))} ms, "
                + $"p95 {Milliseconds(Math.Min(Percentile(_readyAtReport, 95), worstInAll))} ms, worst {Milliseconds(worstInAll)} ms, {refused} refused";
            _askedAtReport = asked;
            _refusedAtReport = refused;
            return line;
        }
    }
}
