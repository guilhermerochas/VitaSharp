using System.Globalization;
using System.Runtime.InteropServices;

namespace VitaSharp.Core.Util;

/// <summary>
/// The clocks an NVIDIA GPU runs at now, from the driver's own library (NVML: Windows and Linux, part of the driver). The driver
/// lowers them when a game leaves the GPU idle between its scenes, and every GPU time in the log grows with it.
/// </summary>
public static unsafe class GpuClocks
{
    private const int GraphicsClock = 0;
    private const int MemoryClock = 2;

    private static readonly Lazy<Nvml?> s_nvml = new(Open);

    /// <summary>The functions used, and the driver's first GPU.</summary>
    private sealed class Nvml
    {
        public required nint Device;
        public required delegate* unmanaged<nint, int, uint*, int> ClockInfo;
        public required delegate* unmanaged<nint, int*, int> PerformanceState;
    }

    /// <summary>"GPU clock 390 MHz, memory 5000 MHz, P3"; null without an NVIDIA driver.</summary>
    public static string? Describe()
    {
        if (s_nvml.Value is not { } nvml)
        {
            return null;
        }

        uint graphics = 0, memory = 0;
        int state = 0;
        if (nvml.ClockInfo(nvml.Device, GraphicsClock, &graphics) != 0 || nvml.ClockInfo(nvml.Device, MemoryClock, &memory) != 0
            || nvml.PerformanceState(nvml.Device, &state) != 0)
        {
            return null;
        }

        return string.Create(CultureInfo.InvariantCulture, $"GPU clock {graphics} MHz, memory {memory} MHz, P{state}");
    }

    private static Nvml? Open()
    {
        string name = OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "nvml.dll") : "libnvidia-ml.so.1";
        if (!(OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) || !NativeLibrary.TryLoad(name, out nint library))
        {
            return null;
        }

        if (!NativeLibrary.TryGetExport(library, "nvmlInit_v2", out nint init)
            || !NativeLibrary.TryGetExport(library, "nvmlDeviceGetHandleByIndex_v2", out nint handleByIndex)
            || !NativeLibrary.TryGetExport(library, "nvmlDeviceGetClockInfo", out nint clockInfo)
            || !NativeLibrary.TryGetExport(library, "nvmlDeviceGetPerformanceState", out nint performanceState))
        {
            return null;
        }

        nint device = 0;
        if (((delegate* unmanaged<int>)init)() != 0 || ((delegate* unmanaged<uint, nint*, int>)handleByIndex)(0, &device) != 0)
        {
            return null;
        }

        return new Nvml
        {
            Device = device,
            ClockInfo = (delegate* unmanaged<nint, int, uint*, int>)clockInfo,
            PerformanceState = (delegate* unmanaged<nint, int*, int>)performanceState,
        };
    }
}
