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
