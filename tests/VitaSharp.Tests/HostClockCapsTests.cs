using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>The clock a warm phone still allows its cores (Util/HostClockCaps.cs): each step down or up is told once.</summary>
public sealed class HostClockCapsTests : IDisposable
{
    private static readonly DateTime s_at = new(2026, 12, 13, 22, 5, 7);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-clockcaps-" + Guid.NewGuid().ToString("N"));

    public HostClockCapsTests()
    {
        Policy("policy0", 2000000, 2000000);
        Policy("policy6", 2200000, 2200000);
    }

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
    }

    private void Policy(string name, long highest, long cap)
    {
        string policy = Directory.CreateDirectory(Path.Combine(_root, name)).FullName;
        File.WriteAllText(Path.Combine(policy, "cpuinfo_max_freq"), highest + "\n");
        File.WriteAllText(Path.Combine(policy, "scaling_max_freq"), cap + "\n");
    }

    [Fact]
    public void AStepIsToldOnceWithItsGroup()
    {
        var caps = new HostClockCaps(_root);
        Assert.Null(caps.Poll(s_at));
        Policy("policy6", 2200000, 1500000);
        Assert.Equal("PERF clock cap: policy6 2200 -> 1500 MHz (of 2200)", caps.Poll(s_at));
        Assert.Null(caps.Poll(s_at.AddSeconds(1)));
        Assert.Equal("PERF clock caps: policy0 2000 of 2000 MHz, policy6 1500 of 2200 MHz; 1 changes: 22:05:07 policy6 2200 -> 1500 MHz", caps.Describe());
    }

    [Fact]
    public void TheSharesAreThoseOfTheFastestCores()
    {
        Policy("policy6", 2200000, 1100000); // the phone was warm before the session
        var caps = new HostClockCaps(_root);
        Assert.Equal((1.0, 0.5), caps.FastestShares());
        Policy("policy6", 2200000, 2200000);
        caps.Poll(s_at);
        Assert.Equal((1.0, 1.0), caps.FastestShares());
        Policy("policy0", 2000000, 1000000); // only the slow cores
        caps.Poll(s_at);
        Assert.Equal((1.0, 1.0), caps.FastestShares());
        Policy("policy6", 2200000, 1100000);
        caps.Poll(s_at);
        Assert.Equal((0.5, 0.5), caps.FastestShares());
        Assert.Equal((null, null), new HostClockCaps(Path.Combine(_root, "none")).FastestShares()); // not 100%: no data
    }

    [Fact]
    public void GroupsThatChangeTogetherShareALine()
    {
        var caps = new HostClockCaps(_root);
        Policy("policy0", 2000000, 1800000);
        Policy("policy6", 2200000, 1800000);
        Assert.Equal("PERF clock cap: policy0 2000 -> 1800 MHz (of 2000), policy6 2200 -> 1800 MHz (of 2200)", caps.Poll(s_at));
    }

    [Fact]
    public void AFileThatCannotBeReadIsNoStep()
    {
        var caps = new HostClockCaps(_root);
        string path = Path.Combine(_root, "policy6", "scaling_max_freq");
        File.Delete(path);
        Assert.Null(caps.Poll(s_at));
        File.WriteAllText(path, "not a number");
        Assert.Null(caps.Poll(s_at));
        Policy("policy6", 2200000, 2200000);
        Assert.Null(caps.Poll(s_at));
    }

    [Fact]
    public void AHostWithoutTheFilesSaysNothing()
    {
        var caps = new HostClockCaps(Path.Combine(_root, "none"));
        Assert.Null(caps.Poll(s_at));
        Assert.Equal("", caps.Describe());
    }

    [Fact]
    public void TheReportKeepsTheLastSteps()
    {
        var caps = new HostClockCaps(_root);
        for (int step = 0; step < 100; step++)
        {
            Policy("policy6", 2200000, step % 2 == 0 ? 1500000 : 1800000);
            Assert.NotNull(caps.Poll(s_at.AddSeconds(step)));
        }

        string line = caps.Describe();
        Assert.Contains("; 100 changes: ", line);
        Assert.Equal(64, line.Split(" -> ").Length - 1);
        Assert.EndsWith("22:06:46 policy6 1500 -> 1800 MHz", line);
    }
}
