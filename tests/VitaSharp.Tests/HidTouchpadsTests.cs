using VitaSharp.Core.Input;
using VitaSharp.HostDevices;

namespace VitaSharp.Tests;

/// <summary>The touch pads of DualShock 4 and DualSense from their HID reports (<see cref="TouchpadReport"/>) and the threads that
/// read them (<see cref="HidTouchpads"/>), with made-up controllers: none of the computer's is opened.</summary>
public sealed class HidTouchpadsTests : IDisposable
{
    /// <summary>One look for controllers, and no other in the test.</summary>
    private const int LookOnce = Timeout.Infinite;

    private const int LookAllTheTime = 1;

    private readonly FakeHid _hid = new();
    private readonly PadSnapshot _read = new();
    private HidTouchpads? _touchpads;

    public void Dispose()
    {
        _touchpads?.Dispose();
        _hid.Dispose();
    }

    [Fact]
    public void ADualShock4sFingersAreRead()
    {
        // x of 1920 and y of 920 points
        Check(FakeHid.DualShock4, FakeReport.DualShock4Usb((480, 230), (1440, 690)), (0.25f, 0.25f), (0.75f, 0.75f));
        Check(FakeHid.DualShock4Slim, FakeReport.DualShock4Usb(null, (960, 460)), null, (0.5f, 0.5f));
        Check(FakeHid.DualShock4Adapter, FakeReport.DualShock4Usb((0, 0)), (0, 0), null);
        Check(FakeHid.DualShock4, FakeReport.DualShock4Bluetooth((480, 230), (1440, 690)), (0.25f, 0.25f), (0.75f, 0.75f));
        Check(FakeHid.DualShock4Slim, FakeReport.DualShock4Bluetooth(null, (960, 460), 547), null, (0.5f, 0.5f)); // Windows' buffer
        Check(FakeHid.DualShock4Slim, FakeReport.DualShock4Usb((960, 460), size: 128), (0.5f, 0.5f), null); // the long one over Bluetooth
    }

    [Fact]
    public void ADualSensesFingersAreRead()
    {
        // x of 1920 and y of 1070 points
        Check(FakeHid.DualSense, FakeReport.DualSenseUsb((480, 535), (1440, 0)), (0.25f, 0.5f), (0.75f, 0));
        Check(FakeHid.DualSenseEdge, FakeReport.DualSenseUsb(null, (960, 535)), null, (0.5f, 0.5f));
        Check(FakeHid.DualSense, FakeReport.DualSenseBluetooth((480, 535), (1440, 0)), (0.25f, 0.5f), (0.75f, 0));
        Check(FakeHid.DualSenseEdge, FakeReport.DualSenseBluetooth(null, (960, 535)), null, (0.5f, 0.5f));
    }

    /// <summary>The touch pad has a few lines more than SDL counts (the Linux driver: 942 and 1080): they are the edge.</summary>
    [Fact]
    public void AFingerPastTheEdgeIsOnIt()
    {
        Check(FakeHid.DualShock4, FakeReport.DualShock4Usb((1919, 941)), (1919 / 1920f, 1), null);
        Check(FakeHid.DualSense, FakeReport.DualSenseUsb((1919, 1079)), (1919 / 1920f, 1), null);
        Check(FakeHid.DualSense, FakeReport.DualSenseUsb((4095, 4095)), (1, 1), null); // all 12 bits of each
    }

    /// <summary>A DualShock 4 sends up to three touch reports with the cable and four over Bluetooth, the oldest first.</summary>
    [Theory]
    [InlineData(false, 3)]
    [InlineData(true, 4)]
    public void TheNewestOfSeveralTouchesCounts(bool isBluetooth, int most)
    {
        int count = isBluetooth ? FakeReport.DualShock4BluetoothCount : FakeReport.DualShock4UsbCount;
        for (int newest = 1; newest <= most; newest++)
        {
            byte[] report = isBluetooth ? FakeReport.DualShock4Bluetooth(null) : FakeReport.DualShock4Usb(null);
            report[count] = (byte)newest;
            for (int touch = 0; touch < most; touch++)
            {
                // each at another place, the ones after the newest too
                int fingers = count + 2 + (touch * FakeReport.DualShock4TouchSize);
                FakeReport.Finger((192 * (touch + 1), 460)).CopyTo(report, fingers);
                FakeReport.Finger(null).CopyTo(report, fingers + 4);
            }

            Check(FakeHid.DualShock4, report, (newest / 10f, 0.5f), null);
        }

        byte[] wrong = isBluetooth ? FakeReport.DualShock4Bluetooth((1, 1)) : FakeReport.DualShock4Usb((1, 1));
        wrong[count] = (byte)(most + 1);
        CheckUnchanged(FakeHid.DualShock4, wrong, TouchpadReportKind.Other);
    }

    [Fact]
    public void AReportWithoutANewTouchKeepsTheFingers()
    {
        byte[] usb = FakeReport.DualShock4Usb(null), bluetooth = FakeReport.DualShock4Bluetooth(null);
        usb[FakeReport.DualShock4UsbCount] = 0;
        bluetooth[FakeReport.DualShock4BluetoothCount] = 0;
        CheckUnchanged(FakeHid.DualShock4, usb, TouchpadReportKind.Fingers);
        CheckUnchanged(FakeHid.DualShock4, bluetooth, TouchpadReportKind.Fingers);
    }

    /// <summary>The short Bluetooth report has the number of the USB one: 10 bytes, or that in Windows' buffer.</summary>
    [Fact]
    public void TheShortBluetoothReportHasNoTouchpad()
    {
        CheckUnchanged(FakeHid.DualShock4, Numbered(0x01, 10), TouchpadReportKind.WithoutTouchpad);
        CheckUnchanged(FakeHid.DualShock4, Numbered(0x01, 547), TouchpadReportKind.WithoutTouchpad);
        CheckUnchanged(FakeHid.DualSense, Numbered(0x01, 10), TouchpadReportKind.WithoutTouchpad);
        CheckUnchanged(FakeHid.DualSense, Numbered(0x01, 78), TouchpadReportKind.WithoutTouchpad);
        CheckUnchanged(FakeHid.DualSense, Numbered(0x01, 128), TouchpadReportKind.WithoutTouchpad);
    }

    [Fact]
    public void OtherReportsAreNotTheTouchpads()
    {
        CheckUnchanged(FakeHid.DualShock4, [], TouchpadReportKind.Other);
        CheckUnchanged(FakeHid.DualShock4, Numbered(0x02, 64), TouchpadReportKind.Other);
        CheckUnchanged(FakeHid.DualShock4, Numbered(0x31, 78), TouchpadReportKind.Other); // the other model's
        CheckUnchanged(FakeHid.DualSense, Numbered(0x11, 78), TouchpadReportKind.Other);
        CheckUnchanged(FakeHid.DualShock4, Numbered(0x11, 77), TouchpadReportKind.Other); // cut
        CheckUnchanged(FakeHid.DualSense, Numbered(0x31, 77), TouchpadReportKind.Other);
        byte[] withoutState = FakeReport.DualShock4Bluetooth((1, 1));
        withoutState[1] = 0x40;
        CheckUnchanged(FakeHid.DualShock4, withoutState, TouchpadReportKind.Other);
    }

    /// <summary>The wireless adapter goes on reporting after its controller was turned off: bit 2 of byte 31.</summary>
    [Fact]
    public void AnAdapterWithoutAControllerHasNoFinger()
    {
        var read = new PadSnapshot();
        read.FingerDown[0] = true;
        byte[] report = FakeReport.DualShock4Usb((960, 460));
        report[31] = 0x04;
        Assert.Equal(TouchpadReportKind.Other, TouchpadReport.Read(report, FakeHid.DualShock4Adapter, read));
        Assert.False(InputMapper.HasFinger(read));
        Assert.Equal(TouchpadReportKind.Fingers, TouchpadReport.Read(report, FakeHid.DualShock4, read)); // only the adapter's
        Assert.True(InputMapper.HasFinger(read));
    }

    [Fact]
    public void OnlyTheseControllersAreRead()
    {
        Assert.Equal("DualShock 4", TouchpadReport.Model(FakeHid.Sony, FakeHid.DualShock4));
        Assert.Equal("DualShock 4", TouchpadReport.Model(FakeHid.Sony, FakeHid.DualShock4Slim));
        Assert.Equal("DualShock 4 (wireless adapter)", TouchpadReport.Model(FakeHid.Sony, FakeHid.DualShock4Adapter));
        Assert.Equal("DualSense", TouchpadReport.Model(FakeHid.Sony, FakeHid.DualSense));
        Assert.Equal("DualSense Edge", TouchpadReport.Model(FakeHid.Sony, FakeHid.DualSenseEdge));
        Assert.Null(TouchpadReport.Model(FakeHid.Sony, 0x0268)); // DualShock 3
        Assert.Null(TouchpadReport.Model(0x045E, FakeHid.DualSense));
        Assert.Null(TouchpadReport.Model(0, 0));
    }

    [Theory]
    [InlineData(@"\\?\hid#vid_054c&pid_09cc&mi_03#8&0&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}", 0x054C, 0x09CC)]
    [InlineData(@"\\?\HID#VID_054C&PID_0CE6&MI_03#8&0&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}", 0x054C, 0x0CE6)]
    [InlineData(@"\\?\hid#{00001124-0000-1000-8000-00805f9b34fb}_vid&0002054c_pid&09cc#9&0&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}", 0x054C, 0x09CC)]
    [InlineData(@"\\?\hid#converteddevice&col01#5&0&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}", 0, 0)]
    [InlineData("vid_", 0, 0)]
    public void AWindowsPathHasTheModel(string path, int vendor, int product)
    {
        Assert.Equal(vendor, HidSystem.NumberAfter(path, "vid"));
        Assert.Equal(product, HidSystem.NumberAfter(path, "pid"));
    }

    [Theory]
    [InlineData("DRIVER=playstation\nHID_ID=0003:0000054C:000009CC\nHID_NAME=Wireless Controller\n", 0x054C, 0x09CC)]
    [InlineData("HID_ID=0005:0000054C:00000CE6", 0x054C, 0x0CE6)]
    [InlineData("HID_ID=0005:0000054C", 0, 0)]
    [InlineData("HID_NAME=x\n", 0, 0)]
    [InlineData("", 0, 0)]
    public void ALinuxDeviceHasTheModel(string uevent, int vendor, int product)
    {
        (ushort readVendor, ushort readProduct) = HidSystem.FromUevent(uevent);
        Assert.Equal(vendor, readVendor);
        Assert.Equal(product, readProduct);
    }

    /// <summary>This computer's own list, which opens nothing, and a device that does not exist.</summary>
    [Fact]
    public void ThisSystemListsItsDevices()
    {
        IHidSystem? system = HidSystem.Create();
        Assert.Equal(OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(), system != null);
        if (system == null)
        {
            return;
        }

        var devices = new List<HidEntry>();
        system.List(devices);
        Assert.DoesNotContain("", devices.Select(static device => device.Path));

        string path = OperatingSystem.IsMacOS() ? "1" : "/dev/" + FakeHid.Secret;
        using IHidReader? reader = system.Open(path, out string error);
        Assert.Null(reader);
        Assert.NotEqual("", error);
        Assert.DoesNotContain(FakeHid.Secret, error, StringComparison.Ordinal);
    }

    [Fact]
    public void AControllersFingersComeAndGo()
    {
        Start(LookOnce, FakeHid.Entry(FakeHid.DualShock4));
        FakeHidReader controller = _hid.NextReader();
        Assert.Equal("DualShock 4: no report of it yet, 0 reports, 0 fingers now", _touchpads!.Status);
        Assert.False(ReadNow().HasTouchpad);

        controller.Send(FakeReport.DualShock4Usb((480, 230), (1440, 690)));
        Assert.Equal("DualShock 4: its touch pad is the Vita's screen", _hid.NextLine());
        Assert.Equal("DualShock 4: its touch pad is the Vita's screen, 1 reports, 2 fingers now", _touchpads.Status);
        CheckFingers(ReadNow(), (0.25f, 0.25f), (0.75f, 0.75f));
        Assert.True(_read.HasTouchpad);

        controller.Send([]); // a time without reports: the fingers are still there
        CheckFingers(ReadNow(), (0.25f, 0.25f), (0.75f, 0.75f));

        controller.Send(FakeReport.DualShock4Usb(null));
        CheckFingers(ReadNow(), null, null);
        Assert.True(_read.HasTouchpad);
        Assert.Single(_hid.Log);
    }

    /// <summary>The short reports until some program asks for the full ones, and a controller that goes back to them.</summary>
    [Fact]
    public void ShortReportsAreSaidAndLeaveNoFinger()
    {
        const string Short = "DualSense: no touch pad, its short Bluetooth reports have none (with the USB cable they have)";
        const string Full = "DualSense: its touch pad is the Vita's screen";
        Start(LookOnce, FakeHid.Entry(FakeHid.DualSense));
        FakeHidReader controller = _hid.NextReader();
        controller.Send(Numbered(0x01, 78));
        controller.Send(Numbered(0x01, 78));
        Assert.StartsWith(Short, _touchpads!.Status, StringComparison.Ordinal);
        Assert.False(ReadNow().HasTouchpad);

        controller.Send(FakeReport.DualSenseBluetooth((960, 535)));
        CheckFingers(ReadNow(), (0.5f, 0.5f), null);

        controller.Send(Numbered(0x01, 78));
        CheckFingers(ReadNow(), null, null);
        Assert.False(_read.HasTouchpad);
        Assert.Equal([Short, Full, Short], _hid.Log.ToList());
    }

    /// <summary>Without a controller the log says so once; one that is plugged in later is found.</summary>
    [Fact]
    public void AControllerPluggedInLaterIsFound()
    {
        const string None = "none (no DualShock 4 or DualSense on this computer";
        Start(LookAllTheTime, new HidEntry("a keyboard", 0x1234, 0x5678));
        Assert.StartsWith(None, _hid.NextLine(), StringComparison.Ordinal);
        Assert.StartsWith(None, _touchpads!.Status, StringComparison.Ordinal);
        _hid.WaitForLooks(4);
        Assert.Single(_hid.Log);

        _hid.Plug(FakeHid.Entry(FakeHid.DualSense));
        _hid.NextReader().Send(FakeReport.DualSenseUsb((960, 535)));
        Assert.Equal("DualSense: its touch pad is the Vita's screen", _hid.NextLine());
        CheckFingers(ReadNow(), (0.5f, 0.5f), null);
    }

    [Fact]
    public void AControllerThatGoesLeavesNoFingerAndIsFoundAgain()
    {
        Start(LookAllTheTime, FakeHid.Entry(FakeHid.DualShock4));
        FakeHidReader first = _hid.NextReader();
        first.Send(FakeReport.DualShock4Usb((960, 460)));
        Assert.Equal("DualShock 4: its touch pad is the Vita's screen", _hid.NextLine());
        _hid.WaitForLooks(4); // it is followed once, however often it is seen

        first.Unplug();
        Assert.Equal("DualShock 4: gone", _hid.NextLine());
        CheckFingers(ReadNow(), null, null);
        Assert.False(_read.HasTouchpad);
        first.WaitUntilClosed();

        FakeHidReader second = _hid.NextReader();
        second.Send(FakeReport.DualShock4Usb(null, (960, 460)));
        Assert.Equal("DualShock 4: its touch pad is the Vita's screen", _hid.NextLine());
        CheckFingers(ReadNow(), null, (0.5f, 0.5f));
        Assert.Equal(3, _hid.Log.Count);
    }

    /// <summary>The first controller with a finger has the panels.</summary>
    [Fact]
    public void OfTwoControllersTheOneThatIsTouchedCounts()
    {
        Start(LookOnce, FakeHid.Entry(FakeHid.DualShock4, 1), FakeHid.Entry(FakeHid.DualSense, 2));
        FakeHidReader[] opened = [_hid.NextReader(), _hid.NextReader()]; // each on its own thread, so in any order
        FakeHidReader dualShock = opened.Single(static reader => reader.Path == FakeHid.Entry(FakeHid.DualShock4, 1).Path);
        FakeHidReader dualSense = opened.Single(static reader => reader.Path == FakeHid.Entry(FakeHid.DualSense, 2).Path);
        dualShock.Send(FakeReport.DualShock4Usb(null));
        dualSense.Send(FakeReport.DualSenseUsb((960, 535)));
        CheckFingers(ReadNow(), (0.5f, 0.5f), null);

        dualShock.Send(FakeReport.DualShock4Usb((480, 230)));
        CheckFingers(ReadNow(), (0.25f, 0.25f), null);

        dualShock.Unplug();
        dualShock.WaitUntilClosed();
        CheckFingers(ReadNow(), (0.5f, 0.5f), null);
        Assert.True(_read.HasTouchpad);
    }

    /// <summary>A controller another program keeps: each look tries it again, the log has it once, and it works when it is free.</summary>
    [Fact]
    public void ARefusedControllerIsSaidOnceAndTriedAgain()
    {
        _hid.Refusal = "another program keeps it for itself (error 32)";
        Start(LookAllTheTime, FakeHid.Entry(FakeHid.DualSense));
        Assert.Equal("DualSense: no touch pad, another program keeps it for itself (error 32)", _hid.NextLine());
        _hid.WaitForOpens(4);
        Assert.Single(_hid.Log);
        Assert.False(ReadNow().HasTouchpad);

        _hid.Refusal = null;
        _hid.NextReader().Send(FakeReport.DualSenseUsb((960, 535)));
        Assert.Equal("DualSense: its touch pad is the Vita's screen", _hid.NextLine());
        CheckFingers(ReadNow(), (0.5f, 0.5f), null);
    }

    [Fact]
    public void TheStatusSaysThatAControllerWasRefused()
    {
        _hid.Refusal = "Windows does not open it (error 5)";
        Start(LookOnce, FakeHid.Entry(FakeHid.DualSense));
        Assert.Equal("DualSense: no touch pad, Windows does not open it (error 5)", _hid.NextLine());
        Assert.Equal("DualSense: no touch pad, Windows does not open it (error 5)", _touchpads!.Status);
    }

    [Fact]
    public void AListThatCannotBeReadIsSaid()
    {
        _hid.IsBroken = true;
        Start(LookAllTheTime);
        Assert.Equal("none (the system's list of devices cannot be read: IOException)", _hid.NextLine());
        Assert.Equal("none (the system's list of devices cannot be read: IOException)", _touchpads!.Status);
        Assert.False(ReadNow().HasTouchpad);
    }

    [Fact]
    public void TheControllersAreClosedAtTheEnd()
    {
        Start(LookOnce, FakeHid.Entry(FakeHid.DualShock4));
        FakeHidReader controller = _hid.NextReader();
        controller.Send(FakeReport.DualShock4Usb((960, 460)));
        _touchpads!.Dispose();
        controller.EndWait();
        controller.WaitUntilClosed();
        Assert.False(InputMapper.HasFinger(ReadNow()));
        Assert.Single(_hid.Log); // it did not go
    }

    /// <summary>The frontend's thread reads the fingers in every frame.</summary>
    [Fact]
    public void ReadingTheFingersAllocatesNothing()
    {
        Start(LookOnce, FakeHid.Entry(FakeHid.DualShock4));
        _hid.NextReader().Send(FakeReport.DualShock4Usb((960, 460)));
        _touchpads!.Read(_read);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int frame = 0; frame < 100; frame++)
        {
            _touchpads.Read(_read);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    private static byte[] Numbered(byte number, int size)
    {
        byte[] report = new byte[size];
        report[0] = number;
        return report;
    }

    /// <summary>Reads a report over fingers that are elsewhere.</summary>
    private static void Check(ushort product, byte[] report, (float X, float Y)? first, (float X, float Y)? second)
    {
        PadSnapshot read = Elsewhere();
        Assert.Equal(TouchpadReportKind.Fingers, TouchpadReport.Read(report, product, read));
        CheckFingers(read, first, second);
    }

    private static void CheckUnchanged(ushort product, byte[] report, TouchpadReportKind kind)
    {
        PadSnapshot read = Elsewhere();
        Assert.Equal(kind, TouchpadReport.Read(report, product, read));
        CheckFingers(read, (0.125f, 0.375f), null);
    }

    private static PadSnapshot Elsewhere()
    {
        var read = new PadSnapshot();
        (read.FingerDown[0], read.FingerX[0], read.FingerY[0]) = (true, 0.125f, 0.375f);
        return read;
    }

    private static void CheckFingers(PadSnapshot read, (float X, float Y)? first, (float X, float Y)? second)
    {
        CheckFinger(read, 0, first);
        CheckFinger(read, 1, second);
    }

    private static void CheckFinger(PadSnapshot read, int finger, (float X, float Y)? place)
    {
        Assert.Equal(place != null, read.FingerDown[finger]);
        if (place is { } at)
        {
            Assert.Equal(at.X, read.FingerX[finger], 5);
            Assert.Equal(at.Y, read.FingerY[finger], 5);
        }
    }

    private void Start(int lookEveryMs, params HidEntry[] devices)
    {
        _hid.Plug(devices);
        _touchpads = new HidTouchpads(_hid, _hid.Write, lookEveryMs);
    }

    private PadSnapshot ReadNow()
    {
        Assert.DoesNotContain(FakeHid.Secret, _touchpads!.Status, StringComparison.Ordinal);
        _touchpads.Read(_read);
        return _read;
    }
}
