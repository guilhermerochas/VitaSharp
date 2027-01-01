using System.Numerics;
using VitaSharp.Core.Capture;
using VitaSharp.Core.Host;
using VitaSharp.Core.Host.ArCards;
using VitaSharp.Mobile.Core.Input;
using VitaSharp.Mobile.Core.Settings;

namespace VitaSharp.Tests;

/// <summary>
/// "Ativar cartas VR" on Android (<see cref="ArCardsMode"/>, docs/ar-cards.md): off (the default) installs nothing and
/// shows no cards button; on in Ajustes or only in the game shows the button and puts the virtual table on the rear
/// camera and the motion sensors; the game's choice wins over the global one; the button turns the mode off and on; the
/// phone's gyroscope turns the virtual Vita; the F8 capture says which state it was in. Synthetic cameras and sensors,
/// no card folder (nothing read or written on disk).
/// </summary>
[Collection("launcher")] // shares CaptureContext.RearCameraInfo with ArCardsSwitchTests and ArCardsTests
public sealed class ArCardsModeTests : IDisposable
{
    public void Dispose()
    {
        CaptureContext.RearCameraInfo = null;
    }

    /// <summary>Phone sensors: a queue of samples, drained by each read (as PhoneMotion's ring).</summary>
    private sealed class PhoneSensors : IMotionSource
    {
        public readonly List<MotionSample> Queue = new();

        public bool HasSensors => true;

        public int ReadSamples(Span<MotionSample> dest)
        {
            int n = Math.Min(Queue.Count, dest.Length);
            for (int i = 0; i < n; i++)
            {
                dest[i] = Queue[i];
            }

            Queue.RemoveRange(0, n);
            return n;
        }
    }

    private static EffectiveSettings Resolve(bool global, bool? game)
    {
        var app = new AppPreferences { ArCards = global };
        GameSettings? settings = game == null ? null : new GameSettings { ArCards = game };
        return EffectiveSettings.Resolve(app, settings);
    }

    private static (HostServices Host, ICameraSource Camera, PhoneSensors Phone) Host()
    {
        byte[] rgba = new byte[16 * 8 * 4];
        new Random(5).NextBytes(rgba);
        var camera = new FacingCameras(null, new StillImageCamera("back", rgba, 16, 8));
        var phone = new PhoneSensors();
        var host = new HostServices { Camera = camera, Motion = phone };
        return (host, camera, phone);
    }

    [Fact]
    public void OffByDefaultInstallsNothingAndShowsNoButton()
    {
        EffectiveSettings settings = Resolve(new AppPreferences().ArCards, null);
        (HostServices host, ICameraSource camera, PhoneSensors phone) = Host();

        Assert.False(ArCardsMode.ButtonShown(settings));
        Assert.Null(ArCardsMode.Install(host, settings, null));
        Assert.Same(camera, host.Camera); // the cameras and sensors of the settings, untouched
        Assert.Same(phone, host.Motion);
        Assert.Null(CaptureContext.RearCameraInfo);
        Assert.Equal("ar cards: off (option off, no cards button)", ArCardsMode.CaptureLine(null));
    }

    [Theory]
    [InlineData(true, null)] // on in Ajustes, no choice of the game
    [InlineData(false, true)] // on only in this game
    [InlineData(true, true)]
    public void OnInAjustesOrOnlyInTheGameShowsTheButtonAndTheVirtualTable(bool global, bool? game)
    {
        EffectiveSettings settings = Resolve(global, game);
        (HostServices host, _, _) = Host();

        Assert.True(ArCardsMode.ButtonShown(settings));
        var mode = ArCardsMode.Install(host, settings, null);
        Assert.NotNull(mode);
        Assert.True(mode!.Active); // on at start, as the desktop's option
        Assert.Same(mode.Switch, host.Camera);
        Assert.Same(mode, host.Motion);
        using ICameraStream stream = host.Camera!.Open(CameraFacing.Back, 640, 480, 30)!;
        byte[] frame = [];
        Assert.True(stream.Frames.CopyLatest(ref frame, out int width, out _, out _));
        Assert.Equal(640, width); // the virtual table's picture, not the 16x8 host picture
        Assert.NotNull(CaptureContext.RearCameraInfo);
        Assert.Equal("ar cards: on (cards button shown, virtual table active)", ArCardsMode.CaptureLine(mode));
    }

    [Theory]
    [InlineData(true, false)] // the game turned it off: wins over Ajustes
    [InlineData(false, false)]
    public void TheGamesChoiceWinsOverTheGlobalOne(bool global, bool? game)
    {
        EffectiveSettings settings = Resolve(global, game);
        (HostServices host, ICameraSource camera, PhoneSensors phone) = Host();

        Assert.False(ArCardsMode.ButtonShown(settings));
        Assert.Null(ArCardsMode.Install(host, settings, null));
        Assert.Same(camera, host.Camera);
        Assert.Same(phone, host.Motion);
    }

    [Fact]
    public void TheButtonTurnsTheModeOffAndOnAndOffTheGameReadsThePhone()
    {
        (HostServices host, _, PhoneSensors phone) = Host();
        ArCardsMode mode = ArCardsMode.Install(host, Resolve(true, null), null)!;
        using ICameraStream stream = host.Camera!.Open(CameraFacing.Back, 640, 480, 30)!;

        Assert.False(mode.Toggle());
        Assert.False(mode.Active);
        byte[] frame = [];
        Assert.True(stream.Frames.CopyLatest(ref frame, out int width, out _, out _));
        Assert.Equal(16, width); // the phone's (here a picture) rear camera again
        Assert.Null(CaptureContext.RearCameraInfo);
        Assert.Equal("ar cards: option on, mode turned off by the cards button", ArCardsMode.CaptureLine(mode));
        var gravity = new Vector3(0.2f, -0.3f, -0.9f);
        phone.Queue.Add(new MotionSample(10, gravity, new Vector3(1, 0, 0)));
        Span<MotionSample> samples = stackalloc MotionSample[8];
        Assert.Equal(1, host.Motion!.ReadSamples(samples));
        Assert.Equal(gravity, samples[0].Acceleration); // the phone's own sample, untouched

        Assert.True(mode.Toggle());
        Assert.True(mode.Active);
        Assert.True(stream.Frames.CopyLatest(ref frame, out width, out _, out _));
        Assert.Equal(640, width);
        Assert.NotNull(CaptureContext.RearCameraInfo);
    }

    [Fact]
    public void WhileOnThePhonesGyroscopeTurnsTheVirtualVita()
    {
        (HostServices host, _, PhoneSensors phone) = Host();
        ArCardsMode mode = ArCardsMode.Install(host, Resolve(true, null), null)!;
        ArPose before = mode.Switch.Environment.Goal;

        // 0.5 rad/s about the Vita's x axis for 0.2 s (samples 100 ms apart)
        phone.Queue.Add(new MotionSample(1_000_000, Vector3.Zero, new Vector3(0.5f, 0, 0)));
        phone.Queue.Add(new MotionSample(1_100_000, Vector3.Zero, new Vector3(0.5f, 0, 0)));
        phone.Queue.Add(new MotionSample(1_200_000, Vector3.Zero, new Vector3(0.5f, 0, 0)));
        Span<MotionSample> samples = stackalloc MotionSample[8];
        host.Motion!.ReadSamples(samples);

        Assert.Empty(phone.Queue); // consumed by the virtual Vita, not passed to the game
        ArPose after = mode.Switch.Environment.Goal;
        float turned = 2 * MathF.Acos(Math.Clamp(MathF.Abs(Quaternion.Dot(before.Orientation, after.Orientation)), 0f, 1f));
        Assert.InRange(turned, 0.05f, 0.15f); // ~0.1 rad
    }
}
