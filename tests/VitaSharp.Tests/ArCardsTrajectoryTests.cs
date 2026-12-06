using System.Numerics;
using VitaSharp.Core.Host;
using VitaSharp.Core.Host.ArCards;

namespace VitaSharp.Tests;

/// <summary>
/// "Ativar cartas VR": the virtual Vita moved by the controls (PageUp / wheel / the panel's distance, tilt, twist) moves
/// on one trajectory of <see cref="ArEnvironment.StepUs"/> steps that the camera and the sensors share, so the sensors
/// read a smooth movement like a Vita carried over a real table, whatever the times the threads read them at. Table
/// Football (F8 capture): the game read the sensors ~280 times a second at uneven host times while PageUp was held; the
/// accelerometer alternated between +1.4 G and -2.2 G every few samples (each sample took the pose at its read time, up
/// to a step later than the sample's own time). Times are the test's, never the host clock.
/// </summary>
public sealed class ArCardsTrajectoryTests
{
    private const long Start = 1_000_000;

    /// <summary>Lying flat, the rear camera looking straight down from 60 cm.</summary>
    private static ArPose Flat => new(0f, 0f, 0f, MathF.PI / 2, 0.6f, 0f);

    /// <summary>Reads the sensors the way the game's sampler did, one read per step at an uneven moment of it (just
    /// after the step, then just before the next one, in turn), with the camera's thread ticking in between, for
    /// <paramref name="steps"/> steps; every sample of every read, in order.</summary>
    private static List<MotionSample> ReadUnevenly(ArEnvironment environment, long from, int steps)
    {
        var all = new List<MotionSample>();
        var buffer = new MotionSample[64];
        for (int step = 1; step <= steps; step++)
        {
            long gridUs = from + step * ArEnvironment.StepUs;
            long readUs = gridUs + (step % 2 == 0 ? 100 : ArEnvironment.StepUs - 100);
            environment.Tick(readUs - 50); // the camera's thread
            int n = environment.Generate(readUs, buffer);
            for (int i = 0; i < n; i++)
            {
                all.Add(buffer[i]);
            }
        }

        return all;
    }

    [Fact]
    public void HoldingZoomInReadsASmoothDescentAtWhateverTimesTheSensorsAreRead()
    {
        var environment = new ArEnvironment { Pose = Flat };
        environment.Generate(Start, new MotionSample[1]);
        environment.SetHeld(new ArHeldControls(ZoomIn: true));
        List<MotionSample> samples = ReadUnevenly(environment, Start, 100);
        Assert.True(samples.Count >= 95, $"{samples.Count} samples");

        float lightest = -1f;
        for (int i = 0; i < samples.Count; i++)
        {
            Vector3 accel = samples[i].Acceleration;
            // carried straight down: no rotation, no sideways reading, at most a hand's acceleration
            Assert.Equal(Vector3.Zero, samples[i].AngularVelocity);
            Assert.True(MathF.Abs(accel.X) < 1e-4f && MathF.Abs(accel.Y) < 1e-4f, $"sample {i}: {accel}");
            Assert.InRange(accel.Z, -1.8f, -0.2f);
            if (i > 0)
            {
                float change = MathF.Abs(accel.Z - samples[i - 1].Acceleration.Z);
                Assert.True(change < 0.25f, $"sample {i}: z {samples[i - 1].Acceleration.Z} -> {accel.Z}");
                Assert.Equal(samples[i - 1].TimestampUs + (ulong)ArEnvironment.StepUs, samples[i].TimestampUs);
            }

            lightest = MathF.Max(lightest, accel.Z);
        }

        // starting to move down towards the table, the Vita feels lighter
        Assert.True(lightest > -0.9f, $"lightest {lightest}");
        Assert.True(environment.Pose.Distance < Flat.Distance - 0.1f, $"distance {environment.Pose.Distance}");
    }

    [Fact]
    public void HeldStillLookingAtTheCardsTheSensorsAreConstantAtWhateverTimesTheyAreRead()
    {
        // tilted over the table looking at the cards, no control held: no step, no spike, only gravity
        var tilted = new ArPose(0f, 0.1f, 0f, 0.8f, 0.35f, 0f);
        var environment = new ArEnvironment { Pose = tilted };
        environment.Generate(Start, new MotionSample[1]);
        List<MotionSample> samples = ReadUnevenly(environment, Start, 250);
        Assert.Equal(250, samples.Count);
        foreach (MotionSample sample in samples)
        {
            Assert.Equal(Vector3.Zero, sample.AngularVelocity);
            Assert.True(Vector3.Distance(tilted.Gravity, sample.Acceleration) < 1e-5f, $"{sample.Acceleration}");
        }
    }

    [Fact]
    public void TwistingReadsASteadyRateAtWhateverTimesTheSensorsAreRead()
    {
        var environment = new ArEnvironment { Pose = Flat };
        environment.Generate(Start, new MotionSample[1]);
        environment.SetHeld(new ArHeldControls(TwistLeft: 1f));
        List<MotionSample> samples = ReadUnevenly(environment, Start, 100);
        float turned = 0f;
        for (int i = 0; i < samples.Count; i++)
        {
            Vector3 gyro = samples[i].AngularVelocity;
            Assert.True(MathF.Abs(gyro.X) < 1e-3f && MathF.Abs(gyro.Y) < 1e-3f, $"sample {i}: {gyro}");
            Assert.True(gyro.Z >= 0f, $"counter-clockwise is +z, sample {i}: {gyro}");
            if (i > 0)
            {
                Assert.True(MathF.Abs(gyro.Z - samples[i - 1].AngularVelocity.Z) < 0.1f, $"sample {i}: {samples[i - 1].AngularVelocity.Z} -> {gyro.Z}");
            }

            turned += gyro.Z * ArEnvironment.StepUs / 1e6f;
        }

        // the gyroscope integrates to the turn the camera shows
        float shown = environment.Pose.Yaw - Flat.Yaw;
        Assert.InRange(turned, shown - 1e-2f, shown + 1e-2f);
    }

    [Fact]
    public void ZoomingInAndChoosingTheSameDistanceInThePanelEndAtTheSamePoseAndReadings()
    {
        var zoomed = new ArEnvironment { Pose = Flat };
        zoomed.Generate(Start, new MotionSample[1]);
        zoomed.SetHeld(new ArHeldControls(ZoomIn: true));
        ReadUnevenly(zoomed, Start, 50);
        zoomed.SetHeld(new ArHeldControls());
        float reached = zoomed.Goal.Distance;

        var chosen = new ArEnvironment { Pose = Flat };
        chosen.Generate(Start, new MotionSample[1]);
        chosen.SetDistance(reached);

        long settleFrom = Start + 101 * ArEnvironment.StepUs;
        List<MotionSample> zoomedEnd = ReadUnevenly(zoomed, settleFrom, 500);
        List<MotionSample> chosenEnd = ReadUnevenly(chosen, Start, 625);
        Assert.Equal(chosen.Pose.Distance, zoomed.Pose.Distance, 1e-4f);
        Assert.Equal(chosen.Pose, zoomed.Pose with { Distance = chosen.Pose.Distance });
        Assert.True(Vector3.Distance(new Vector3(0, 0, -1), zoomedEnd[^1].Acceleration) < 1e-3f, $"{zoomedEnd[^1].Acceleration}");
        Assert.True(Vector3.Distance(new Vector3(0, 0, -1), chosenEnd[^1].Acceleration) < 1e-3f, $"{chosenEnd[^1].Acceleration}");

        const int Width = 160;
        const int Height = 120;
        byte[] zoomedPicture = new byte[Width * Height * 4];
        byte[] chosenPicture = new byte[Width * Height * 4];
        zoomed.Render(zoomedPicture, Width, Height);
        chosen.Render(chosenPicture, Width, Height);
        Assert.Equal(chosenPicture, zoomedPicture);
    }

    [Fact]
    public void AJumpOfThePoseStillTurnsOverTheNextRead()
    {
        // Pose set directly (a jump, not a movement of the controls): as before, a bounded rotation over the stretch
        var environment = new ArEnvironment { Pose = Flat };
        environment.Generate(Start, new MotionSample[1]);
        environment.Pose = Flat with { Yaw = 0.2f };
        var samples = new MotionSample[64];
        int n = environment.Generate(Start + 10 * ArEnvironment.StepUs, samples);
        Assert.Equal(10, n);
        float turned = 0f;
        for (int i = 0; i < n; i++)
        {
            Assert.InRange(samples[i].AngularVelocity.Z, 0.2f / 0.04f - 1e-2f, 0.2f / 0.04f + 1e-2f);
            turned += samples[i].AngularVelocity.Z * ArEnvironment.StepUs / 1e6f;
        }

        Assert.InRange(turned, 0.2f - 1e-3f, 0.2f + 1e-3f);
    }
}
