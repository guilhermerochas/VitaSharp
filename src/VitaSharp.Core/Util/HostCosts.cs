using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace VitaSharp.Core.Util;

/// <summary>
/// What the host spends that the guest's own cycles do not explain, readable on every system: the .NET JIT time of the
/// calling thread (a guest thread that runs a path for the first time compiles the emulator's methods for it on the
/// desktop's JIT builds; Dead Space's mixer worker paid 12-14 ms for 17 methods of the VFP vector-mode interpreter in
/// its first job; NativeAOT builds, Android among them, read zero), the process page faults (first touch of lazily
/// committed guest memory, mapped files) and the calling thread's own CPU time (busy on the host against preempted).
/// The PERF host line gives the faults per report window; the HLE gaps and the PERF cycles lines carry the JIT time per
/// thread.
/// </summary>
public static unsafe partial class HostCosts
{
    /// <summary>JIT compilation time of the calling thread so far, in Stopwatch ticks (0 without a JIT).</summary>
    public static long ThreadJitTicks()
    {
        long ticks = System.Runtime.JitInfo.GetCompilationTime(currentThread: true).Ticks;
        return Stopwatch.Frequency == TimeSpan.TicksPerSecond ? ticks : (long)(ticks * ((double)Stopwatch.Frequency / TimeSpan.TicksPerSecond));
    }

    /// <summary>Page faults of the whole process so far (Windows: all faults; Linux and Android: minor + major), or -1
    /// when the host does not tell (macOS).</summary>
    public static long ProcessPageFaults()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                ProcessMemoryCounters counters = default;
                counters.Size = (uint)sizeof(ProcessMemoryCounters);
                return GetProcessMemoryInfo(GetCurrentProcess(), &counters, counters.Size) != 0 ? counters.PageFaultCount : -1;
            }

            if (OperatingSystem.IsLinux() || OperatingSystem.IsAndroid())
            {
                return ReadProcStatFaults(ProcStatHandle());
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
        {
            return -1;
        }

        return -1;
    }

    /// <summary>/proc/self/stat, opened once: every read is a pread at offset 0, which makes procfs generate the line
    /// again (the gap trace reads it at every HLE entry and return of a traced thread).</summary>
    private static Microsoft.Win32.SafeHandles.SafeFileHandle? s_procStat;

    private static Microsoft.Win32.SafeHandles.SafeFileHandle ProcStatHandle()
    {
        Microsoft.Win32.SafeHandles.SafeFileHandle? handle = Volatile.Read(ref s_procStat);
        if (handle != null)
        {
            return handle;
        }

        Microsoft.Win32.SafeHandles.SafeFileHandle opened = File.OpenHandle("/proc/self/stat", FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        handle = Interlocked.CompareExchange(ref s_procStat, opened, null);
        if (handle != null)
        {
            opened.Dispose();
            return handle;
        }

        return opened;
    }

    /// <summary>minflt + majflt of the stat line read from <paramref name="handle"/> at offset 0, with no managed
    /// allocation: File.ReadAllText and a Split per call made the gap trace (VITASHARP_GAP_TRACE) allocate ~20-30 KB per
    /// HLE call on Android, 5-53 MB per frame in Dead Space (a young GC every ~20 ms, 25% of the time paused).</summary>
    internal static long ReadProcStatFaults(Microsoft.Win32.SafeHandles.SafeFileHandle handle)
    {
        const int MaxStatLine = 1024; // ~52 numeric fields and a command name of at most 16 characters
        Span<byte> buffer = stackalloc byte[MaxStatLine];
        int read = RandomAccess.Read(handle, buffer, 0);
        return ParseProcStatFaults(buffer[..read]);
    }

    /// <summary>minflt + majflt of a /proc/&lt;pid&gt;/stat line (fields 10 and 12, counted after the command name,
    /// which is in parentheses and may hold spaces); -1 when the line does not parse.</summary>
    internal static long ParseProcStatFaults(string stat)
    {
        int maxBytes = System.Text.Encoding.UTF8.GetMaxByteCount(stat.Length);
        Span<byte> bytes = maxBytes <= 1024 ? stackalloc byte[1024] : new byte[maxBytes];
        int length = System.Text.Encoding.UTF8.GetBytes(stat, bytes);
        return ParseProcStatFaults(bytes[..length]);
    }

    /// <summary><see cref="ParseProcStatFaults(string)"/> on the bytes of the line, with no allocation.</summary>
    internal static long ParseProcStatFaults(ReadOnlySpan<byte> stat)
    {
        int close = stat.LastIndexOf((byte)')');
        if (close < 0)
        {
            return -1;
        }

        // after the name: state (field 3) is the first one, so field n is the (n - 3)th after the name
        const int MinorFaultField = 10;
        const int MajorFaultField = 12;
        ReadOnlySpan<byte> rest = stat[(close + 1)..];
        long minor = -1;
        long major = -1;
        int field = 3;
        int at = 0;
        while (at < rest.Length)
        {
            if (rest[at] == (byte)' ' || rest[at] == (byte)'\n')
            {
                at++;
                continue;
            }

            int end = at;
            while (end < rest.Length && rest[end] != (byte)' ' && rest[end] != (byte)'\n')
            {
                end++;
            }

            if (field == MinorFaultField || field == MajorFaultField)
            {
                if (!System.Buffers.Text.Utf8Parser.TryParse(rest[at..end], out long value, out int consumed) || consumed != end - at)
                {
                    return -1;
                }

                if (field == MinorFaultField)
                {
                    minor = value;
                }
                else
                {
                    major = value;
                    return minor + major;
                }
            }

            field++;
            at = end;
        }

        return -1;
    }

    /// <summary>The calling thread's own CPU time so far: microseconds on Linux, Android and macOS, kilo-cycles on Windows
    /// (QueryThreadCycleTime: the only exact per-thread figure there, GetThreadTimes ticks at 15.6 ms); -1 when unknown.</summary>
    public static long ThreadCpu(out string unit)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                unit = "Kc";
                ulong cycles;
                return QueryThreadCycleTime(GetCurrentThread(), &cycles) != 0 ? (long)(cycles / 1000) : -1;
            }

            unit = "us";
            int clock = OperatingSystem.IsMacOS() ? 16 : 3; // CLOCK_THREAD_CPUTIME_ID
            Timespec time;
            return clock_gettime(clock, &time) == 0 ? (long)time.Seconds * 1_000_000 + (long)time.Nanoseconds / 1000 : -1;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            unit = "";
            return -1;
        }
    }

    private static long s_faultsAtReport = -1;
    private static long s_ticksAtReport;

    /// <summary>"PERF host: N page faults since the last report (X/s)", null when the host does not count them. The first
    /// call counts from the start of the process.</summary>
    public static string? WindowLine()
    {
        long faults = ProcessPageFaults();
        if (faults < 0)
        {
            return null;
        }

        long now = Stopwatch.GetTimestamp();
        long from = s_faultsAtReport < 0 ? 0 : s_faultsAtReport;
        double seconds = s_faultsAtReport < 0
            ? (DateTime.Now - Process.GetCurrentProcess().StartTime).TotalSeconds
            : (now - s_ticksAtReport) / (double)Stopwatch.Frequency;
        string span = s_faultsAtReport < 0 ? "since the process started" : "since the last report";
        s_faultsAtReport = faults;
        s_ticksAtReport = now;
        return FormatWindowLine(faults - from, seconds, span);
    }

    /// <summary>The PERF host line for <paramref name="faults"/> page faults in <paramref name="seconds"/>.</summary>
    internal static string FormatWindowLine(long faults, double seconds, string span) =>
        string.Create(CultureInfo.InvariantCulture, $"PERF host: {faults} page faults {span} ({faults / Math.Max(0.001, seconds):F0}/s, whole process)");

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCounters
    {
        public uint Size;
        public uint PageFaultCount;
        public nuint PeakWorkingSetSize;
        public nuint WorkingSetSize;
        public nuint QuotaPeakPagedPoolUsage;
        public nuint QuotaPagedPoolUsage;
        public nuint QuotaPeakNonPagedPoolUsage;
        public nuint QuotaNonPagedPoolUsage;
        public nuint PagefileUsage;
        public nuint PeakPagefileUsage;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Timespec
    {
        public nint Seconds;
        public nint Nanoseconds;
    }

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentThread();

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();

    [LibraryImport("kernel32.dll")]
    private static partial int QueryThreadCycleTime(nint thread, ulong* cycles);

    [LibraryImport("psapi.dll")]
    private static partial int GetProcessMemoryInfo(nint process, ProcessMemoryCounters* counters, uint size);

    [LibraryImport("libc")]
    private static partial int clock_gettime(int clock, Timespec* time);
}
