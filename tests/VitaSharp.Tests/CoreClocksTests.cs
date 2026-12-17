using VitaSharp.Core.Capture;
using VitaSharp.Core.Util;
using VitaSharp.Mobile.Core.Performance;

namespace VitaSharp.Tests;

/// <summary>
/// "PERF clocks" (Util/CoreClocks.cs): a warm phone lowered its clocks from 2000 to 1700 MHz and the log said "fast cores
/// allowed 100%", because the app could not read the limit. The ceiling comes from the clocks the busy cores reach; a
/// light scene, whose clocks fall by themselves, is no limit, and without any clock it is unknown.
/// </summary>
public sealed class CoreClocksTests : IDisposable
{
    /// <summary>A thread id past every system's largest, so that no thread of this process has it.</summary>
    private const int ThreadId = 900_000_101;

    private static readonly DateTime s_start = new(2026, 12, 17, 1, 30, 0);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-clocks-" + Guid.NewGuid().ToString("N"));
    private readonly ClusterSampler _sampler;
    private readonly long[] _runNs = new long[8];
    private int _second;

    public CoreClocksTests()
    {
        _sampler = new ClusterSampler(Path.Combine(_root, "task"), Path.Combine(_root, "cpu"));
    }

    public void Dispose()
    {
        _sampler.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    /// <summary>For <paramref name="seconds"/>, a sample each second: thread N runs <paramref name="busy"/> of the time on
    /// core N of <paramref name="cores"/>, at the clock given. A maximum of 0: the system gives no clock files.</summary>
    private void Play(int seconds, double busy, params (int Core, int MaxMhz, int Mhz)[] cores)
    {
        var names = new Dictionary<int, string>();
        for (int second = 0; second < seconds; second++)
        {
            for (int thread = 0; thread < cores.Length; thread++)
            {
                (int core, int maxMhz, int mhz) = cores[thread];
                int id = ThreadId + thread;
                names[id] = "thread " + thread;
                _runNs[thread] += (long)(busy * 1e9);
                string task = Directory.CreateDirectory(Path.Combine(_root, "task", id.ToString(System.Globalization.CultureInfo.InvariantCulture))).FullName;
                File.WriteAllText(Path.Combine(task, "schedstat"), $"{_runNs[thread]} 0 1\n");
                File.WriteAllText(Path.Combine(task, "stat"), $"{id} (t) R {string.Join(' ', Enumerable.Repeat(0, 35))} {core} 0 0\n");
                if (maxMhz > 0)
                {
                    string clock = Directory.CreateDirectory(Path.Combine(_root, "cpu", "cpu" + core, "cpufreq")).FullName;
                    File.WriteAllText(Path.Combine(clock, "cpuinfo_max_freq"), maxMhz + "000\n");
                    File.WriteAllText(Path.Combine(clock, "scaling_cur_freq"), mhz + "000\n");
                }
            }

            _sampler.Sample(names, _second, s_start.AddSeconds(_second));
            _second++;
        }
    }

    private string Line() => _sampler.Clocks.Line(capture: false);

    [Fact]
    public void AFallUnderLoadIsToldWithItsTimeAndShare()
    {
        Play(21, 0.8, (6, 2200, 2000), (0, 2000, 1800));
        Assert.Equal((1.0, 2000 / 2200.0), _sampler.Clocks.FastestShares());
        Play(15, 0.8, (6, 2200, 1700), (0, 2000, 1600));
        (double? ofSession, double? ofHardware) = _sampler.Clocks.FastestShares();
        Assert.Equal(0.85, ofSession!.Value, 6);
        Assert.Equal(1700 / 2200.0, ofHardware!.Value, 6);
        _sampler.Clocks.SetHeadroom(0.714, s_start.AddSeconds(20));
        Assert.Equal(
            "PERF clocks (what the cores reached since the last line): cores 6 highest 2000 of 2200 MHz, average 1871, ceiling 1700 (2000 -> 1700 at 01:30:21, 1 changes);"
            + " cores 0 highest 1800 of 2000 MHz, average 1714, ceiling 1600 (1800 -> 1600 at 01:30:21, 1 changes); thermal headroom 0.71 at 01:30:20 (1.0 = severe throttling)",
            Line());
    }

    [Fact]
    public void TheLimitsLineHasTheFallAndTheNoticeStaysQuiet()
    {
        Play(21, 0.8, (6, 2200, 2000));
        Play(15, 0.8, (6, 2200, 1700));
        (double? ofSession, double? ofHardware) = _sampler.Clocks.FastestShares();
        var notice = new HeatNotice();
        for (int second = 0; second <= 120; second += 2)
        {
            // as slow as a phone held by heat, but the limit is only seen from the clocks
            Assert.False(notice.Sample(new HeatSample(second, second * 30, 60, ofSession, ofHardware, 2, false, false, ClockObserved: true), true, s_start));
        }

        Assert.Contains("fast cores reach 85% of this session's highest and 77% of their maximum", notice.Describe(), StringComparison.Ordinal);
        Assert.Contains("fast cores held 120 s", notice.Describe(), StringComparison.Ordinal);
    }

    [Fact]
    public void WithoutAnyClockItIsUnknownAndNeverFullSpeed()
    {
        Play(40, 0.8, (6, 0, 0));
        Assert.Equal((null, null), _sampler.Clocks.FastestShares());
        Assert.Equal("PERF clocks (what the cores reached since the last line): unknown, the system tells no clock; thermal headroom unknown", Line());
        var notice = new HeatNotice();
        notice.Sample(new HeatSample(1, 60, 60, null, null, 0, false, false, ClockObserved: true), true, s_start);
        Assert.Contains("fast cores allowed unknown, speed", notice.Describe(), StringComparison.Ordinal);
        Assert.DoesNotContain("100%", notice.Describe(), StringComparison.Ordinal);
    }

    [Fact]
    public void ClocksThatFallWithLittleToDoAreNoLimit()
    {
        Play(21, 0.8, (6, 2200, 2000));
        Play(120, 0.3, (6, 2200, 1000)); // a menu
        Assert.Equal((1.0, 2000 / 2200.0), _sampler.Clocks.FastestShares());
        Assert.Contains("ceiling 2000;", Line(), StringComparison.Ordinal);
    }

    [Fact]
    public void ClocksThatGoUpAndDownUnderLoadAreNoLimit()
    {
        Play(21, 0.8, (6, 2200, 2000));
        for (int round = 0; round < 20; round++) // a lighter scene: the clock follows the work
        {
            Play(1, 0.7, (6, 2200, 1200));
            Play(1, 0.7, (6, 2200, 1500));
            Play(1, 0.7, (6, 2200, 1700));
            Play(1, 0.7, (6, 2200, 1350));
        }

        Assert.Contains("ceiling 2000;", Line(), StringComparison.Ordinal);
    }

    [Fact]
    public void AShortDipIsNoLimitAndAHigherClockRaisesItAtOnce()
    {
        Play(21, 0.8, (6, 2200, 2000));
        Play(8, 0.8, (6, 2200, 1700));
        Play(1, 0.8, (6, 2200, 2000));
        Play(8, 0.8, (6, 2200, 1700));
        Assert.Equal(1.0, _sampler.Clocks.FastestShares().OfSession);
        Play(1, 0.1, (6, 2200, 2200));
        Assert.Equal((1.0, 1.0), _sampler.Clocks.FastestShares());
        Assert.Contains("ceiling 2200 (2000 -> 2200 at 01:30:38, 1 changes);", Line(), StringComparison.Ordinal);
    }

    [Fact]
    public void BeforeABusyStretchTheCeilingIsUnknown()
    {
        Play(60, 0.3, (6, 2200, 1000));
        Assert.Equal((null, null), _sampler.Clocks.FastestShares());
        Assert.Contains("cores 6 highest 1000 of 2200 MHz, average 1000, ceiling unknown;", Line(), StringComparison.Ordinal);
    }

    [Fact]
    public void ASystemWithOneGroupOfCoresHasOneCeiling()
    {
        Play(21, 0.8, (0, 3000, 3000), (1, 3000, 3000), (3, 3000, 3000));
        Assert.Contains("cores 0-1,3 highest 3000 of 3000 MHz, average 3000, ceiling 3000;", Line(), StringComparison.Ordinal);
        Assert.Equal((1.0, 1.0), _sampler.Clocks.FastestShares());
    }

    [Fact]
    public void TheSharesOfThreeGroupsAreThoseOfTheFastest()
    {
        Play(21, 0.8, (0, 1800, 1800), (4, 2400, 2400), (7, 3000, 3000));
        Play(15, 0.8, (0, 1800, 900), (4, 2400, 1200), (7, 3000, 3000));
        Assert.Equal((1.0, 1.0), _sampler.Clocks.FastestShares());
        Play(15, 0.8, (0, 1800, 900), (4, 2400, 1200), (7, 3000, 1500));
        Assert.Equal((0.5, 0.5), _sampler.Clocks.FastestShares());
        string line = Line();
        Assert.True(line.IndexOf("cores 7 ", StringComparison.Ordinal) < line.IndexOf("cores 4 ", StringComparison.Ordinal)); // fastest first
        Assert.Contains("cores 0 ", line, StringComparison.Ordinal);
    }

    [Fact]
    public void TheLogAndTheCaptureHaveTheirOwnWindowsAndANewGameStartsOver()
    {
        Play(21, 0.8, (6, 2200, 2000));
        Line();
        Assert.Contains("cores 6 not used, maximum 2200 MHz, ceiling 2000;", Line(), StringComparison.Ordinal);
        string capture = _sampler.Clocks.Line(capture: true);
        Assert.Contains("highest 2000 of 2200 MHz", capture, StringComparison.Ordinal);
        Assert.Equal([capture], CaptureContext.HostThreadLines(["screen: on", capture])); // report.txt has it too
        _sampler.Clocks.Reset();
        Assert.Equal((null, null), _sampler.Clocks.FastestShares());
    }

    [Fact]
    public void TheClocksCostNoReadOfTheirOwn()
    {
        Play(1, 0.8, (6, 2200, 2000));
        long reads = _sampler.Reads;
        Play(10, 0.8, (6, 2200, 2000));
        Line();
        _sampler.Clocks.FastestShares();
        Assert.Equal(reads + 1 + (10 * 3), _sampler.Reads); // the maximum once; per sample the run time, the core and its clock, as before
    }
}
