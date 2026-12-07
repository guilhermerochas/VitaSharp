using System.Globalization;
using System.Text;

namespace VitaSharp.Core.Gpu;

/// <summary>Kind of a Vulkan physical device (VkPhysicalDeviceType).</summary>
public enum GpuDeviceKind
{
    Other,
    Integrated,
    Discrete,
    Virtual,
    Cpu,
}

/// <summary>One Vulkan physical device as the loader enumerates it: its name, kind and Vulkan version.</summary>
public readonly record struct GpuDeviceSummary(string Name, GpuDeviceKind Kind, uint ApiVersion)
{
    /// <summary>VK_MAKE_API_VERSION(0, 1, 1, 0): the renderer's minimum.</summary>
    public const uint Vulkan11 = (1u << 22) | (1u << 12);

    /// <summary>VK_MAKE_API_VERSION(0, 1, 3, 0): preferred within a device kind.</summary>
    public const uint Vulkan13 = (1u << 22) | (3u << 12);

    /// <summary>The renderer can run on it (Vulkan 1.1 or newer).</summary>
    public bool Usable => ApiVersion >= Vulkan11;

    /// <summary>"1.3" from the packed API version.</summary>
    public string ApiText => string.Create(CultureInfo.InvariantCulture, $"{ApiVersion >> 22}.{(ApiVersion >> 12) & 0x3FF}");
}

/// <summary>Where the device in use came from.</summary>
public enum GpuDeviceSource
{
    /// <summary>The automatic order (discrete, integrated, the rest; Vulkan 1.3 first within a kind).</summary>
    Automatic,
    /// <summary>The launcher's "GPU" option (--gpu=), global or the game's own.</summary>
    Option,
    /// <summary>VITASHARP_GPU_DEVICE.</summary>
    EnvironmentVariable,
}

/// <summary>The device picked by <see cref="GpuDeviceChoice.Select"/>: its index in the enumeration (-1 = no usable
/// device), how it was chosen, and the requests that matched nothing (they fell back to the next source).</summary>
public sealed record GpuDeviceSelection(int Index, GpuDeviceSource Source, IReadOnlyList<string> NotFound);

/// <summary>
/// Which Vulkan device the renderer uses. In order: VITASHARP_GPU_DEVICE when set and it matches a usable device, then
/// the launcher's "GPU" option (--gpu=), then the automatic order (the renderer's original choice: discrete GPU, then
/// integrated, then the rest, Vulkan 1.3 preferred within a kind, the first enumerated on a tie). A request is a
/// device index (enumeration order) or a name: the exact name first (case ignored), else the best device whose name
/// contains it. A request that matches no usable device (the GPU was removed, a driver update renamed it) is logged and
/// the next source decides. Pure: the Vulkan enumeration is VkCore's (Renderer.Vulkan).
/// </summary>
public static class GpuDeviceChoice
{
    /// <summary>The run option of the launcher's "GPU" choice: --gpu=&lt;name or index&gt;.</summary>
    public const string Option = "--gpu";

    /// <summary>The automatic order's score of a device; higher wins.</summary>
    public static int AutomaticScore(GpuDeviceSummary device)
    {
        int kindScore = device.Kind switch
        {
            GpuDeviceKind.Discrete => 1000,
            GpuDeviceKind.Integrated => 1000,
            _ => 1000,
        };
        return kindScore + (device.ApiVersion >= GpuDeviceSummary.Vulkan13 ? 100 : 0);
    }

    /// <summary>The automatic choice: the usable device with the highest <see cref="AutomaticScore"/>, the first one on
    /// a tie; -1 when no device is usable.</summary>
    public static int AutomaticIndex(IReadOnlyList<GpuDeviceSummary> devices)
    {
        int best = -1;
        int bestScore = int.MinValue;
        for (int i = 0; i < devices.Count; i++)
        {
            if (!devices[i].Usable)
            {
                continue;
            }

            int score = AutomaticScore(devices[i]);
            if (score > bestScore)
            {
                bestScore = score;
                best = i;
            }
        }

        return best;
    }

    /// <summary>The usable device <paramref name="request"/> names (index, exact name, else the best device whose name
    /// contains it); -1 when none.</summary>
    public static int Match(IReadOnlyList<GpuDeviceSummary> devices, string request)
    {
        string wanted = request.Trim();
        if (wanted.Length == 0)
        {
            return -1;
        }

        if (int.TryParse(wanted, NumberStyles.None, CultureInfo.InvariantCulture, out int index))
        {
            return index < devices.Count && devices[index].Usable ? index : -1;
        }

        for (int i = 0; i < devices.Count; i++)
        {
            if (devices[i].Usable && string.Equals(devices[i].Name, wanted, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        int best = -1;
        int bestScore = int.MinValue;
        for (int i = 0; i < devices.Count; i++)
        {
            if (!devices[i].Usable || !devices[i].Name.Contains(wanted, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            int score = AutomaticScore(devices[i]);
            if (score > bestScore)
            {
                bestScore = score;
                best = i;
            }
        }

        return best;
    }

    /// <summary>The device to use: <paramref name="environmentRequest"/> (VITASHARP_GPU_DEVICE) wins, then
    /// <paramref name="optionRequest"/> (--gpu=), then the automatic order; empty or null requests are not set.</summary>
    public static GpuDeviceSelection Select(IReadOnlyList<GpuDeviceSummary> devices, string? environmentRequest, string? optionRequest)
    {
        var notFound = new List<string>();
        if (!string.IsNullOrWhiteSpace(environmentRequest))
        {
            int index = Match(devices, environmentRequest);
            if (index >= 0)
            {
                return new GpuDeviceSelection(index, GpuDeviceSource.EnvironmentVariable, notFound);
            }

            notFound.Add($"{Util.EnvVars.GpuDevice}={environmentRequest.Trim()}");
        }

        if (!string.IsNullOrWhiteSpace(optionRequest))
        {
            int index = Match(devices, optionRequest);
            if (index >= 0)
            {
                return new GpuDeviceSelection(index, GpuDeviceSource.Option, notFound);
            }

            notFound.Add($"{Option}={optionRequest.Trim()}");
        }

        return new GpuDeviceSelection(AutomaticIndex(devices), GpuDeviceSource.Automatic, notFound);
    }

    /// <summary>"discrete", "integrated", "virtual", "cpu" or "other" (log and F8 text, not translated).</summary>
    public static string KindName(GpuDeviceKind kind) => kind switch
    {
        GpuDeviceKind.Discrete => "discrete",
        GpuDeviceKind.Integrated => "integrated",
        GpuDeviceKind.Virtual => "virtual",
        GpuDeviceKind.Cpu => "cpu",
        _ => "other",
    };

    /// <summary>"automatic", "option (--gpu=)" or "VITASHARP_GPU_DEVICE".</summary>
    public static string SourceName(GpuDeviceSource source) => source switch
    {
        GpuDeviceSource.Option => $"option ({Option}=)",
        GpuDeviceSource.EnvironmentVariable => Util.EnvVars.GpuDevice,
        _ => "automatic",
    };

    /// <summary>The log/F8 line of the choice: "GPU choice: &lt;source&gt;: #i Name[; not found: ...]".</summary>
    public static string DescribeChoice(IReadOnlyList<GpuDeviceSummary> devices, GpuDeviceSelection selection)
    {
        var text = new StringBuilder("GPU choice: ");
        text.Append(SourceName(selection.Source)).Append(": ");
        if (selection.Index >= 0 && selection.Index < devices.Count)
        {
            text.Append(CultureInfo.InvariantCulture, $"#{selection.Index} {devices[selection.Index].Name}");
        }
        else
        {
            text.Append("no usable device");
        }

        if (selection.NotFound.Count > 0)
        {
            text.Append("; not found, fell back: ").Append(string.Join(", ", selection.NotFound));
        }

        return text.ToString();
    }

    /// <summary>The log/F8 line of every enumerated device: "GPU devices: #0 Name (discrete, Vulkan 1.3), ...".</summary>
    public static string DescribeDevices(IReadOnlyList<GpuDeviceSummary> devices, int inUse)
    {
        var text = new StringBuilder("GPU devices: ");
        if (devices.Count == 0)
        {
            text.Append("none");
        }

        for (int i = 0; i < devices.Count; i++)
        {
            GpuDeviceSummary device = devices[i];
            if (i > 0)
            {
                text.Append(", ");
            }

            text.Append(CultureInfo.InvariantCulture, $"#{i} {device.Name} ({KindName(device.Kind)}, Vulkan {device.ApiText}");
            if (!device.Usable)
            {
                text.Append(", below Vulkan 1.1: not usable");
            }

            if (i == inUse)
            {
                text.Append(", in use");
            }

            text.Append(')');
        }

        return text.ToString();
    }
}
