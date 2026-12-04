using System.Diagnostics;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>Two games in one process: the second starts with a clock of its own.</summary>
public sealed unsafe partial class LibretroDevicesTests
{
    /// <summary>A game whose threads were late left the clock's ceiling for late threads spent, and it takes 10 s to refill:
    /// the next game's start is when its threads are late.</summary>
    [Fact]
    public void AGameHasTheWholeCeilingForItsLateThreads()
    {
        Load();
        LeaveOut();
        Call("retro_unload_game");
        (long owed, long total) = (GuestClock.LagTicks, GuestClock.LagTotalTicks);

        Load();
        LeaveOut();
        long leftOut = (GuestClock.LagTotalTicks - total) * 1000 / Stopwatch.Frequency;
        Assert.True(owed == 0 && leftOut >= 300, $"{owed} ticks of the first game not given back, {leftOut} ms left out in the second");
    }

    /// <summary>A game closed while the storage had ten minutes of its requests to serve: the next game's first read takes its
    /// own time (0.5 ms and 7000 bytes at 7 MB/s), not the closed game's.</summary>
    [Fact]
    public void AGamesFirstReadDoesNotWaitForTheGameBefore()
    {
        double speed = IoTiming.BytesPerSecond;
        IoTiming.BytesPerSecond = IoTiming.VitaBytesPerSecond;
        try
        {
            Load();
            DeviceSeconds(600 * (long)IoTiming.VitaBytesPerSecond);
            Call("retro_unload_game");

            Load();
            Assert.InRange(DeviceSeconds(7000), 0, 60); // the game's own reads may be in front of this one
        }
        finally
        {
            IoTiming.BytesPerSecond = speed;
            IoTiming.ResetDeviceTimeline();
        }
    }

    /// <summary>The guest seconds an asynchronous read made now takes.</summary>
    private static double DeviceSeconds(long bytes)
    {
        long start = GuestClock.Ticks;
        IoTiming.BeginDeferred(start);
        IoTiming.Read(bytes);
        return (IoTiming.EndDeferred() - start) / (double)Stopwatch.Frequency;
    }

    /// <summary>Four threads late by 10 s.</summary>
    private static void LeaveOut()
    {
        for (int thread = 0; thread < 4; thread++)
        {
            GuestClock.LagBudget budget = default;
            long before = GuestClock.LagTotalTicks;
            do
            {
                Call("retro_run"); // without calls the clock is stopped, and leaves nothing out
                GuestClock.LeaveOutLag(GuestClock.LagTicks + 10 * Stopwatch.Frequency, ref budget, out _);
            }
            while (GuestClock.Frozen && GuestClock.LagTotalTicks == before);
        }
    }
}
