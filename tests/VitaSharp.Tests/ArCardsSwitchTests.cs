using System.Numerics;
using VitaSharp.Core.Capture;
using VitaSharp.Core.Host;
using VitaSharp.Core.Host.ArCards;
using VitaSharp.Core.Util;
using VitaSharp.Desktop.Launcher;

namespace VitaSharp.Tests;

/// <summary>
/// "Ativar cartas VR" switched while the game runs (<see cref="ArCardsSwitch"/>, the in-game panel's first row): the rear
/// camera stream the game already holds and the motion sensors change source at once and come back byte for byte;
/// with the option off and nobody touching the switch nothing differs from a run without it; the game's choice is
/// saved per game. Synthetic cameras and sensors; a scratch data folder (never the user's).
/// </summary>
[Collection("launcher")]
public sealed class ArCardsSwitchTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-arswitch-" + Guid.NewGuid().ToString("N"));
    private readonly string? _savedData = Environment.GetEnvironmentVariable(EnvVars.Data);

    public void Dispose()
    {
        CaptureContext.RearCameraInfo = null;
        Environment.SetEnvironmentVariable(EnvVars.Data, _savedData);
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    private static (byte[] Pixels, StillImageCamera Camera) Picture(int width, int height, int seed)
    {
        byte[] rgba = new byte[width * height * 4];
        new Random(seed).NextBytes(rgba);
        return ((byte[])rgba.Clone(), new StillImageCamera("p" + seed, rgba, width, height));
    }

    private static (byte[] Pixels, long Sequence, int Width) Latest(ICameraStream stream)
    {
        byte[] copy = [];
        Assert.True(stream.Frames.CopyLatest(ref copy, out int width, out _, out long sequence));
        return (copy, sequence, width);
    }

    /// <summary>Host sensors that report one fixed sample per read.</summary>
    private sealed class OneSample(Vector3 gravity) : IMotionSource
    {
        public bool HasSensors => true;

        public int ReadSamples(Span<MotionSample> dest)
        {
            dest[0] = new MotionSample(1, gravity, Vector3.Zero);
            return 1;
        }
    }

    [Fact]
    public void OffAndUntouchedTheGameReadsExactlyWhatItReadWithoutTheSwitch()
    {
        (byte[] backPixels, StillImageCamera back) = Picture(40, 30, 7);
        (_, StillImageCamera front) = Picture(32, 24, 3);
        var cameras = new FacingCameras(front, back);
        int made = 0;
        var cardsSwitch = new ArCardsSwitch(cameras, new OneSample(new Vector3(0.1f, 0.2f, -0.9f)), () =>
        {
            made++;
            return new ArEnvironment();
        }, enabled: false);

        using ICameraStream direct = cameras.Open(CameraFacing.Back, 640, 480, 30)!;
        using ICameraStream switched = cardsSwitch.Open(CameraFacing.Back, 640, 480, 30)!;
        (byte[] pixels, long sequence, int width) = Latest(switched);
        Assert.Equal(backPixels, pixels);
        Assert.Equal(Latest(direct).Sequence, sequence);
        Assert.Equal(40, width);
        using ICameraStream frontStream = cardsSwitch.Open(CameraFacing.Front, 640, 480, 30)!;
        Assert.Equal(32, Latest(frontStream).Width);

        Span<MotionSample> samples = stackalloc MotionSample[4];
        Assert.Equal(1, cardsSwitch.ReadSamples(samples));
        Assert.Equal(new Vector3(0.1f, 0.2f, -0.9f), samples[0].Acceleration);
        Assert.True(cardsSwitch.HasSensors);
        Assert.Null(cardsSwitch.Active);
        Assert.Equal(0, made); // no environment, no card folder, no file read
        Assert.Null(CaptureContext.RearCameraInfo);
    }

    [Fact]
    public void OffWithoutAHostCameraTheRearCameraStaysGrey()
    {
        var cardsSwitch = new ArCardsSwitch(null, null, () => new ArEnvironment(), enabled: false);
        using ICameraStream stream = cardsSwitch.Open(CameraFacing.Back, 640, 480, 30)!;
        byte[] copy = [];
        Assert.False(stream.Frames.CopyLatest(ref copy, out _, out _, out _)); // the camera HLE's grey frames
        Assert.Null(cardsSwitch.Open(CameraFacing.Front, 640, 480, 30));
        Assert.False(cardsSwitch.HasSensors);
        Span<MotionSample> samples = stackalloc MotionSample[2];
        Assert.Equal(0, cardsSwitch.ReadSamples(samples));
    }

    [Fact]
    public void SwitchingInGameChangesTheOpenStreamAndTheSensorsAndBackByteForByte()
    {
        (byte[] backPixels, StillImageCamera back) = Picture(40, 30, 11);
        var hostGravity = new Vector3(0.3f, -0.4f, -0.8f);
        var cardsSwitch = new ArCardsSwitch(new FacingCameras(null, back), new OneSample(hostGravity), () => new ArEnvironment(), enabled: false);
        var changes = new List<bool>();
        cardsSwitch.Changed += changes.Add;
        using ICameraStream stream = cardsSwitch.Open(CameraFacing.Back, 640, 480, 30)!;
        (byte[] before, long firstSequence, _) = Latest(stream);
        Assert.Equal(backPixels, before);

        cardsSwitch.SetEnabled(true);
        (byte[] table, long tableSequence, int tableWidth) = Latest(stream);
        Assert.Equal(640, tableWidth); // the environment's picture, in the stream the game already had
        Assert.NotEqual(firstSequence, tableSequence); // a new frame number: the game does not keep the old picture
        byte[] expected = new byte[640 * 480 * 4];
        cardsSwitch.Environment.Render(expected, 640, 480);
        Assert.Equal(expected, table);
        Span<MotionSample> samples = stackalloc MotionSample[8];
        int n = cardsSwitch.ReadSamples(samples);
        Assert.True(n >= 1);
        Assert.True(Vector3.Distance(ArPose.OverTable.Gravity, samples[n - 1].Acceleration) < 1e-4f);
        Assert.NotNull(CaptureContext.RearCameraInfo);

        cardsSwitch.SetEnabled(false);
        (byte[] after, long backSequence, _) = Latest(stream);
        Assert.Equal(backPixels, after); // the host camera again, byte for byte
        Assert.NotEqual(tableSequence, backSequence);
        Assert.Equal(1, cardsSwitch.ReadSamples(samples));
        Assert.Equal(hostGravity, samples[0].Acceleration);
        Assert.Null(cardsSwitch.Active);
        Assert.Null(CaptureContext.RearCameraInfo);
        Assert.Equal(new[] { true, false }, changes);

        cardsSwitch.SetEnabled(false); // no change, no event
        Assert.Equal(2, changes.Count);
    }

    [Fact]
    public void InstallWrapsTheHostAndOnAtStartIsOnFromTheFirstFrame()
    {
        (_, StillImageCamera back) = Picture(40, 30, 5);
        using var host = new HostServices { Camera = new FacingCameras(null, back) };
        ArCardsSwitch cardsSwitch = ArCardsOption.Install(host, enabled: true, cardFolder: null);
        Assert.Same(cardsSwitch, host.Camera);
        Assert.Same(cardsSwitch, host.Motion);
        Assert.True(cardsSwitch.Enabled);
        using ICameraStream stream = host.Camera!.Open(CameraFacing.Back, 320, 240, 30)!;
        Assert.Equal(320, Latest(stream).Width);
    }

    [Fact]
    public void ThePanelsFirstRowSwitchesAndWhileOffTheTablesControlsDoNothing()
    {
        var cardsSwitch = new ArCardsSwitch(null, null, () => new ArEnvironment(), enabled: false);
        var panel = new ArPanel(cardsSwitch.Environment, cardsSwitch);
        Assert.False(panel.Active);
        (float x, float y) = (ArPanel.NoneButton.X + 5, ArPanel.NoneButton.Y + 5);
        Assert.True(panel.PointerDown(x, y)); // taken (not the game's), but nothing happens
        Assert.All(cardsSwitch.Environment.Snapshot().Cards, c => Assert.True(c.OnTable));

        Assert.True(panel.PointerDown(ArPanel.EnableRow.X + 5, ArPanel.EnableRow.Y + 5));
        Assert.True(cardsSwitch.Enabled);
        Assert.True(panel.PointerDown(x, y));
        Assert.All(cardsSwitch.Environment.Snapshot().Cards, c => Assert.False(c.OnTable));
        Assert.True(panel.PointerDown(ArPanel.EnableRow.X + 5, ArPanel.EnableRow.Y + 5));
        Assert.False(cardsSwitch.Enabled);
    }

    [Fact]
    public void TheInGameChoiceIsSavedPerGameAndTheLauncherKeepsIt()
    {
        string data = Path.Combine(_root, "data");
        Directory.CreateDirectory(data);
        Environment.SetEnvironmentVariable(EnvVars.Data, data);
        var launcher = new LauncherSettings { CameraBack = "none" };
        launcher.Save();

        LauncherSettings.SaveGameArCards("PCSB00001", true); // the game process
        var saved = LauncherSettings.Load();
        Assert.True(saved.Games["PCSB00001"].ArCards);
        Assert.Equal("none", saved.CameraBack); // the rest of the file kept
        Assert.Contains("--ar-cards=on", saved.RunOptions("PCSB00001"));
        Assert.DoesNotContain("--ar-cards=on", saved.RunOptions("PCSB00002"));

        launcher.ReloadGameArCards("PCSB00001"); // the launcher, when the game ends
        Assert.True(launcher.Games["PCSB00001"].ArCards);
        launcher.Save(); // its next save keeps the choice
        Assert.True(LauncherSettings.Load().Games["PCSB00001"].ArCards);

        LauncherSettings.SaveGameArCards("PCSB00001", false);
        Assert.False(LauncherSettings.Load().Games["PCSB00001"].ArCards);
        Assert.DoesNotContain("--ar-cards=on", LauncherSettings.Load().RunOptions("PCSB00001"));
    }
}
