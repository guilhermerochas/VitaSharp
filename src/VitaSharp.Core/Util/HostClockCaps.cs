using System.Globalization;
using System.Text;

namespace VitaSharp.Core.Util;

/// <summary>
/// The highest clock the system allows each group of cores now (Linux and Android, cpufreq/policyN/scaling_max_freq). A
/// phone that gets warm lowers it in steps while its thermal status still says "none": the same game then runs slower
/// from one second to the next, and nothing in the log said why. Every step is logged with its time and kept for the
/// session report and the F8 capture.
/// </summary>
public sealed class HostClockCaps
{
    private const int StepsKept = 64;

    private sealed class Group
    {
        public string CapPath = "";
        public string Name = "";
        public long Highest;
        public long HighestCap;
        public long Cap;
    }

    private static HostClockCaps? s_current;

    private readonly List<Group> _groups = [];
    private readonly Queue<string> _steps = new();
    private readonly Lock _lock = new();
    private long _stepCount;

    /// <param name="root">the directory of the cpufreq policies (tests give their own)</param>
    public HostClockCaps(string root = "/sys/devices/system/cpu/cpufreq")
    {
        if (!Directory.Exists(root))
        {
            return;
        }

        foreach (string policy in Directory.GetDirectories(root, "policy*").Order(StringComparer.Ordinal))
        {
            long highest = Read(Path.Combine(policy, "cpuinfo_max_freq"));
            string capPath = Path.Combine(policy, "scaling_max_freq");
            long cap = Read(capPath);
            if (highest > 0 && cap > 0)
            {
                _groups.Add(new Group { CapPath = capPath, Name = Path.GetFileName(policy), Highest = highest, HighestCap = cap, Cap = cap });
            }
        }
    }

    /// <summary>The running session's, null when its host does not poll one (anything but Android).</summary>
    public static HostClockCaps? Current
    {
        get => Volatile.Read(ref s_current);
        set => Volatile.Write(ref s_current, value);
    }

    /// <summary>Looks at the caps again. The groups whose cap changed, as one line for the log; null when none did.</summary>
    public string? Poll(DateTime now)
    {
        StringBuilder? text = null;
        lock (_lock)
        {
            foreach (Group group in _groups)
            {
                long cap = Read(group.CapPath);
                if (cap <= 0 || cap == group.Cap)
                {
                    continue; // a file that cannot be read this time changes nothing
                }

                string step = $"{group.Name} {Megahertz(group.Cap)} -> {Megahertz(cap)} MHz";
                group.Cap = cap;
                group.HighestCap = Math.Max(group.HighestCap, cap);
                text ??= new StringBuilder("PERF clock cap: ");
                if (text[^1] != ' ')
                {
                    text.Append(", ");
                }

                text.Append(step).Append(CultureInfo.InvariantCulture, $" (of {Megahertz(group.Highest)})");
                _steps.Enqueue(string.Create(CultureInfo.InvariantCulture, $"{now:HH:mm:ss} {step}"));
                _stepCount++;
                if (_steps.Count > StepsKept)
                {
                    _steps.Dequeue();
                }
            }
        }

        return text?.ToString();
    }

    /// <summary>How much of their speed the fastest cores (the highest own maximum), which run the game's busiest threads,
    /// may use since the last <see cref="Poll"/>: as a share of their highest cap since this object was made, and of their
    /// own maximum. Null when the host tells none: no limit is known then, which is not the same as none being there.</summary>
    public (double? OfSession, double? OfHardware) FastestShares()
    {
        lock (_lock)
        {
            Group? fastest = null;
            foreach (Group group in _groups)
            {
                if (fastest == null || group.Highest > fastest.Highest)
                {
                    fastest = group;
                }
            }

            return fastest == null ? (null, null) : (fastest.Cap / (double)fastest.HighestCap, fastest.Cap / (double)fastest.Highest);
        }
    }

    /// <summary>The report's line: each group's cap now and the last steps; empty when the host tells none.</summary>
    public string Describe()
    {
        lock (_lock)
        {
            if (_groups.Count == 0)
            {
                return "";
            }

            string now = string.Join(", ", _groups.Select(group => $"{group.Name} {Megahertz(group.Cap)} of {Megahertz(group.Highest)} MHz"));
            string steps = _steps.Count == 0 ? "" : ": " + string.Join("; ", _steps);
            return $"PERF clock caps: {now}; {_stepCount} changes{steps}";
        }
    }

    private static long Megahertz(long kilohertz) => kilohertz / 1000;

    private static long Read(string path)
    {
        try
        {
            return long.TryParse(File.ReadAllText(path).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long value) ? value : 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }
}
