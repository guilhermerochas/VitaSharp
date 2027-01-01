using System.Numerics;
using VitaSharp.Core;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Host;
using VitaSharp.Core.SaveState;
using VitaSharp.Mobile.Core.Input;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The phone's sensors were on for the whole game (accelerometer, gyroscope and magnetometer, 50 events a second each,
/// 0.59 ms of each frame) in a game that never reads them. On the console they work between a client's start and stop:
/// so do the host's, in the foreground and not paused, and a loaded state that samples turns them on again.
/// </summary>
[Collection("guest")]
public sealed class MotionSensorDemandTests(GuestMemoryFixture fixture) : IDisposable
{
    private const int NotSampling = unchecked((int)0x80360206);

    private readonly HleHarness _harness = new(fixture, "motion-demand");

    public void Dispose() => _harness.Dispose();

    private Sensors Motion => _harness.Module<Sensors>();

    private MotionDemand Demand => _harness.Emu.Host.MotionDemand;

    [Theory]
    [InlineData("sceMotionStartSampling", "sceMotionStopSampling")]
    [InlineData("MotionLocationStart", "MotionLocationStop")]
    [InlineData("MotionInternalStart", "MotionInternalStop")]
    [InlineData("sceMotionDevSamplingStart", "sceMotionDevSamplingStop")]
    public void EachClientsSwitchAsksForTheSensors(string start, string stop)
    {
        Assert.False(Demand.Active);
        Assert.Equal(0, Call(Motion, start));
        Assert.True(Demand.Active);
        Assert.Equal(0, Call(Motion, stop));
        Assert.False(Demand.Active);
    }

    [Fact]
    public void TheyStayOnUntilTheLastClientStops()
    {
        Assert.Equal(0, Call(Motion, "sceMotionStartSampling"));
        Assert.Equal(0, Call(Motion, "MotionLocationStart"));
        Assert.Equal(0, Call(Motion, "sceMotionStopSampling"));
        Assert.True(Demand.Active);
        Assert.Contains("the location service", Sensors.ContextLine(_harness.Emu));
        Assert.Equal(0, Call(Motion, "MotionLocationStop"));
        Assert.False(Demand.Active);
        Assert.Contains("asked for by nobody", Sensors.ContextLine(_harness.Emu));
    }

    /// <summary>A program that reads without starting gets the library's error, as on the console, and turns nothing on.</summary>
    [Fact]
    public void AReadWithoutAStartIsRefusedAndTurnsNothingOn()
    {
        uint state = _harness.Alloc(0xF8);
        Assert.Equal(NotSampling, Call(Motion, "sceMotionGetState", state));
        Assert.False(Demand.Active);
    }

    /// <summary>The driver's records are read by system code: the HLE answers without its start, so the read asks.</summary>
    [Fact]
    public void AReadOfTheDriversRecordsAsksForTheSensors()
    {
        uint records = _harness.Alloc(0xF0 * 4);
        Assert.Equal(1, Call(Motion, "sceMotionDevRead", records, 4, 0u)); // at rest: one record
        Assert.True(Demand.Active);
    }

    /// <summary>Without the idle savings (the desktop) they are on in the foreground though nobody asks.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WithoutTheSavingTheSensorsFollowTheForegroundOnly(bool savings)
    {
        bool before = VitaSharp.Core.Util.IdleSavings.Enabled;
        (bool On, bool Magnetometer) applied = default;
        try
        {
            VitaSharp.Core.Util.IdleSavings.Enabled = savings;
            using var sensors = new MotionSensorSwitch((on, magnetometer) => applied = (on, magnetometer));
            sensors.Attach(Demand);
            sensors.SetForeground(true);
            Assert.Equal((!savings, !savings), applied);
            sensors.SetForeground(false);
            Assert.Equal((false, false), applied);
        }
        finally
        {
            VitaSharp.Core.Util.IdleSavings.Enabled = before;
        }
    }

    [Fact]
    public void TheMagnetometerIsAskedForOnlyWhileItIsOn()
    {
        Assert.Equal(0, Call(Motion, "sceMotionMagnetometerOn"));
        Assert.False(Demand.Active); // the switch alone starts no sampling
        Assert.Equal(0, Call(Motion, "sceMotionStartSampling"));
        Assert.True(Demand.Magnetometer);
        Assert.Equal(0, Call(Motion, "sceMotionMagnetometerOff"));
        Assert.True(Demand.Active);
        Assert.False(Demand.Magnetometer);
    }

    /// <summary>The state was taken while the game sampled; the session that loads it had stopped.</summary>
    [Fact]
    public void ALoadedStateThatSamplesTurnsThemOnAndOneThatDoesNotTurnsThemOff()
    {
        Assert.Equal(0, Call(Motion, "sceMotionStartSampling"));
        byte[] sampling = Saved();
        Assert.Equal(0, Call(Motion, "sceMotionStopSampling"));
        byte[] stopped = Saved();
        Assert.False(Demand.Active);

        Load(sampling);
        Assert.True(Demand.Active);
        Load(stopped);
        Assert.False(Demand.Active);
    }

    private byte[] Saved()
    {
        var writer = new SnapshotWriter();
        ((ISnapshotState)Motion).SaveState(writer);
        return writer.Data.ToArray();
    }

    /// <summary>What a save-state load does with each module: its state, then its guest-time sources.</summary>
    private void Load(byte[] state)
    {
        ((ISnapshotState)Motion).LoadState(new SnapshotReader(state));
        object module = Motion;
        if (module is ISnapshotTimers timers)
        {
            timers.ClearTimers();
            timers.RearmTimers();
        }
    }

    [Fact]
    public void AProcessThatEndsWhileSamplingTurnsThemOff()
    {
        Assert.Equal(0, Call(Motion, "sceMotionStartSampling"));
        Assert.True(Demand.Active);
        _harness.Emu.Hle.DisposeModules();
        Assert.False(Demand.Active);
    }

    [Fact]
    public void TheSwitchFollowsTheGameTheForegroundAndThePause()
    {
        using var switches = new PrecompileSwitches(on: true);
        var applied = new List<(bool On, bool Magnetometer)>();
        using var sensors = new MotionSensorSwitch((on, magnetometer) => applied.Add((on, magnetometer)));
        sensors.SetForeground(true);
        sensors.Attach(Demand);
        Assert.Empty(applied); // the game does not sample
        Assert.Contains("host sensors off, asked for by nobody", Sensors.ContextLine(_harness.Emu));

        Assert.Equal(0, Call(Motion, "sceMotionStartSampling"));
        Assert.Equal([(true, false)], applied);
        Assert.Equal(0, Call(Motion, "sceMotionMagnetometerOn"));
        Assert.Equal([(true, false), (true, true)], applied);
        Assert.Contains("host sensors on with the magnetometer", Sensors.ContextLine(_harness.Emu));

        applied.Clear();
        sensors.SetForeground(false);
        sensors.SetForeground(true);
        Assert.Equal([(false, false), (true, true)], applied);

        applied.Clear();
        EmulationPause.Pause("motion demand test");
        try
        {
            Assert.Equal([(false, false)], applied);
        }
        finally
        {
            EmulationPause.Resume("motion demand test");
        }

        Assert.Equal([(false, false), (true, true)], applied);

        applied.Clear();
        Assert.Equal(0, Call(Motion, "sceMotionStopSampling"));
        Assert.Equal([(false, false)], applied);
    }

    /// <summary>The pause menu's re-centre, with the sensors off while paused: it takes the pose of the next reading, not
    /// the one from before the pause.</summary>
    [Fact]
    public void RecentreWhileTheSensorsAreOffTakesTheNextPose()
    {
        const float G = 9.80665f;
        var source = new SensorMotionSource(SensorFrame.Phone, "test") { DisplayRotation = 1 };
        source.OnAccelerometer(new Vector3(0, 0, G)); // lying flat before the pause
        source.Idle = true;
        source.Recenter();
        source.Idle = false;
        source.OnAccelerometer(new Vector3(G, 0, 0)); // held upright when the game goes on
        source.OnGyroscope(1000, Vector3.Zero);
        var samples = new MotionSample[1];
        Assert.Equal(1, source.ReadSamples(samples));
        Assert.True(Vector3.Distance(new Vector3(0, 0, -1), samples[0].Acceleration) < 1e-3f, $"{samples[0].Acceleration}");
    }
}
