using Microsoft.Win32.SafeHandles;
using System.Buffers.Text;
using System.Globalization;

namespace VitaSharp.Core.Util;

/// <summary>
/// "PERF clusters" (F8 report and log, Linux and Android): for the busiest named host threads, the share of their CPU
/// time spent on each core cluster (cores grouped by their maximum clock: a phone's big and little cores) and the
/// cores' current clock against their maximum while the thread ran there, over the window since the previous report.
/// The phone measurements needed it to tell why a thread was slow (FIFA 13: the game's main thread on the 1.4 GHz
/// little cores, 13.9-14.3 ns per guest cycle, against 6.2-6.5 on a big core), and a shell script reading
/// /proc/PID/task/TID/stat broke on thread names with spaces ("GPU worker"). A timer samples every
/// <see cref="SampleMs"/> ms: each named thread's run time (/proc/self/task/TID/schedstat, ns), the core it is on (stat
/// field 39, counted after the last ')' so a name with spaces is safe) and that core's scaling_cur_freq; the run time
/// since the previous sample is charged to that core's cluster. The files are read into one reused buffer and parsed
/// as bytes (paths cached per thread): no strings per sample. Other systems: no line.
/// </summary>
public static class HostClusters
{
    /// <summary>Sampling period of the timer.</summary>
    public const int SampleMs = 200;

    private static readonly object s_lock = new();
    private static readonly ClusterSampler s_sampler = new("/proc/self/task", "/sys/devices/system/cpu");
    private static Timer? s_timer;
    private static long s_windowStart;

    /// <summary>The line for the window since the previous call (the first call starts the sampler); null on systems
    /// without /proc or when no thread ran in the window.</summary>
    public static string? Line()
    {
        if (!(OperatingSystem.IsLinux() || OperatingSystem.IsAndroid()))
        {
            return null;
        }

        lock (s_lock)
        {
            long now = Environment.TickCount64;
            if (s_timer == null)
            {
                s_timer = new Timer(static _ => Sample(), null, SampleMs, SampleMs);
                s_windowStart = now;
                return null;
            }

            string? line = s_sampler.Window.Line((now - s_windowStart) / 1000.0);
            s_sampler.Window.Clear();
            s_windowStart = now;
            return line;
        }
    }

    private static void Sample()
    {
        lock (s_lock)
        {
            s_sampler.Sample(NativeThread.Names);
        }
    }

    /// <summary>The run time on a CPU (ns): the first field of /proc/.../schedstat.</summary>
    internal static bool TryRunNs(ReadOnlySpan<byte> schedstat, out long runNs) => Utf8Parser.TryParse(schedstat, out runNs, out _);

    /// <summary>The core the thread last ran on: field 39 of /proc/.../stat, counted after the last ')' of the name.</summary>
    internal static bool TryCore(ReadOnlySpan<byte> stat, out int core)
    {
        core = -1;
        int close = stat.LastIndexOf((byte)')');
        if (close < 0)
        {
            return false;
        }

        // after "pid (comm)" the fields start at 3 (state): field 39 is the 37th after the name
        int field = 2;
        int index = close + 1;
        while (index < stat.Length)
        {
            while (index < stat.Length && stat[index] == (byte)' ')
            {
                index++;
            }

            int start = index;
            while (index < stat.Length && stat[index] != (byte)' ' && stat[index] != (byte)'\n')
            {
                index++;
            }

            if (index == start)
            {
                break;
            }

            field++;
            if (field == 39)
            {
                return Utf8Parser.TryParse(stat[start..index], out core, out int used) && used == index - start;
            }
        }

        return false;
    }
}

/// <summary>Reads the named threads' run time, core and clock (PERF clusters) under <paramref name="threadsRoot"/>
/// (/proc/self/task) and <paramref name="coresRoot"/> (/sys/devices/system/cpu) into <see cref="Window"/>.</summary>
internal sealed class ClusterSampler(string threadsRoot, string coresRoot)
{
    private readonly Dictionary<int, (string Sched, string Stat, long RunNs, long Registration)> _threads = [];
    /// <summary>Ended threads by the registration they had: not read again until a new thread registers with the id.</summary>
    private readonly Dictionary<int, long> _ended = [];
    private readonly Dictionary<int, (string Cur, long MaxKhz)> _cores = [];
    private readonly byte[] _buffer = new byte[1024];

    public ClusterWindow Window { get; } = new();

    /// <summary>Reads that failed, each one an exception (tests).</summary>
    public long FailedReads { get; private set; }

    public void Sample(IEnumerable<KeyValuePair<int, string>> threads)
    {
        foreach (KeyValuePair<int, string> thread in threads)
        {
            SampleThread(thread.Key, thread.Value);
        }
    }

    private void SampleThread(int tid, string name)
    {
        // taken before the reads: a thread that registers with this id meanwhile has another one
        long registration = NativeThread.Registration(tid);
        if (_ended.TryGetValue(tid, out long endedRegistration) && endedRegistration == registration)
        {
            return;
        }

        if (!_threads.TryGetValue(tid, out (string Sched, string Stat, long RunNs, long Registration) entry) || entry.Registration != registration)
        {
            entry = ($"{threadsRoot}/{tid}/schedstat", $"{threadsRoot}/{tid}/stat", -1, registration);
        }

        int length = Read(entry.Sched);
        if (length <= 0 || !HostClusters.TryRunNs(_buffer.AsSpan(0, length), out long runNs))
        {
            _threads.Remove(tid);
            _ended[tid] = registration;
            return;
        }

        length = Read(entry.Stat);
        if (length <= 0 || !HostClusters.TryCore(_buffer.AsSpan(0, length), out int core))
        {
            _threads.Remove(tid);
            _ended[tid] = registration;
            return;
        }

        long lastNs = entry.RunNs;
        _threads[tid] = (entry.Sched, entry.Stat, runNs, registration);
        if (lastNs < 0 || runNs <= lastNs)
        {
            return;
        }

        if (!_cores.TryGetValue(core, out (string Cur, long MaxKhz) coreEntry))
        {
            length = Read($"{coresRoot}/cpu{core}/cpufreq/cpuinfo_max_freq");
            long maxKhz = length > 0 && Utf8Parser.TryParse(_buffer.AsSpan(0, length), out long parsed, out _) ? parsed : 0;
            coreEntry = ($"{coresRoot}/cpu{core}/cpufreq/scaling_cur_freq", maxKhz);
            _cores[core] = coreEntry;
        }

        length = Read(coreEntry.Cur);
        long curKhz = length > 0 && Utf8Parser.TryParse(_buffer.AsSpan(0, length), out long current, out _) ? current : 0;
        Window.Add(name, coreEntry.MaxKhz, runNs - lastNs, curKhz);
    }

    /// <summary>Reads a small proc/sys file into <see cref="_buffer"/>: its length, 0 when it cannot be read.</summary>
    private int Read(string path)
    {
        try
        {
            using SafeFileHandle handle = File.OpenHandle(path);
            return RandomAccess.Read(handle, _buffer, 0);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            FailedReads++;
            return 0;
        }
    }
}

/// <summary>The run time of each thread per cluster in a window, with the clock of the cores it ran on (PERF clusters).</summary>
internal sealed class ClusterWindow
{
    private sealed class Row
    {
        public readonly Dictionary<long, (long Ns, double KhzNs)> ByCluster = [];
        public long Ns;
    }

    private readonly Dictionary<string, Row> _rows = [];

    /// <summary>Thread <paramref name="name"/> ran <paramref name="ns"/> ns on a core of the cluster whose maximum clock is
    /// <paramref name="maxKhz"/>, at <paramref name="curKhz"/> (0: unknown).</summary>
    public void Add(string name, long maxKhz, long ns, long curKhz)
    {
        if (!_rows.TryGetValue(name, out Row? row))
        {
            row = new Row();
            _rows[name] = row;
        }

        (long clusterNs, double khzNs) = row.ByCluster.GetValueOrDefault(maxKhz);
        row.ByCluster[maxKhz] = (clusterNs + ns, khzNs + (double)curKhz * ns);
        row.Ns += ns;
    }

    /// <summary>Starts a new window (the rows are kept, emptied).</summary>
    public void Clear()
    {
        foreach (Row row in _rows.Values)
        {
            row.ByCluster.Clear();
            row.Ns = 0;
        }
    }

    /// <summary>The line for <paramref name="seconds"/> of window: the 6 busiest threads, each cluster's share of their
    /// CPU and the average current / maximum MHz there. Null when nothing ran.</summary>
    public string? Line(double seconds)
    {
        if (seconds <= 0)
        {
            return null;
        }

        var busy = new List<(string Name, Row Row)>();
        foreach (KeyValuePair<string, Row> row in _rows)
        {
            if (row.Value.Ns > 0)
            {
                busy.Add((row.Key, row.Value));
            }
        }

        if (busy.Count == 0)
        {
            return null;
        }

        busy.Sort(static (a, b) => b.Row.Ns.CompareTo(a.Row.Ns));
        var line = new System.Text.StringBuilder(FormattableString.Invariant($"PERF clusters (last {seconds:F1} s; per thread: % of one core, then each cluster's share of its CPU at average current/max MHz):"));
        for (int i = 0; i < busy.Count && i < 6; i++)
        {
            (string name, Row row) = busy[i];
            line.Append(FormattableString.Invariant($" {name} {row.Ns / 1e7 / seconds:F0}%"));
            var clusters = new List<KeyValuePair<long, (long Ns, double KhzNs)>>(row.ByCluster);
            clusters.Sort(static (a, b) => b.Key.CompareTo(a.Key));
            foreach (KeyValuePair<long, (long Ns, double KhzNs)> cluster in clusters)
            {
                long maxMhz = cluster.Key / 1000;
                line.Append(FormattableString.Invariant($" [{maxMhz} MHz cores {100.0 * cluster.Value.Ns / row.Ns:F0}% at {cluster.Value.KhzNs / cluster.Value.Ns / 1000:F0}/{maxMhz} MHz]"));
            }

            line.Append(';');
        }

        return line.ToString();
    }
}
