using System.Diagnostics;
using VitaSharp.Core.Gpu;

namespace VitaSharp.Tests;

/// <summary>
/// The GPU worker's always-on meter (Gpu/GpuWorkerMeter.cs): commands by kind, the Windows cycle-to-time calibration of
/// its CPU, the per-window difference and its text, and no allocation on the per-command path.
/// </summary>
public sealed class GpuWorkerMeterTests
{
    [Fact]
    public void CommandsAreSortedByKind()
    {
        Assert.Equal(GpuWorkerMeter.Kind.Draw, GpuWorkerMeter.KindOf(new DrawCommand()));
        Assert.Equal(GpuWorkerMeter.Kind.Present, GpuWorkerMeter.KindOf(new PresentCommand { Frame = new DisplayFrame(0, 960, 960, 544, DisplayPixelFormat.A8B8G8R8) }));
        Assert.Equal(GpuWorkerMeter.Kind.EndScene, GpuWorkerMeter.KindOf(new EndSceneCommand()));
        Assert.Equal(GpuWorkerMeter.Kind.Other, GpuWorkerMeter.KindOf(new FinishCommand()));
        Assert.Equal((int)GpuWorkerMeter.Kind.Count, GpuWorkerMeter.Names.Length);
    }

    /// <summary>Windows: cycles become time with the ratio of the thread's times to its cycles since the start, once it
    /// has 0.5 s of CPU; before that the interval's own thread times (15.6 ms ticks) are used.</summary>
    [Fact]
    public void WindowsCyclesBecomeTimeWithTheRunsCalibration()
    {
        // 3 GHz: 3,000 Kc per ms; 1 s of thread times (10,000,000 x 100 ns) for 3,000,000 Kc
        Assert.Equal(17_000_000, GpuWorkerMeter.WindowsNanos(51_000, 156_250, 3_000_000, 10_000_000));
        // not calibrated yet: the interval's thread times
        Assert.Equal(15_625_000, GpuWorkerMeter.WindowsNanos(51_000, 156_250, 300_000, 1_000_000));
    }

    [Fact]
    public void AWindowIsTheDifferenceOfTwoSnapshots()
    {
        var before = new GpuWorkerMeter.Snapshot(10, 1, 2, 3, 4, 5, 6, 100);
        var now = new GpuWorkerMeter.Snapshot(30, 2, 4, 6, 8, 10, 12, 300);
        GpuWorkerMeter.Snapshot window = now.Since(before);
        Assert.Equal(new GpuWorkerMeter.Snapshot(20, 1, 2, 3, 4, 5, 6, 200), window);
        Assert.Equal(41, window.Ticks);
        Assert.False(window.IsEmpty);
        Assert.True(default(GpuWorkerMeter.Snapshot).IsEmpty);
    }

    /// <summary>The per-command path runs thousands of times per frame: it allocates nothing.</summary>
    [Fact]
    public void MeteringACommandAllocatesNothing()
    {
        var draw = new DrawCommand();
        GpuWorkerMeter.Charge(GpuWorkerMeter.KindOf(draw), GpuWorkerMeter.Begin()); // first call: statics initialised
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            GpuWorkerMeter.Region region = GpuWorkerMeter.Begin();
            GpuWorkerMeter.Charge(GpuWorkerMeter.KindOf(draw), region);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    /// <summary>The worker itself charges the commands it runs, each to its kind. Other queues of the suite may add to the
    /// same counters, never take from them; a fence wait they count in the middle of a command lowers that command's
    /// charge, so there are several.</summary>
    [Fact]
    public void TheWorkerChargesTheCommandsItRuns()
    {
        const int Commands = 50;
        var before = GpuWorkerMeter.Snapshot.Now();
        int ran = 0;
        using (var queue = new GpuQueue())
        {
            for (int i = 0; i < Commands; i++)
            {
                queue.Submit(new CallbackCommand
                {
                    Action = () =>
                    {
                        long start = Stopwatch.GetTimestamp();
                        while (Stopwatch.GetTimestamp() - start < 100)
                        {
                            Thread.SpinWait(10);
                        }

                        ran++;
                    },
                });
            }

            queue.WaitIdle();
        } // the worker charges a command after it ran: once it ended, it has charged them all

        GpuWorkerMeter.Snapshot window = GpuWorkerMeter.Snapshot.Now().Since(before);
        Assert.Equal(Commands, ran);
        Assert.True(window.Callback > 0, $"callback {window.Callback} ticks for {Commands} commands");
    }

    /// <summary>A command run inside another one (a flip run ahead from a sync object wait inside a callback) is not
    /// charged twice: the outer one is charged without the inner one's time. The inner command takes 100 us, far more
    /// than the few ticks between the outer region's start and the inner one's, so an outer charge that kept the inner
    /// time would make the thread's total pass the wall time on every host (1 GHz and 10 MHz Stopwatch alike).</summary>
    [Fact]
    public void ANestedCommandIsChargedOnce()
    {
        long innerTicks = Math.Max(2, Stopwatch.Frequency / 10_000);
        Charges charges = MeasureWithoutOtherWaits(() =>
        {
            long chargedBefore = GpuWorkerMeter.ChargedOnThisThread;
            long start = Stopwatch.GetTimestamp();
            GpuWorkerMeter.Region outer = GpuWorkerMeter.Begin();
            GpuWorkerMeter.Region inner = GpuWorkerMeter.Begin();
            Spin(innerTicks);
            GpuWorkerMeter.Charge(GpuWorkerMeter.Kind.Present, inner);
            long innerCharged = GpuWorkerMeter.ChargedOnThisThread - chargedBefore;
            GpuWorkerMeter.Charge(GpuWorkerMeter.Kind.Callback, outer);
            long wall = Stopwatch.GetTimestamp() - start;
            return new Charges(innerCharged, GpuWorkerMeter.ChargedOnThisThread - chargedBefore - innerCharged, wall);
        });

        Assert.True(charges.First >= innerTicks, $"inner charged {charges.First} ticks for a {innerTicks}-tick command");
        Assert.True(charges.First + charges.Second <= charges.Wall,
            $"charged {charges.First + charges.Second} ticks (inner {charges.First}, outer {charges.Second}) in a wall time of {charges.Wall}");
    }

    /// <summary>The neighbour of the nested case: two commands one after the other are each charged their whole time,
    /// none of the first is taken from the second.</summary>
    [Fact]
    public void CommandsOneAfterTheOtherAreEachChargedTheirOwnTime()
    {
        long commandTicks = Math.Max(2, Stopwatch.Frequency / 10_000);
        Charges charges = MeasureWithoutOtherWaits(() =>
        {
            long chargedBefore = GpuWorkerMeter.ChargedOnThisThread;
            long start = Stopwatch.GetTimestamp();
            GpuWorkerMeter.Region first = GpuWorkerMeter.Begin();
            Spin(commandTicks);
            GpuWorkerMeter.Charge(GpuWorkerMeter.Kind.Draw, first);
            long firstCharged = GpuWorkerMeter.ChargedOnThisThread - chargedBefore;
            GpuWorkerMeter.Region second = GpuWorkerMeter.Begin();
            Spin(commandTicks);
            GpuWorkerMeter.Charge(GpuWorkerMeter.Kind.Draw, second);
            long wall = Stopwatch.GetTimestamp() - start;
            return new Charges(firstCharged, GpuWorkerMeter.ChargedOnThisThread - chargedBefore - firstCharged, wall);
        });

        Assert.True(charges.First >= commandTicks, $"first charged {charges.First} ticks for a {commandTicks}-tick command");
        Assert.True(charges.Second >= commandTicks, $"second charged {charges.Second} ticks for a {commandTicks}-tick command");
        Assert.True(charges.First + charges.Second <= charges.Wall, $"charged {charges.First + charges.Second} ticks in a wall time of {charges.Wall}");
    }

    /// <summary>Two charges on this thread and the wall time around them.</summary>
    private readonly record struct Charges(long First, long Second, long Wall);

    /// <summary>Runs <paramref name="measure"/> until no wait counted elsewhere (another test's GPU worker waiting for
    /// a fence or the display at the same time) grew during it: such a wait is taken from the charges.</summary>
    private static Charges MeasureWithoutOtherWaits(Func<Charges> measure)
    {
        for (int attempt = 0; attempt < 50; attempt++)
        {
            long waitsBefore = GpuWorkerMeter.WaitsCountedElsewhere();
            Charges charges = measure();
            if (GpuWorkerMeter.WaitsCountedElsewhere() == waitsBefore)
            {
                return charges;
            }
        }

        Assert.Fail("other GPU workers counted waits during each of 50 measurements");
        return default;
    }

    private static void Spin(long ticks)
    {
        long start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetTimestamp() - start < ticks)
        {
            Thread.SpinWait(10);
        }
    }
}
