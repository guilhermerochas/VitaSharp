using VitaSharp.Core.Input;

namespace VitaSharp.HostDevices;

/// <summary>What an input report of a controller said about its touch pad.</summary>
internal enum TouchpadReportKind
{
    /// <summary>Not a report of the controller's state.</summary>
    Other,

    /// <summary>The short report a controller sends over Bluetooth until a program asks for the full one: it has no touch pad.</summary>
    WithoutTouchpad,

    /// <summary>The fingers were read.</summary>
    Fingers,
}

/// <summary>
/// The touch pad in the HID input reports of DualShock 4 and DualSense (layouts: Linux, drivers/hid/hid-playstation.c). A report
/// starts with its number. The sizes of the touch pad are the ones SDL uses (SDL_hidapi_ps4.c and _ps5.c), so the desktop app and
/// this give the same place; the Linux driver has 942 and 1080 lines for the same touch pads.
/// </summary>
internal static class TouchpadReport
{
    public const ushort Sony = 0x054C;

    private const ushort DualShock4 = 0x05C4, DualShock4Slim = 0x09CC, DualShock4Adapter = 0x0BA0;
    private const ushort DualSense = 0x0CE6, DualSenseEdge = 0x0DF2;

    private const byte UsbReport = 0x01, DualShock4BluetoothReport = 0x11, DualSenseBluetoothReport = 0x31;

    /// <summary>The USB report's size. Over Bluetooth report 1 is the short one: 10 bytes, which Windows gives in a longer buffer.</summary>
    private const int UsbReportSize = 64;

    /// <summary>The second DualShock 4 may send the USB report over Bluetooth too, in this size (SDL_hidapi_ps4.c).</summary>
    private const int DualShock4LongReportSize = 128;

    /// <summary>The full Bluetooth reports' size; Windows gives them in a longer buffer.</summary>
    private const int BluetoothReportSize = 78;

    private const int DualShock4Touches = 33, DualShock4TouchSize = 9, DualShock4MostUsbTouches = 3, DualShock4MostBluetoothTouches = 4;
    private const int DualShock4Status = 31, DualShock4AdapterIsEmpty = 0x04, DualShock4HasState = 0x80;
    private const int DualSenseFingers = 33;
    private const int FingerSize = 4;
    private const float Width = 1920, DualShock4Height = 920, DualSenseHeight = 1070;

    /// <summary>The model's name; null for a device that is none of them.</summary>
    public static string? Model(ushort vendor, ushort product)
    {
        return vendor != Sony ? null : product switch
        {
            DualShock4 or DualShock4Slim => "DualShock 4",
            DualShock4Adapter => "DualShock 4 (wireless adapter)",
            DualSense => "DualSense",
            DualSenseEdge => "DualSense Edge",
            _ => null,
        };
    }

    /// <summary>Takes the fingers of a report.</summary>
    public static TouchpadReportKind Read(ReadOnlySpan<byte> report, ushort product, PadSnapshot into)
    {
        bool isDualSense = product is DualSense or DualSenseEdge;
        if (report.Length == 0)
        {
            return TouchpadReportKind.Other;
        }

        if (report[0] == UsbReport)
        {
            if (report.Length != UsbReportSize && (isDualSense || report.Length != DualShock4LongReportSize))
            {
                return TouchpadReportKind.WithoutTouchpad;
            }

            if (product == DualShock4Adapter && (report[DualShock4Status] & DualShock4AdapterIsEmpty) != 0)
            {
                Array.Clear(into.FingerDown); // the adapter reports also with no controller
                return TouchpadReportKind.Other;
            }

            return isDualSense
                ? Fingers(report[DualSenseFingers..], DualSenseHeight, into)
                : DualShock4Report(report[DualShock4Touches..], DualShock4MostUsbTouches, into);
        }

        // over Bluetooth the same state comes after one more byte (DualSense) or two (DualShock 4)
        if (report.Length < BluetoothReportSize)
        {
            return TouchpadReportKind.Other;
        }

        if (isDualSense && report[0] == DualSenseBluetoothReport)
        {
            return Fingers(report[(DualSenseFingers + 1)..], DualSenseHeight, into);
        }

        if (!isDualSense && report[0] == DualShock4BluetoothReport && (report[1] & DualShock4HasState) != 0)
        {
            return DualShock4Report(report[(DualShock4Touches + 2)..], DualShock4MostBluetoothTouches, into);
        }

        return TouchpadReportKind.Other;
    }

    /// <summary>The number of touch reports, then each: a time and two fingers. The last is the newest.</summary>
    private static TouchpadReportKind DualShock4Report(ReadOnlySpan<byte> touches, int most, PadSnapshot into)
    {
        int count = touches[0];
        if (count > most)
        {
            return TouchpadReportKind.Other; // not a report of this layout: the driver refuses it too
        }

        if (count == 0)
        {
            return TouchpadReportKind.Fingers; // nothing new on the touch pad
        }

        int newest = 1 + ((count - 1) * DualShock4TouchSize) + 1;
        return Fingers(touches[newest..], DualShock4Height, into);
    }

    /// <summary>Each finger: its number, with the high bit set while it is up, then x and y of 12 bits.</summary>
    private static TouchpadReportKind Fingers(ReadOnlySpan<byte> fingers, float height, PadSnapshot into)
    {
        if (fingers.Length < PadSnapshot.MaxFingers * FingerSize)
        {
            return TouchpadReportKind.Other;
        }

        for (int index = 0; index < PadSnapshot.MaxFingers; index++)
        {
            ReadOnlySpan<byte> finger = fingers.Slice(index * FingerSize, FingerSize);
            into.FingerDown[index] = (finger[0] & 0x80) == 0;
            into.FingerX[index] = Math.Min((finger[1] | ((finger[2] & 0x0F) << 8)) / Width, 1);
            into.FingerY[index] = Math.Min(((finger[2] >> 4) | (finger[3] << 4)) / height, 1);
        }

        return TouchpadReportKind.Fingers;
    }
}
