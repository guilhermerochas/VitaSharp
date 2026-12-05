using VitaSharp.Core.Capture;
using VitaSharp.Core.Host.ArCards;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// The card pictures on the virtual table (<see cref="ArRenderer"/>): a picture that is not square keeps its proportions
/// (a real AR Play Card is a portrait card, the square marker above its number) instead of being stretched into the
/// 8 cm square, which flattened the marker so that games did not recognise it; the log says when a picture is not
/// square. Synthetic faces only.
/// </summary>
[Collection("launcher")] // the log sink is global
public sealed class ArCardsPictureTests : IDisposable
{
    private const int Width = 640;
    private const int Height = 480;
    private const float Distance = 0.3f;
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "vitasharp-arcards-picture-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, true);
        }
    }

    [Theory]
    [InlineData(64, 96)]
    [InlineData(96, 64)]
    [InlineData(64, 64)]
    public void TheCardOnTheTableHasThePicturesProportions(int faceWidth, int faceHeight)
    {
        byte[] rgba = RenderAlone(Black(faceWidth, faceHeight));

        (int across, int down) = DarkExtent(rgba);
        float expected = (float)faceHeight / faceWidth;
        float measured = (float)down / across;
        Assert.True(MathF.Abs(measured - expected) < 0.04f * expected, $"{faceWidth}x{faceHeight}: the card is {across} x {down} pixels (ratio {measured:0.000}, the picture's is {expected:0.000})");
        // the shorter side is the 8 cm of the square card: focal / distance pixels per metre
        float shorter = Math.Min(across, down);
        float eightCentimetres = ArScene.CardSize * ArRenderer.FocalPixels(Height) / Distance;
        Assert.True(MathF.Abs(shorter - eightCentimetres) <= 2f, $"shorter side {shorter} px, 8 cm is {eightCentimetres:0.0} px");
    }

    [Fact]
    public void APortraitCardIsPickedOverItsWholeHeight()
    {
        var scene = new ArScene();
        ArCard card = scene.Card(1);
        var environment = new ArEnvironment(scene);
        float northX = card.X - 0.05f * MathF.Sin(card.Rotation);
        float northY = card.Y + 0.05f * MathF.Cos(card.Rotation);
        // 5 cm towards its top edge: off the square 8 cm card, on the 8 x 12 cm portrait one
        Assert.Equal(0, environment.CardAt(northX, northY));
        environment.EditScene(s => s.Card(1).Face = Black(64, 96));
        Assert.Equal(1, environment.CardAt(northX, northY));
        ArCardView view = environment.Snapshot().Cards.First(c => c.Number == 1);
        Assert.Equal(ArScene.CardSize / 2, view.HalfWidth);
        Assert.Equal(ArScene.CardSize * 0.75f, view.HalfHeight, 5);
    }

    [Fact]
    public void ThePictureThatIsNotSquareIsInTheLogAndTheSquareOneIsNot()
    {
        Directory.CreateDirectory(_folder);
        CapturePng.Write(Path.Combine(_folder, "1.png"), Rgba(32, 48), 32, 48);
        CapturePng.Write(Path.Combine(_folder, "2.png"), Rgba(32, 32), 32, 32);
        ILogSink? saved = Log.Sink;
        var sink = new CollectingSink(saved);
        Log.Sink = sink;
        var scene = new ArScene();
        try
        {
            Assert.Equal([1, 2], scene.LoadUserCards(_folder));
        }
        finally
        {
            Log.Sink = saved;
        }

        Assert.True(sink.Contains("card 01 (1.png) is 32x48, not square: the card is drawn 8.0 x 12.0 cm"), "no line for the portrait picture");
        Assert.False(sink.Contains("card 02 (2.png)"), "a line for the square picture");
        Assert.Equal(ArScene.CardSize / 2, scene.Card(2).Face.HalfWidth);
        Assert.Equal(ArScene.CardSize / 2, scene.Card(2).Face.HalfHeight);
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>Card 01 alone on the table, at the origin, unturned, seen straight down from <see cref="Distance"/>.</summary>
    private static byte[] RenderAlone(ArCardFace face)
    {
        var scene = new ArScene { Background = ArBackground.Room };
        foreach (ArCard each in scene.Cards)
        {
            each.OnTable = each.Number == 1;
        }

        ArCard card = scene.Card(1);
        card.X = 0f;
        card.Y = 0f;
        card.Rotation = 0f;
        card.Face = face;
        byte[] rgba = new byte[Width * Height * 4];
        ArRenderer.Render(scene, new ArPose(0f, 0f, 0f, MathF.PI / 2, Distance, 0f), rgba, Width, Height);
        return rgba;
    }

    /// <summary>The dark pixels along the middle row and the middle column (the black card on the wood).</summary>
    private static (int Across, int Down) DarkExtent(byte[] rgba)
    {
        int across = 0;
        for (int x = 0; x < Width; x++)
        {
            across += Luma(rgba, x, Height / 2) < 60 ? 1 : 0;
        }

        int down = 0;
        for (int y = 0; y < Height; y++)
        {
            down += Luma(rgba, Width / 2, y) < 60 ? 1 : 0;
        }

        return (across, down);
    }

    private static int Luma(byte[] rgba, int x, int y)
    {
        int o = (y * Width + x) * 4;
        return (rgba[o] + rgba[o + 1] + rgba[o + 2]) / 3;
    }

    private static ArCardFace Black(int width, int height) => new(new byte[width * height * 3], width, height, $"black {width}x{height}");

    private static byte[] Rgba(int width, int height)
    {
        byte[] rgba = new byte[width * height * 4];
        for (int i = 3; i < rgba.Length; i += 4)
        {
            rgba[i] = 255;
        }

        return rgba;
    }

    private sealed class CollectingSink(ILogSink? next) : ILogSink
    {
        private readonly List<string> _messages = [];

        public void Write(LogLevel level, string thread, string message)
        {
            lock (_messages)
            {
                _messages.Add(message);
            }

            next?.Write(level, thread, message);
        }

        public bool Contains(string text)
        {
            lock (_messages)
            {
                return _messages.Exists(m => m.Contains(text, StringComparison.Ordinal));
            }
        }
    }
}
