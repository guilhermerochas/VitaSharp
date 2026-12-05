using System.Diagnostics;
using VitaSharp.Core.Host.ArCards;
using Xunit.Abstractions;

namespace VitaSharp.Tests;

/// <summary>
/// The table renderer's speed-up (<see cref="ArRenderer"/>): every picture is byte for byte the one of the renderer
/// before it (<see cref="ArRendererReference"/>), for every background, pose and card layout here; nothing is allocated
/// per frame; the time per 640x480 frame is printed (no assertion on the host's speed).
/// </summary>
public sealed class ArRendererSpeedTests(ITestOutputHelper output)
{
    private const int Width = 640;
    private const int Height = 480;

    public static TheoryData<string> Cases => new()
    {
        "over-dark", "over-room", "level-dark", "level-room", "level-webcam", "level-nowebcam", "down-card1", "rolled-yawed",
        "close-edge", "cards-off", "odd-size",
    };

    private static (ArScene Scene, ArPose Pose, byte[] Backdrop, int BackdropWidth, int BackdropHeight, int Width, int Height) Case(string name)
    {
        var scene = new ArScene();
        ArPose pose = ArPose.OverTable;
        byte[] backdrop = [];
        int backdropWidth = 0;
        int backdropHeight = 0;
        int width = Width;
        int height = Height;
        var level = new ArPose(0f, 0f, 0.3f, ArPose.MinElevation, 0.5f, 0f);
        switch (name)
        {
            case "over-room":
                scene.Background = ArBackground.Room;
                break;
            case "level-dark":
                pose = level;
                break;
            case "level-room":
                scene.Background = ArBackground.Room;
                pose = level;
                break;
            case "level-webcam":
            case "level-nowebcam":
                scene.Background = ArBackground.Webcam;
                pose = level;
                if (name == "level-webcam")
                {
                    (backdropWidth, backdropHeight) = (64, 48);
                    backdrop = new byte[64 * 48 * 4];
                    new Random(5).NextBytes(backdrop);
                }

                break;
            case "down-card1":
                ArCard card = scene.Card(1);
                pose = new ArPose(card.X, card.Y, 0f, MathF.PI / 2, 0.2f, 0f);
                break;
            case "rolled-yawed":
                pose = new ArPose(0.05f, -0.1f, 2.2f, 0.9f, 0.45f, 0.7f);
                scene.Card(3).Rotation = 1.1f;
                break;
            case "close-edge":
                pose = new ArPose(0.68f, 0.44f, -0.8f, 1.0f, 0.13f, -0.3f);
                break;
            case "cards-off":
                foreach (ArCard each in scene.Cards)
                {
                    each.OnTable = each.Number % 2 == 0;
                }

                scene.Card(2).X = 0.66f;
                break;
            case "odd-size":
                (width, height) = (333, 211);
                break;
        }

        return (scene, pose, backdrop, backdropWidth, backdropHeight, width, height);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void ThePictureIsByteForByteTheOneOfTheRendererBefore(string name)
    {
        (ArScene scene, ArPose pose, byte[] backdrop, int backdropWidth, int backdropHeight, int width, int height) = Case(name);
        byte[] expected = new byte[width * height * 4];
        byte[] actual = new byte[width * height * 4];
        ArRendererReference.Render(scene, pose, expected, width, height, backdrop, backdropWidth, backdropHeight);
        ArRenderer.Render(scene, pose, actual, width, height, backdrop, backdropWidth, backdropHeight, ArRenderQuality.Basic);
        int first = expected.AsSpan().CommonPrefixLength(actual);
        Assert.True(first == expected.Length, $"{name}: first difference at pixel {first / 4} ({first / 4 % width}, {first / 4 / width})");
    }

    /// <summary>The calling thread's band is the empty background above the table and the others have the table and the
    /// cards: it ends first and has to block until they do, which the small frame before did not need.</summary>
    [Fact]
    public void AFrameThatWaitsForTheOtherBandsAllocatesNothing()
    {
        const int TallHeight = 1920;
        var scene = new ArScene();
        var level = new ArPose(0f, 0f, 0.3f, ArPose.MinElevation, 0.5f, 0f);
        byte[] rgba = new byte[Width * TallHeight * 4];
        int bands = ArRenderer.Bands;
        ArRenderer.Bands = 4;
        try
        {
            ArRenderer.Render(scene, level, rgba, 16, 192);
            long before = ThreadAllocations.Start();
            ArRenderer.Render(scene, level, rgba, Width, TallHeight);
            Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        finally
        {
            ArRenderer.Bands = bands;
        }
    }

    [Fact]
    public void AFrameAllocatesNothingAndItsTimeIsReported()
    {
        var scene = new ArScene();
        byte[] rgba = new byte[Width * Height * 4];
        for (int i = 0; i < 10; i++)
        {
            ArRenderer.Render(scene, ArPose.OverTable, rgba, Width, Height);
            ArRendererReference.Render(scene, ArPose.OverTable, rgba, Width, Height);
        }

        long before = ThreadAllocations.Start();
        ArRenderer.Render(scene, ArPose.OverTable, rgba, Width, Height);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        const int Frames = 30;
        var clock = Stopwatch.StartNew();
        for (int i = 0; i < Frames; i++)
        {
            ArRendererReference.Render(scene, ArPose.OverTable, rgba, Width, Height);
        }

        double reference = clock.Elapsed.TotalMilliseconds / Frames;
        clock.Restart();
        for (int i = 0; i < Frames; i++)
        {
            ArRenderer.Render(scene, ArPose.OverTable, rgba, Width, Height);
        }

        double now = clock.Elapsed.TotalMilliseconds / Frames;
        int bands = ArRenderer.Bands;
        ArRenderer.Bands = 1;
        clock.Restart();
        for (int i = 0; i < Frames; i++)
        {
            ArRenderer.Render(scene, ArPose.OverTable, rgba, Width, Height);
        }

        double oneCore = clock.Elapsed.TotalMilliseconds / Frames;
        ArRenderer.Bands = bands;
        output.WriteLine($"AR camera {Width}x{Height} (over the table, dark): before {reference:0.00} ms, now {now:0.00} ms per frame ({bands} bands; {oneCore:0.00} ms on one core)");

        // the sharp mode against the basic one, over the table and close over card 01 (the card fills the picture)
        ArCard card = scene.Card(1);
        var close = new ArPose(card.X, card.Y, 0f, MathF.PI / 2, 0.15f, 0f);
        foreach ((string label, ArPose pose) in new[] { ("over the table", ArPose.OverTable), ("close over card 01", close) })
        {
            double basic = Time(pose, ArRenderQuality.Basic);
            double sharp = Time(pose, ArRenderQuality.Sharp);
            output.WriteLine($"AR camera {Width}x{Height} ({label}): basic {basic:0.00} ms, sharp {sharp:0.00} ms per frame ({bands} bands)");
        }

        double Time(ArPose pose, ArRenderQuality quality)
        {
            ArRenderer.Render(scene, pose, rgba, Width, Height, default, 0, 0, quality);
            clock.Restart();
            for (int i = 0; i < Frames; i++)
            {
                ArRenderer.Render(scene, pose, rgba, Width, Height, default, 0, 0, quality);
            }

            return clock.Elapsed.TotalMilliseconds / Frames;
        }
    }
}
