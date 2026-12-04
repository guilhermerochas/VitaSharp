using System.Reflection;
using VitaSharp.Core.Gpu;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// The pixel-interlock path of programmable blending (VulkanRenderer.Interlock.cs): a draw that reads the surface colour
/// in a one-sample RGBA8 scene, on a device with VK_EXT_fragment_shader_interlock pixel interlock and no
/// rasterization-order access, renders whole in a depth-only render pass and reads/writes the surface as a storage image
/// in the shader's critical section; without interlock the draw keeps the input-attachment fetch pass (one piece per
/// primitive with a barrier in between, VulkanRenderer.SingleFetch.cs). The workload's draw is the same triangle twice
/// (two fully overlapping primitives of one draw).
/// </summary>
[Collection("guest")]
public sealed class RendererInterlockTests(GuestMemoryFixture fx)
{
    private static long Stat(VulkanRenderer r, string field) =>
        Convert.ToInt64(typeof(VulkanRenderer).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(r)!);

    private static bool DeviceInterlock(VulkanRenderer r)
    {
        object core = typeof(VulkanRenderer).GetField("_core", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(r)!;
        return (bool)core.GetType().GetField("PixelInterlock")!.GetValue(core)!;
    }

    /// <summary>Masks rasterization-order access, which the renderer prefers to interlock: a device with both (Mesa's
    /// lavapipe) then takes the interlock path, as a device with interlock alone does (NVIDIA and Intel desktop).</summary>
    private const string NoRasterizationOrder = "-" + nameof(GpuFeature.RasterizationOrderColor);

    /// <summary>Runs the overlapping programmable-blending draw and returns (interlock draws, fetch-pass draws, device
    /// interlock, the startup colour-read line).</summary>
    private (long Interlock, long FetchPass, bool Device, string Line) RunOverlappingFetchDraw(string? gpuQuirks = null)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        var renderer = new VulkanRenderer(new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false, CompileOnProgramLoad = false, GpuQuirks = gpuQuirks });
        using var h = new HleHarness(fx, "interlock");
        try
        {
            h.Emu.Gpu.Backend = renderer;
            var w = new RendererTextureTests.Workload(h);
            w.RunFetch();
            h.Emu.Gpu.WaitIdle();
            w.Terminate();
            object core = typeof(VulkanRenderer).GetField("_core", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(renderer)!;
            var caps = (GpuCapabilities)core.GetType().GetField("Caps")!.GetValue(core)!;
            return (Stat(renderer, "_statInterlockDraws"), Stat(renderer, "_statSingleFetchDraws"), DeviceInterlock(renderer), caps.ColourReadPathLine());
        }
        finally
        {
            h.Emu.Gpu.WaitIdle();
            h.Emu.Gpu.Backend = null;
            renderer.Dispose();
        }
    }

    /// <summary>On a device with pixel interlock the overlapping draw renders through it, whole (no fetch-pass pieces),
    /// and the startup/F8 line names the path.</summary>
    [SoftwareVulkanInterlockFact]
    public void OverlappingPrimitivesOfOneDrawRenderThroughPixelInterlock()
    {
        (long interlock, long fetchPass, bool device, string line) = RunOverlappingFetchDraw(NoRasterizationOrder);

        Assert.True(device);
        Assert.True(interlock > 0, $"{interlock} interlock draws, {fetchPass} fetch-pass draws");
        Assert.Equal(0, fetchPass);
        Assert.StartsWith("GPU colour read in the draw: interlock", line);
    }

    /// <summary>Whatever the device: interlock draws happen exactly when the device enabled interlock, and otherwise the
    /// draw keeps the fetch pass (SwiftShader: no interlock).</summary>
    [SoftwareVulkanFact]
    public void TheDrawTakesTheInterlockPathOnlyWhenTheDeviceHasIt()
    {
        (long interlock, long fetchPass, bool device, string line) = RunOverlappingFetchDraw();

        if (device)
        {
            Assert.True(interlock > 0 && fetchPass == 0, $"{interlock} interlock draws, {fetchPass} fetch-pass draws");
            Assert.StartsWith("GPU colour read in the draw: interlock", line);
        }
        else
        {
            Assert.Equal(0, interlock);
            Assert.True(fetchPass > 0, "the fetch pass took no draw");
            Assert.DoesNotContain("GPU colour read in the draw: interlock", line);
        }
    }
}
