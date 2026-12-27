using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace VitaSharp.Core.Util;

/// <summary>
/// "PERF window": the host GPU time per presented frame (<see cref="GpuBusy"/>) and the load of the whole machine
/// (every logical CPU, all processes) and of this process, since the previous line of the same window. The PERF gpu
/// line averages the GPU over the whole run (the boot and the loads in it), and a run on a machine busy with other work
/// (builds, another emulator) looks like an emulator slowdown unless the log says how loaded the machine was.
/// Each user keeps its own window (the desktop's periodic line, the Android periodic summary, the F8 capture's
/// context.txt), so one reader does not reset another's.
/// </summary>
public sealed class PerfWindow
{
    /// <summary>One sample: frames presented, GPU nanoseconds, machine CPU time (busy and total, in the platform's
    /// units; -1 when unknown), this process's CPU time and the time it was taken.</summary>
    internal readonly record struct Mark(long Frame, long Timestamp, long GpuNanos, long MachineBusy, long MachineTotal, double ProcessCpuMs,
        Gpu.GpuWorkerMeter.Snapshot Worker = default, Gpu.GpuWorkerSchedule? Schedule = null);

    private Mark? _previous;

    /// <summary>The line since the previous call of this window (null on the first one).</summary>
    public string? Line(long frame)
    {
        Mark now = Take(frame);
        string? line = _previous is { } before ? Format(before, now, Environment.ProcessorCount) : null;
        _previous = now;
        return line != null && GpuClocks.Describe() is { } clocks ? $"{line}; {clocks}" : line;
    }

    private static Mark Take(long frame)
    {
        long busy = -1;
        long total = -1;
        if (MachineCpuTimes(out long machineBusy, out long machineTotal))
        {
            busy = machineBusy;
            total = machineTotal;
        }

        double processMs = 0;
        try
        {
            processMs = Process.GetCurrentProcess().TotalProcessorTime.TotalMilliseconds;
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException or PlatformNotSupportedException)
        {
        }

        return new Mark(frame, Stopwatch.GetTimestamp(), GpuBusy.Nanos, busy, total, processMs, Gpu.GpuWorkerMeter.Snapshot.Now(),
            Gpu.GpuWorkerSchedule.Read());
    }

    /// <summary>The line from two samples (pure, unit-tested). <paramref name="cpus"/>: logical CPUs of the machine.</summary>
    internal static string Format(Mark before, Mark now, int cpus)
    {
        CultureInfo inv = CultureInfo.InvariantCulture;
        long frames = now.Frame - before.Frame;
        double seconds = Math.Max(1e-9, (now.Timestamp - before.Timestamp) / (double)Stopwatch.Frequency);
        double gpuMs = (now.GpuNanos - before.GpuNanos) / 1e6;
        string gpu = now.GpuNanos == 0
            ? "GPU no timestamps"
            : frames > 0
                ? string.Format(inv, "GPU {0:F2} ms/frame (busy {1:F0}% of the time)", gpuMs / frames, 100.0 * gpuMs / (seconds * 1000.0))
                : string.Format(inv, "GPU {0:F0} ms, no frame presented", gpuMs);
        long machineTotal = now.MachineTotal - before.MachineTotal;
        string machine = before.MachineTotal < 0 || now.MachineTotal < 0 || machineTotal <= 0
            ? "machine cpu unknown"
            : string.Format(inv, "machine cpu {0:F0}%", 100.0 * (now.MachineBusy - before.MachineBusy) / machineTotal);
        double processPercent = 100.0 * (now.ProcessCpuMs - before.ProcessCpuMs) / (seconds * 1000.0 * Math.Max(1, cpus));
        Gpu.GpuWorkerMeter.Snapshot worker = now.Worker.Since(before.Worker);
        // the GPU worker's host time by kind of command and its own CPU (none counted: a reading without a renderer)
        string workerSplit = worker.IsEmpty || frames <= 0 ? "" : "; " + worker.Describe(frames);
        // why the worker was off its CPU inside those commands (a sample taken without asking the system has no reading)
        if (workerSplit.Length > 0 && now.Schedule is { } schedule)
        {
            workerSplit += "; " + Gpu.GpuWorkerSchedule.Describe(before.Schedule.GetValueOrDefault(), schedule, worker, frames);
        }

        return string.Format(inv, "PERF window (frames {0}-{1}, {2:F1} s): {3}; {4} of {5} logical CPUs, this process {6:F0}%{7}",
            before.Frame, now.Frame, seconds, gpu, machine, cpus, processPercent, workerSplit);
    }

    /// <summary>The machine's CPU time so far, summed over every logical CPU: <paramref name="busy"/> (not idle) and
    /// <paramref name="total"/>, in the platform's units (only their ratio and differences mean something). False where
    /// the platform does not say.</summary>
    internal static bool MachineCpuTimes(out long busy, out long total)
    {
        busy = 0;
        total = 0;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                // kernel time includes the idle time
                if (!GetSystemTimes(out long idle, out long kernel, out long user))
                {
                    return false;
                }

                total = kernel + user;
                busy = total - idle;
                return true;
            }

            if (OperatingSystem.IsLinux() || OperatingSystem.IsAndroid())
            {
                // Android 8+ refuses /proc/stat to apps (SELinux): the line then says "unknown"
                using var reader = new StreamReader("/proc/stat");
                return reader.ReadLine() is { } first && ParseProcStat(first, out busy, out total);
            }

            if (OperatingSystem.IsMacOS())
            {
                return MacHostCpuTimes(out busy, out total);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
        {
        }

        return false;
    }

    /// <summary>The first line of /proc/stat ("cpu  user nice system idle iowait irq softirq steal ..."), in clock
    /// ticks: busy is everything but idle and iowait.</summary>
    internal static bool ParseProcStat(string line, out long busy, out long total)
    {
        busy = 0;
        total = 0;
        string[] fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 6 || fields[0] != "cpu")
        {
            return false;
        }

        long idle = 0;
        // guest and guest_nice (fields 9 and 10) are already counted in user and nice
        int count = Math.Min(fields.Length, 9);
        for (int i = 1; i < count; i++)
        {
            if (!long.TryParse(fields[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out long value))
            {
                return false;
            }

            total += value;
            if (i is 4 or 5)
            {
                idle += value;
            }
        }

        busy = total - idle;
        return true;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out long idleTime, out long kernelTime, out long userTime);

    private const int HostCpuLoadInfo = 3;

    [DllImport("/usr/lib/libSystem.dylib")]
    private static extern uint mach_host_self();

    [DllImport("/usr/lib/libSystem.dylib")]
    private static extern unsafe int host_statistics(uint host, int flavor, uint* info, ref uint count);

    /// <summary>macOS: host_statistics(HOST_CPU_LOAD_INFO), ticks in user, system, idle and nice of every CPU.</summary>
    private static unsafe bool MacHostCpuTimes(out long busy, out long total)
    {
        uint* ticks = stackalloc uint[4];
        uint count = 4;
        busy = 0;
        total = 0;
        if (host_statistics(mach_host_self(), HostCpuLoadInfo, ticks, ref count) != 0)
        {
            return false;
        }

        total = (long)ticks[0] + ticks[1] + ticks[2] + ticks[3];
        busy = total - ticks[2];
        return true;
    }
}
