using System.Globalization;

namespace VitaSharp.Core.Util;

/// <summary>
/// What the memory did while the emulation was paused, for the "Emulation resumed" line. FIFA 13 on the phone
/// (01/01/2027), back from another app: 140 MB of managed allocations (92% large objects) in the window of the resume
/// and young GCs of 110-132 ms right after it (20-30 ms before), 4-14 times slower for the same bytes promoted; the log
/// could not say whether the memory was allocated during the pause or after it, nor whether Android had swapped the
/// process's pages out while it was in the background (a GC that touches swapped pages waits for each one to come
/// back). The line gives the managed allocations and GCs during the pause and, on Linux and Android, the process's
/// major page faults and swapped-out memory (/proc/self/stat field 12, /proc/self/status VmSwap).
/// </summary>
public static class PauseMemory
{
    /// <summary>One sample: managed bytes allocated so far, the heap now, the GC counts, the major page faults so far
    /// and the swapped-out memory (kB); -1 where the system does not say.</summary>
    internal readonly record struct Sample(long AllocatedBytes, long HeapBytes, int Gen0, int Gen1, int Gen2, long MajorFaults, long SwapKb);

    /// <summary>The sample now (reads two small /proc files on Linux and Android).</summary>
    internal static Sample Take()
    {
        long faults = -1;
        long swapKb = -1;
        if (OperatingSystem.IsLinux() || OperatingSystem.IsAndroid())
        {
            try
            {
                faults = MajorFaults(File.ReadAllText("/proc/self/stat"));
                swapKb = SwapKb(File.ReadAllText("/proc/self/status"));
            }
            catch (IOException)
            {
                // the line leaves the process part out
            }
            catch (UnauthorizedAccessException)
            {
                // the same
            }
        }

        return new Sample(GC.GetTotalAllocatedBytes(), GC.GetTotalMemory(false), GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2), faults, swapKb);
    }

    /// <summary>The part of the resume line (pure, unit-tested).</summary>
    internal static string Describe(Sample atPause, Sample now)
    {
        CultureInfo inv = CultureInfo.InvariantCulture;
        string line = string.Format(inv, "; during the pause: managed allocations +{0:F1} MB, heap {1} -> {2} MB, GCs gen0 +{3} gen1 +{4} gen2 +{5}",
            (now.AllocatedBytes - atPause.AllocatedBytes) / 1048576.0, atPause.HeapBytes >> 20, now.HeapBytes >> 20,
            now.Gen0 - atPause.Gen0, now.Gen1 - atPause.Gen1, now.Gen2 - atPause.Gen2);
        if (atPause.MajorFaults < 0 || now.MajorFaults < 0 || atPause.SwapKb < 0 || now.SwapKb < 0)
        {
            return line;
        }

        return line + string.Format(inv, "; process: major page faults +{0}, swapped out {1} -> {2} MB",
            now.MajorFaults - atPause.MajorFaults, atPause.SwapKb / 1024, now.SwapKb / 1024);
    }

    /// <summary>Field 12 (majflt) of /proc/self/stat; -1 when it cannot be read. The command name (field 2) is in
    /// parentheses and may hold spaces: the fields are counted after the last ')'.</summary>
    internal static long MajorFaults(string stat)
    {
        int end = stat.LastIndexOf(')');
        if (end < 0 || end + 2 >= stat.Length)
        {
            return -1;
        }

        // the fields after the name start at field 3 (state): majflt, field 12, is the tenth
        string[] fields = stat[(end + 2)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return fields.Length > 9 && long.TryParse(fields[9], NumberStyles.Integer, CultureInfo.InvariantCulture, out long faults) ? faults : -1;
    }

    /// <summary>VmSwap of /proc/self/status in kB; -1 when the line is missing.</summary>
    internal static long SwapKb(string status)
    {
        foreach (string line in status.Split('\n'))
        {
            if (!line.StartsWith("VmSwap:", StringComparison.Ordinal))
            {
                continue;
            }

            string[] parts = line["VmSwap:".Length..].Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            return parts.Length > 0 && long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out long kb) ? kb : -1;
        }

        return -1;
    }
}
