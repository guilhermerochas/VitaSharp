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

    /// <summary>Neighbour: with VITASHARP_ANDROID_SURFACE_SIZE=game too, the picture keeps its own size and every
    /// fragment samples exactly one texel's centre; the bars are 124 and 125 pixels and change sides with the turn.</summary>
    [Theory]
    [InlineData(0, 124, 0, 960, 544)]
    [InlineData(90, 0, 124, 544, 960)]
    [InlineData(180, 125, 0, 960, 544)]
    [InlineData(270, 0, 125, 544, 960)]
    public void ASurfaceOfTheGamesHeightShowsThePicturePixelByPixel(int turn, int left, int top, uint width, uint height)
    {
        Assert.True(VitaSharp.Core.Util.SurfaceBufferSize.TryChoose("game", 2400, 1080, out int windowWidth, out int windowHeight));
        var rotation = (PresentRotation)turn;
        SurfaceTransformFlagsKHR transform = turn switch
        {
            90 => Rotate90,
            180 => Rotate180,
            270 => Rotate270,
            _ => Identity,
        };
        PresentOrientation orientation = PresentRotationMath.Choose(transform, All, new Extent2D((uint)windowWidth, (uint)windowHeight), windowWidth, windowHeight, prerotate: true);
        Assert.Equal((1209u, 544u), (orientation.Window.Width, orientation.Window.Height));
        Assert.Equal(turn is 90 or 270 ? (544u, 1209u) : (1209u, 544u), (orientation.Image.Width, orientation.Image.Height));
        Assert.Equal(rotation, orientation.Rotation);

        Rect2D picture = PresentRotationMath.Letterbox(960, 544, orientation.Window);
        Rect2D scissor = PresentRotationMath.MapRect(picture, orientation.Window, rotation);
        Assert.Equal((left, top, width, height), (scissor.Offset.X, scissor.Offset.Y, scissor.Extent.Width, scissor.Extent.Height));

        PresentMapping mapping = PresentRotationMath.SourceMapping(picture, orientation.Window, rotation, 960, 544, 960, 544);
        foreach ((int x, int y) in new[] { (0, 0), (959, 0), (0, 543), (959, 543), (700, 300) })
        {
            var pixel = new Rect2D(new Offset2D(picture.Offset.X + x, picture.Offset.Y + y), new Extent2D(1, 1));
            Rect2D fragment = PresentRotationMath.MapRect(pixel, orientation.Window, rotation);
            float fragmentX = fragment.Offset.X + 0.5f;
            float fragmentY = fragment.Offset.Y + 0.5f;
            Assert.Equal(x + 0.5f, mapping.SourceXPerX * fragmentX + mapping.SourceXPerY * fragmentY + mapping.SourceXOffset);
            Assert.Equal(y + 0.5f, mapping.SourceYPerX * fragmentX + mapping.SourceYPerY * fragmentY + mapping.SourceYOffset);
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
    [InlineData(90, 32, 128, 32, false, 0)] // 1:1, powers of two: the normalised coordinates are exact
    [InlineData(180, 32, 128, 32, false, 0)]
    [InlineData(270, 32, 128, 32, false, 0)]
    [InlineData(90, 32, 128, 32, true, 0)]
    [InlineData(180, 32, 128, 32, true, 0)]
    [InlineData(270, 32, 128, 32, true, 0)]
    [InlineData(90, 40, 240, 108, false, 2)]
    [InlineData(90, 40, 240, 108, true, 2)]
    [InlineData(270, 40, 240, 108, true, 2)]
    [InlineData(90, 40, 60, 108, true, 2)] // split screen: bars above and below
    [InlineData(90, 32, 81, 32, false, 0)] // a surface of the game's height: 1:1, bars of 8 and 9 pixels
    [InlineData(180, 32, 81, 32, false, 0)]
    [InlineData(270, 32, 81, 32, false, 0)]
    [InlineData(90, 32, 81, 32, true, 2)]
    [InlineData(270, 32, 81, 32, true, 2)]
    public void TheTurnedImageIsTodaysImageTurned(int turn, uint gameHeight, uint windowWidth, uint windowHeight, bool overlays, int tolerance)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        using var harness = new HleHarness(fixture, "presentrotation");
        using var renderer = new VulkanRenderer(new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false });
        const int GameWidth = 64;
        byte[] game = Picture(GameWidth, (int)gameHeight, 1);
        var window = new Extent2D(windowWidth, windowHeight);
        var rotation = (PresentRotation)turn;
        if (overlays)
        {
            renderer.SetStatusOverlay(Picture(13, 5, 2), 13, 5);
            renderer.SetCenterOverlay(Picture(300, 7, 3), 300, 7); // wider than the window: cut on the right
            renderer.SetSideOverlay(Picture(11, 17, 4), 11, 17);
            renderer.SetOverlay(Picture(9, 6, 5), 9, 6);
        }

        byte[] today = renderer.PresentForTest(game, GameWidth, gameHeight, window, PresentRotation.None);
        byte[] turned = renderer.PresentForTest(game, GameWidth, gameHeight, window, rotation);
        byte[] again = renderer.PresentForTest(game, GameWidth, gameHeight, window, rotation); // the turned overlays kept

        byte[] expected = PresentRotationMath.RotatePixels(today, (int)windowWidth, (int)windowWidth, (int)windowHeight, rotation);
        Assert.InRange(LargestDifference(expected, turned), 0, tolerance);
        Assert.Equal(turned, again);
        // the case tells a wrong turn apart: the opposite one is far off
        var opposite = (PresentRotation)((turn + 180) % 360);
        byte[] upsideDown = PresentRotationMath.RotatePixels(today, (int)windowWidth, (int)windowWidth, (int)windowHeight, opposite);
        Assert.True(LargestDifference(upsideDown, turned) > 50);
    }

    private static VulkanRenderer NewRenderer() =>
        new(new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false });

    /// <summary>Random pixels with every alpha, not only 255 (a game's surface holds whatever it blended there).</summary>
    private static byte[] Translucent(uint width, uint height, int seed)
    {
        byte[] pixels = new byte[width * height * 4];
        new Random(seed).NextBytes(pixels);
        return pixels;
    }

    private static void SetOverlays(VulkanRenderer renderer, int seed)
    {
        renderer.SetStatusOverlay(Picture(13, 5, seed), 13, 5);
        renderer.SetCenterOverlay(Picture(300, 7, seed + 1), 300, 7);
        renderer.SetSideOverlay(Picture(11, 17, seed + 2), 11, 17);
        renderer.SetOverlay(Picture(9, 6, seed + 3), 9, 6);
    }

    private static byte[] Turned(byte[] today, Extent2D window, int turn) =>
        PresentRotationMath.RotatePixels(today, (int)window.Width, (int)window.Width, (int)window.Height, (PresentRotation)turn);

    private static void SwapRedAndBlue(byte[] pixels)
    {
        for (int i = 0; i < pixels.Length; i += 4)
        {
            (pixels[i], pixels[i + 2]) = (pixels[i + 2], pixels[i]);
        }
    }

    /// <summary>
    /// The targets a game presents that are not a plain one shown whole, with every alpha and the overlays: another
    /// internal resolution (its image is scaled, the picture's place is not), a frame smaller than the surface it is in,
    /// and either channel order on both sides. Tolerance 0 where a fragment falls on a texel's centre and the sizes are
    /// powers of two; the scaled ones as in <see cref="TheTurnedImageIsTodaysImageTurned"/>.
    /// </summary>
    [SoftwareVulkanTheory]
    [InlineData(90, 64, 32, 0.75f, 128, 32, false, false, 2)]
    [InlineData(270, 64, 32, 0.75f, 128, 32, false, false, 2)]
    [InlineData(90, 64, 32, 2f, 128, 64, false, false, 0)] // the 2x image pixel by pixel
    [InlineData(180, 64, 32, 2f, 128, 64, false, false, 0)]
    [InlineData(270, 64, 32, 2f, 128, 32, false, false, 2)] // the 2x image halved
    [InlineData(90, 32, 16, 1f, 32, 32, false, false, 0)] // the target's top-left quarter, bars above and below
    [InlineData(180, 32, 16, 1f, 128, 16, false, false, 0)]
    [InlineData(270, 32, 16, 1f, 128, 16, false, false, 0)]
    [InlineData(90, 64, 32, 1f, 128, 32, true, false, 0)]
    [InlineData(90, 64, 32, 1f, 128, 32, false, true, 0)]
    [InlineData(270, 64, 32, 1f, 128, 32, true, true, 0)]
    public void EveryKindOfTargetIsTurned(int turn, uint shownWidth, uint shownHeight, float scale, uint windowWidth, uint windowHeight,
        bool rgbaGame, bool rgbaWindow, int tolerance)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        using var harness = new HleHarness(fixture, "presenttargets");
        using VulkanRenderer renderer = NewRenderer();
        const uint TargetWidth = 64;
        const uint TargetHeight = 32;
        byte[] game = Translucent((uint)(TargetWidth * scale), (uint)(TargetHeight * scale), 11);
        var window = new Extent2D(windowWidth, windowHeight);
        var target = new PresentTestTarget(shownWidth, shownHeight, scale,
            rgbaGame ? Format.R8G8B8A8Unorm : Format.B8G8R8A8Unorm, rgbaWindow ? Format.R8G8B8A8Unorm : Format.B8G8R8A8Unorm);
        SetOverlays(renderer, 20);

        byte[] today = renderer.PresentForTest(game, TargetWidth, TargetHeight, window, PresentRotation.None, target);
        byte[] turned = renderer.PresentForTest(game, TargetWidth, TargetHeight, window, (PresentRotation)turn, target);

        Assert.InRange(LargestDifference(Turned(today, window, turn), turned), 0, tolerance);
        Assert.True(LargestDifference(Turned(today, window, (turn + 180) % 360), turned) > 50);
    }

    /// <summary>The colours are the same whatever the channel order of the target and of the window's images. Without the
    /// side overlay, the only one that is blended and not copied.</summary>
    [SoftwareVulkanTheory]
    [InlineData(0)]
    [InlineData(90)]
    public void TheChannelOrdersChangeNoColour(int turn)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        using var harness = new HleHarness(fixture, "presentchannels");
        using VulkanRenderer renderer = NewRenderer();
        byte[] bgra = Translucent(64, 32, 12);
        byte[] rgba = (byte[])bgra.Clone();
        SwapRedAndBlue(rgba);
        var window = new Extent2D(128, 32);
        renderer.SetStatusOverlay(Picture(13, 5, 30), 13, 5);
        renderer.SetOverlay(Picture(9, 6, 31), 9, 6);

        byte[] plain = renderer.PresentForTest(bgra, 64, 32, window, (PresentRotation)turn);
        byte[] rgbaGame = renderer.PresentForTest(rgba, 64, 32, window, (PresentRotation)turn, new PresentTestTarget(GameFormat: Format.R8G8B8A8Unorm));
        byte[] rgbaWindow = renderer.PresentForTest(bgra, 64, 32, window, (PresentRotation)turn, new PresentTestTarget(WindowFormat: Format.R8G8B8A8Unorm));

        Assert.Equal(plain, rgbaGame);
        SwapRedAndBlue(rgbaWindow);
        Assert.Equal(plain, rgbaWindow);
    }

    /// <summary>A frame smaller than its surface, enlarged: the rest of the surface never bleeds into the picture's edge
    /// (there is red only in what is not shown). Today's blit may take those texels at the last half texel, so this case
    /// is not compared with it.</summary>
    [SoftwareVulkanTheory]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public void TheRestOfTheSurfaceDoesNotBleedIntoTheTurnedPicture(int turn)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        using var harness = new HleHarness(fixture, "presentbleed");
        using VulkanRenderer renderer = NewRenderer();
        byte[] game = new byte[64 * 32 * 4];
        for (int y = 0; y < 32; y++)
        {
            for (int x = 0; x < 64; x++)
            {
                int offset = (y * 64 + x) * 4;
                bool shown = x < 32 && y < 16;
                game[offset] = shown ? (byte)255 : (byte)0;
                game[offset + 2] = shown ? (byte)0 : (byte)255;
                game[offset + 3] = 255;
            }
        }

        byte[] turned = renderer.PresentForTest(game, 64, 32, new Extent2D(128, 64), (PresentRotation)turn, new PresentTestTarget(32, 16));

        for (int i = 0; i < turned.Length; i += 4)
        {
            Assert.Equal((255, 0, 0), (turned[i], turned[i + 1], turned[i + 2]));
        }
    }

    /// <summary>The turned pixels kept with an overlay are those of this overlay and of this turn: the same overlay on a
    /// display turned from 90 to 270 degrees (the same size) and back, then others of the same sizes, then none.</summary>
    [SoftwareVulkanFact]
    public void TheKeptTurnedOverlaysFollowTheTurnAndTheOverlay()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        using var harness = new HleHarness(fixture, "presentkeptoverlays");
        using VulkanRenderer renderer = NewRenderer();
        byte[] game = Translucent(64, 32, 13);
        var window = new Extent2D(128, 32);
        SetOverlays(renderer, 40);
        byte[] first = renderer.PresentForTest(game, 64, 32, window, PresentRotation.None);
        foreach (int turn in new[] { 90, 270, 90, 180 })
        {
            Assert.Equal(Turned(first, window, turn), renderer.PresentForTest(game, 64, 32, window, (PresentRotation)turn));
        }

        byte[] before = renderer.PresentForTest(game, 64, 32, window, PresentRotation.Clockwise90);
        SetOverlays(renderer, 50);
        byte[] after = renderer.PresentForTest(game, 64, 32, window, PresentRotation.Clockwise90);
        byte[] second = renderer.PresentForTest(game, 64, 32, window, PresentRotation.None);
        Assert.Equal(Turned(second, window, 90), after);
        Assert.NotEqual(before, after);

        renderer.SetStatusOverlay(null, 0, 0);
        renderer.SetCenterOverlay(null, 0, 0);
        renderer.SetSideOverlay(null, 0, 0);
        renderer.SetOverlay(null, 0, 0);
        byte[] bare = renderer.PresentForTest(game, 64, 32, window, PresentRotation.Clockwise90);
        Assert.Equal(Turned(renderer.PresentForTest(game, 64, 32, window, PresentRotation.None), window, 90), bare);
        Assert.NotEqual(after, bare);
    }
}
