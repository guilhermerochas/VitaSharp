namespace VitaSharp.Core.Host;

/// <summary>
/// Which of the system's motion clients ask for samples now. The console's sensors work only between a client's start
/// and stop (sceMotionStartSampling, the location service's and the library's internal client, the sensor driver's own
/// switch), and the magnetometer only while it is switched on: a host whose sensors cost power (a phone) turns them on
/// and off with this. One per emulated system, set by every process's SceMotion (<see cref="Hle.Modules.Sensors"/>).
/// Thread-safe.
/// </summary>
public sealed class MotionDemand
{
    private readonly object _lock = new();
    private readonly Dictionary<object, (string Who, bool Magnetometer)> _clients = [];

    /// <summary>Raised after <see cref="Active"/> or <see cref="Magnetometer"/> changed, on the thread that changed it (a
    /// guest thread): handlers must not block.</summary>
    public event Action? Changed;

    /// <summary>Whether a client samples now.</summary>
    public bool Active
    {
        get
        {
            lock (_lock)
            {
                return _clients.Count > 0;
            }
        }
    }

    /// <summary>Whether a client that samples has the magnetometer on.</summary>
    public bool Magnetometer
    {
        get
        {
            lock (_lock)
            {
                return AnyMagnetometer();
            }
        }
    }

    /// <summary>What the host did with it, for the F8 report; a host that does not follow it leaves its sensors on.</summary>
    public string HostSensors { get; set; } = "not switched";

    /// <summary>Sets what <paramref name="owner"/> asks for: <paramref name="who"/> samples (for the report), null when
    /// nothing of it does.</summary>
    public void Set(object owner, string? who, bool magnetometer)
    {
        bool changed;
        lock (_lock)
        {
            bool active = _clients.Count > 0;
            bool field = AnyMagnetometer();
            if (who == null)
            {
                _clients.Remove(owner);
            }
            else
            {
                _clients[owner] = (who, magnetometer);
            }

            changed = active != _clients.Count > 0 || field != AnyMagnetometer();
        }

        if (changed)
        {
            Changed?.Invoke();
        }
    }

    /// <summary>For the F8 report: who samples, and what the host's sensors do.</summary>
    public string Describe()
    {
        lock (_lock)
        {
            string asked = _clients.Count == 0 ? "nobody" : string.Join(", ", _clients.Values.Select(static client => client.Who));
            return $"host sensors {HostSensors}, asked for by {asked}";
        }
    }

    private bool AnyMagnetometer()
    {
        foreach ((string _, bool magnetometer) in _clients.Values)
        {
            if (magnetometer)
            {
                return true;
            }
        }

        return false;
    }
}
