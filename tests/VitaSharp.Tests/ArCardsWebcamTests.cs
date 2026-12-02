using VitaSharp.Core.Host;
using VitaSharp.Core.Host.ArCards;
using VitaSharp.Desktop.Host;
using VitaSharp.Desktop.Launcher;
using VitaSharp.Mobile.Core.Settings;

namespace VitaSharp.Tests;

/// <summary>
/// The "Minha webcam atras" background of the VR cards (<see cref="ArBackground.Webcam"/>): the host's webcam (the rear
/// camera's own source) behind the table and the cards, the same stream the game already opened (a webcam is opened
/// once), grey with a notice without a webcam, and the setting on both apps. Fake webcams with known pictures.
/// </summary>
[Collection("launcher")] // the in-game switch sets CaptureContext.RearCameraInfo, which ArCardsTests reads
public sealed class ArCardsWebcamTests
{
    private const int Width = 320;
    private const int Height = 240;

    /// <summary>A webcam whose frames the test publishes; counts how often it is opened and closed.</summary>
    private sealed class FakeWebcam : ICameraSource
    {
        public int Opens;
        public int Closes;
        public readonly List<Stream> Streams = new();

        public IReadOnlyList<string> DeviceNames => ["Fake webcam"];

        public ICameraStream? Open(CameraFacing facing, int width, int height, int fps)
        {
            Opens++;
            var stream = new Stream(this);
            Streams.Add(stream);
            return stream;
        }

        public void Dispose()
        {
        }

        public sealed class Stream(FakeWebcam owner) : ICameraStream
        {
            public CameraFrameBuffer Frames { get; } = new();

            public void Show(byte r, byte g, byte b)
            {
                byte[] rgba = new byte[16 * 12 * 4];
                for (int i = 0; i < rgba.Length; i += 4)
                {
                    rgba[i] = r;
                    rgba[i + 1] = g;
                    rgba[i + 2] = b;
                    rgba[i + 3] = 255;
                }

                Frames.Publish(rgba, 16, 12);
            }

            public void Dispose()
            {
                owner.Closes++;
            }
        }
    }

    /// <summary>Looking almost level across the table: the top of the picture is behind the table, the bottom is the table.</summary>
    private static ArPose Level => new(0f, 0f, 0f, ArPose.MinElevation, 0.5f, 0f);

    private static byte[] Render(ArEnvironment environment)
    {
        byte[] rgba = new byte[Width * Height * 4];
        environment.Render(rgba, Width, Height);
        return rgba;
    }

    private static (byte R, byte G, byte B) At(byte[] rgba, int x, int y)
    {
        int o = (y * Width + x) * 4;
        return (rgba[o], rgba[o + 1], rgba[o + 2]);
    }

    [Fact]
    public void TheWebcamIsBehindTheTableAndTheCardsStayInFront()
    {
        var webcam = new FakeWebcam();
        var environment = new ArEnvironment { Pose = Level, BackdropCamera = webcam };
        environment.SetBackground(ArBackground.Webcam);
        Assert.Equal(1, webcam.Opens);
        webcam.Streams[0].Show(255, 0, 255);
        Assert.False(environment.WebcamMissing);

        byte[] picture = Render(environment);
        Assert.Equal(((byte)255, (byte)0, (byte)255), At(picture, Width / 2, 5)); // behind the table: the webcam
        (byte r, byte g, byte b) = At(picture, Width / 2, Height - 5); // the table in front of it: wood
        Assert.True(r > b && g < 200 && !(r == 255 && b == 255), $"table {r},{g},{b}");

        // straight down over card 01: its black frame is drawn over everything
        ArCard card = new ArScene().Card(1);
        environment.Pose = new ArPose(card.X, card.Y, 0f, MathF.PI / 2, 0.2f, 0f);
        picture = Render(environment);
        float focal = ArRenderer.FocalPixels(Height);
        int frameY = (int)(Height / 2f - (0.5f - 0.123f) * ArScene.CardSize * MathF.Cos(card.Rotation) * focal / 0.2f);
        int frameX = (int)(Width / 2f - (0.5f - 0.123f) * ArScene.CardSize * MathF.Sin(card.Rotation) * focal / 0.2f);
        (r, g, b) = At(picture, frameX, frameY);
        Assert.True(r < 60 && g < 60 && b < 60, $"card frame {r},{g},{b}");
    }

    [Fact]
    public void ANewWebcamPictureIsRenderedAgain()
    {
        var webcam = new FakeWebcam();
        var environment = new ArEnvironment { Pose = Level, BackdropCamera = webcam };
        environment.SetBackground(ArBackground.Webcam);
        webcam.Streams[0].Show(200, 0, 0);
        environment.Tick(1_000_000);
        Render(environment);
        long version = environment.Version;
        webcam.Streams[0].Show(0, 0, 200);
        environment.Tick(1_100_000);
        Assert.NotEqual(version, environment.Version); // the camera's thread renders again
        Assert.Equal(((byte)0, (byte)0, (byte)200), At(Render(environment), Width / 2, 5));
    }

    [Fact]
    public void WithoutAWebcamTheBackgroundIsGreyWithANotice()
    {
        var environment = new ArEnvironment { Pose = Level };
        environment.SetBackground(ArBackground.Webcam);
        Assert.True(environment.WebcamMissing);
        Assert.Equal((ArRenderer.NoWebcamGrey, ArRenderer.NoWebcamGrey, ArRenderer.NoWebcamGrey), At(Render(environment), Width / 2, 5));
        Assert.Contains("no webcam: grey", environment.Describe());

        // a webcam that has not sent a picture yet: grey too
        var webcam = new FakeWebcam();
        environment.BackdropCamera = webcam;
        Assert.True(environment.WebcamMissing);
        Assert.Equal((ArRenderer.NoWebcamGrey, ArRenderer.NoWebcamGrey, ArRenderer.NoWebcamGrey), At(Render(environment), Width / 2, 5));
        Assert.NotNull(ArPanelOverlay.Render(environment, 1f, "Tab"));
    }

    [Fact]
    public void LeavingTheWebcamBackgroundClosesTheWebcamAndOtherBackgroundsNeverOpenIt()
    {
        var webcam = new FakeWebcam();
        var environment = new ArEnvironment { BackdropCamera = webcam };
        environment.SetBackground(ArBackground.Room);
        environment.SetBackground(ArBackground.Dark);
        Assert.Equal(0, webcam.Opens);
        environment.SetBackground(ArBackground.Webcam);
        environment.SetBackground(ArBackground.Room);
        Assert.Equal((1, 1), (webcam.Opens, webcam.Closes));
        Assert.False(environment.WebcamMissing);
    }

    [Fact]
    public void InGameTheBackgroundSharesTheRearCameraStreamTheGameOpened()
    {
        var webcam = new FakeWebcam();
        var cardsSwitch = new ArCardsSwitch(new FacingCameras(null, webcam), null, () => new ArEnvironment { Pose = Level }, enabled: false);
        using ICameraStream game = cardsSwitch.Open(CameraFacing.Back, 640, 480, 30)!;
        webcam.Streams[0].Show(0, 255, 0);
        cardsSwitch.SetEnabled(true);
        var panel = new ArPanel(cardsSwitch.Environment, cardsSwitch);
        Assert.True(panel.PointerDown(ArPanel.WebcamButton.X + 5, ArPanel.WebcamButton.Y + 5));
        Assert.Equal(ArBackground.Webcam, cardsSwitch.Environment.Snapshot().Background);
        Assert.Equal(1, webcam.Opens); // the webcam is opened once
        Assert.Equal(((byte)0, (byte)255, (byte)0), At(Render(cardsSwitch.Environment), Width / 2, 5));
        cardsSwitch.SetEnabled(false);
    }

    [Theory]
    [InlineData("", ArBackground.Dark)]
    [InlineData("room", ArBackground.Room)]
    [InlineData("webcam", ArBackground.Webcam)]
    [InlineData(" Webcam ", ArBackground.Webcam)]
    [InlineData("garbage", ArBackground.Dark)]
    public void TheSettingIsTheSameOnBothAppsAndDarkByDefault(string value, ArBackground expected)
    {
        Assert.Equal(expected, ArCardsOption.ParseBackground(value));
        Assert.Equal(ArBackground.Dark, ArCardsOption.ParseBackground(null));
        Assert.Equal("", new LauncherSettings().ArCardsBackground);
        Assert.Equal("", new AppPreferences().ArCardsBackground);
        Assert.DoesNotContain(new LauncherSettings().RunOptions(), o => o.StartsWith(ArCardsOption.BackgroundOption, StringComparison.Ordinal));
        string setting = ArCardsOption.BackgroundValue(expected);
        if (setting.Length > 0)
        {
            Assert.Contains($"--ar-cards-background={setting}", new LauncherSettings { ArCardsBackground = setting }.RunOptions());
        }
    }
}
