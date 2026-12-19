namespace VitaSharp.Tests;

/// <summary>Which tests a computer without shaderc skips: the renderer writes its shaders as SPIR-V itself, so only the
/// tests of its GLSL path may ask for the library.</summary>
public sealed class SoftwareVulkanAttributeTests
{
    private const string Missing = "no shaderc in this test";

    /// <summary>No attribute of a test that draws gives the missing library as its reason. An attribute skipped for
    /// another reason (no software Vulkan driver, no test game) says nothing here.</summary>
    [Fact]
    public void TheSoftwareVulkanTestsNeedNoShaderc()
    {
        using IDisposable without = ShadercAvailability.Without(Missing);
        FactAttribute[] attributes =
        [
            new SoftwareVulkanFactAttribute(),
            new SoftwareVulkanTheoryAttribute(),
            new SoftwareVulkanHeadlessFactAttribute(),
            new SoftwareVulkanInterlockFactAttribute(),
            new HiddenWindowVulkanFactAttribute(),
            new MachineVulkanFactAttribute(),
            new TestGameFactAttribute(),
            new RendererPresentRotationSwapchainTests.HeadlessTheoryAttribute(),
        ];

        Assert.Empty(attributes.Where(attribute => attribute.Skip == Missing).Select(attribute => attribute.GetType().Name));
    }
}
