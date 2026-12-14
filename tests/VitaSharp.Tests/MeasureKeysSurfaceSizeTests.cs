using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>The size the Android activity gives the game surface's buffers, on the PERF measure keys line (new API).</summary>
[Collection("guest")]
public sealed class MeasureKeysSurfaceSizeTests
{
    [Fact]
    public void TheSizeTheHostGaveTheSurfaceIsOnTheLine()
    {
        string? saved = MeasureKeys.SurfaceSize;
        try
        {
            MeasureKeys.SurfaceSize = "1209x544";
            Assert.Contains(EnvVars.AndroidSurfaceSize + " 1209x544", MeasureKeys.Line(null));
            MeasureKeys.SurfaceSize = null;
            Assert.Contains(EnvVars.AndroidSurfaceSize + " the window's own", MeasureKeys.Line(null));
        }
        finally
        {
            MeasureKeys.SurfaceSize = saved;
        }
    }
}
