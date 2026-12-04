using System.Numerics;
using VitaSharp.Core.Host;
using VitaSharp.Core.Input;
using VitaSharp.Core.Util;

namespace VitaSharp.Libretro;

/// <summary>
/// The frontend's accelerometer and gyroscope as the Vita's. libretro.h has the device's axes as the Vita's (x right, y top
/// edge, z out of the screen), the acceleration in g with +1 on z when lying flat, and the rotation in radians a second.
/// The sensors are turned on when the guest first asks for motion, and read once per retro_run.
/// </summary>
internal sealed unsafe class RetroMotion : IMotionSource
{
    /// <summary>The readings kept for a guest that does not ask for them.</summary>
    private const int Capacity = 64;

    /// <summary>Readings a second asked of the frontend (there is one per frame).</summary>
    private const uint Rate = 60;

    private readonly RetroSensorInterface _sensors;
    private readonly Queue<MotionSample> _samples = new(Capacity);
    private volatile bool _wanted;
    private volatile bool _on;
    private bool _tried;

    private RetroMotion(RetroSensorInterface sensors)
    {
        _sensors = sensors;
    }

    public bool HasSensors
    {
        get
        {
            _wanted = true;
            return _on;
        }
    }

    /// <summary>Null when the frontend has no sensors.</summary>
    public static RetroMotion? TryCreate()
    {
        RetroSensorInterface sensors = default;
        if (RetroCore.Environment == null || RetroCore.Environment(RetroDeviceApi.EnvironmentGetSensorInterface, &sensors) == 0
            || sensors.SetState == null || sensors.GetInput == null)
        {
            return null;
        }

        return new RetroMotion(sensors);
    }

    public int ReadSamples(Span<MotionSample> dest)
    {
        lock (_samples)
        {
            while (_samples.Count > dest.Length)
            {
                _samples.Dequeue();
            }

            int count = _samples.Count;
            for (int i = 0; i < count; i++)
            {
                dest[i] = _samples.Dequeue();
            }

            return count;
        }
    }

    /// <summary>Once per retro_run, on the frontend's thread.</summary>
    public void Update()
    {
        if (_wanted && !_tried)
        {
            _tried = true;
            TurnOn();
        }

        if (!_on)
        {
            return;
        }

        Vector3 acceleration = Vector(RetroDeviceApi.AccelerometerX) * MotionAxes.StandardGravity;
        MotionSample sample = MotionAxes.FromDevice((ulong)TouchSampler.StopwatchMicroseconds(), acceleration, Vector(RetroDeviceApi.GyroscopeX));
        lock (_samples)
        {
            if (_samples.Count == Capacity)
            {
                _samples.Dequeue();
            }

            _samples.Enqueue(sample);
        }
    }

    /// <summary>On the frontend's thread, when the game ends.</summary>
    public void TurnOff()
    {
        if (_on)
        {
            _on = false;
            _sensors.SetState(0, RetroDeviceApi.AccelerometerDisable, Rate);
            _sensors.SetState(0, RetroDeviceApi.GyroscopeDisable, Rate);
        }
    }

    private void TurnOn()
    {
        bool accelerometer = _sensors.SetState(0, RetroDeviceApi.AccelerometerEnable, Rate) != 0;
        bool gyroscope = _sensors.SetState(0, RetroDeviceApi.GyroscopeEnable, Rate) != 0;
        _on = accelerometer && gyroscope;
        if (!_on)
        {
            // one alone is no motion sensor of the Vita
            if (accelerometer)
            {
                _sensors.SetState(0, RetroDeviceApi.AccelerometerDisable, Rate);
            }

            if (gyroscope)
            {
                _sensors.SetState(0, RetroDeviceApi.GyroscopeDisable, Rate);
            }
        }

        Log.Info(_on
            ? "libretro: motion: the frontend's accelerometer and gyroscope are on"
            : $"libretro: motion: at rest, the frontend's input driver has no accelerometer ({accelerometer}) and gyroscope ({gyroscope})");
    }

    private Vector3 Vector(uint x)
    {
        return new Vector3(_sensors.GetInput(0, x), _sensors.GetInput(0, x + 1), _sensors.GetInput(0, x + 2));
    }
}
