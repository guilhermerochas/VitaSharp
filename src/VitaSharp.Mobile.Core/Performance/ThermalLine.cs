using System.Globalization;

namespace VitaSharp.Mobile.Core.Performance;

/// <summary>The "PERF thermal" line of the game process (docs/android/README.md, "CPU cores and ADPF").</summary>
public static class ThermalLine
{
    /// <param name="status">PowerManager's thermal status name</param>
    /// <param name="headroomBefore">the headroom read 15 s before, not a number when the system gave none</param>
    /// <param name="headroomSoon">the headroom forecast for 10 s from now, not a number when the system gave none</param>
    /// <param name="batteryTenths">the battery's temperature in tenths of a degree Celsius (EXTRA_TEMPERATURE); null when
    /// the phone did not tell</param>
    /// <param name="plugged">the power source (EXTRA_PLUGGED, 0 = none); null when the phone did not tell</param>
    public static string Format(string status, float headroomBefore, float headroomSoon, int? batteryTenths, int? plugged)
    {
        return $"PERF thermal: status {status}, headroom {Number(headroomBefore)} 15 s ago, {Number(headroomSoon)} in 10 s (1.0 = severe throttling), {Battery(batteryTenths, plugged)}";
    }

    private static string Battery(int? batteryTenths, int? plugged)
    {
        string temperature = batteryTenths is int tenths
            ? string.Create(CultureInfo.InvariantCulture, $"battery {tenths / 10.0:F1} C")
            : "battery unknown";

        // BatteryManager.BATTERY_PLUGGED_*
        string? source = plugged switch
        {
            null => batteryTenths == null ? null : "charge unknown",
            0 => "not charging",
            1 => "charging ac",
            2 => "charging usb",
            4 => "charging wireless",
            8 => "charging dock",
            _ => "charging other",
        };

        return source == null ? temperature : $"{temperature} {source}";
    }

    private static string Number(float value)
    {
        return float.IsNaN(value) ? "n/a" : value.ToString("F2", CultureInfo.InvariantCulture);
    }
}
