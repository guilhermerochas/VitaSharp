using System.Diagnostics;
using System.Numerics;
using VitaSharp.Core.Capture;
using VitaSharp.Core.Host;
using VitaSharp.Core.Host.ArCards;
using VitaSharp.Core.Input;
using VitaSharp.Core.Media;
using VitaSharp.Desktop.Launcher;
using VitaSharp.Mobile.Core.Settings;
using Xunit.Abstractions;

namespace VitaSharp.Tests;

/// <summary>
/// "Ativar cartas VR" (<see cref="ArCardsOption"/>, <see cref="ArEnvironment"/>): off by default on both apps and, off,
/// the cameras and sensors stay exactly as configured; on, the rear camera shows the virtual table seen from the virtual
/// Vita's pose and the accelerometer reads the gravity of that same pose. Synthetic scenes only (generic markers).
/// </summary>
[Collection("launcher")] // shares CaptureContext.RearCameraInfo with ArCardsSwitchTests
public sealed class ArCardsTests(ITestOutputHelper output) : IDisposable
{
    private const int Width = 640;
    private const int Height = 480;
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "vitasharp-arcards-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        CaptureContext.RearCameraInfo = null;
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, true);
        }
    }

    // ------------------------------------------------------------------ the option: off by default, off changes nothing

    [Fact]
    public void TheOptionIsOffByDefaultOnBothAppsAndAddsNoRunOption()
    {
        Assert.False(ArCardsOption.DefaultEnabled);
        Assert.False(new LauncherSettings().ArCards);
        Assert.False(new AppPreferences().ArCards);
        Assert.False(EffectiveSettings.Resolve(new AppPreferences(), null).ArCards);
        Assert.DoesNotContain(new LauncherSettings().RunOptions("PCSB00001"), o => o.StartsWith(ArCardsOption.Option, StringComparison.Ordinal));
        Assert.True(new GameOptions().IsDefault);
        Assert.False(new GameSettings().HasOverrides);
    }

    [Fact]
    public void TheGameChoiceWinsOverTheGlobalOneTheSameWayOnBothApps()
    {
        var desktop = new LauncherSettings { Games = { ["PCSB00001"] = new GameOptions { ArCards = true } } };
        Assert.Contains("--ar-cards=on", desktop.RunOptions("PCSB00001"));
        Assert.DoesNotContain("--ar-cards=on", desktop.RunOptions("PCSB00002"));
        var globalOn = new LauncherSettings { ArCards = true, Games = { ["PCSB00001"] = new GameOptions { ArCards = false } } };
        Assert.DoesNotContain("--ar-cards=on", globalOn.RunOptions("PCSB00001"));
        Assert.Contains("--ar-cards=on", globalOn.RunOptions("PCSB00002"));

        Assert.True(EffectiveSettings.Resolve(new AppPreferences(), new GameSettings { ArCards = true }).ArCards);
        Assert.False(EffectiveSettings.Resolve(new AppPreferences { ArCards = true }, new GameSettings { ArCards = false }).ArCards);
        Assert.True(EffectiveSettings.Resolve(new AppPreferences { ArCards = true }, null).ArCards);
        Assert.True(new GameSettings { ArCards = false }.HasOverrides);
    }

    [Fact]
    public void OffLeavesTheCamerasAndSensorsUntouchedByteForByte()
    {
        (byte[] frontPixels, StillImageCamera front) = Picture(32, 24, 11);
        (byte[] backPixels, StillImageCamera back) = Picture(40, 30, 77);
        var cameras = new FacingCameras(front, back);
        var motion = new FixedMotion();
        using var host = new HostServices { Camera = cameras, Motion = motion };

        Assert.Null(ArCardsOption.Apply(host, enabled: false, _folder));

        Assert.Same(cameras, host.Camera);
        Assert.Same(motion, host.Motion);
        Assert.Null(CaptureContext.RearCameraInfo);
        Assert.False(Directory.Exists(_folder)); // off creates nothing either
        Assert.Equal(backPixels, Latest(host.Camera!, CameraFacing.Back));
        Assert.Equal(frontPixels, Latest(host.Camera!, CameraFacing.Front));
    }

    [Fact]
    public void OnTheRearCameraAndSensorsComeFromTheEnvironmentAndTheFrontCameraKeepsItsSource()
    {
        (byte[] frontPixels, StillImageCamera front) = Picture(32, 24, 11);
        (_, StillImageCamera back) = Picture(40, 30, 77);
        using var host = new HostServices { Camera = new FacingCameras(front, back), Motion = new FixedMotion() };

        ArEnvironment? environment = ArCardsOption.Apply(host, enabled: true, _folder);

        Assert.NotNull(environment);
        Assert.Same(environment, host.Camera);
        Assert.Same(environment, host.Motion);
        Assert.True(Directory.Exists(_folder)); // the empty card folder shows where the pictures go
        Assert.Equal(frontPixels, Latest(host.Camera!, CameraFacing.Front));
        byte[] rear = Latest(host.Camera!, CameraFacing.Back, Width, Height);
        Assert.Equal(Width * Height * 4, rear.Length);
        // the F8 capture says where the rear camera's picture comes from
        string info = CaptureContext.RearCameraInfo!();
        Assert.Contains("Ambiente AR virtual", info);
        Assert.Contains("background dark", info);
        Assert.Contains("01 at", info);
        Assert.Contains("Vita looking at", info);
    }

    // ------------------------------------------------------------------ the picture

    [Fact]
    public void OverCard01TheMarkerIsWhereTheCameraGeometryPutsIt()
    {
        var environment = new ArEnvironment();
        ArCard card = new ArScene().Card(1);
        const float Distance = 0.2f;
        environment.Pose = new ArPose(card.X, card.Y, 0f, MathF.PI / 2, Distance, 0f);
        byte[] rgba = new byte[Width * Height * 4];
        environment.Render(rgba, Width, Height);

        // straight down, top edge north: a table point (x, y) lands at the centre + (dx, -dy) * focal / Distance
        float frameBand = 0.5f - (15f / 256 + 48f / 256) / 2; // between the white margin and the inner area
        Assert.True(Luma(At(card, 0f, frameBand)) < 60, "black frame above the middle");
        Assert.True(Luma(At(card, frameBand, 0f)) < 60, "black frame right of the middle");
        Assert.True(Luma(At(card, 0f, 0.5f - 0.015f)) > 200, "white margin");
        // the orientation square is in the inner top-left corner only: the picture is not mirrored or turned
        Assert.True(Luma(At(card, -0.26f, 0.26f)) < 60, "orientation square, top left");
        Assert.True(Luma(At(card, 0.26f, 0.26f)) > 200, "top right is white");
        Assert.True(Luma(At(card, -0.26f, -0.26f)) > 200, "bottom left is white");
        Assert.True(Luma(At(card, 0.26f, -0.26f)) > 200, "bottom right is white");
        // just off the card: the table's wood
        byte[] wood = At(card, 0.5f + 0.1f, 0f);
        Assert.True(wood[0] > wood[1] && wood[1] > wood[2] && wood[0] > 100, $"wood {wood[0]},{wood[1]},{wood[2]}");

        byte[] At(ArCard c, float u, float v)
        {
            float cos = MathF.Cos(c.Rotation);
            float sin = MathF.Sin(c.Rotation);
            float x = c.X + (u * cos - v * sin) * ArScene.CardSize;
            float y = c.Y + (u * sin + v * cos) * ArScene.CardSize;
            float focal = ArRenderer.FocalPixels(Height);
            int px = (int)MathF.Floor(Width / 2f + (x - card.X) * focal / Distance);
            int py = (int)MathF.Floor(Height / 2f - (y - card.Y) * focal / Distance);
            int o = (py * Width + px) * 4;
            return [rgba[o], rgba[o + 1], rgba[o + 2]];
        }
    }

    [Fact]
    public void TurningTheVitaTurnsThePictureTheOtherWay()
    {
        // yaw 90 degrees (counter-clockwise from above): north, which was up, now points to the picture's right
        var environment = new ArEnvironment();
        ArCard card = new ArScene().Card(1);
        environment.Pose = new ArPose(card.X, card.Y, MathF.PI / 2, MathF.PI / 2, 0.2f, 0f);
        byte[] rgba = new byte[Width * Height * 4];
        environment.Render(rgba, Width, Height);
        float focal = ArRenderer.FocalPixels(Height);
        // the card's top-left orientation square (world offset rotated by the card's own turn)
        float u = -0.26f * ArScene.CardSize, v = 0.26f * ArScene.CardSize;
        float dx = u * MathF.Cos(card.Rotation) - v * MathF.Sin(card.Rotation);
        float dy = u * MathF.Sin(card.Rotation) + v * MathF.Cos(card.Rotation);
        // device right = world north, device up = world west
        int px = (int)MathF.Floor(Width / 2f + dy * focal / 0.2f);
        int py = (int)MathF.Floor(Height / 2f - (-dx) * focal / 0.2f);
        int o = (py * Width + px) * 4;
        Assert.True(Luma([rgba[o], rgba[o + 1], rgba[o + 2]]) < 60);
    }

    [Fact]
    public void TheDarkBackgroundIsDarkAndTheRoomIsNot()
    {
        var environment = new ArEnvironment();
        // looking almost level across the table: the upper half of the picture is what is behind it
        environment.Pose = new ArPose(0f, 0f, 0f, ArPose.MinElevation, 0.5f, 0f);
        byte[] rgba = new byte[Width * Height * 4];
        environment.Render(rgba, Width, Height);
        Assert.True(Luma(Pixel(rgba, Width / 2, 10)) < 20);
        environment.EditScene(scene => scene.Background = ArBackground.Room);
        environment.Render(rgba, Width, Height);
        Assert.True(Luma(Pixel(rgba, Width / 2, 10)) > 120);
    }

    [Fact]
    public void RenderingAllocatesNothingAndItsCostIsReported()
    {
        var environment = new ArEnvironment();
        byte[] rgba = new byte[Width * Height * 4];
        environment.Render(rgba, Width, Height);
        long before = GC.GetAllocatedBytesForCurrentThread();
        environment.Render(rgba, Width, Height);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        const int Frames = 20;
        for (int i = 0; i < 5; i++)
        {
            environment.Render(rgba, Width, Height);
        }

        var clock = Stopwatch.StartNew();
        for (int i = 0; i < Frames; i++)
        {
            environment.Render(rgba, Width, Height);
        }

        output.WriteLine($"AR camera {Width}x{Height}: {clock.Elapsed.TotalMilliseconds / Frames:0.00} ms per frame (no assertion: host speed varies)");
    }

    // ------------------------------------------------------------------ the sensors

    [Theory]
    [InlineData(0f)]
    [InlineData(90f)]
    [InlineData(-135f)]
    public void ATiltedPoseReadsTheExpectedAccelerometerInTheVitasAxes(float yawDegrees)
    {
        const float Deg = MathF.PI / 180;
        // top edge raised 30 degrees: the rear camera looks 60 degrees down; turning about the vertical changes nothing
        var tilted = new ArPose(0f, 0f, yawDegrees * Deg, 60 * Deg, 0.3f, 0f);
        AssertClose(new Vector3(0f, -0.5f, -MathF.Sqrt(3) / 2), tilted.Gravity);
        AssertClose(MotionAxes.TiltGravity(30 * Deg, 0f), tilted.Gravity);
        // flat (straight down) is the Vita lying screen up
        AssertClose(new Vector3(0, 0, -1), new ArPose(0f, 0f, yawDegrees * Deg, MathF.PI / 2, 0.3f, 0f).Gravity);
        // rolled 90 degrees about the view axis while looking 60 degrees down: the slope is along the x axis now
        AssertClose(new Vector3(-0.5f, 0f, -MathF.Sqrt(3) / 2), new ArPose(0f, 0f, yawDegrees * Deg, 60 * Deg, 0.3f, 90 * Deg).Gravity);
    }

    [Fact]
    public void TheSensorsFollowThePoseThroughABoundedRotation()
    {
        var environment = new ArEnvironment();
        environment.Pose = new ArPose(0f, 0f, 0f, MathF.PI / 2, 0.3f, 0f);
        Span<MotionSample> samples = stackalloc MotionSample[64];
        Assert.Equal(1, environment.Generate(1_000_000, samples));
        AssertClose(new Vector3(0, 0, -1), samples[0].Acceleration);

        environment.Pose = new ArPose(0f, 0f, 0f, MathF.PI / 3, 0.3f, 0f); // 30 degrees in one jump
        int n = environment.Generate(1_000_000 + 25 * ArEnvironment.StepUs, samples);
        Assert.Equal(25, n);
        float turned = 0;
        for (int i = 0; i < n; i++)
        {
            Assert.True(samples[i].AngularVelocity.Length() <= ArEnvironment.MaxRate + 1e-3f);
            turned += samples[i].AngularVelocity.X * ArEnvironment.StepUs / 1e6f;
        }

        Assert.InRange(turned, 30 * MathF.PI / 180 - 1e-3f, 30 * MathF.PI / 180 + 1e-3f); // raising the top edge is +x
        // the lens moved on its orbit (linear acceleration); held still afterwards, the accelerometer settles on gravity
        long now = 1_000_000 + 25 * ArEnvironment.StepUs;
        for (int round = 0; round < 4; round++)
        {
            now += 64 * ArEnvironment.StepUs;
            n = environment.Generate(now, samples);
        }

        Assert.True(Vector3.Distance(new Vector3(0f, -0.5f, -MathF.Sqrt(3) / 2), samples[n - 1].Acceleration) < 1e-3f);
        Assert.True(environment.HasSensors);
    }

    // ------------------------------------------------------------------ re-centre: B, keypad 2 and the 2 key

    [Fact]
    public void TheTwoKeyAndTheMappedRecenterBringTheVitaBackOverTheTable()
    {
        var environment = new ArEnvironment();
        var away = new ArPose(0.3f, -0.2f, 1f, 0.5f, 0.8f, 0.4f);
        environment.Pose = away;
        environment.SetKeys(new HashSet<string> { "Number2" }, mappedRecenter: false);
        Assert.Equal(ArPose.OverTable, environment.Goal);

        // held: no repeat
        environment.Pose = away;
        environment.SetKeys(new HashSet<string> { "Number2" }, mappedRecenter: false);
        Assert.Equal(away.Clamped(new ArScene()), environment.Goal);

        // released, then B / keypad 2 (the mapped "Recentralizar")
        environment.SetKeys(new HashSet<string>(), mappedRecenter: false);
        environment.SetKeys(new HashSet<string> { "B" }, mappedRecenter: true);
        Assert.Equal(ArPose.OverTable, environment.Goal);
    }

    [Fact]
    public void TheTwoAndFiveKeysPressNoVitaButtonInTheDefaultKeyboardProfile()
    {
        ControllerProfile keyboard = DefaultMappings.Keyboard();
        string five = InputBinding.OfKey(ArEnvironment.RecenterKeys[0]).ToString();
        Assert.DoesNotContain(keyboard.Bindings.Values.SelectMany(v => v), b => b == five);
    }

    // ------------------------------------------------------------------ the player's card pictures

    [Fact]
    public void CardPicturesNamedByNumberReplaceThoseCardsAndTheOthersStayGeneric()
    {
        Directory.CreateDirectory(_folder);
        byte[] red = new byte[16 * 16 * 4];
        for (int i = 0; i < red.Length; i += 4)
        {
            red[i] = 220;
            red[i + 3] = 255;
        }

        CapturePng.Write(Path.Combine(_folder, "1.png"), red, 16, 16);
        byte[] gray = new byte[16 * 16];
        Array.Fill(gray, (byte)40);
        (byte[] luma, byte[] chroma) = JpegEncoder.TablesForRatio(16);
        File.WriteAllBytes(Path.Combine(_folder, "3.jpg"), JpegEncoder.Encode(gray, 16, [], [], 0, 16, 16, 1, 1, luma, chroma));

        var scene = new ArScene();
        Assert.Equal([1, 3], scene.LoadUserCards(_folder));
        Assert.Equal("1.png", scene.Card(1).Face.Source);
        Assert.Equal("3.jpg", scene.Card(3).Face.Source);
        Assert.Equal("generic marker 02", scene.Card(2).Face.Source);
        Assert.Equal(220, scene.Card(1).Face.Rgb[0]);
        Assert.InRange(scene.Card(3).Face.Rgb[0], 30, 50);

        string line = ArCardsOption.DescribeCards([1, 3], _folder);
        Assert.Contains(": 1, 3;", line);
        Assert.Contains("2, 4, 5, 6", line);
    }

    // ------------------------------------------------------------------ helpers

    private static (byte[] Pixels, StillImageCamera Camera) Picture(int width, int height, int seed)
    {
        byte[] rgba = new byte[width * height * 4];
        new Random(seed).NextBytes(rgba);
        return ((byte[])rgba.Clone(), new StillImageCamera("p" + seed, rgba, width, height));
    }

    private static byte[] Latest(ICameraSource source, CameraFacing facing, int width = 0, int height = 0)
    {
        using ICameraStream stream = source.Open(facing, width, height, 30)!;
        byte[] copy = [];
        Assert.True(stream.Frames.CopyLatest(ref copy, out _, out _, out _));
        return copy;
    }

    private static byte[] Pixel(byte[] rgba, int x, int y)
    {
        int o = (y * Width + x) * 4;
        return [rgba[o], rgba[o + 1], rgba[o + 2]];
    }

    private static int Luma(byte[] rgb) => (rgb[0] * 299 + rgb[1] * 587 + rgb[2] * 114) / 1000;

    private static void AssertClose(Vector3 expected, Vector3 actual)
    {
        Assert.True(Vector3.Distance(expected, actual) < 1e-4f, $"expected {expected}, got {actual}");
    }

    private sealed class FixedMotion : IMotionSource
    {
        public bool HasSensors => false;

        public int ReadSamples(Span<MotionSample> dest) => 0;
    }
}
