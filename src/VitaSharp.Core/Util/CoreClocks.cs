using System.Globalization;
using System.Text;

namespace VitaSharp.Core.Util;

/// <summary>
/// "PERF clocks" (log and F8 report, Linux and Android): the highest clock each group of cores reaches, taken from the
/// current clocks <see cref="ClusterSampler"/> reads anyway. A warm phone lowers the clocks in steps, and some systems do
/// not let a program read the limit itself (<see cref="HostClockCaps"/>): what the cores reach is then the only sign.
/// <para>
/// A low clock alone is no limit: in a menu the clocks fall because there is little to do. A reading below the known
/// ceiling only counts when one thread kept a core of the group busy (<see cref="BusyShare"/> of the time), and the
/// ceiling only comes down when, for <see cref="SettleSeconds"/>, none of those readings was higher and at least half of
/// them were at the same clock. A reading above the ceiling raises it at once. Without any reading it is unknown.
/// </para>
/// </summary>
internal sealed class CoreClocks
{
    /// <summary>A sample counts for a group when one thread ran on it for this share of the time.</summary>
    internal const double BusyShare = 0.6;

    /// <summary>How long the busy readings have to stay below the ceiling before it comes down.</summary>
    internal const double SettleSeconds = 9;

    /// <summary>Readings older than this say nothing about now.</summary>
    private const double KeptSeconds = 15;

    /// <summary>Two readings this close are the same clock.</summary>
    private const double SameClock = 0.02;

    private readonly record struct Reading(double Seconds, DateTime At, long Khz);

    /// <summary>The readings of a report's window.</summary>
    private struct WindowReadings
    {
        public long HighestKhz;
        public double SumKhz;
        public int Count;
    }

    /// <summary>The cores with one maximum clock, as in "PERF clusters".</summary>
    private sealed class Group
    {
        public readonly SortedSet<int> Cores = [];
        public readonly List<Reading> Lower = [];
        public readonly WindowReadings[] Windows = new WindowReadings[2];
        public long SampleKhz;
        public long LongestRunNs;
        public long CeilingKhz;
        public long HighestCeilingKhz;
        public long PreviousKhz;
        public DateTime ChangedAt;
        public int Changes;
    }

    private readonly Lock _lock = new();
    private readonly SortedDictionary<long, Group> _groups = new(Comparer<long>.Create(static (a, b) => b.CompareTo(a)));
    private double _lastSeconds = double.NaN;
    private double _headroom = double.NaN;
    private DateTime _headroomAt;

    /// <summary>A new game: what the cores reached before says nothing about it.</summary>
    public void Reset()
    {
        lock (_lock)
        {
            _groups.Clear();
            _headroom = double.NaN;
        }
    }

    /// <summary>The thermal headroom the host read last (1 = severe throttling), not a number when it gave none.</summary>
    public void SetHeadroom(double headroom, DateTime at)
    {
        lock (_lock)
        {
            _headroom = headroom;
            _headroomAt = at;
        }
    }

    /// <summary>In this sample a thread ran <paramref name="runNs"/> on <paramref name="core"/>, whose clock is
    /// <paramref name="khz"/> now and <paramref name="maxKhz"/> at most (0: the system does not tell).</summary>
    public void Add(int core, long maxKhz, long runNs, long khz)
    {
        if (maxKhz <= 0 || khz <= 0)
        {
            return;
        }

        lock (_lock)
        {
            if (!_groups.TryGetValue(maxKhz, out Group? group))
            {
                group = new Group();
                _groups[maxKhz] = group;
            }

            group.Cores.Add(core);
            group.SampleKhz = Math.Max(group.SampleKhz, khz);
            group.LongestRunNs = Math.Max(group.LongestRunNs, runNs);
        }
    }

    /// <summary>Every thread of the sample was added. <paramref name="seconds"/> only goes forward; <paramref name="at"/>
    /// is the time for the log.</summary>
    public void EndSample(double seconds, DateTime at)
    {
        lock (_lock)
        {
            double elapsed = seconds - _lastSeconds;
            _lastSeconds = seconds;
            foreach (Group group in _groups.Values)
            {
                if (group.SampleKhz > 0)
                {
                    for (int window = 0; window < group.Windows.Length; window++)
                    {
                        ref WindowReadings readings = ref group.Windows[window];
                        readings.HighestKhz = Math.Max(readings.HighestKhz, group.SampleKhz);
                        readings.SumKhz += group.SampleKhz;
                        readings.Count++;
                    }

                    bool busy = elapsed > 0 && group.LongestRunNs >= BusyShare * elapsed * 1e9;
                    Follow(group, new Reading(seconds, at, group.SampleKhz), busy);
                }

                group.SampleKhz = 0;
                group.LongestRunNs = 0;
            }
        }
    }

    private static void Follow(Group group, Reading reading, bool busy)
    {
        if (group.CeilingKhz > 0 && reading.Khz >= group.CeilingKhz * (1 - SameClock))
        {
            group.Lower.Clear();
            if (reading.Khz > group.CeilingKhz * (1 + SameClock))
            {
                Change(group, reading.Khz, reading.At);
            }

            return;
        }

        if (!busy)
        {
            return;
        }

        while (group.Lower.Count > 0 && reading.Seconds - group.Lower[0].Seconds > KeptSeconds)
        {
            group.Lower.RemoveAt(0);
        }

        group.Lower.Add(reading);
        if (reading.Seconds - group.Lower[0].Seconds >= SettleSeconds)
        {
            Settle(group);
        }
    }

    /// <summary>The ceiling comes down to the highest of the low readings when at least half of them are there.</summary>
    private static void Settle(Group group)
    {
        long highest = 0;
        foreach (Reading lower in group.Lower)
        {
            highest = Math.Max(highest, lower.Khz);
        }

        int same = 0;
        DateTime since = default;
        foreach (Reading lower in group.Lower)
        {
            if (lower.Khz >= highest * (1 - SameClock))
            {
                since = same == 0 ? lower.At : since;
                same++;
            }
        }

        if (2 * same >= group.Lower.Count)
        {
            Change(group, highest, since);
            group.Lower.Clear();
        }
    }

    private static void Change(Group group, long khz, DateTime at)
    {
        if (group.CeilingKhz > 0)
        {
            group.PreviousKhz = group.CeilingKhz;
            group.ChangedAt = at;
            group.Changes++;
        }

        group.CeilingKhz = khz;
        group.HighestCeilingKhz = Math.Max(group.HighestCeilingKhz, khz);
    }

    /// <summary>The ceiling of the fastest cores seen, as a share of the highest one since <see cref="Reset"/> and of
    /// their own maximum; null while it is unknown.</summary>
    public (double? OfSession, double? OfHardware) FastestShares()
    {
        lock (_lock)
        {
            foreach (KeyValuePair<long, Group> fastest in _groups)
            {
                long ceiling = fastest.Value.CeilingKhz;
                return ceiling > 0 ? (ceiling / (double)fastest.Value.HighestCeilingKhz, ceiling / (double)fastest.Key) : (null, null);
            }

            return (null, null);
        }
    }

    /// <summary>The line since the last one; <paramref name="capture"/> has a window of its own, as "PERF clusters".</summary>
    public string Line(bool capture)
    {
        int window = capture ? 1 : 0;
        lock (_lock)
        {
            var line = new StringBuilder("PERF clocks (what the cores reached since the last line):");
            if (_groups.Count == 0)
            {
                line.Append(" unknown, the system tells no clock;");
            }

            foreach (KeyValuePair<long, Group> entry in _groups)
            {
                Group group = entry.Value;
                WindowReadings readings = group.Windows[window];
                group.Windows[window] = default;
                line.Append(CultureInfo.InvariantCulture, $" cores {Ranges(group.Cores)} ");
                if (readings.Count > 0)
                {
                    line.Append(CultureInfo.InvariantCulture, $"highest {Megahertz(readings.HighestKhz)} of {Megahertz(entry.Key)} MHz, average {Megahertz((long)(readings.SumKhz / readings.Count))}");
                }
                else
                {
                    line.Append(CultureInfo.InvariantCulture, $"not used, maximum {Megahertz(entry.Key)} MHz");
                }

                line.Append(", ceiling ").Append(group.CeilingKhz > 0 ? Megahertz(group.CeilingKhz).ToString(CultureInfo.InvariantCulture) : "unknown");
                if (group.Changes > 0)
                {
                    line.Append(CultureInfo.InvariantCulture, $" ({Megahertz(group.PreviousKhz)} -> {Megahertz(group.CeilingKhz)} at {group.ChangedAt:HH:mm:ss}, {group.Changes} changes)");
                }

                line.Append(';');
            }

            line.Append(double.IsFinite(_headroom)
                ? string.Create(CultureInfo.InvariantCulture, $" thermal headroom {_headroom:F2} at {_headroomAt:HH:mm:ss} (1.0 = severe throttling)")
                : " thermal headroom unknown");
            return line.ToString();
        }
    }

    private static long Megahertz(long kilohertz) => kilohertz / 1000;

    /// <summary>"0-5" or "0,2-3": the cores of a group that ran something.</summary>
    private static string Ranges(SortedSet<int> cores)
    {
        var text = new StringBuilder();
        int first = -1;
        int last = -1;
        foreach (int core in cores)
        {
            if (core == last + 1 && first >= 0)
            {
                last = core;
                continue;
            }

            AppendRange(text, first, last);
            first = core;
            last = core;
        }

        AppendRange(text, first, last);
        return text.ToString();
    }

    private static void AppendRange(StringBuilder text, int first, int last)
    {
        if (first < 0)
        {
            return;
        }

        if (text.Length > 0)
        {
            text.Append(',');
        }

        text.Append(first);
        if (last > first)
        {
            text.Append('-').Append(last);
        }
    }
}
