using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// "PERF clusters": how long each thread was ready without a host core and how many times it got one (the second and
/// third fields of /proc/self/task/TID/schedstat). A thread slow because the host runs others in its place looks, by
/// its CPU time alone, as one with little to do.
/// </summary>
public sealed class HostClustersWaitTests : IDisposable
{
    /// <summary>A thread id past every system's largest: no thread of this process has it.</summary>
    private const int ThreadId = 900_000_001;

    private const string Name = "waiting thread";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-waits-" + Guid.NewGuid().ToString("N"));
    private readonly ClusterSampler _sampler;

    public HostClustersWaitTests()
    {
        _sampler = new ClusterSampler(Path.Combine(_root, "task"), Path.Combine(_root, "cpu"));
        string clock = Path.Combine(_root, "cpu", "cpu0", "cpufreq");
        Directory.CreateDirectory(clock);
        File.WriteAllText(Path.Combine(clock, "cpuinfo_max_freq"), "2000000\n");
        File.WriteAllText(Path.Combine(clock, "scaling_cur_freq"), "1000000\n");
    }

    public void Dispose()
    {
        Directory.Delete(_root, true);
    }

    /// <summary>One sample with the thread's schedstat holding <paramref name="schedstat"/>.</summary>
    private void Sample(string schedstat)
    {
        string directory = Path.Combine(_root, "task", ThreadId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "schedstat"), schedstat);
        File.WriteAllText(Path.Combine(directory, "stat"), $"{ThreadId} ({Name}) R {string.Join(' ', Enumerable.Repeat(0, 49))}\n");
        _sampler.Sample(new Dictionary<int, string> { [ThreadId] = Name });
    }

    [Fact]
    public void TheTimeReadyWithoutACoreAndTheTurnsOfTheWindowAreShown()
    {
        Sample("10000000 1000000 5\n");
        Sample("30000000 13500000 12\n");
        Assert.Contains($"{Name} 2% [2000 MHz cores 100% at 1000/2000 MHz] ready without a core 12.5 ms, 7 turns;", _sampler.Window.Line(1.0));

        // the next window starts from zero, not from the thread's totals
        _sampler.Window.Clear();
        Sample("40000000 15500000 14\n");
        Assert.Contains("ready without a core 2.0 ms, 2 turns;", _sampler.Window.Line(1.0));
    }

    /// <summary>A thread that waited the whole window has no CPU time and is the one to see.</summary>
    [Fact]
    public void AThreadThatOnlyWaitedIsShown()
    {
        Sample("10000000 0 5\n");
        Sample("10000000 150000000 5\n");
        Assert.Contains($"{Name} 0% ready without a core 150.0 ms, 0 turns;", _sampler.Window.Line(1.0));
    }

    /// <summary>A system without those fields: the line as before, and nothing that looks like "it never waited".</summary>
    [Theory]
    [InlineData("10000000\n", "30000000\n")]
    [InlineData("10000000 5\n", "30000000 9\n")]
    [InlineData("10000000 x 5\n", "30000000 x 9\n")]
    [InlineData("10000000\n", "30000000 9 9\n")] // the fields came later: nothing to subtract from
    public void WithFewerFieldsOnlyTheCpuIsShown(string first, string second)
    {
        Sample(first);
        Sample(second);
        string? line = _sampler.Window.Line(1.0);
        Assert.Contains($"{Name} 2% [2000 MHz cores 100% at 1000/2000 MHz];", line);
        Assert.DoesNotContain("ms, ", line);
    }

    /// <summary>No schedstat at all (or an empty one): no line, and the file is not read again.</summary>
    [Fact]
    public void WithoutSchedstatThereIsNoLine()
    {
        var names = new Dictionary<int, string> { [ThreadId] = Name };
        _sampler.Sample(names);
        _sampler.Sample(names);
        Assert.Null(_sampler.Window.Line(1.0));
        Assert.Equal(1, _sampler.FailedReads);
    }
}
