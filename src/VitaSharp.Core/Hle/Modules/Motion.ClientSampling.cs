using VitaSharp.Core.SaveState;

namespace VitaSharp.Core.Hle.Modules;

/// <summary>
/// The SceMotion sampling switches of the system's other motion clients (driver_us.suprx 3.74): besides
/// sceMotionStartSampling the library keeps one started flag per client (the location service's, NID_ACEFA121 /
/// NID_BC5C86C5, and a second internal one, NID_0D9FA7EA / NID_D88B731D) over a shared count that starts and stops
/// the motion device; starting a started client is 0x80360207, stopping a stopped one 0x80360206. The per-client flags
/// are kept here, and the count's part (the sensors work while any client samples) is the host's
/// <see cref="Host.MotionDemand"/>: a phone turns its sensors on and off with it.
/// </summary>
public sealed partial class Sensors : ISnapshotTimers, IDisposable
{
    /// <summary>System code reads the sensor driver itself (SceMotionDev), by its start or by a read without one. Not
    /// saved: after a load the next read says it again.</summary>
    [SnapshotIgnore]
    private bool _driverSampling;

    /// <summary>Tells the host which clients of this process sample now (on a PS TV none: no sensor to read).</summary>
    private void UpdateDemand()
    {
        if (NoMotionSensor)
        {
            return;
        }

        string? who = null;
        AddClient(ref who, _sampling, "the program");
        AddClient(ref who, _locationSampling, "the location service");
        AddClient(ref who, _internalSampling, "the library's internal client");
        AddClient(ref who, _driverSampling, "a reader of the sensor driver");
        Emu?.Host.MotionDemand.Set(this, who, _magnetometer); // no emulator: the module made alone
    }

    private static void AddClient(ref string? who, bool samples, string client)
    {
        if (samples)
        {
            who = who == null ? client : who + " and " + client;
        }
    }

    private void SetDriverSampling(bool samples)
    {
        if (_driverSampling != samples)
        {
            _driverSampling = samples;
            UpdateDemand();
        }
    }

    /// <summary>After a load: the sensors follow the loaded state's clients, not the running session's.</summary>
    void ISnapshotTimers.RearmTimers()
    {
        _driverSampling = false;
        UpdateDemand();
    }

    /// <summary>The process ended: none of its clients samples.</summary>
    void IDisposable.Dispose() => Emu?.Host.MotionDemand.Set(this, null, false);

    [SnapshotMissing] // states of builds before it: the call did not exist, so it was never set
    bool _locationSampling, _internalSampling;

    [Hle("NID_ACEFA121", Nid = 0xACEFA121, Library = "SceMotion")]
    int MotionLocationStart()
    {
        if (_locationSampling)
        {
            return ERR_ALREADY_SAMPLING;
        }
        _locationSampling = true;
        UpdateDemand();
        return 0;
    }

    [Hle("NID_BC5C86C5", Nid = 0xBC5C86C5, Library = "SceMotion")]
    int MotionLocationStop()
    {
        if (!_locationSampling)
        {
            return ERR_NOT_SAMPLING;
        }
        _locationSampling = false;
        UpdateDemand();
        return 0;
    }

    [Hle("NID_0D9FA7EA", Nid = 0x0D9FA7EA, Library = "SceMotion")]
    int MotionInternalStart()
    {
        if (_internalSampling)
        {
            return ERR_ALREADY_SAMPLING;
        }
        _internalSampling = true;
        UpdateDemand();
        return 0;
    }

    [Hle("NID_D88B731D", Nid = 0xD88B731D, Library = "SceMotion")]
    int MotionInternalStop()
    {
        if (!_internalSampling)
        {
            return ERR_NOT_SAMPLING;
        }
        _internalSampling = false;
        UpdateDemand();
        return 0;
    }
}
