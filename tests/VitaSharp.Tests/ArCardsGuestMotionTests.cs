using System.Numerics;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Hle.Motion;
using VitaSharp.Core.Host;
using VitaSharp.Core.Host.ArCards;
using VitaSharp.Core.Memory;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// "Ativar cartas VR" end to end: the pose of the virtual Vita of the <see cref="ArEnvironment"/> reaches what the game
/// reads through SceMotion (sceMotionGetSensorState records, sceMotionGetState). Table Top Tanks reads 32 records per
/// frame on its AR thread and the fused state on its main thread. SDK units (psp2/motion.h): accelerometer in G (lying
/// flat and still: (0, 0, -1)), gyro in rad/s about the Vita's axes (x right, y top edge, z out of the screen; right
/// hand). The environment runs on a controlled clock (no host time).
/// </summary>
[Collection("guest")]
public sealed class ArCardsGuestMotionTests(GuestMemoryFixture fixture) : IDisposable
{
    private const int Records = 32;
    private readonly HleHarness _harness = new(fixture, "armotion");

    public void Dispose() => _harness.Dispose();

    /// <summary>The environment as the game's motion source, on a clock the test moves.</summary>
    private sealed class ControlledEnvironment(ArEnvironment environment) : IMotionSource
    {
        public long NowUs { get; set; } = 1_000_000;

        public bool HasSensors => environment.HasSensors;

        public int ReadSamples(Span<MotionSample> dest) => environment.Generate(NowUs, dest);
    }

    private Sensors Module => _harness.Module<Sensors>();

    private (ArEnvironment Environment, ControlledEnvironment Source, uint Buffer) Start(ArPose pose)
    {
        var environment = new ArEnvironment();
        environment.Pose = pose;
        var source = new ControlledEnvironment(environment);
        _harness.Emu.Host.Motion = source;
        Assert.Equal(0, Call(Module, "sceMotionStartSampling"));
        uint buffer = _harness.Alloc(Records * MotionDevice.SensorStateSize);
        Assert.Equal(0, Call(Module, "sceMotionGetSensorState", buffer, Records));
        return (environment, source, buffer);
    }

    /// <summary>One frame of the game: 16 ms later it reads its 32 records.</summary>
    private void Frame(ControlledEnvironment source, uint buffer)
    {
        source.NowUs += 16_000;
        Assert.Equal(0, Call(Module, "sceMotionGetSensorState", buffer, Records));
    }

    private static Vector3 Accel(uint buffer, int record) => ReadVector(buffer + (uint)(record * MotionDevice.SensorStateSize));

    private static Vector3 Gyro(uint buffer, int record) => ReadVector(buffer + (uint)(record * MotionDevice.SensorStateSize) + 0x0C);

    private static Vector3 ReadVector(uint address) => new(
        GuestMemory.Read<float>(address),
        GuestMemory.Read<float>(address + 4),
        GuestMemory.Read<float>(address + 8));

    private static void AssertNear(Vector3 expected, Vector3 actual, float tolerance = 1e-3f)
    {
        Assert.True(Vector3.Distance(expected, actual) < tolerance, $"expected {expected}, got {actual}");
    }

    [Fact]
    public void HeldStillTheGameReadsGravityOnlyAndNoRotation()
    {
        const float Deg = MathF.PI / 180;
        var tilted = new ArPose(0f, 0f, 0f, 60 * Deg, 0.34f, 0f);
        (_, ControlledEnvironment source, uint buffer) = Start(tilted);
        for (int frame = 0; frame < 10; frame++)
        {
            Frame(source, buffer);
        }

        for (int record = 0; record < Records; record++)
        {
            AssertNear(tilted.Gravity, Accel(buffer, record));
            Assert.InRange(Accel(buffer, record).Length(), 0.999f, 1.001f);
            AssertNear(Vector3.Zero, Gyro(buffer, record));
        }

        uint state = _harness.Alloc(MotionDevice.StateSize);
        Assert.Equal(0, Call(Module, "sceMotionGetState", state));
        AssertNear(tilted.Gravity, ReadVector(state + 4));
        AssertNear(Vector3.Zero, ReadVector(state + 16));
    }

    [Fact]
    public void TwistingTheVitaOnTheTableIsARotationAboutItsScreenNormal()
    {
        const float Deg = MathF.PI / 180;
        // lying flat over the table, turned 10 degrees counter-clockwise (seen from above) in one jump of the pose
        var flat = new ArPose(0f, 0f, 0f, MathF.PI / 2, 0.34f, 0f);
        (ArEnvironment environment, ControlledEnvironment source, uint buffer) = Start(flat);
        Frame(source, buffer);
        environment.Pose = flat with { Yaw = 10 * Deg };
        float turned = 0;
        for (int frame = 0; frame < 4; frame++)
        {
            Frame(source, buffer);
            for (int record = Records - 4; record < Records; record++)
            {
                Vector3 gyro = Gyro(buffer, record);
                Assert.True(MathF.Abs(gyro.X) < 1e-3f && MathF.Abs(gyro.Y) < 1e-3f, $"only z turns, got {gyro}");
                Assert.True(gyro.Z >= 0, $"counter-clockwise is +z, got {gyro}");
                turned += gyro.Z * ArEnvironment.StepUs / 1e6f;
                AssertNear(new Vector3(0, 0, -1), Accel(buffer, record));
            }
        }

        Assert.InRange(turned, 10 * Deg - 1e-3f, 10 * Deg + 1e-3f);
    }

    [Fact]
    public void RaisingTheTopEdgeIsAPositiveRotationAboutX()
    {
        const float Deg = MathF.PI / 180;
        var flat = new ArPose(0f, 0f, 0f, MathF.PI / 2, 0.34f, 0f);
        (ArEnvironment environment, ControlledEnvironment source, uint buffer) = Start(flat);
        Frame(source, buffer);
        environment.Pose = flat with { Elevation = 80 * Deg };
        float turned = 0;
        for (int frame = 0; frame < 4; frame++)
        {
            Frame(source, buffer);
            for (int record = Records - 4; record < Records; record++)
            {
                turned += Gyro(buffer, record).X * ArEnvironment.StepUs / 1e6f;
            }
        }

        Assert.InRange(turned, 10 * Deg - 1e-3f, 10 * Deg + 1e-3f);
    }

    [Fact]
    public void MovingTheVitaTowardsTheCardIsReadByTheAccelerometerWithoutRotation()
    {
        // lying flat, the rear camera looks down: zooming in moves the Vita down (world -z) without turning it
        var far = new ArPose(0f, 0f, 0f, MathF.PI / 2, 0.6f, 0f);
        (ArEnvironment environment, ControlledEnvironment source, uint buffer) = Start(far);
        for (int frame = 0; frame < 3; frame++)
        {
            Frame(source, buffer);
        }

        environment.Pose = far with { Distance = 0.3f };
        float lightest = -1f;
        for (int frame = 0; frame < 2; frame++)
        {
            Frame(source, buffer);
            for (int record = Records - 4; record < Records; record++)
            {
                AssertNear(Vector3.Zero, Gyro(buffer, record));
                lightest = MathF.Max(lightest, Accel(buffer, record).Z);
            }
        }

        // accelerating downwards the Vita feels lighter: z above -1 G
        Assert.True(lightest > -0.9f, $"the start of the move reads on the accelerometer, z {lightest}");
        for (int frame = 0; frame < 30; frame++)
        {
            Frame(source, buffer);
        }

        AssertNear(new Vector3(0, 0, -1), Accel(buffer, Records - 1));
    }

    [Fact]
    public void TheCaptureLineShowsTheLatestRecordTheGameRead()
    {
        const float Deg = MathF.PI / 180;
        var tilted = new ArPose(0f, 0f, 0f, 60 * Deg, 0.34f, 0f);
        (_, ControlledEnvironment source, uint buffer) = Start(tilted);
        Frame(source, buffer);
        string line = Sensors.ContextLine(_harness.Emu);
        Assert.Matches(@"latest record accel -?0\.000 -0\.500 -0\.866 G gyro -?0\.000 -?0\.000 -?0\.000 rad/s at \d+ us, attitude ", line);
    }
}
