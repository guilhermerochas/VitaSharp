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

/// <summary>The sampler reads a thread that ended at most once: names of ended threads can stay in
/// <see cref="NativeThread.Names"/>, and reading each of them again every 200 ms threw ~90 exceptions a second on the
/// phone. The system reuses thread ids: a new thread that registers with the id is measured, whatever its name.</summary>
public sealed class ClusterSamplerTests : IDisposable
{
    private const string Name = "cluster sampler test";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-clusters-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    /// <summary>Thread <paramref name="id"/> is alive on core 0 and has run <paramref name="runMs"/> ms.</summary>
    private void Alive(int id, long runMs)
    {
        string directory = Path.Combine(_root, "task", id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "schedstat"), $"{runMs * 1_000_000} 0 1\n");
        File.WriteAllText(Path.Combine(directory, "stat"), $"{id} ({Name}) R {string.Join(' ', Enumerable.Repeat(0, 49))}\n");
        string clock = Path.Combine(_root, "cpu", "cpu0", "cpufreq");
        Directory.CreateDirectory(clock);
        File.WriteAllText(Path.Combine(clock, "cpuinfo_max_freq"), "2000000\n");
        File.WriteAllText(Path.Combine(clock, "scaling_cur_freq"), "1000000\n");
    }

    /// <summary>Runs <paramref name="body"/> on a thread of its own, whose id and names no other test uses.</summary>
    private static void OnOwnThread(Action<int> body)
    {
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                NativeThread.Register(Name);
                body(NativeThread.CurrentId());
            }
            catch (Exception e)
            {
                failure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e);
            }
            finally
            {
                NativeThread.Unregister(Name);
            }
        });
        thread.Start();
        thread.Join();
        failure?.Throw();
    }

    private ClusterSampler NewSampler() => new(Path.Combine(_root, "task"), Path.Combine(_root, "cpu"));

    [Fact]
    public void AnEndedThreadIsReadOnce() => OnOwnThread(id =>
    {
        var names = new Dictionary<int, string> { [id] = Name };
        ClusterSampler sampler = NewSampler();
        Alive(id, 10);
        sampler.Sample(names);
        Alive(id, 30);
        sampler.Sample(names);
        Assert.Contains($"{Name} 2% [2000 MHz cores 100% at 1000/2000 MHz]", sampler.Window.Line(1.0));
        Assert.Equal(0, sampler.FailedReads);

        Directory.Delete(Path.Combine(_root, "task"), true);
        for (int sample = 0; sample < 50; sample++)
        {
            sampler.Sample(names);
        }

        Assert.Equal(1, sampler.FailedReads);
    });

    [Fact]
    public void ANewThreadWithAnEndedThreadsIdIsMeasured() => OnOwnThread(id =>
    {
        var names = new Dictionary<int, string> { [id] = Name };
        ClusterSampler sampler = NewSampler();
        sampler.Sample(names);
        sampler.Sample(names);
        Assert.Null(sampler.Window.Line(1.0));

        NativeThread.Register(Name); // the new thread: same id, even the same name
        Alive(id, 10);
        sampler.Sample(names);
        Alive(id, 50);
        sampler.Sample(names);
        Assert.Contains($"{Name} 4% ", sampler.Window.Line(1.0));
    });

    [Fact]
    public void AnIdReusedBetweenTwoSamplesStartsFromTheNewThreadsTime() => OnOwnThread(id =>
    {
        var names = new Dictionary<int, string> { [id] = Name };
        ClusterSampler sampler = NewSampler();
        Alive(id, 10);
        sampler.Sample(names);
        NativeThread.Register(Name);
        Alive(id, 500);
        sampler.Sample(names);
        Assert.Null(sampler.Window.Line(1.0)); // no time of the new thread measured yet
        Alive(id, 520);
        sampler.Sample(names);
        Assert.Contains($"{Name} 2% ", sampler.Window.Line(1.0));
    });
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
