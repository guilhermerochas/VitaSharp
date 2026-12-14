using Silk.NET.Vulkan;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// VITASHARP_PRESENT_PREROTATE (VulkanRenderer.PresentRotation.cs): the image handed to a turned display is today's image
/// turned, overlays included; without the key, or on a surface that is not turned, nothing changes.
/// </summary>
[Collection("guest")]
public sealed class RendererPresentRotationTests(GuestMemoryFixture fixture)
{
    private const SurfaceTransformFlagsKHR Identity = SurfaceTransformFlagsKHR.IdentityBitKhr;
    private const SurfaceTransformFlagsKHR Rotate90 = SurfaceTransformFlagsKHR.Rotate90BitKhr;
    private const SurfaceTransformFlagsKHR Rotate180 = SurfaceTransformFlagsKHR.Rotate180BitKhr;
    private const SurfaceTransformFlagsKHR Rotate270 = SurfaceTransformFlagsKHR.Rotate270BitKhr;
    private const SurfaceTransformFlagsKHR Mirror = SurfaceTransformFlagsKHR.HorizontalMirrorBitKhr;
    private const SurfaceTransformFlagsKHR All = Identity | Rotate90 | Rotate180 | Rotate270 | Mirror;

    // the surface's transform and extent, the front end's window; the images, the window kept, the turn
    [Theory]
    [InlineData(Rotate90, 2400, 1080, 2400, 1080, 1080, 2400, 2400, 1080, 90)]
    [InlineData(Rotate270, 2400, 1080, 2400, 1080, 1080, 2400, 2400, 1080, 270)]
    [InlineData(Rotate90, 1080, 2400, 2400, 1080, 1080, 2400, 2400, 1080, 90)] // extent in the panel's orientation
    [InlineData(Rotate180, 1080, 2400, 1080, 2400, 1080, 2400, 1080, 2400, 180)]
    [InlineData(Rotate90, 900, 1080, 900, 1080, 1080, 900, 900, 1080, 90)] // split screen, taller than wide
    [InlineData(Identity, 1080, 1200, 1080, 1200, 1080, 1200, 1080, 1200, 0)] // split screen on an upright phone
    public void ATurnedSurfaceGetsImagesInThePanelsOrientation(SurfaceTransformFlagsKHR current, uint extentWidth, uint extentHeight,
        int windowWidth, int windowHeight, uint imageWidth, uint imageHeight, uint keptWidth, uint keptHeight, int turn)
    {
        PresentOrientation orientation = PresentRotationMath.Choose(current, All, new Extent2D(extentWidth, extentHeight), windowWidth, windowHeight, prerotate: true);

        Assert.Equal(current, orientation.PreTransform);
        Assert.Equal((imageWidth, imageHeight), (orientation.Image.Width, orientation.Image.Height));
        Assert.Equal((keptWidth, keptHeight), (orientation.Window.Width, orientation.Window.Height));
        Assert.Equal(turn, (int)orientation.Rotation);
        Assert.False(orientation.SuboptimalExpected);
    }

    [Theory]
    [InlineData(Rotate90, 1080, 2400, false)]
    [InlineData(Rotate90, 2400, 1080, false)]
    [InlineData(Rotate270, 2400, 1080, false)]
    [InlineData(Mirror, 2400, 1080, true)] // not a plain turn: the compositor's, even with the key
    public void OtherwiseTheCompositorStillRotates(SurfaceTransformFlagsKHR current, uint extentWidth, uint extentHeight, bool prerotate)
    {
        PresentOrientation orientation = PresentRotationMath.Choose(current, All, new Extent2D(extentWidth, extentHeight), 2400, 1080, prerotate);

        Assert.Equal(Identity, orientation.PreTransform);
        Assert.Equal((2400u, 1080u), (orientation.Image.Width, orientation.Image.Height));
        Assert.Equal(PresentRotation.None, orientation.Rotation);
        Assert.True(orientation.SuboptimalExpected);
    }

    [Theory]
    [InlineData(0, 247, 0, 1905, 1080)]
    [InlineData(90, 0, 247, 1080, 1905)]
    [InlineData(180, 248, 0, 1905, 1080)]
    [InlineData(270, 0, 248, 1080, 1905)]
    public void TheLetterboxIsTurnedWithTheWindow(int turn, int left, int top, uint width, uint height)
    {
        var window = new Extent2D(2400, 1080);
        Rect2D picture = PresentRotationMath.Letterbox(960, 544, window);
        Assert.Equal((247, 0, 1905u, 1080u), (picture.Offset.X, picture.Offset.Y, picture.Extent.Width, picture.Extent.Height));

        Rect2D mapped = PresentRotationMath.MapRect(picture, window, (PresentRotation)turn);

        Assert.Equal((left, top, width, height), (mapped.Offset.X, mapped.Offset.Y, mapped.Extent.Width, mapped.Extent.Height));
    }

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(90, 1079, 0)]
    [InlineData(180, 2399, 1079)]
    [InlineData(270, 0, 2399)]
    public void TheTopLeftPixelGoesToTheTurnedCorner(int turn, int x, int y)
    {
        var pixel = new Rect2D(new Offset2D(0, 0), new Extent2D(1, 1));
        Rect2D mapped = PresentRotationMath.MapRect(pixel, new Extent2D(2400, 1080), (PresentRotation)turn);
        Assert.Equal((x, y), (mapped.Offset.X, mapped.Offset.Y));
    }

    /// <summary>The fragment a window pixel is turned to samples the texel that pixel shows today.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public void EachFragmentSamplesItsWindowPixelsTexel(int turn)
    {
        var window = new Extent2D(2400, 1080);
        var rotation = (PresentRotation)turn;
        Rect2D picture = PresentRotationMath.Letterbox(960, 544, window);
        PresentMapping mapping = PresentRotationMath.SourceMapping(picture, window, rotation, 960, 544, 960, 544);
        foreach ((int x, int y) in new[] { (0, 0), (1904, 0), (0, 1079), (1904, 1079), (700, 300) })
        {
            var pixel = new Rect2D(new Offset2D(picture.Offset.X + x, picture.Offset.Y + y), new Extent2D(1, 1));
            Rect2D fragment = PresentRotationMath.MapRect(pixel, window, rotation);
            float fragmentX = fragment.Offset.X + 0.5f;
            float fragmentY = fragment.Offset.Y + 0.5f;
            double sourceX = mapping.SourceXPerX * fragmentX + mapping.SourceXPerY * fragmentY + mapping.SourceXOffset;
            double sourceY = mapping.SourceYPerX * fragmentX + mapping.SourceYPerY * fragmentY + mapping.SourceYOffset;
            Assert.InRange(sourceX, (x + 0.5) * 960 / 1905 - 0.001, (x + 0.5) * 960 / 1905 + 0.001);
            Assert.InRange(sourceY, (y + 0.5) * 544 / 1080 - 0.001, (y + 0.5) * 544 / 1080 + 0.001);
        }
    }

    // ------------------------------------------------------------------ software Vulkan

    private static byte[] Picture(int width, int height, int seed)
    {
        byte[] bgra = new byte[width * height * 4];
        new Random(seed).NextBytes(bgra);
        for (int i = 3; i < bgra.Length; i += 4)
        {
            bgra[i] = 255;
        }

        return bgra;
    }

    private static int LargestDifference(byte[] expected, byte[] actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        int largest = 0;
        for (int i = 0; i < expected.Length; i++)
        {
            largest = Math.Max(largest, Math.Abs(expected[i] - actual[i]));
        }

        return largest;
    }

    /// <summary>
    /// The turned pass against today's blit turned on the CPU, every pixel. At 1:1 the samples fall on texel centres: no
    /// difference. Scaled: at most 2 levels, as the blit and the sampler may each round the two filter weights to the
    /// device's sub-texel bits (8 bits: half a step of 255/256 per axis) and then the result to 8 bits.
    /// </summary>
    [SoftwareVulkanTheory]
    [InlineData(90, 100, 40, false, 0)]
    [InlineData(180, 100, 40, false, 0)]
    [InlineData(270, 100, 40, false, 0)]
    [InlineData(90, 100, 40, true, 0)]
    [InlineData(180, 100, 40, true, 0)]
    [InlineData(270, 100, 40, true, 0)]
    [InlineData(90, 240, 108, false, 2)]
    [InlineData(90, 240, 108, true, 2)]
    [InlineData(270, 240, 108, true, 2)]
    [InlineData(90, 60, 108, true, 2)] // split screen: bars above and below
    public void TheTurnedImageIsTodaysImageTurned(int turn, uint windowWidth, uint windowHeight, bool overlays, int tolerance)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        using var harness = new HleHarness(fixture, "presentrotation");
        using var renderer = new VulkanRenderer(new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false });
        const int GameWidth = 64;
        const int GameHeight = 40;
        byte[] game = Picture(GameWidth, GameHeight, 1);
        var window = new Extent2D(windowWidth, windowHeight);
        var rotation = (PresentRotation)turn;
        if (overlays)
        {
            renderer.SetStatusOverlay(Picture(13, 5, 2), 13, 5);
            renderer.SetCenterOverlay(Picture(300, 7, 3), 300, 7); // wider than the window: cut on the right
            renderer.SetSideOverlay(Picture(11, 17, 4), 11, 17);
            renderer.SetOverlay(Picture(9, 6, 5), 9, 6);
        }

        byte[] today = renderer.PresentForTest(game, GameWidth, GameHeight, window, PresentRotation.None);
        byte[] turned = renderer.PresentForTest(game, GameWidth, GameHeight, window, rotation);
        byte[] again = renderer.PresentForTest(game, GameWidth, GameHeight, window, rotation); // the turned overlays kept

        byte[] expected = PresentRotationMath.RotatePixels(today, (int)windowWidth, (int)windowWidth, (int)windowHeight, rotation);
        Assert.InRange(LargestDifference(expected, turned), 0, tolerance);
        Assert.Equal(turned, again);
        // the case tells a wrong turn apart: the opposite one is far off
        var opposite = (PresentRotation)((turn + 180) % 360);
        byte[] upsideDown = PresentRotationMath.RotatePixels(today, (int)windowWidth, (int)windowWidth, (int)windowHeight, opposite);
        Assert.True(LargestDifference(upsideDown, turned) > 50);
    }
}
