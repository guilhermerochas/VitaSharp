using VitaSharp.Core.Util;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// The software Vulkan driver is chosen for the whole process (<see cref="SoftwareVulkan"/>), while tests of other
/// classes run at the same time: a renderer test (<see cref="SoftwareVulkan.Use"/>) that starts while a test without
/// Vulkan (<see cref="SoftwareVulkan.Without"/>, the libretro core tests) holds "no Vulkan" waits until it is given
/// back, and then finds the software driver. Before, the renderer test took the forced "no Vulkan" library and failed
/// on a loaded machine (RendererTextureTests next to LibretroCoreTests in the full suite).
/// </summary>
public sealed class SoftwareVulkanChoiceTests
{
    private const string NoVulkan = "no-vulkan-in-this-test";

    [SoftwareVulkanFact]
    public void ARendererTestWaitsForATestWithoutVulkanAndThenFindsTheSoftwareDriver()
    {
        IDisposable without = SoftwareVulkan.Without();
        string? seen = null;
        IVulkanDriverProvider? provider = null;
        using var taken = new ManualResetEventSlim();
        using var giveBack = new ManualResetEventSlim();
        var renderer = new Thread(() =>
        {
            using IDisposable driver = SoftwareVulkan.Use();
            seen = Environment.GetEnvironmentVariable(EnvVars.VulkanLib);
            provider = VulkanLoader.DriverProvider;
            taken.Set();
            giveBack.Wait();
        })
        { IsBackground = true, Name = "renderer test" };
        try
        {
            renderer.Start();
            // the renderer test waits for the choice: no time decides it
            HleHarness.Until(() => SoftwareVulkan.ChoiceWaiters > 0 || taken.IsSet, "the renderer test to ask for the driver");
            Assert.False(taken.IsSet, "the renderer test took the driver while a test without Vulkan held it");
            Assert.Equal(NoVulkan, Environment.GetEnvironmentVariable(EnvVars.VulkanLib));
        }
        finally
        {
            without.Dispose();
        }

        try
        {
            HleHarness.Until(() => taken.IsSet || !renderer.IsAlive, "the renderer test to take the driver");
            Assert.True(taken.IsSet);
            Assert.NotEqual(NoVulkan, seen);
            Assert.True(provider != null || Environment.GetEnvironmentVariable("VK_DRIVER_FILES") != null,
                "the renderer test found neither the software driver nor its manifest");
        }
        finally
        {
            giveBack.Set();
            renderer.Join();
        }
    }
}
