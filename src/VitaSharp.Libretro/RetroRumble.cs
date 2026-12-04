using VitaSharp.Core.Host;

namespace VitaSharp.Libretro;

/// <summary>The controllers' vibration (a PS TV's) through the frontend's rumble interface. The guest's threads set it, the
/// frontend's thread hands the changes over once per retro_run.</summary>
internal sealed unsafe class RetroRumble : IControllerVibration
{
    private const int Ports = 4;

    private readonly delegate* unmanaged[Cdecl]<uint, int, ushort, byte> _set;
    private readonly Lock _lock = new();
    private readonly (byte Small, byte Large)[] _wanted = new (byte, byte)[Ports];
    private readonly (byte Small, byte Large)[] _given = new (byte, byte)[Ports];

    private RetroRumble(delegate* unmanaged[Cdecl]<uint, int, ushort, byte> set)
    {
        _set = set;
    }

    /// <summary>Null when the frontend has no rumble.</summary>
    public static RetroRumble? TryCreate()
    {
        // struct retro_rumble_interface: one function pointer
        delegate* unmanaged[Cdecl]<uint, int, ushort, byte> set = null;
        return RetroCore.Environment == null || RetroCore.Environment(RetroDeviceApi.EnvironmentGetRumbleInterface, &set) == 0 || set == null
            ? null
            : new RetroRumble(set);
    }

    public void SetVibration(int port, byte small, byte large)
    {
        if (port is >= 1 and <= Ports)
        {
            lock (_lock)
            {
                _wanted[port - 1] = (small, large);
            }
        }
    }

    /// <summary>Once per retro_run, on the frontend's thread.</summary>
    public void Update()
    {
        for (int port = 0; port < Ports; port++)
        {
            (byte Small, byte Large) wanted;
            lock (_lock)
            {
                wanted = _wanted[port];
            }

            if (wanted != _given[port])
            {
                _given[port] = wanted;
                _set((uint)port, RetroDeviceApi.RumbleStrong, (ushort)(wanted.Large * 0x101));
                _set((uint)port, RetroDeviceApi.RumbleWeak, (ushort)(wanted.Small * 0x101));
            }
        }
    }

    /// <summary>On the frontend's thread, when the game ends.</summary>
    public void Stop()
    {
        lock (_lock)
        {
            Array.Clear(_wanted);
        }

        Update();
    }
}
