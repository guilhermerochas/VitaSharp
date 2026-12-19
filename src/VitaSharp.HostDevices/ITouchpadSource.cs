using VitaSharp.Core.Input;

namespace VitaSharp.HostDevices;

/// <summary>The touch pads of the controllers plugged into the computer.</summary>
public interface ITouchpadSource : IDisposable
{
    /// <summary>What is there now, or why there is no touch pad, for the log and the capture. No serial number and no path.</summary>
    string Status { get; }

    /// <summary>Copies the fingers that are down now (<see cref="PadSnapshot.HasTouchpad"/> and the fingers; nothing else of it):
    /// the first touch pad with one. It does not wait and does not allocate.</summary>
    void Read(PadSnapshot into);
}
