using VitaSharp.Core.Gpu;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// The launcher's "GPU" choice on a real Vulkan device (the software one): the device list without opening a device
/// (the launcher's dropdowns), --gpu= picking a device by name, a device no longer there falling back to the automatic
/// order, and the choice, how it was made and every device in the renderer's diagnostics (the F8 report's
/// "renderer:" lines, info.txt, GPU dumps). VITASHARP_GPU_DEVICE is read once per process, so its precedence is
/// covered by <see cref="GpuDeviceChoiceTests"/>.
/// </summary>
[Collection("guest")]
public sealed class GpuDeviceRendererTests
{
    [SoftwareVulkanFact]
    public void The_devices_are_listed_and_the_option_picks_one_by_name()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        IReadOnlyList<GpuDeviceSummary> listed = VkCore.ListDevices();
        Assert.NotEmpty(listed);

        using var automatic = new VkCore(null, false);
        Assert.Equal(listed, automatic.AvailableDevices);
        Assert.Equal(GpuDeviceSource.Automatic, automatic.DeviceSelection.Source);
        Assert.Equal(GpuDeviceChoice.AutomaticIndex(listed), automatic.DeviceSelection.Index);

        string name = automatic.DeviceName;
        using var byName = new VkCore(null, false, gpuDevice: name);
        Assert.Equal(GpuDeviceSource.Option, byName.DeviceSelection.Source);
        Assert.Equal(name, byName.DeviceName);
    }

    [SoftwareVulkanFact]
    public void A_device_no_longer_there_falls_back_to_automatic_and_the_f8_report_says_so()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        using var renderer = new VulkanRenderer(new VulkanRendererOptions
        {
            VSync = false,
            AsyncShaders = false,
            AsyncPipelines = false,
            GpuDevice = "A GPU that was removed",
        });
        string report = renderer.DescribeForDiagnostics();
        Assert.Contains($"GPU choice: automatic: #", report, StringComparison.Ordinal);
        Assert.Contains("not found, fell back: --gpu=A GPU that was removed", report, StringComparison.Ordinal);
        Assert.Contains("GPU devices: #0 ", report, StringComparison.Ordinal);
        Assert.Contains(", in use)", report, StringComparison.Ordinal);
    }
}
