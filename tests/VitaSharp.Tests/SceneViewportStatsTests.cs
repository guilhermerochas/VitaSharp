using VitaSharp.Core.Gpu;

namespace VitaSharp.Tests;

/// <summary>
/// PERF scene viewport (periodic report, F8 context.txt): the width a dynamic-resolution game renders its main scene
/// at. Killzone Mercenary keeps a 960x544 colour surface and narrows its draws' viewport (VpScaleX 240 = 480 pixels),
/// then stretches the scene when it composes the frame; the line tells that choice of the game from the emulator's
/// internal resolution.
/// </summary>
public sealed class SceneViewportStatsTests
{
    private const uint MainSurface = 0x65C78000;
    private const uint Composite = 0x65000000;

    private static void Scene(SceneViewportStats stats, uint address, uint width, uint height, float scaleX, int draws, float otherScaleX = 0, int otherDraws = 0)
    {
        stats.Observe(new BeginSceneCommand { Width = width, Height = height, Color = new ColorSurfaceInfo(address, width, height, width, 0, 0, false, 0) });
        for (int i = 0; i < draws; i++)
        {
            stats.Observe(Draw(scaleX));
        }

        for (int i = 0; i < otherDraws; i++)
        {
            stats.Observe(Draw(otherScaleX));
        }

        stats.Observe(new EndSceneCommand());
    }

    private static DrawCommand Draw(float scaleX)
    {
        var draw = new DrawCommand();
        draw.State.ViewportEnabled = true;
        draw.State.VpScaleX = scaleX;
        draw.State.VpScaleY = -272;
        return draw;
    }

    private static void Present(SceneViewportStats stats) =>
        stats.Observe(new PresentCommand { Frame = new DisplayFrame(Composite, 960, 960, 544, DisplayPixelFormat.A8B8G8R8) });

    [Fact]
    public void AHalfWidthViewportOnAFullSurfaceCountsAsBelowTheSurfaceWidth()
    {
        var stats = new SceneViewportStats();
        // a frame as Killzone's: the composite (21 draws at 960), the main scene (350 draws at 480, one full-width
        // draw), a small offscreen pass
        Scene(stats, Composite, 960, 544, 480, 21);
        Scene(stats, MainSurface, 960, 544, 240, 350, 480, 1);
        Scene(stats, 0x663D6000, 240, 136, 120, 1);
        Present(stats);

        string? line = stats.Report();

        Assert.NotNull(line);
        Assert.Contains("0x65C78000 960x544", line);
        Assert.Contains("viewport width min 480, median 480, max 480 over 1 frames; 1 frames below the surface width", line);
    }

    [Fact]
    public void AFullWidthViewportIsNotBelowAndTheWindowStartsAgain()
    {
        var stats = new SceneViewportStats();
        Scene(stats, MainSurface, 960, 544, 480, 300);
        Present(stats);
        Scene(stats, MainSurface, 960, 544, 240, 300);
        Present(stats);
        Scene(stats, MainSurface, 960, 544, 480, 300);
        Present(stats);

        string? line = stats.Report();

        Assert.NotNull(line);
        Assert.Contains("viewport width min 480, median 960, max 960 over 3 frames; 1 frames below the surface width", line);
        Assert.Null(stats.Report()); // nothing presented since the last report
    }

    [Fact]
    public void AFrameWithoutDrawsIsNotCounted()
    {
        var stats = new SceneViewportStats();
        Present(stats);

        Assert.Null(stats.Report());
    }
}
