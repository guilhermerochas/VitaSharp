using VitaSharp.Core.Capture;
using VitaSharp.Mobile.Core.Performance;

namespace VitaSharp.Tests;

/// <summary>The F8 capture's context.txt says what held the phone back and which notices were shown, only where the host
/// tells (Android).</summary>
[Collection("guest")]
public sealed class PerformanceNoticeCaptureTests(GuestMemoryFixture fixture)
{
    [Fact]
    public void TheCaptureHasTheLineOnlyWhereTheHostGivesOne()
    {
        using var harness = new HleHarness(fixture, "limits");
        Func<string>? before = CaptureContext.HostLimitsInfo;
        try
        {
            CaptureContext.HostLimitsInfo = null;
            Assert.DoesNotContain("PERF limits", CaptureContext.Describe(harness.Emu, "start"));
            CaptureContext.HostLimitsInfo = new HeatNotice().Describe;
            Assert.Contains("PERF limits: no sample yet; heat notice not shown", CaptureContext.Describe(harness.Emu, "stop"));
        }
        finally
        {
            CaptureContext.HostLimitsInfo = before;
        }
    }
}
