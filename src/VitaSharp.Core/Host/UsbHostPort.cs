using System.Globalization;
using VitaSharp.Core.Hle;

namespace VitaSharp.Core.Host;

/// <summary>A microphone on the PS TV's USB host port, as SceUsbAudio (FW 3.74) takes it: 48 kHz, 16-bit, two channels.</summary>
public interface IUsbMicrophone
{
    ushort VendorId { get; }

    ushort ProductId { get; }

    /// <summary>The device's volume control (its lowest, highest and current value), or null when it has none.</summary>
    UsbVolumeControl? Volume { get; }

    /// <summary>The next samples, two channels interleaved. Never blocks: what was not captured yet is silence.</summary>
    void Read(Span<short> samples);
}

/// <summary>The volume control of a USB audio device, in the device's own units.</summary>
public sealed class UsbVolumeControl(short minimum, short maximum, short current)
{
    public short Minimum { get; } = minimum;

    public short Maximum { get; } = maximum;

    public short Current { get; set; } = current;
}

/// <summary>
/// What is attached to the PS TV's USB host port. FW 3.74 loads class drivers for the DualShock 3 and 4 (SceDs3), audio
/// input (SceUsbAudio) and USB Ethernet (SceUsbEtherRtl/Smsc) in the normal system; the storage driver (SceUsbMass) is
/// loaded in safe mode only, and no driver takes a keyboard. Only microphones are modelled so far. Nothing is attached
/// unless the front-end attaches it, and the handheld has no host port.
/// </summary>
public sealed class UsbHostPort
{
    /// <summary>The bus in a device's id ((bus &lt;&lt; 16) | address). Which bus the PS TV's connector is on was not
    /// confirmed on a unit; programs only pass the id back.</summary>
    private const int Bus = 1;

    private readonly Lock _gate = new();
    private readonly SortedDictionary<int, IUsbMicrophone> _microphones = [];
    private int _lastAddress;

    /// <summary>Attaches a microphone; returns the device's id.</summary>
    public int Attach(IUsbMicrophone microphone)
    {
        lock (_gate)
        {
            _lastAddress++;
            int id = (Bus << 16) | _lastAddress;
            _microphones.Add(id, microphone);
            return id;
        }
    }

    /// <summary>Takes a device out of the port.</summary>
    public void Detach(int id)
    {
        lock (_gate)
        {
            _microphones.Remove(id);
        }
    }

    /// <summary>The ids of the attached microphones, in the order they were attached.</summary>
    public int[] MicrophoneIds()
    {
        lock (_gate)
        {
            return [.. _microphones.Keys];
        }
    }

    /// <summary>The microphone with that id, or null.</summary>
    public IUsbMicrophone? Microphone(int id)
    {
        lock (_gate)
        {
            return _microphones.GetValueOrDefault(id);
        }
    }

    /// <summary>The F8 capture's line: how many devices of each kind, never their names.</summary>
    public static string CaptureLine(UsbHostPort? port, ConsoleModel model)
    {
        if (model != ConsoleModel.PsTv)
        {
            return "usb host port: none (handheld)";
        }

        int microphones = port?.MicrophoneIds().Length ?? 0;
        return microphones == 0 ? "usb host port: no device" : string.Create(CultureInfo.InvariantCulture, $"usb host port: {microphones} device(s): microphone {microphones}");
    }
}
