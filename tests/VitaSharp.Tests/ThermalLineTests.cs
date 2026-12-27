using VitaSharp.Mobile.Core.Performance;

namespace VitaSharp.Tests;

/// <summary>The "PERF thermal" line: a measure on a phone needs the battery's temperature and whether the cable is
/// charging it, or a run slowed by heat cannot be told from a slower build.</summary>
public sealed class ThermalLineTests
{
    private const string Heat = "PERF thermal: status None, headroom 0.71 15 s ago, 0.73 in 10 s (1.0 = severe throttling)";

    [Theory]
    [InlineData(374, 2, "battery 37.4 C charging usb")]
    [InlineData(341, 0, "battery 34.1 C not charging")]
    [InlineData(400, 1, "battery 40.0 C charging ac")]
    [InlineData(305, 4, "battery 30.5 C charging wireless")]
    [InlineData(-15, 8, "battery -1.5 C charging dock")]
    [InlineData(374, 16, "battery 37.4 C charging other")]
    [InlineData(374, null, "battery 37.4 C charge unknown")]
    [InlineData(null, 2, "battery unknown charging usb")]
    [InlineData(null, null, "battery unknown")]
    public void TheLineTellsTheBatteryAndTheCable(int? tenths, int? plugged, string battery)
    {
        Assert.Equal($"{Heat}, {battery}", ThermalLine.Format("None", 0.71f, 0.73f, tenths, plugged));
    }

    [Fact]
    public void AHeadroomTheSystemDidNotTellStaysNotAvailable()
    {
        Assert.Equal(
            "PERF thermal: status Light, headroom n/a 15 s ago, n/a in 10 s (1.0 = severe throttling), battery unknown",
            ThermalLine.Format("Light", float.NaN, float.NaN, null, null));
    }

    /// <summary>The Android process does not run here, so its source is read.</summary>
    [Fact]
    public void TheGameProcessLogsTheStickyBatteryStateWithTheThermalLine()
    {
        string source = File.ReadAllText(Path.Combine(TestRepoRoot.Get(), "src", "VitaSharp.Android", "Platforms", "Android", "Game", "NativeGameState.cs"));
        Assert.Contains("ThermalLine.Format(", source, StringComparison.Ordinal);
        Assert.Contains("Intent.ActionBatteryChanged", source, StringComparison.Ordinal);
        Assert.Contains("BatteryManager.ExtraTemperature", source, StringComparison.Ordinal);
        Assert.Contains("BatteryManager.ExtraPlugged", source, StringComparison.Ordinal);
    }
}
