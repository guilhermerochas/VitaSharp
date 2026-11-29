using VitaSharp.Core.Util;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// The game session's host timer (<see cref="HostTimerResolution"/>): the 1 ms request comes with the Windows 11
/// opt-out that keeps it when the window is minimized or hidden (without it, Sleep(1) of a minimized emulator went from
/// 2.0 to 15.6 ms after ~20 s on the reference PC). Checked through the state the system reads back, never through the
/// host clock (the Sleep(1) figure of the PERF line is only reported, not asserted).
/// </summary>
public sealed class HostTimerResolutionTests
{
    [Fact]
    public void BeginAsksWindowsToHonourTheTimerWhateverTheWindowState()
    {
        HostTimerResolution.Begin();
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Null(HostTimerResolution.QueryThrottling());
                Assert.Contains("no system timer request on this OS", HostTimerResolution.Line());
                return;
            }

            // Windows 10 and Server 2022 do not know the flag (and never drop the request): the call fails there and
            // the line says so
            if (HostTimerResolution.OptOutError is { } error and not 0)
            {
                Assert.Contains($"opt-out not taken (error {error})", HostTimerResolution.Line());
                return;
            }

            Assert.Equal(0, HostTimerResolution.OptOutError);
            (uint ControlMask, uint StateMask)? masks = HostTimerResolution.QueryThrottling();
            Assert.True(masks.HasValue, "GetProcessInformation(ProcessPowerThrottling) answered nothing after the opt-out was taken");
            Assert.True((masks.Value.ControlMask & HostTimerResolution.IgnoreTimerResolution) != 0, $"control mask 0x{masks.Value.ControlMask:X}: IGNORE_TIMER_RESOLUTION is not controlled");
            Assert.True((masks.Value.StateMask & HostTimerResolution.IgnoreTimerResolution) == 0, $"state mask 0x{masks.Value.StateMask:X}: the system may still ignore the timer request");
            Assert.True(HostTimerResolution.TimerOptOutOn);
            string line = HostTimerResolution.Line();
            Assert.StartsWith("PERF timer: requested 1 ms (timeBeginPeriod), ignore-timer-resolution opt-out on", line);
            Assert.Contains("Sleep(1) p50", line);
        }
        finally
        {
            HostTimerResolution.End();
        }
    }

    [Fact]
    public void TheLineSaysWhenNoGameHoldsTheRequest()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // no Begin here: other tests of the class may hold one at the same time, so only the shape is checked
        string line = HostTimerResolution.Line();
        Assert.Matches(@"^PERF timer: (requested 1 ms \(timeBeginPeriod\)|no request \(timeBeginPeriod not active\)), ", line);
        Assert.Matches(@"Sleep\(1\) p50 \d+[.,]\d\d ms$", line);
    }
}
