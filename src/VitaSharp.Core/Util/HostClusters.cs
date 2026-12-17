using Microsoft.Win32.SafeHandles;
using System.Buffers.Text;
using System.Diagnostics;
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
/// as bytes: no strings per sample. Other systems: no line.
/// <para>
/// The sampler must not be a cost of its own: two files opened and closed per thread five times a second were 1.2-1.5 ms
/// of each frame on a phone. The files stay open while their thread lives, and a thread whose run time did not move
/// costs one read: its core does not matter then, but its schedstat is always read, because a thread waiting for a core
/// has a run time that stands still too, and that wait is what the line is for. A sample is also taken when a line is
/// asked for, so both windows end and start at that moment. The line ends with what the sampling cost.
/// </para>
/// <para>
/// schedstat's second and third fields (Linux Documentation/scheduler/sched-stats: time waiting on a runqueue, number of
/// timeslices run) say how long the thread was ready while the host ran others on its cores, and how many times it got
/// one. Besides the busiest threads the line always has the present thread and the one that waited the longest.
/// </para>
/// </summary>
public static class HostClusters
{
    /// <summary>Sampling period of the timer.</summary>
    public const int SampleMs = 1000;

    /// <summary>The time between samples in effect: 200 ms without <see cref="EnvVars.IdleSavings"/>=1.</summary>
    private static int PeriodMs => IdleSavings.Enabled ? SampleMs : 200;

    private static readonly object s_lock = new();
    private static readonly ClusterSampler s_sampler = new("/proc/self/task", "/sys/devices/system/cpu", keepOpen: IdleSavings.Enabled);
    private static Timer? s_timer;
    private static long s_windowStart, s_captureStart;

    /// <summary>The line for the window since the previous call (the first call, or the first <see cref="CaptureLine"/>,
    /// starts the sampler); null on systems without /proc or when no thread ran in the window.</summary>
    public static string? Line() => Line(s_sampler.Window, ref s_windowStart);

    /// <summary>The same for the F8 capture's context.txt, on a window of its own: at the stop it covers the recording,
    /// and the periodic summary's window is not cut short.</summary>
    internal static string? CaptureLine() => Line(s_sampler.CaptureWindow, ref s_captureStart);

    /// <summary>The line "PERF clocks" (<see cref="CoreClocks"/>) from the samples of "PERF clusters", for the log or the F8
    /// capture; null on systems without /proc.</summary>
    internal static string? ClocksLine(bool capture) =>
        OperatingSystem.IsLinux() || OperatingSystem.IsAndroid() ? s_sampler.Clocks.Line(capture) : null;

    /// <summary>What the fastest cores reach, as shares (<see cref="CoreClocks.FastestShares"/>); null while unknown.</summary>
    public static (double? OfSession, double? OfHardware) FastestShares() => s_sampler.Clocks.FastestShares();

    /// <summary>A new game starts: its clocks are followed from here.</summary>
    public static void ResetClocks() => s_sampler.Clocks.Reset();

    /// <summary>The thermal headroom the host just read, for "PERF clocks".</summary>
    public static void SetThermalHeadroom(double headroom) => s_sampler.Clocks.SetHeadroom(headroom, DateTime.Now);

    private static string? Line(ClusterWindow window, ref long windowStart)
    {
        if (!(OperatingSystem.IsLinux() || OperatingSystem.IsAndroid()))
        {
            return null;
        }

        lock (s_lock)
        {
            long now = Environment.TickCount64;
            s_sampler.Sample(NativeThread.Names);
            if (s_timer == null)
            {
                s_timer = new Timer(static _ => Sample(), null, PeriodMs, PeriodMs);
                s_windowStart = now;
                s_captureStart = now;
                return null;
            }

            string? line = window.Line((now - windowStart) / 1000.0);
            string cost = window.CostText(s_sampler.OpenFiles);
            window.Clear();
            windowStart = now;
            return line == null ? null : line + cost;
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

    /// <summary>The time ready without a core (ns) and the times it got one: the second and third fields of
    /// /proc/.../schedstat. False, and both -1, when either is missing.</summary>
    internal static bool TryWait(ReadOnlySpan<byte> schedstat, out long waitNs, out long turns)
    {
        waitNs = -1;
        turns = -1;
        if (!TryField(ref schedstat, out _) || !TryField(ref schedstat, out long wait) || !TryField(ref schedstat, out long count))
        {
            return false;
        }

        waitNs = wait;
        turns = count;
        return true;
    }

    /// <summary>The number at the start of <paramref name="text"/>, which then starts after it.</summary>
    private static bool TryField(ref ReadOnlySpan<byte> text, out long value)
    {
        int start = 0;
        while (start < text.Length && text[start] == (byte)' ')
        {
            start++;
        }

        if (!Utf8Parser.TryParse(text[start..], out value, out int used))
        {
            return false;
        }

        text = text[(start + used)..];
        return true;
    }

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
/// (/proc/self/task) and <paramref name="coresRoot"/> (/sys/devices/system/cpu) into <see cref="Window"/>.
/// <paramref name="keepOpen"/>: the files stay open between samples, for /proc and /sys, where a read from the start
/// gives the values of now and fails once the thread ended (an ordinary file deleted meanwhile would still be read).</summary>
internal sealed class ClusterSampler(string threadsRoot, string coresRoot, bool keepOpen = false) : IDisposable
{
    internal bool KeepOpen { get; } = keepOpen;

    /// <summary>Files opened so far, files read so far (the sampler's own cost).</summary>
    public long Opens { get; private set; }

    public long Reads { get; private set; }

    /// <summary>A file read at every sample.</summary>
    private sealed class SampledFile(string path)
    {
        public string Path { get; } = path;
        public SafeFileHandle? Handle;
    }

    private sealed class ThreadEntry(string directory, long registration)
    {
        public SampledFile Sched { get; } = new(directory + "/schedstat");
        public SampledFile Stat { get; } = new(directory + "/stat");
        public long Registration { get; } = registration;
        public long RunNs = -1, WaitNs = -1, Turns = -1;
        /// <summary>The last sample that had the thread's name.</summary>
        public long Sample;
    }

    private readonly Dictionary<int, ThreadEntry> _threads = [];
    /// <summary>Ended threads by the registration they had: not read again until a new thread registers with the id.</summary>
    private readonly Dictionary<int, long> _ended = [];
    private readonly Dictionary<int, (SampledFile Cur, long MaxKhz)> _cores = [];
    private readonly byte[] _buffer = new byte[1024];
    private long _sample;

    public ClusterWindow Window { get; } = new();

    /// <summary>The same samples, for the F8 capture's window.</summary>
    public ClusterWindow CaptureWindow { get; } = new();

    /// <summary>The clocks of the same samples, for "PERF clocks".</summary>
    public CoreClocks Clocks { get; } = new();

    /// <summary>Reads that failed, each one an exception (tests).</summary>
    public long FailedReads { get; private set; }

    public void Sample(IEnumerable<KeyValuePair<int, string>> threads) =>
        Sample(threads, Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency, DateTime.Now);

    /// <summary>The sample taken at <paramref name="seconds"/> of a clock that only goes forward, <paramref name="at"/> for
    /// the log.</summary>
    internal void Sample(IEnumerable<KeyValuePair<int, string>> threads, double seconds, DateTime at)
    {
        long opens = Opens;
        long reads = Reads;
        _sample++;
        foreach (KeyValuePair<int, string> thread in threads)
        {
            SampleThread(thread.Key, thread.Value);
        }

        // a thread that took its name back ended: its files must not stay open
        foreach (KeyValuePair<int, ThreadEntry> thread in _threads)
        {
            if (thread.Value.Sample != _sample)
            {
                Forget(thread.Key, thread.Value);
            }
        }

        Clocks.EndSample(seconds, at);
        Window.AddCost(Opens - opens, Reads - reads);
        CaptureWindow.AddCost(Opens - opens, Reads - reads);
    }

    private void Forget(int tid, ThreadEntry entry)
    {
        Close(entry.Sched);
        Close(entry.Stat);
        _threads.Remove(tid);
    }

    /// <summary>Its files cannot be read: not looked at again until a new thread registers with the id.</summary>
    private void End(int tid, ThreadEntry entry)
    {
        Forget(tid, entry);
        _ended[tid] = entry.Registration;
    }

    private void SampleThread(int tid, string name)
    {
        // taken before the reads: a thread that registers with this id meanwhile has another one
        long registration = NativeThread.Registration(tid);
        if (_ended.TryGetValue(tid, out long endedRegistration) && endedRegistration == registration)
        {
            return;
        }

        if (_threads.TryGetValue(tid, out ThreadEntry? entry) && entry.Registration != registration)
        {
            Forget(tid, entry); // another thread has the id now
            entry = null;
        }

        if (entry == null)
        {
            entry = new ThreadEntry($"{threadsRoot}/{tid}", registration);
            _threads[tid] = entry;
        }

        entry.Sample = _sample;
        // read for every thread, also one whose run time stands still: it may be waiting for a core
        int length = Read(entry.Sched);
        if (length <= 0 || !HostClusters.TryRunNs(_buffer.AsSpan(0, length), out long runNs))
        {
            End(tid, entry);
            return;
        }

        HostClusters.TryWait(_buffer.AsSpan(0, length), out long waitNs, out long turns);
        long lastNs = entry.RunNs;
        long lastWaitNs = entry.WaitNs;
        long lastTurns = entry.Turns;
        entry.RunNs = runNs;
        entry.WaitNs = waitNs;
        entry.Turns = turns;
        if (NativeThread.Roles.TryGetValue(tid, out NativeThread.Role role) && role == NativeThread.Role.Present)
        {
            Window.Keep(name);
            CaptureWindow.Keep(name);
        }

        // before the run time: a thread that waited since the last sample may not have run at all
        if (lastWaitNs >= 0 && waitNs >= lastWaitNs && turns >= lastTurns)
        {
            Window.AddWait(name, waitNs - lastWaitNs, turns - lastTurns);
            CaptureWindow.AddWait(name, waitNs - lastWaitNs, turns - lastTurns);
        }

        if (lastNs < 0 || runNs <= lastNs)
        {
            return; // no run time to charge to a core: which one it was on does not matter
        }

        length = Read(entry.Stat);
        if (length <= 0 || !HostClusters.TryCore(_buffer.AsSpan(0, length), out int core))
        {
            End(tid, entry);
            return;
        }

        if (!_cores.TryGetValue(core, out (SampledFile Cur, long MaxKhz) coreEntry))
        {
            length = Read($"{coresRoot}/cpu{core}/cpufreq/cpuinfo_max_freq");
            long maxKhz = length > 0 && Utf8Parser.TryParse(_buffer.AsSpan(0, length), out long parsed, out _) ? parsed : 0;
            coreEntry = (new SampledFile($"{coresRoot}/cpu{core}/cpufreq/scaling_cur_freq"), maxKhz);
            _cores[core] = coreEntry;
        }

        // no maximum: the system gives no clocks, and asking at every sample would fail every time
        length = coreEntry.MaxKhz > 0 ? Read(coreEntry.Cur) : 0;
        long curKhz = length > 0 && Utf8Parser.TryParse(_buffer.AsSpan(0, length), out long current, out _) ? current : 0;
        Clocks.Add(core, coreEntry.MaxKhz, runNs - lastNs, curKhz);
        Window.Add(name, coreEntry.MaxKhz, runNs - lastNs, curKhz);
        CaptureWindow.Add(name, coreEntry.MaxKhz, runNs - lastNs, curKhz);
    }

    /// <summary>Files open now.</summary>
    public int OpenFiles { get; private set; }

    public void Dispose()
    {
        foreach (ThreadEntry entry in _threads.Values)
        {
            Close(entry.Sched);
            Close(entry.Stat);
        }

        foreach ((SampledFile cur, long _) in _cores.Values)
        {
            Close(cur);
        }
    }

    private void Close(SampledFile file)
    {
        if (file.Handle != null)
        {
            file.Handle.Dispose();
            file.Handle = null;
            OpenFiles--;
        }
    }

    /// <summary><see cref="Read(string)"/> of a file kept open for the next sample (<see cref="KeepOpen"/>); closed when it
    /// cannot be read: the thread ended, the core is off.</summary>
    private int Read(SampledFile file)
    {
        if (!KeepOpen)
        {
            return Read(file.Path);
        }

        try
        {
            if (file.Handle == null)
            {
                Opens++;
                file.Handle = File.OpenHandle(file.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                OpenFiles++;
            }

            Reads++;
            return RandomAccess.Read(file.Handle, _buffer, 0);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            FailedReads++;
            Close(file);
            return 0;
        }
    }

    /// <summary>Reads a small proc/sys file into <see cref="_buffer"/>: its length, 0 when it cannot be read.</summary>
    private int Read(string path)
    {
        Opens++;
        Reads++;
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
        /// <summary>The time ready without a core and the times it got one, when <see cref="WaitKnown"/>.</summary>
        public long WaitNs, Turns;
        public bool WaitKnown, Keep;
    }

    private readonly Dictionary<string, Row> _rows = [];
    private long _samples, _opens, _reads;

    /// <summary>One sample was taken, with this many files opened and read.</summary>
    public void AddCost(long opens, long reads)
    {
        _samples++;
        _opens += opens;
        _reads += reads;
    }

    /// <summary>The end of the line: what the window's samples cost.</summary>
    public string CostText(int openFiles) => FormattableString.Invariant(
        $" sampler: {_samples} samples, {_opens} files opened, {_reads} reads, {openFiles} files open");

    /// <summary>Thread <paramref name="name"/> ran <paramref name="ns"/> ns on a core of the cluster whose maximum clock is
    /// <paramref name="maxKhz"/>, at <paramref name="curKhz"/> (0: unknown).</summary>
    public void Add(string name, long maxKhz, long ns, long curKhz)
    {
        Row row = RowOf(name);
        (long clusterNs, double khzNs) = row.ByCluster.GetValueOrDefault(maxKhz);
        row.ByCluster[maxKhz] = (clusterNs + ns, khzNs + (double)curKhz * ns);
        row.Ns += ns;
    }

    /// <summary>Thread <paramref name="name"/> was ready for <paramref name="waitNs"/> ns without a core and got one
    /// <paramref name="turns"/> times.</summary>
    public void AddWait(string name, long waitNs, long turns)
    {
        Row row = RowOf(name);
        row.WaitNs += waitNs;
        row.Turns += turns;
        row.WaitKnown = true;
    }

    /// <summary>The window's line has thread <paramref name="name"/> however little it runs.</summary>
    public void Keep(string name)
    {
        RowOf(name).Keep = true;
    }

    private Row RowOf(string name)
    {
        if (!_rows.TryGetValue(name, out Row? row))
        {
            row = new Row();
            _rows[name] = row;
        }

        return row;
    }

    /// <summary>Starts a new window (the rows are kept, emptied).</summary>
    public void Clear()
    {
        _samples = 0;
        _opens = 0;
        _reads = 0;
        foreach (Row row in _rows.Values)
        {
            row.ByCluster.Clear();
            row.Ns = 0;
            row.WaitNs = 0;
            row.Turns = 0;
            row.WaitKnown = false;
            row.Keep = false;
        }
    }

    /// <summary>The line for <paramref name="seconds"/> of window: the 6 busiest threads, the kept ones
    /// (<see cref="Keep"/>) and the one that waited the longest; each cluster's share of their CPU, the average current /
    /// maximum MHz there, and their time ready without a core. Null when nothing ran or waited.</summary>
    public string? Line(double seconds)
    {
        if (seconds <= 0)
        {
            return null;
        }

        var busy = new List<(string Name, Row Row)>();
        bool active = false;
        Row? longestWait = null;
        foreach (KeyValuePair<string, Row> row in _rows)
        {
            bool ranOrWaited = row.Value.Ns > 0 || row.Value.WaitNs > 0;
            active |= ranOrWaited;
            if (ranOrWaited || row.Value.Keep)
            {
                busy.Add((row.Key, row.Value));
            }

            if (row.Value.WaitNs > (longestWait?.WaitNs ?? 0))
            {
                longestWait = row.Value;
            }
        }

        if (!active)
        {
            return null;
        }

        busy.Sort(static (a, b) => b.Row.Ns.CompareTo(a.Row.Ns));
        var line = new System.Text.StringBuilder(FormattableString.Invariant($"PERF clusters (last {seconds:F1} s; per thread: % of one core, then each cluster's share of its CPU at average current/max MHz, then the time it was ready without a core and the times it got one):"));
        for (int i = 0; i < busy.Count; i++)
        {
            (string name, Row row) = busy[i];
            if (i >= 6 && !row.Keep && row != longestWait)
            {
                continue;
            }

            line.Append(FormattableString.Invariant($" {name} {row.Ns / 1e7 / seconds:F0}%"));
            var clusters = new List<KeyValuePair<long, (long Ns, double KhzNs)>>(row.ByCluster);
            clusters.Sort(static (a, b) => b.Key.CompareTo(a.Key));
            foreach (KeyValuePair<long, (long Ns, double KhzNs)> cluster in clusters)
            {
                long maxMhz = cluster.Key / 1000;
                line.Append(FormattableString.Invariant($" [{maxMhz} MHz cores {100.0 * cluster.Value.Ns / row.Ns:F0}% at {cluster.Value.KhzNs / cluster.Value.Ns / 1000:F0}/{maxMhz} MHz]"));
            }

            if (row.WaitKnown)
            {
                line.Append(FormattableString.Invariant($" ready without a core {row.WaitNs / 1e6:F1} ms, {row.Turns} turns"));
            }

            line.Append(';');
        }

        return line.ToString();
    }
}
