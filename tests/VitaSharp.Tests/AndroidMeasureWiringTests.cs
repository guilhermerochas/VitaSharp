namespace VitaSharp.Tests;

/// <summary>What the Android app does with VITASHARP_ANDROID_SURFACE_SIZE and VITASHARP_MEASURE_RES_SCALE. The activity
/// does not run here, so its sources are read; the rules are in <see cref="SurfaceBufferSizeTests"/> and
/// <see cref="MeasuredResScaleTests"/>.</summary>
public sealed class AndroidMeasureWiringTests
{
    private static string AndroidSource(string file)
    {
        return File.ReadAllText(Path.Combine(TestRepoRoot.Get(), "src", "VitaSharp.Android", "Platforms", "Android", "Game", file));
    }

    /// <summary>Fails without the fix: a view that became lower than the asked height kept the buffers of the view
    /// before, with its aspect, and the display stretched the picture.</summary>
    [Fact]
    public void TheBuffersGoBackToTheViewsOwnSize()
    {
        Assert.Contains("SetSizeFromLayout()", AndroidSource("GameActivity.cs"), StringComparison.Ordinal);
    }

    /// <summary>Fails without the fix: the size in use reaches the PERF measure keys line.</summary>
    [Fact]
    public void TheActivityTellsTheSizeInUse()
    {
        Assert.Contains("MeasureKeys.SurfaceSize = ", AndroidSource("GameActivity.cs"), StringComparison.Ordinal);
    }

    /// <summary>Fails without the fix: the session used a rule of its own.</summary>
    [Fact]
    public void TheSessionUsesTheTestedRuleOfTheMeasuredScale()
    {
        Assert.Contains("MeasuredResScale.Resolve(", AndroidSource("EmulationSession.cs"), StringComparison.Ordinal);
    }
}
