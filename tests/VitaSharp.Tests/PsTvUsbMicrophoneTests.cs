using VitaSharp.Core.Capture;
using VitaSharp.Core.Hle;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Host;
using VitaSharp.Core.Memory;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// A USB microphone on the PS TV's host port, through SceUsbAudioIn (FW 3.74 SceUsbAudio, loaded by the PS TV's
/// configuration only): it is listed, opened by one process at a time at 16 bits and 48 kHz, gives blocks of 8 ms of
/// two channels and answers its volume control. Without a device, and on the handheld whatever is attached, nothing
/// changes. The microphone is made here: no USB of the computer is touched.
/// </summary>
[Collection("guest")]
public sealed class PsTvUsbMicrophoneTests(GuestMemoryFixture fixture)
{
    private const int BadArgument = unchecked((int)0x803E0001), NoDevice = unchecked((int)0x803E0004), NotSupported = unchecked((int)0x803E0005),
        AlreadyOpen = unchecked((int)0x803E0007), NotTheOwner = unchecked((int)0x803E0008), TooManyOpen = unchecked((int)0x803E000F);

    private const int BlockBytes = 0x600, BlockSamples = BlockBytes / 2;

    /// <summary>A microphone whose samples count up from 1.</summary>
    private sealed class CountingMicrophone(UsbVolumeControl? volume) : IUsbMicrophone
    {
        private short _next = 1;

        public ushort VendorId => 0x1234;

        public ushort ProductId => 0x5678;

        public UsbVolumeControl? Volume { get; } = volume;

        public void Read(Span<short> samples)
        {
            foreach (ref short sample in samples)
            {
                sample = _next++;
            }
        }
    }

    private (HleHarness Harness, UsbHostPort Port) Make(ConsoleModel model)
    {
        var harness = new HleHarness(fixture, "usbmic", model: model);
        var port = new UsbHostPort();
        harness.Emu.Host.UsbHostPort = port;
        return (harness, port);
    }

    private static SystemServicesVsh Services(HleHarness harness) => harness.Module<SystemServicesVsh>();

    private static int[] List(HleHarness harness, int max = 8)
    {
        uint ids = harness.Alloc(0x40);
        uint count = harness.Word(0xAAAAAAAA);
        Assert.Equal(0, Call(Services(harness), "sceUsbAudioInGetDeviceIdList", ids, count, max));
        return [.. Enumerable.Range(0, (int)GuestMemory.R32(count)).Select(i => (int)GuestMemory.R32(ids + ((uint)i * 4)))];
    }

    [Fact]
    public void AnAttachedMicrophoneIsListedWithItsVendorAndProduct()
    {
        (HleHarness harness, UsbHostPort port) = Make(ConsoleModel.PsTv);
        using (harness)
        {
            int first = port.Attach(new CountingMicrophone(null));
            int second = port.Attach(new CountingMicrophone(null));

            Assert.Equal([first, second], List(harness));
            Assert.Equal([first], List(harness, max: 1));

            uint info = harness.Alloc(0x18);
            Assert.Equal(0, Call(Services(harness), "sceUsbAudioInGetDeviceInformation", first, info));
            Assert.Equal(0x56781234u, GuestMemory.R32(info));

            port.Detach(first);
            Assert.Equal([second], List(harness));
            Assert.Equal(NoDevice, Call(Services(harness), "sceUsbAudioInGetDeviceInformation", first, info));
        }
    }

    [Fact]
    public void AnOpenMicrophoneGivesItsSamplesInBlocksOfEightMilliseconds()
    {
        (HleHarness harness, UsbHostPort port) = Make(ConsoleModel.PsTv);
        using (harness)
        {
            int id = port.Attach(new CountingMicrophone(null));
            uint buffer = harness.Alloc(BlockBytes + 4);
            GuestMemory.W32(buffer + BlockBytes, 0xAAAAAAAA);
            int[] results = [-1, -1, -1];
            harness.OnGuest(_ =>
            {
                results[0] = Call(Services(harness), "sceUsbAudioInOpenDevice", id, 16, 48000);
                results[1] = Call(Services(harness), "sceUsbAudioInInput", id, buffer);
                results[2] = Call(Services(harness), "sceUsbAudioInInput", id, buffer);
            });

            Assert.Equal([0, 0, 0], results);
            Assert.Equal((short)(BlockSamples + 1), GuestMemory.Read<short>(buffer)); // the second block goes on from the first
            Assert.Equal((short)(BlockSamples * 2), GuestMemory.Read<short>(buffer + BlockBytes - 2));
            Assert.Equal(0xAAAAAAAAu, GuestMemory.R32(buffer + BlockBytes));
        }
    }

    [Fact]
    public void OpeningClosingAndReadingCheckWhoHasTheMicrophone()
    {
        (HleHarness harness, UsbHostPort port) = Make(ConsoleModel.PsTv);
        using (harness)
        {
            SystemServicesVsh services = Services(harness);
            int id = port.Attach(new CountingMicrophone(null));
            int other = port.Attach(new CountingMicrophone(null));
            int third = port.Attach(new CountingMicrophone(null));
            uint buffer = harness.Alloc(BlockBytes);

            Assert.Equal(BadArgument, Call(services, "sceUsbAudioInInput", id, 0u));
            Assert.Equal(NotTheOwner, Call(services, "sceUsbAudioInInput", id, buffer));
            Assert.Equal(NotTheOwner, Call(services, "sceUsbAudioInCloseDevice", id));
            Assert.Equal(BadArgument, Call(services, "sceUsbAudioInOpenDevice", id, 16, 44100));
            Assert.Equal(0, Call(services, "sceUsbAudioInOpenDevice", id, 16, 48000));
            Assert.Equal(AlreadyOpen, Call(services, "sceUsbAudioInOpenDevice", id, 16, 48000));
            Assert.Equal(0, Call(services, "sceUsbAudioInOpenDevice", other, 16, 48000));
            Assert.Equal(TooManyOpen, Call(services, "sceUsbAudioInOpenDevice", third, 16, 48000));
            Assert.Equal(0, Call(services, "sceUsbAudioInCloseDevice", id));
            Assert.Equal(0, Call(services, "sceUsbAudioInOpenDevice", third, 16, 48000));
            Assert.Equal(NotTheOwner, Call(services, "sceUsbAudioInCloseDevice", id));

            port.Detach(other);
            Assert.Equal(NoDevice, Call(services, "sceUsbAudioInInput", other, buffer));
            Assert.Equal(NoDevice, Call(services, "sceUsbAudioInCloseDevice", other));
            Assert.Equal(0, Call(services, "sceUsbAudioInOpenDevice", id, 16, 48000)); // the one taken out counts no more
        }
    }

    [Fact]
    public void TheVolumeIsTheDevices()
    {
        (HleHarness harness, UsbHostPort port) = Make(ConsoleModel.PsTv);
        using (harness)
        {
            SystemServicesVsh services = Services(harness);
            int id = port.Attach(new CountingMicrophone(new UsbVolumeControl(-100, 200, 50)));
            int plain = port.Attach(new CountingMicrophone(null));
            uint value = harness.Word(0);

            Assert.Equal(NotTheOwner, Call(services, "UsbAudioInGetCurrentValueOfVolume", id, value));
            Assert.Equal(0, Call(services, "sceUsbAudioInOpenDevice", id, 16, 48000));
            Assert.Equal(0, Call(services, "sceUsbAudioInOpenDevice", plain, 16, 48000));
            Assert.Equal(BadArgument, Call(services, "sceUsbAudioInGetMinValueOfVolume", id, 0u));
            Assert.Equal(0, Call(services, "sceUsbAudioInGetMinValueOfVolume", id, value));
            Assert.Equal(-100, (int)GuestMemory.R32(value));
            Assert.Equal(0, Call(services, "sceUsbAudioInGetMaxValueOfVolume", id, value));
            Assert.Equal(200, (int)GuestMemory.R32(value));
            Assert.Equal(0, Call(services, "sceUsbAudioInSetCurrentValueOfVolume", id, -20));
            Assert.Equal(0, Call(services, "UsbAudioInGetCurrentValueOfVolume", id, value));
            Assert.Equal(-20, (int)GuestMemory.R32(value));
            Assert.Equal(NotSupported, Call(services, "sceUsbAudioInSetCurrentValueOfVolume", plain, 1));
            Assert.Equal(NotSupported, Call(services, "UsbAudioInGetCurrentValueOfVolume", plain, value));
        }
    }

    [Fact]
    public void TheCaptureCountsTheDevicesOnThePort()
    {
        (HleHarness harness, UsbHostPort port) = Make(ConsoleModel.PsTv);
        using (harness)
        {
            Assert.Contains("usb host port: no device", CaptureContext.Describe(harness.Emu, "stop"));
            port.Attach(new CountingMicrophone(null));
            Assert.Contains("usb host port: 1 device(s): microphone 1", CaptureContext.Describe(harness.Emu, "stop"));
        }
    }

    /// <summary>The handheld has no host port and does not load SceUsbAudio: an attached device changes nothing there.</summary>
    [Fact]
    public void TheHandheldSeesNoDevice()
    {
        (HleHarness harness, UsbHostPort port) = Make(ConsoleModel.Handheld);
        using (harness)
        {
            int id = port.Attach(new CountingMicrophone(null));
            Assert.Empty(List(harness));
            Assert.Equal(NoDevice, Call(Services(harness), "sceUsbAudioInOpenDevice", id, 16, 48000));
            Assert.Equal(NoDevice, Call(Services(harness), "sceUsbAudioInInput", id, harness.Alloc(BlockBytes)));
        }
    }

    [Fact]
    public void APsTvWithNothingAttachedAnswersAsBefore()
    {
        (HleHarness harness, _) = Make(ConsoleModel.PsTv);
        using (harness)
        {
            harness.Emu.Host.UsbHostPort = null;
            Assert.Empty(List(harness));
            Assert.Equal(NoDevice, Call(Services(harness), "sceUsbAudioInOpenDevice", 0, 16, 48000));
        }
    }
}
