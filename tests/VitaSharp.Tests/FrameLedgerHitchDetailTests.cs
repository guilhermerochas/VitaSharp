using System.Diagnostics;
using VitaSharp.Core.Hle;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Util;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// What the <c>[hitch]</c> line says besides the host's causes: the emulated card's device reads, whether the GPU worker
/// and the GPU were busy, and what each thread of the game waited for. A phone's screen changes of 700 ms read as "gc" or
/// "no measured cause" while the game's loader was waiting for the card at the console's speed. Host time is virtual
/// (<see cref="VirtualHostTime"/>): nothing here depends on the host's speed.
/// </summary>
[Collection("guest")]
public sealed class FrameLedgerHitchDetailTests(GuestMemoryFixture fixture) : IDisposable
{
    private const int Rounds = 1000;
    private readonly HleHarness _harness = new(fixture, "hitch-detail");
    private readonly HleFunction _wait = new() { Nid = 1, Name = "sceTestWait", Library = "test", CostClass = HleCost.SchedulerWait };
    private readonly HleFunction _otherWait = new() { Nid = 2, Name = "sceTestOtherWait", Library = "test", CostClass = HleCost.SchedulerWait };

    public void Dispose()
    {
        _harness.Dispose();
    }

    private static long Ms(double ms)
    {
        return (long)(ms * Stopwatch.Frequency / 1000);
    }

    private static string? Line(FrameLedger.HitchDetail detail, double intervalMs = 200)
    {
        long[] zero = new long[(int)FrameLedger.Cat.Count];
        return FrameLedger.HitchLine(3, intervalMs, zero, zero, 0, detail: detail);
    }

    [Fact]
    public void TheLineNamesTheCardTheGpuAndTheThreadsThatStoodStill()
    {
        GuestThread.HitchWaits[] threads =
        [
            new("audio", false, Ms(195), 0, Ms(20), "sceTestWait"),
            new("loader", false, Ms(3), Ms(158), Ms(2), "sceTestWait"),
            new("main", true, Ms(199), 0, Ms(160), "sceTestOtherWait"),
            new("render", false, 0, 0, 0, ""),
        ];

        string? line = Line(new FrameLedger.HitchDetail(16, 1_048_576, Ms(158), Ms(188), 9_000_000, threads));

        Assert.Equal("[hitch] present 3: 200 ms since the previous one; no measured cause (guest code, GPU, or an unmeasured host wait)"
            + "; card: 16 device reads, 1.05 MB, 158 ms of device time; GPU worker busy 12 ms, GPU 9 ms (work finished in the interval)"
            + "; threads: main (presents) waited 199 ms (longest 160 ms in sceTestOtherWait), render waited 0 ms"
            + ", loader waited 3 ms (longest 2 ms in sceTestWait) and 158 ms for the card; 1 threads waited all of it", line);
    }

    [Fact]
    public void WithoutReadsOrGpuTimestampsTheLineSaysSo()
    {
        string? line = Line(new FrameLedger.HitchDetail(0, 0, 0, 0, -1, []));

        Assert.NotNull(line);
        Assert.EndsWith("; card: no device read; GPU worker busy 200 ms, GPU not timed", line, StringComparison.Ordinal);
    }

    [Fact]
    public void AGameWithManyBusyThreadsHasAShortLine()
    {
        GuestThread.HitchWaits[] threads = [.. Enumerable.Range(0, 10).Select(i => new GuestThread.HitchWaits($"job{i}", false, Ms(i), 0, 0, ""))];

        string? line = Line(new FrameLedger.HitchDetail(0, 0, 0, 0, -1, threads));

        Assert.NotNull(line);
        Assert.Contains("job5 waited 5 ms, 4 more", line, StringComparison.Ordinal);
        Assert.DoesNotContain("job6", line, StringComparison.Ordinal);
    }

    /// <summary>The capture report still reads the line: its length, and the time that is not the game's.</summary>
    [Fact]
    public void TheCaptureReportStillReadsTheLine()
    {
        long[] zero = new long[(int)FrameLedger.Cat.Count];
        long[] totals = new long[(int)FrameLedger.Cat.Count];
        totals[(int)FrameLedger.Cat.DumpWait] = Ms(310);
        string? line = FrameLedger.HitchLine(10828, 340, totals, zero, 0,
            detail: new FrameLedger.HitchDetail(2, 7000, Ms(2), 0, -1, [new("main", true, Ms(1), 0, 0, "")]));
        string dir = Path.Combine(Path.GetTempPath(), "vitasharp-hitchdetail-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllLines(Path.Combine(dir, "log.txt"),
            [
                "[01:25:01.000] [Info ] [Guest:main] [hitch] present 7: 120 ms since the previous one; texUpload 90 ms",
                "[01:25:02.000] [Info ] [Guest:main] " + line,
            ]);

            List<string> lines = Core.Capture.CaptureAnalyzer.HitchLines(dir);

            Assert.EndsWith("; 1 of them name time that is not the game's: dumpWait 1):", lines[1], StringComparison.Ordinal);
            Assert.StartsWith("  present 10828: 340 ms since the previous one; not the game's: dumpWait 310 ms; card: 2 device reads, ", lines[2], StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    /// <summary>A thread's waits are those inside the interval: the part of a wait before the last present is not, and
    /// the next present starts again. Nothing is allocated, however many presents and waits.</summary>
    [Fact]
    public void AThreadsWaitsAreThoseSinceTheLastPresentAndNothingIsAllocated()
    {
        GuestThread.HitchWaits first = default;
        GuestThread.HitchWaits second = default;
        GuestThread.HitchWaits none = default;
        long allocated = -1;
        using var host = new VirtualHostTime(lagClock: false);
        _harness.OnGuest(thread =>
        {
            thread.SplitAtHleEntry(false, true);
            host.Advance(10 * VirtualHostTime.Ms);
            FrameLedger.BeginHitchInterval(); // a present during the wait
            host.Advance(30 * VirtualHostTime.Ms);
            thread.SplitAtHleReturn(_wait);
            thread.SplitAtHleEntry(false, true);
            host.Advance(5 * VirtualHostTime.Ms);
            thread.SplitAtHleReturn(_otherWait);
            first = thread.HitchWaitsNow(true, host.Now);

            FrameLedger.BeginHitchInterval();
            none = thread.HitchWaitsNow(false, host.Now);
            thread.SplitAtHleEntry(false, true);
            host.Advance(2 * VirtualHostTime.Ms);
            thread.SplitAtHleReturn(_otherWait);
            second = thread.HitchWaitsNow(false, host.Now);

            long before = ThreadAllocations.Start();
            for (int i = 0; i < Rounds; i++)
            {
                FrameLedger.BeginHitchInterval();
                thread.SplitAtHleEntry(false, true);
                host.Advance(VirtualHostTime.Us);
                thread.SplitAtHleReturn(_wait);
            }

            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        }, "waiter");

        Assert.Equal(new GuestThread.HitchWaits("waiter", true, 35 * VirtualHostTime.Ms, 0, 30 * VirtualHostTime.Ms, "sceTestWait"), first);
        Assert.Equal(new GuestThread.HitchWaits("waiter", false, 0, 0, 0, ""), none);
        Assert.Equal(new GuestThread.HitchWaits("waiter", false, 2 * VirtualHostTime.Ms, 0, 2 * VirtualHostTime.Ms, "sceTestOtherWait"), second);
        Assert.Equal(0, allocated);
    }

    /// <summary>A present with no hitch allocates nothing: the line's data is only put together for a line. The smallest
    /// of a few rounds: a host that stops this test for longer than a hitch makes a line in that round.</summary>
    [Fact]
    public void APresentWithoutAHitchAllocatesNothing()
    {
        long smallest = long.MaxValue;
        _harness.OnGuest(_ =>
        {
            FrameLedger.OnPresent(0, _harness.Emu.Kernel);
            for (int round = 0; round < 5 && smallest > 0; round++)
            {
                ThreadAllocations.Start();
                FrameLedger.OnPresent(1, _harness.Emu.Kernel); // the collection above may itself be a hitch
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 100; i++)
                {
                    FrameLedger.OnPresent(i, _harness.Emu.Kernel);
                }

                smallest = Math.Min(smallest, GC.GetAllocatedBytesForCurrentThread() - before);
            }
        });

        Assert.Equal(0, smallest);
    }

    /// <summary>A read at the card's speed (7000 bytes: 1 ms and 0.5 ms of latency) counts its bytes and the wait of the
    /// thread that made it, also while the thread is still in it.</summary>
    [Fact]
    public void AReadsWaitForTheCardIsTheThreadsThatMadeIt()
    {
        double speed = IoTiming.BytesPerSecond;
        double latency = IoTiming.LatencySeconds;
        GuestThread.HitchWaits during = default;
        GuestThread.HitchWaits after = default;
        long bytes = 0;
        long deviceTicks = 0;
        using var host = new VirtualHostTime(lagClock: false);
        try
        {
            IoTiming.BytesPerSecond = 7e6;
            IoTiming.LatencySeconds = 0.0005;
            // the virtual host time starts before the guest clock's zero, where the idle card is free from: a read would wait
            // for that zero, as long as the computer has been on
            host.Advance(Math.Max(0, -GuestClock.Ticks));
            IoTiming.ResetDeviceTimeline();
            _harness.OnGuest(thread =>
            {
                IoTiming.ResetThreadTimeline();
                IoTiming.WaitUntilForTest = (deadline, _) =>
                {
                    host.Advance(VirtualHostTime.Ms);
                    during = thread.HitchWaitsNow(false, host.Now);
                    host.Advance(Math.Max(0, deadline - GuestClock.Ticks));
                };
                FrameLedger.BeginHitchInterval();
                bytes = IoTiming.TimedBytes;
                deviceTicks = IoTiming.DeviceTicks;
                IoTiming.Read(7000);
                bytes = IoTiming.TimedBytes - bytes;
                deviceTicks = IoTiming.DeviceTicks - deviceTicks;
                after = thread.HitchWaitsNow(false, host.Now);
            }, "loader");
        }
        finally
        {
            IoTiming.WaitUntilForTest = null;
            IoTiming.ResetDeviceTimeline();
            IoTiming.BytesPerSecond = speed;
            IoTiming.LatencySeconds = latency;
        }

        Assert.Equal(7000, bytes);
        Assert.Equal(GuestClock.FromSeconds(0.0015), deviceTicks);
        Assert.Equal(VirtualHostTime.Ms, during.CardTicks);
        Assert.InRange(after.CardTicks, deviceTicks, deviceTicks + VirtualHostTime.Us);
        Assert.Equal(0, after.WaitTicks);
    }

    /// <summary>The GPU worker's wait still open at a present counts up to it: added only at its end, a worker that had
    /// nothing to do for the whole interval read as busy all of it.</summary>
    [Fact]
    public void AnOpenWaitOfTheGpuWorkerIsIdleTime()
    {
        var idle = new IdleMeter();
        idle.Begin(100);
        idle.End(150);
        Assert.Equal(50, idle.SoFar(1000));
        idle.Begin(1100);
        Assert.Equal(50 + 400, idle.SoFar(1500));
        idle.End(1600);
        idle.End(1700); // not waiting: nothing more
        Assert.Equal(50 + 500, idle.SoFar(2000));
    }
}
