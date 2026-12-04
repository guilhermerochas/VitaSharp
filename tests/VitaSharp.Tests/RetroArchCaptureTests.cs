using VitaSharp.Core.Capture;

namespace VitaSharp.Tests;

/// <summary>The F8 capture says whether the launcher keeps a RetroArch list, and how its last update went.</summary>
[Collection("guest")]
public sealed class RetroArchCaptureTests(GuestMemoryFixture fixture)
{
    [Fact]
    public void TheContextHasTheRetroArchList()
    {
        using var harness = new HleHarness(fixture, "retroarchcapture");
        Assert.Contains("retroarch list: none", CaptureContext.Describe(harness.Emu, "stop"), StringComparison.Ordinal);
    }
}
