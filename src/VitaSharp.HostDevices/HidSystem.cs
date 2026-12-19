using System.Globalization;

namespace VitaSharp.HostDevices;

/// <summary>A HID device of the computer.</summary>
/// <param name="Path">The system's name for it. It can have the controller's Bluetooth address: never in a log.</param>
/// <param name="Vendor">The maker's USB number.</param>
/// <param name="Product">The model's USB number.</param>
internal readonly record struct HidEntry(string Path, ushort Vendor, ushort Product);

/// <summary>An open device, used by the one thread that opened it.</summary>
internal interface IHidReader : IDisposable
{
    /// <summary>Waits for an input report: its length, 0 when none came in time, -1 when the device is gone.</summary>
    int Read(Span<byte> report, int timeoutMs);
}

/// <summary>The operating system's HID devices.</summary>
internal interface IHidSystem
{
    /// <summary>Adds the devices that are there now, without opening any.</summary>
    void List(List<HidEntry> devices);

    /// <summary>Opens a device for reading only, shared with every program that has it; null, and why, when that fails.</summary>
    IHidReader? Open(string path, out string error);
}

internal static class HidSystem
{
    /// <summary>This system's; null where it has none.</summary>
    public static IHidSystem? Create()
    {
        return OperatingSystem.IsWindows() ? new HidWindows()
            : OperatingSystem.IsLinux() ? new HidLinux()
            : OperatingSystem.IsMacOS() ? new HidMac()
            : null;
    }

    /// <summary>The number after <paramref name="name"/> in a device's path on Windows: "vid_054c" over USB, "vid&amp;0002054c" over
    /// Bluetooth (the first digits are who gave the number). 0: none.</summary>
    internal static ushort NumberAfter(string path, string name)
    {
        int start = path.IndexOf(name, StringComparison.OrdinalIgnoreCase);
        if (start < 0)
        {
            return 0;
        }

        start += name.Length + 1;
        int end = start;
        while (end < path.Length && char.IsAsciiHexDigit(path[end]))
        {
            end++;
        }

        return end - start >= 4 ? ushort.Parse(path.AsSpan(end - 4, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture) : (ushort)0;
    }

    /// <summary>The device of a Linux "uevent" file: the line HID_ID=bus:vendor:product, in hexadecimal.</summary>
    internal static (ushort Vendor, ushort Product) FromUevent(string text)
    {
        const string Key = "HID_ID=";
        foreach (string line in text.Split('\n'))
        {
            string[] parts = line.StartsWith(Key, StringComparison.Ordinal) ? line[Key.Length..].Trim().Split(':') : [];
            if (parts.Length == 3
                && uint.TryParse(parts[1], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint vendor)
                && uint.TryParse(parts[2], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint product))
            {
                return ((ushort)vendor, (ushort)product);
            }
        }

        return default;
    }
}
