using System.Diagnostics;
using System.Globalization;
using System.Text;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Gpu;

/// <summary>
/// What the Linux scheduler says about the GPU worker thread so far, read only when a PERF window line is written
/// (never per command or per frame): its time ready to run without a core (/proc/self/task/TID/schedstat, second field)
/// and its context switches (/proc/self/task/TID/status, voluntary_ctxt_switches and nonvoluntary_ctxt_switches). The
/// difference of two readings splits the worker's time off its CPU. Linux and Android only: Windows, macOS and a kernel
/// without those files give an unavailable reading, and the line says so.
/// </summary>
public readonly record struct GpuWorkerSchedule(bool Available, int Tid, long WaitNs, long Voluntary, long Involuntary)
{
    /// <summary>A reading of the running worker; unavailable outside Linux and Android.</summary>
    public static GpuWorkerSchedule Read() => OperatingSystem.IsLinux() || OperatingSystem.IsAndroid()
        ? Read("/proc/self/task", GpuWorkerMeter.WorkerTid)
        : default;

    /// <summary>A reading of thread <paramref name="tid"/> under <paramref name="taskRoot"/> (/proc/self/task, or a
    /// test's folder); unavailable when a file is missing or does not have the fields.</summary>
    internal static GpuWorkerSchedule Read(string taskRoot, int tid)
    {
        if (tid <= 0)
        {
            return default;
        }

        try
        {
            string directory = Path.Combine(taskRoot, tid.ToString(CultureInfo.InvariantCulture));
            byte[] schedstat = Encoding.ASCII.GetBytes(File.ReadAllText(Path.Combine(directory, "schedstat")));
            string status = File.ReadAllText(Path.Combine(directory, "status"));
            if (!HostClusters.TryWait(schedstat, out long waitNs, out _)
                || !TryStatusValue(status, "voluntary_ctxt_switches:", out long voluntary)
                || !TryStatusValue(status, "nonvoluntary_ctxt_switches:", out long involuntary))
            {
                return default;
            }

            return new GpuWorkerSchedule(true, tid, waitNs, voluntary, involuntary);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return default;
        }
    }

    /// <summary>The number of the status line that starts with <paramref name="name"/>.</summary>
    private static bool TryStatusValue(string status, string name, out long value)
    {
        foreach (ReadOnlySpan<char> line in status.AsSpan().EnumerateLines())
        {
            if (line.StartsWith(name, StringComparison.Ordinal))
            {
                return long.TryParse(line[name.Length..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
            }
        }

        value = 0;
        return false;
    }

    /// <summary>
    /// "off its CPU in commands X ms/frame: ready without a core Y, blocked Z, voluntary switches N/frame, involuntary
    /// M/frame" for the <paramref name="worker"/> window of <paramref name="frames"/> frames between the readings
    /// <paramref name="before"/> and <paramref name="now"/>. X is the time in commands minus the worker's CPU; Y and the
    /// switches are the whole thread's (the kernel does not know the commands), so Z = X - Y (not below 0) is the least
    /// the worker was blocked inside commands.
    /// </summary>
    internal static string Describe(in GpuWorkerSchedule before, in GpuWorkerSchedule now, in GpuWorkerMeter.Snapshot worker, long frames)
    {
        if (!before.Available || !now.Available || before.Tid != now.Tid)
        {
            return "off its CPU in commands: not available on this system";
        }

        double count = Math.Max(1, frames);
        double offCpu = Math.Max(0, (worker.Ticks * 1000.0 / Stopwatch.Frequency - worker.CpuNs / 1e6) / count);
        double ready = (now.WaitNs - before.WaitNs) / 1e6 / count;
        double blocked = Math.Max(0, offCpu - ready);
        return string.Create(CultureInfo.InvariantCulture,
            $"off its CPU in commands {offCpu:F1} ms/frame: ready without a core {ready:F1}, blocked {blocked:F1}, voluntary switches {(now.Voluntary - before.Voluntary) / count:F1}/frame, involuntary {(now.Involuntary - before.Involuntary) / count:F1}/frame");
    }
}
