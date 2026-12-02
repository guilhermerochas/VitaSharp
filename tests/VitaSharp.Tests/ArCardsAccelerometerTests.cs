using System.Numerics;
using VitaSharp.Core.Host;
using VitaSharp.Core.Host.ArCards;

namespace VitaSharp.Tests;

/// <summary>
/// The virtual Vita's accelerometer while it moves (<see cref="ArEnvironment.Generate"/>, as the approved prototype):
/// gravity minus the lens's linear acceleration, in G and in the Vita's axes, smoothed, within the sensor's range; at
/// rest only gravity. Time is the test's.
/// </summary>
public sealed class ArCardsAccelerometerTests
{
    private const long Start = 1_000_000;

    /// <summary>Lying flat looking down, the lens at <paramref name="x"/> metres east of the table's centre.</summary>
    private static ArPose Flat(float x) => new(x, 0f, 0f, MathF.PI / 2, 0.3f, 0f);

    private static Vector3 Last(ArEnvironment environment, long nowUs)
    {
        Span<MotionSample> samples = stackalloc MotionSample[4];
        int n = environment.Generate(nowUs, samples);
        Assert.True(n > 0);
        return samples[n - 1].Acceleration;
    }

    [Fact]
    public void AcceleratingEastReadsMinusTheAccelerationOnTheVitasX()
    {
        const float Acceleration = 2f; // m/s², along world x = the flat Vita's x (its right edge)
        var environment = new ArEnvironment { Pose = Flat(0f) };
        Last(environment, Start);
        Vector3 reading = default;
        for (int step = 1; step <= 150; step++)
        {
            float t = step * ArEnvironment.StepUs / 1e6f;
            environment.Pose = Flat(0.5f * Acceleration * t * t / 10f); // stays on the table: a tenth of the distance
            reading = Last(environment, Start + step * ArEnvironment.StepUs);
        }

        float expected = -(Acceleration / 10f) / ArEnvironment.StandardGravity;
        Assert.InRange(reading.X, expected - 1e-3f, expected + 1e-3f);
        Assert.InRange(reading.Y, -1e-3f, 1e-3f);
        Assert.InRange(reading.Z, -1f - 1e-3f, -1f + 1e-3f); // gravity stays
    }

    [Fact]
    public void AtRestOnlyGravityAndAJumpIsSmoothedAndClamped()
    {
        var environment = new ArEnvironment { Pose = Flat(0f) };
        Assert.Equal(new Vector3(0, 0, -1), Last(environment, Start));
        Assert.True(Vector3.Distance(new Vector3(0, 0, -1), Last(environment, Start + ArEnvironment.StepUs)) < 1e-6f);

        // a sudden jump of 10 cm in one sample: a short, bounded spike, gone again once the Vita is still
        environment.Pose = Flat(0.1f);
        Vector3 spike = Last(environment, Start + 2 * ArEnvironment.StepUs);
        Assert.True(spike.X < -1f, $"spike {spike}");
        Assert.True(MathF.Abs(spike.X) <= ArEnvironment.AccelerometerRange);
        Vector3 settled = default;
        for (int step = 3; step < 300; step++)
        {
            settled = Last(environment, Start + step * ArEnvironment.StepUs);
        }

        Assert.True(Vector3.Distance(new Vector3(0, 0, -1), settled) < 1e-3f, $"settled {settled}");
    }

    [Fact]
    public void TheReadingIsInTheVitasAxes()
    {
        // turned 90 degrees (its right edge points north): accelerating north reads on its x
        Quaternion turned = new ArPose(0f, 0f, MathF.PI / 2, MathF.PI / 2, 0.3f, 0f).Orientation;
        Vector3 reading = ArEnvironment.Accelerometer(turned, new Vector3(0f, ArEnvironment.StandardGravity, 0f));
        Assert.True(Vector3.Distance(new Vector3(-1f, 0f, -1f), reading) < 1e-5f, $"{reading}");
        Assert.Equal(new Vector3(ArEnvironment.AccelerometerRange, 0, -1), ArEnvironment.Accelerometer(Quaternion.Identity, new Vector3(-100f * ArEnvironment.StandardGravity, 0, 0)));
    }
}
