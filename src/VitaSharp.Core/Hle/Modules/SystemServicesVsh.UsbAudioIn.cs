using VitaSharp.Core.Host;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using VitaSharp.Core.SaveState;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Hle.Modules;

// SceUsbAudioIn (os0:kd/bootimage.skprx SceUsbAudio, FW 3.74, read in the module, study only): USB microphones. The PS
// TV's configuration (psp2config_dolce) loads the module, the handheld's does not. A device is opened by one process at
// a time, two at most in the system (0x803E000F, checked before the device is looked up), as 16-bit 48 kHz; an input
// waits for the next 0x600 bytes (8 ms of two channels). Every call on a device looks it up first (0x803E0004), then
// asks whether the caller opened it (0x803E0008). The volume requests are the device's control (0x803E0005 without
// one); its values are signed 16-bit. The kernel side (SceUsbAudioForDriver) and SceUsbd still list no device.
public sealed partial class SystemServicesVsh
{
    /// <summary>SceUsbAudio: the device has no such control (0x803E0005).</summary>
    const int USBAUDIO_ERR_NOT_SUPPORTED = unchecked((int)0x803E0005);

    /// <summary>SceUsbAudio: the device is open already (0x803E0007).</summary>
    const int USBAUDIO_ERR_ALREADY_OPEN = unchecked((int)0x803E0007);

    /// <summary>SceUsbAudio: the calling process did not open the device (0x803E0008).</summary>
    const int USBAUDIO_ERR_NOT_OWNER = unchecked((int)0x803E0008);

    /// <summary>SceUsbAudio: two devices are open (0x803E000F).</summary>
    const int USBAUDIO_ERR_TOO_MANY_OPEN = unchecked((int)0x803E000F);

    const int UsbAudioInMaxOpen = 2, UsbAudioInMaxDevices = 8;

    /// <summary>One input: 8 ms of 48 kHz, two channels of 16 bits (0x600 bytes).</summary>
    const int UsbAudioInFrames = 384, UsbAudioInChannels = 2, UsbAudioInRate = 48000;

    /// <summary>Later than this, the capture starts again from now instead of giving the missed blocks at once.</summary>
    const double UsbAudioInLateSeconds = 0.1;

    /// <summary>The devices this process opened.</summary>
    [SnapshotMissing] // states of builds before it: no device was ever attached
    readonly List<int> _usbAudioInOpen = [];

    /// <summary>When each open device's next block is ready, on the guest clock.</summary>
    [SnapshotIgnore]
    readonly Dictionary<int, double> _usbAudioInDeadlines = [];

    /// <summary>The PS TV's USB host port, null on the handheld or with nothing to attach to.</summary>
    UsbHostPort? UsbAudioInPort => Emu.Options.Model == ConsoleModel.PsTv ? Emu.Host.UsbHostPort : null;

    /// <summary>Copies the attached microphones' ids to the guest, up to <paramref name="max"/>, and returns how many.</summary>
    uint UsbAudioInCopyIds(uint ids, int max)
    {
        int[] attached = UsbAudioInPort?.MicrophoneIds() ?? [];
        int count = Math.Min(Math.Min(attached.Length, UsbAudioInMaxDevices), max);
        for (int i = 0; i < count; i++)
        {
            GuestMemory.W32(ids + ((uint)i * 4), (uint)attached[i]);
        }

        return (uint)count;
    }

    /// <summary>The microphone with that id when this process opened it; else null and the module's error.</summary>
    IUsbMicrophone? UsbAudioInOwned(int id, out int error)
    {
        IUsbMicrophone? microphone = UsbAudioInPort?.Microphone(id);
        if (microphone == null)
        {
            error = USBAUDIO_ERR_NO_DEVICE;
            return null;
        }

        lock (_usbAudioInOpen)
        {
            error = _usbAudioInOpen.Contains(id) ? 0 : USBAUDIO_ERR_NOT_OWNER;
        }

        return error == 0 ? microphone : null;
    }

    /// <summary>The attached devices the system's processes have open.</summary>
    HashSet<int> UsbAudioInOpenInSystem(UsbHostPort port)
    {
        var open = new HashSet<int>();
        foreach (Emulator process in Emu.Vita.Processes)
        {
            foreach (SystemServicesVsh services in process.Hle.Modules.OfType<SystemServicesVsh>())
            {
                lock (services._usbAudioInOpen)
                {
                    open.UnionWith(services._usbAudioInOpen.Where(id => port.Microphone(id) != null));
                }
            }
        }

        return open;
    }

    int UsbAudioInOpen(int id)
    {
        if (UsbAudioInPort is not { } port)
        {
            return USBAUDIO_ERR_NO_DEVICE;
        }

        lock (port)
        {
            HashSet<int> open = UsbAudioInOpenInSystem(port);
            if (open.Count >= UsbAudioInMaxOpen)
            {
                return USBAUDIO_ERR_TOO_MANY_OPEN;
            }

            if (port.Microphone(id) == null)
            {
                return USBAUDIO_ERR_NO_DEVICE;
            }

            if (open.Contains(id))
            {
                return USBAUDIO_ERR_ALREADY_OPEN;
            }

            lock (_usbAudioInOpen)
            {
                _usbAudioInOpen.Add(id);
                _usbAudioInDeadlines[id] = GuestClock.Seconds;
            }
        }

        return 0;
    }

    int UsbAudioInClose(int id)
    {
        if (UsbAudioInOwned(id, out int error) == null)
        {
            return error;
        }

        lock (_usbAudioInOpen)
        {
            _usbAudioInOpen.Remove(id);
            _usbAudioInDeadlines.Remove(id);
        }

        return 0;
    }

    int UsbAudioInRead(int id, uint buffer)
    {
        if (UsbAudioInPort?.Microphone(id) == null)
        {
            return USBAUDIO_ERR_NO_DEVICE;
        }

        if (buffer == 0)
        {
            return USBAUDIO_ERR_NULL;
        }

        if (UsbAudioInOwned(id, out int error) is not { } microphone)
        {
            return error;
        }

        UsbAudioInWait(id);
        microphone.Read(GuestMemory.Span<short>(buffer, UsbAudioInFrames * UsbAudioInChannels));
        return 0;
    }

    /// <summary>Waits until the device's next block is complete.</summary>
    void UsbAudioInWait(int id)
    {
        double next;
        lock (_usbAudioInOpen)
        {
            double now = GuestClock.Seconds;
            double previous = _usbAudioInDeadlines.GetValueOrDefault(id, now);
            next = (previous < now - UsbAudioInLateSeconds ? now : previous) + ((double)UsbAudioInFrames / UsbAudioInRate);
            _usbAudioInDeadlines[id] = next;
        }

        long deadline = GuestClock.FromSeconds(next);
        if (GuestClock.Ticks >= deadline)
        {
            return;
        }

        using Scheduler.Blocked blocked = Scheduler.Block();
        GuestClock.WaitUntil(deadline);
    }

    /// <summary>The first words of the device's information (0x18 bytes): the vendor and product ids; the module leaves
    /// the rest unset.</summary>
    int UsbAudioInInformation(int id, uint info)
    {
        if (info == 0)
        {
            return USBAUDIO_ERR_NULL;
        }

        if (UsbAudioInPort?.Microphone(id) is not { } microphone)
        {
            return USBAUDIO_ERR_NO_DEVICE;
        }

        GuestMemory.W32(info, microphone.VendorId | ((uint)microphone.ProductId << 16));
        return 0;
    }

    int UsbAudioInSetVolume(int id, int value)
    {
        if (UsbAudioInOwned(id, out int error) is not { } microphone)
        {
            return error;
        }

        if (microphone.Volume is not { } volume)
        {
            return USBAUDIO_ERR_NOT_SUPPORTED;
        }

        volume.Current = unchecked((short)value);
        return 0;
    }

    int UsbAudioInGetVolume(int id, uint value, Func<UsbVolumeControl, short> which)
    {
        if (UsbAudioInOwned(id, out int error) is not { } microphone)
        {
            return error;
        }

        if (value == 0)
        {
            return USBAUDIO_ERR_NULL;
        }

        if (microphone.Volume is not { } volume)
        {
            return USBAUDIO_ERR_NOT_SUPPORTED;
        }

        GuestMemory.W32(value, unchecked((uint)(int)which(volume)));
        return 0;
    }
}
