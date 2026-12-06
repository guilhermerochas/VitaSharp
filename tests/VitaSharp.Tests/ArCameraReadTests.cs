using System.Numerics;
using System.Reflection;
using VitaSharp.Core.Capture;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Host;
using VitaSharp.Core.Host.ArCards;
using VitaSharp.Core.Media;
using VitaSharp.Core.Memory;

namespace VitaSharp.Tests;

/// <summary>
/// What a game reads from the rear camera with "Ativar cartas VR" on, through sceCameraRead as the Table Top Tanks does
/// it (back camera, 640x480, ABGR = format 5, 60 fps, the buffer given at open): the marker of card 01 seen from the pose
/// of the user's F8 capture is a sharp, high-contrast square in the bytes the game gets, the channels are in the ABGR
/// order and the frame number advances on every read with the pose still. And the F8 capture keeps the last frame the
/// game read (<see cref="CameraLastRead"/>), decoded back from its format.
/// </summary>
[Collection("guest")] // CameraLastRead and guest memory are shared with CameraHleTests
public sealed class ArCameraReadTests(GuestMemoryFixture fixture) : IDisposable
{
    private const int Width = 640;
    private const int Height = 480;
    private const int FrameBytes = Width * Height * 4;
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "vitasharp-arcamera-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        CameraLastRead.Clear();
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, true);
        }
    }

    private static int Call(Camera camera, string name, params object[] args) =>
        (int)typeof(Camera).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(camera, args)!;

    /// <summary>The pose of the capture's "rear camera:" line: looking at (-0.193, 0.097) m, yaw 8, elevation 90, 34 cm,
    /// roll 0; card 01 (the square generic marker) where the capture had it, at (-0.200, 0.100), 6 degrees.</summary>
    private static ArEnvironment CaptureScene(bool wholeCard = false)
    {
        var scene = new ArScene();
        ArCard card = scene.Card(1);
        if (wholeCard)
        {
            card.Face = WholeCard(card.Face);
        }

        card.X = -0.200f;
        card.Y = 0.100f;
        card.Rotation = 6f * MathF.PI / 180f;
        var environment = new ArEnvironment(scene)
        {
            Pose = new ArPose(-0.193f, 0.097f, 8f * MathF.PI / 180f, MathF.PI / 2, 0.34f, 0f),
        };
        return environment;
    }

    /// <summary>Opens the back camera as the game does, reads <paramref name="reads"/> frames and returns the last
    /// one's bytes with every frame number read.</summary>
    private (byte[] Bytes, List<ulong> Frames) ReadAsTheGame(ICameraSource source, int reads)
    {
        GuestMemory memory = fixture.Memory;
        uint info = memory.Alloc(0x1000, "arcaminfo");
        uint read = memory.Alloc(0x1000, "arcamread");
        uint buffer = memory.Alloc(FrameBytes + 0x1000, "arcambuf");
        var camera = new Camera { HostOverride = new HostServices { Camera = source } };
        var frames = new List<ulong>();
        try
        {
            GuestMemory.Fill(info, 0, 0x30);
            GuestMemory.W32(info + 0x00, 0x30);
            GuestMemory.Write<ushort>(info + 0x06, 5); // ABGR
            GuestMemory.Write<ushort>(info + 0x08, 1); // 640x480
            GuestMemory.Write<ushort>(info + 0x0A, 60);
            GuestMemory.W32(info + 0x14, FrameBytes);
            GuestMemory.W32(info + 0x20, buffer);
            Assert.Equal(0, Call(camera, "sceCameraOpen", 1, info));
            Assert.Equal(0, Call(camera, "sceCameraStart", 1));
            for (int i = 0; i < reads; i++)
            {
                GuestMemory.Fill(read, 0, 0x48);
                GuestMemory.W32(read + 0x00, 0x48);
                GuestMemory.W32(read + 0x04, 0); // wait for the next frame
                Assert.Equal(0, Call(camera, "sceCameraRead", 1, read));
                Assert.Equal(0u, GuestMemory.R32(read + 0x0C)); // a new frame
                frames.Add(GuestMemory.Read<ulong>(read + 0x10));
            }

            byte[] bytes = GuestMemory.ReadSpan(buffer, FrameBytes).ToArray();
            Assert.Equal(0, Call(camera, "sceCameraClose", 1));
            return (bytes, frames);
        }
        finally
        {
            memory.Free(info);
            memory.Free(read);
            memory.Free(buffer);
        }
    }

    // ------------------------------------------------------------------ the game sees the marker

    /// <summary><paramref name="wholeCard"/>: the picture is the whole portrait card (the square marker above a white
    /// part where the number is), as the user's pictures were; stretched into the 8 cm square it was a flattened
    /// marker.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FromTheCapturesPoseTheGameReadsASharpSquareMarkerInAbgrAndNewFrameNumbers(bool wholeCard)
    {
        using ArEnvironment environment = CaptureScene(wholeCard);
        (byte[] bytes, List<ulong> frames) = ReadAsTheGame(environment, 3);

        // the frame number advances on every read with the Vita still
        Assert.True(frames[1] > frames[0] && frames[2] > frames[1], $"frames {string.Join(", ", frames)}");

        // ABGR: bytes R, G, B, A. The wood (red > green > blue) in the top-left corner, alpha 255 everywhere
        int corner = (8 * Width + 8) * 4;
        Assert.True(bytes[corner] > bytes[corner + 1] && bytes[corner + 1] > bytes[corner + 2], $"wood bytes {bytes[corner]},{bytes[corner + 1]},{bytes[corner + 2]}");
        for (int i = 3; i < bytes.Length; i += 4)
        {
            Assert.Equal(255, bytes[i]);
        }

        // the marker's black frame: the 4 outer corners are the extremes of x + y and x - y of the dark pixels near the
        // middle (the frame turned by 6 - 8 = -2 degrees)
        var dark = new List<Vector2>();
        for (int y = Height / 2 - 150; y < Height / 2 + 150; y++)
        {
            for (int x = Width / 2 - 150; x < Width / 2 + 150; x++)
            {
                if (Luma(bytes, x, y) < 60)
                {
                    dark.Add(new Vector2(x + 0.5f, y + 0.5f));
                }
            }
        }

        Assert.NotEmpty(dark);
        Vector2 topLeft = dark.MinBy(p => p.X + p.Y);
        Vector2 bottomRight = dark.MaxBy(p => p.X + p.Y);
        Vector2 topRight = dark.MaxBy(p => p.X - p.Y);
        Vector2 bottomLeft = dark.MinBy(p => p.X - p.Y);
        Vector2[] quad = [topLeft, topRight, bottomRight, bottomLeft];
        float[] sides = [Vector2.Distance(topLeft, topRight), Vector2.Distance(topRight, bottomRight), Vector2.Distance(bottomRight, bottomLeft), Vector2.Distance(bottomLeft, topLeft)];
        string where = string.Join(" ", quad.Select(p => $"({p.X:0},{p.Y:0})"));
        // a square, not flattened: equal sides and equal diagonals
        Assert.True(sides.Max() / sides.Min() < 1.04f, $"sides {string.Join(", ", sides.Select(s => s.ToString("0.0")))} at {where}");
        float diagonals = Vector2.Distance(topLeft, bottomRight) / Vector2.Distance(topRight, bottomLeft);
        Assert.InRange(diagonals, 0.97f, 1.03f);
        // its size: the outer frame is 88% of the 8 cm card, seen from 34 cm
        float expected = (1 - 2 * ArMarker.Margin) * ArScene.CardSize * ArRenderer.FocalPixels(Height) / 0.34f;
        Assert.True(MathF.Abs(sides.Average() - expected) < 0.04f * expected, $"side {sides.Average():0.0} px, expected {expected:0.0}");

        // straight sharp edges with a high contrast: along each side, 3 px inside is black and 3 px outside is the
        // white margin
        for (int side = 0; side < 4; side++)
        {
            Vector2 from = quad[side];
            Vector2 to = quad[(side + 1) % 4];
            var along = Vector2.Normalize(to - from);
            var outward = new Vector2(along.Y, -along.X); // the corners go clockwise on the screen (y down)
            for (int step = 1; step < 10; step++)
            {
                var point = Vector2.Lerp(from, to, step / 10f);
                int inside = Luma(bytes, point - outward * 3);
                int outside = Luma(bytes, point + outward * 3);
                Assert.True(inside < 40 && outside > 170, $"side {side}, point ({point.X:0},{point.Y:0}): inside {inside}, outside {outside}");
            }
        }
    }

    /// <summary>A square marker is told apart by its pattern, and a mirrored pattern is another marker: seen from
    /// above with the Vita upright, the card's top-left corner (red) is on the top-left of the frame and its top-right
    /// (blue) on the top-right; a camera turns the card's face, it never mirrors it.</summary>
    [Fact]
    public void FromAboveTheGameReadsTheCardTurnedNeverMirrored()
    {
        const int Side = 64;
        byte[] rgb = new byte[Side * Side * 3];
        Array.Fill(rgb, (byte)255);
        for (int y = 0; y < Side / 2; y++)
        {
            for (int x = 0; x < Side; x++)
            {
                int o = (y * Side + x) * 3;
                bool left = x < Side / 2;
                rgb[o] = (byte)(left ? 255 : 0);
                rgb[o + 1] = 0;
                rgb[o + 2] = (byte)(left ? 0 : 255);
            }
        }

        var scene = new ArScene();
        ArCard card = scene.Card(1);
        card.Face = new ArCardFace(rgb, Side, Side, "corners");
        card.X = 0f;
        card.Y = 0f;
        card.Rotation = 0f;
        using var environment = new ArEnvironment(scene)
        {
            Pose = new ArPose(0f, 0f, 0f, MathF.PI / 2, 0.34f, 0f),
        };
        (byte[] bytes, _) = ReadAsTheGame(environment, 1);

        Vector2 red = Centroid(bytes, (r, g, b) => r > 180 && g < 80 && b < 80);
        Vector2 blue = Centroid(bytes, (r, g, b) => b > 180 && r < 80 && g < 80);
        Assert.True(red.X < Width / 2f && blue.X > Width / 2f, $"red at ({red.X:0},{red.Y:0}), blue at ({blue.X:0},{blue.Y:0}): mirrored left-right");
        Assert.True(red.Y < Height / 2f && blue.Y < Height / 2f, $"red at ({red.X:0},{red.Y:0}), blue at ({blue.X:0},{blue.Y:0}): mirrored top-bottom");
    }

    private static Vector2 Centroid(byte[] rgba, Func<int, int, int, bool> wanted)
    {
        Vector2 sum = Vector2.Zero;
        int count = 0;
        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < Width; x++)
            {
                int o = (y * Width + x) * 4;
                if (wanted(rgba[o], rgba[o + 1], rgba[o + 2]))
                {
                    sum += new Vector2(x, y);
                    count++;
                }
            }
        }

        Assert.True(count > 0, "colour not in the frame");
        return sum / count;
    }

    // ------------------------------------------------------------------ the F8 capture keeps the frame the game read

    [Fact]
    public void TheCaptureKeepsTheLastFrameTheGameReadAsAPngWithItsNumber()
    {
        CameraLastRead.Clear();
        using ArEnvironment environment = CaptureScene();
        (byte[] bytes, List<ulong> frames) = ReadAsTheGame(environment, 2);

        (byte[] Rgba, int Width, int Height, int Format, ulong Number, long Reads)? latest = CameraLastRead.Latest(CameraLastRead.Back);
        Assert.NotNull(latest);
        Assert.Equal(frames[^1], latest.Value.Number);
        Assert.Equal(2, latest.Value.Reads);
        Assert.Equal(5, latest.Value.Format);
        // ABGR bytes are R, G, B, A: the decoded RGBA is the game's buffer byte for byte
        Assert.Equal(bytes, latest.Value.Rgba);
        Assert.Null(CameraLastRead.Latest(CameraLastRead.Front));

        Directory.CreateDirectory(_folder);
        List<string> lines = CameraLastRead.WritePngs(_folder);
        Assert.Equal($"rear camera last read: frame {frames[^1]} (2 delivered), 640x480 format=5 (ABGR), alpha 255..255 -> camera_back_last.png", Assert.Single(lines));
        (byte[] png, int pngWidth, int pngHeight) = StillImageCamera.Decode(File.ReadAllBytes(Path.Combine(_folder, "camera_back_last.png")), "png");
        Assert.Equal((Width, Height), (pngWidth, pngHeight));
        Assert.Equal(bytes, png);
        Assert.False(File.Exists(Path.Combine(_folder, "camera_front_last.png")));
    }

    [Fact]
    public void NoCameraReadMeansNoPictureInTheCapture()
    {
        CameraLastRead.Clear();
        Directory.CreateDirectory(_folder);
        Assert.Empty(CameraLastRead.WritePngs(_folder));
        Assert.Empty(Directory.GetFiles(_folder));
    }

    /// <summary>Every format the game can ask for comes back from its bytes to the picture: exact for ABGR/ARGB, within
    /// the YUV rounding for the others (flat 2x2 blocks, so the shared chroma is exact).</summary>
    [Theory]
    [InlineData(VitaCameraFormat.Abgr, true, 0)]
    [InlineData(VitaCameraFormat.Argb, true, 0)]
    [InlineData(VitaCameraFormat.Yuv422Packed, true, 3)]
    [InlineData(VitaCameraFormat.Yuv422Planar, false, 3)]
    [InlineData(VitaCameraFormat.Yuv420Planar, true, 3)]
    public void EachFormatDecodesBackToThePicture(int format, bool fullRange, int tolerance)
    {
        const int W = 16;
        const int H = 8;
        const int Stride = 20;
        byte[] rgba = new byte[W * H * 4];
        for (int y = 0; y < H; y++)
        {
            for (int x = 0; x < W; x++)
            {
                int o = (y * W + x) * 4;
                int block = (y / 2) * (W / 2) + x / 2;
                rgba[o] = (byte)(30 + block * 7 % 200);
                rgba[o + 1] = (byte)(200 - block * 5 % 180);
                rgba[o + 2] = (byte)(60 + block * 11 % 150);
                rgba[o + 3] = 255;
            }
        }

        (int i, int u, int v) = CameraImage.PlaneSizes(format, W, H, Stride);
        byte[] iPlane = new byte[i];
        byte[] uPlane = new byte[u];
        byte[] vPlane = new byte[v];
        CameraImage.Encode(rgba, W, H, format, fullRange, Stride, iPlane, uPlane, vPlane);
        byte[] back = new byte[W * H * 4];
        CameraImage.Decode(iPlane, uPlane, vPlane, format, fullRange, W, H, Stride, back);
        for (int k = 0; k < rgba.Length; k++)
        {
            Assert.True(Math.Abs(rgba[k] - back[k]) <= tolerance, $"byte {k}: {rgba[k]} -> {back[k]}");
        }
    }

    /// <summary>The square marker on top of a portrait card 1.5 times as tall, the rest white.</summary>
    private static ArCardFace WholeCard(ArCardFace marker)
    {
        int width = marker.Width;
        int height = marker.Height * 3 / 2;
        byte[] rgb = new byte[width * height * 3];
        Array.Fill(rgb, (byte)255);
        marker.Rgb.AsSpan(0, width * marker.Height * 3).CopyTo(rgb);
        return new ArCardFace(rgb, width, height, "whole card");
    }

    private static int Luma(byte[] rgba, int x, int y)
    {
        int o = (y * Width + x) * 4;
        return (rgba[o] + rgba[o + 1] + rgba[o + 2]) / 3;
    }

    private static int Luma(byte[] rgba, Vector2 point) => Luma(rgba, (int)MathF.Floor(point.X), (int)MathF.Floor(point.Y));
}
