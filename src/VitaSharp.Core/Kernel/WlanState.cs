using VitaSharp.Core.Firmware;
using VitaSharp.Core.SaveState;

namespace VitaSharp.Core.Kernel;

/// <summary>
/// The Wi-Fi driver's state (FW 3.74 SceWlanBt), one for the system: Settings and the shell change it, and libmtp, in the
/// shell, reads it.
/// <list type="bullet">
/// <item>It starts from the registry (0x81008388): /CONFIG/NET/wifi_flag is the Wi-Fi switch and
/// /CONFIG/SYSTEM/flight_mode airplane mode, which keeps a Wi-Fi that was on to bring it back. The driver does that only
/// with a network configured (wifi_config); here the host's network always is. Only values the system software wrote
/// count: without them the Wi-Fi is on. The driver never writes the registry, its callers do.</item>
/// <item>Two callback slots, one per process (0x810007DC), given back when the process ends (its process event
/// handler).</item>
/// </list>
/// A save state has the two callback slots (<see cref="SaveSlots"/>), which belong to the programs. The switch and airplane
/// mode are system settings, so no save state has them: loading one keeps the console's own.
/// </summary>
public sealed class WlanState
{
    internal const int ErrAlreadyRegistered = unchecked((int)0x80418002);
    internal const int ErrNoSlot = unchecked((int)0x80418005);
    internal const string WifiKey = "/CONFIG/NET/wifi_flag";
    internal const string AirplaneKey = "/CONFIG/SYSTEM/flight_mode";

    /// <summary>The driver's state bits: 0 Wi-Fi on, 1 airplane mode, 3 the Wi-Fi side of the chip running.</summary>
    private const int StateOn = 1, StateAirplane = 2, StateRunning = 8;

    private const int CallbackSlots = 2;

    private readonly object _lock = new();

    /// <summary>The slots (0x8100E0D4..): the owner (process id + 1, 0 = free) and its callback.</summary>
    private readonly int[] _callbackOwner = new int[CallbackSlots];
    private readonly int[] _callbackUid = new int[CallbackSlots];

    private bool _started;
    private bool _off;
    private bool _airplane;
    private bool _onAfterAirplane;
    private string _origin = "";

    /// <summary>The driver's state word (0x8100981C).</summary>
    public int Word(string fsRoot)
    {
        lock (_lock)
        {
            Start(fsRoot);
            return (_off ? 0 : StateOn | StateRunning) | (_airplane ? StateAirplane : 0);
        }
    }

    /// <summary>The state and where it comes from, for the F8 capture.</summary>
    internal string Describe(string fsRoot)
    {
        lock (_lock)
        {
            Start(fsRoot);
            return $"Wi-Fi {(_off ? "off" : "on")}{(_airplane ? " (airplane mode)" : "")}; state: {_origin}";
        }
    }

    /// <summary>How many callback slots are taken, for the F8 capture.</summary>
    internal string CallbackLine()
    {
        lock (_lock)
        {
            int taken = _callbackOwner.Count(owner => owner != 0);
            return $"wifi callbacks: {taken} of {CallbackSlots} slots taken";
        }
    }

    /// <summary>Writes the taken callback slots: how many, then each one's process id and callback.</summary>
    internal void SaveSlots(SnapshotWriter writer)
    {
        lock (_lock)
        {
            writer.Write(_callbackOwner.Count(owner => owner != 0));
            for (int slot = 0; slot < CallbackSlots; slot++)
            {
                if (_callbackOwner[slot] != 0)
                {
                    writer.Write(_callbackOwner[slot] - 1);
                    writer.Write(_callbackUid[slot]);
                }
            }
        }
    }

    /// <summary>The slots <see cref="SaveSlots"/> wrote.</summary>
    internal static List<(int Pid, int Callback)> ReadSlots(SnapshotReader reader)
    {
        int count = reader.ReadInt32();
        if (count is < 0 or > CallbackSlots)
        {
            throw new SnapshotException("the save state's Wi-Fi callback slots are corrupt");
        }

        var slots = new List<(int Pid, int Callback)>();
        for (int i = 0; i < count; i++)
        {
            int pid = reader.ReadInt32();
            int callback = reader.ReadInt32();
            slots.Add((pid, callback));
        }

        return slots;
    }

    /// <summary>Puts a loaded state's slots in place of the running session's.</summary>
    internal void RestoreSlots(IEnumerable<(int Pid, int Callback)> slots)
    {
        lock (_lock)
        {
            Array.Clear(_callbackOwner);
            Array.Clear(_callbackUid);
            foreach ((int pid, int callback) in slots)
            {
                Register(pid, callback);
            }
        }
    }

    /// <summary>Applies a request (0x810098AC): 0 Wi-Fi off, 1 on, 3 airplane mode (Wi-Fi off until 2 ends it, when it
    /// was on at the last request 3). The other requests do not touch these bits.</summary>
    public void Apply(string fsRoot, int request, int pid)
    {
        lock (_lock)
        {
            Start(fsRoot);
            switch (request)
            {
                case 0:
                case 1:
                    _off = request == 0;
                    _onAfterAirplane = false;
                    break;
                case 2:
                    _airplane = false;
                    _off = _off && !_onAfterAirplane;
                    _onAfterAirplane = false;
                    break;
                case 3:
                    _onAfterAirplane = !_off;
                    _airplane = true;
                    _off = true;
                    break;
                default:
                    return;
            }

            _origin = $"request {request} of process 0x{pid:X}";
        }
    }

    /// <summary>Takes a slot for the process's callback; 0, or the driver's error.</summary>
    public int Register(int pid, int callback)
    {
        lock (_lock)
        {
            if (Array.IndexOf(_callbackOwner, pid + 1) >= 0)
            {
                return ErrAlreadyRegistered;
            }

            int slot = Array.IndexOf(_callbackOwner, 0);
            if (slot < 0)
            {
                return ErrNoSlot;
            }

            _callbackOwner[slot] = pid + 1;
            _callbackUid[slot] = callback;
        }

        return 0;
    }

    /// <summary>Frees the process's slot, when it has one (its own call, or its end).</summary>
    public void Unregister(int pid)
    {
        lock (_lock)
        {
            int slot = Array.IndexOf(_callbackOwner, pid + 1);
            if (slot >= 0)
            {
                _callbackOwner[slot] = 0;
                _callbackUid[slot] = 0;
            }
        }
    }

    /// <summary>The driver reports a change of state to the registered callbacks, of any process (0x81000A00: each slot's
    /// callback is notified with the state word).</summary>
    public void Notify(ObjectTable objects, int state)
    {
        Span<int> callbacks = stackalloc int[CallbackSlots];
        int count = 0;
        lock (_lock)
        {
            for (int slot = 0; slot < CallbackSlots; slot++)
            {
                if (_callbackOwner[slot] != 0)
                {
                    callbacks[count++] = _callbackUid[slot];
                }
            }
        }

        for (int i = 0; i < count; i++)
        {
            objects.Get<Callback>(callbacks[i])?.Notify(state);
        }
    }

    private void Start(string fsRoot)
    {
        if (_started)
        {
            return;
        }

        _started = true;
        Registry registry = Registry.For(fsRoot);
        bool wifiWritten = registry.TryGetWrittenInt(WifiKey, out int wifi);
        bool airplaneWritten = registry.TryGetWrittenInt(AirplaneKey, out int airplane);
        _off = wifiWritten && wifi == 0;
        _origin = wifiWritten || airplaneWritten ? "the registry" : "the default, nothing in the registry";
        if (airplane != 0)
        {
            _onAfterAirplane = !_off;
            _airplane = true;
            _off = true;
        }
    }
}
