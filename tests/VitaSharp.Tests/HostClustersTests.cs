using System.Text;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// The F8 line "PERF clusters" (Util/HostClusters.cs): which core cluster each busy host thread ran on and at what clock.
/// The phone's shell script read the core from /proc/PID/task/TID/stat with cut and gave -1 for the GPU worker: its
/// name has a space. The core is counted after the last ')' of the name, and each cluster's share and average clock
/// come from the run time charged to it.
/// </summary>
public sealed class HostClustersTests
{
    /// <summary>A stat line of a thread named "GPU worker" last on core 6 (field 39).</summary>
    private static byte[] Stat(string name, int core)
    {
        var fields = new StringBuilder($"1234 ({name}) R");
        for (int field = 4; field <= 52; field++)
        {
            fields.Append(' ').Append(field == 39 ? core : field);
        }

        return Encoding.ASCII.GetBytes(fields.Append('\n').ToString());
    }

    [Fact]
    public void TheCoreIsReadAfterAThreadNameWithSpacesAndParentheses()
    {
        Assert.True(HostClusters.TryCore(Stat("GPU worker", 6), out int core));
        Assert.Equal(6, core);
        Assert.True(HostClusters.TryCore(Stat("a (b) c", 1), out core));
        Assert.Equal(1, core);
        Assert.False(HostClusters.TryCore(Encoding.ASCII.GetBytes("1234 (short) R 1 2 3\n"), out _));
        Assert.True(HostClusters.TryRunNs(Encoding.ASCII.GetBytes("123456789 2000 17\n"), out long ns));
        Assert.Equal(123456789, ns);
    }

    [Fact]
    public void EachClusterGetsItsShareOfTheThreadsCpuAndItsAverageClock()
    {
        var window = new ClusterWindow();
        window.Add("GPU worker", 2_200_000, 30_000_000, 1_500_000); // 30 ms on a big core at 1.5 GHz
        window.Add("GPU worker", 2_200_000, 10_000_000, 2_200_000); // 10 ms there at 2.2 GHz
        window.Add("GPU worker", 1_400_000, 10_000_000, 1_400_000); // 10 ms on a little core
        window.Add("main", 1_400_000, 5_000_000, 1_000_000);
        string? line = window.Line(1.0);
        Assert.NotNull(line);
        Assert.Contains("GPU worker 5% [2200 MHz cores 80% at 1675/2200 MHz] [1400 MHz cores 20% at 1400/1400 MHz];", line);
        Assert.True(line.IndexOf("GPU worker", StringComparison.Ordinal) < line.IndexOf("main", StringComparison.Ordinal)); // busiest first
        window.Clear();
        Assert.Null(window.Line(1.0)); // a new window starts empty
    }
}

/// <summary>The PERF worker line (VITASHARP_WORKER_PROF=1) gives the worker's CPU outside Execute: ~6 ms a frame of the
/// phone's GPU worker had no owner in the line (its whole-thread CPU less the CPU in Execute).</summary>
public sealed class WorkerCpuOutsideExecuteTests
{
    [Fact]
    public void TheCpuOutsideExecuteIsTheThreadsCpuLessTheCpuInExecute()
    {
        Assert.Equal(6_000_000, VitaSharp.Renderer.Vulkan.VulkanRenderer.CpuOutsideExecute(1_000_000, 29_000_000, 22_000_000));
        Assert.Equal(0, VitaSharp.Renderer.Vulkan.VulkanRenderer.CpuOutsideExecute(0, 0, 5)); // no present measured yet
    }
}
