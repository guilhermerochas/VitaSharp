using System.Reflection;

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

    /// <summary>The tests of the GLSL path, all of them: they compare it with the direct path, or check what it alone does.
    /// A test added here is a test that a computer without shaderc does not run.</summary>
    [Fact]
    public void OnlyTheTestsOfTheGlslPathNeedShadercToDraw()
    {
        Type[] glslPath = [typeof(GlslPathFactAttribute), typeof(GlslPathTheoryAttribute), typeof(GlslPathInlineDataAttribute)];
        string[] tests =
        [
            .. typeof(SoftwareVulkanAttributeTests).Assembly.GetTypes()
                .SelectMany(type => type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))
                .Where(method => method.CustomAttributes.Any(attribute => glslPath.Contains(attribute.AttributeType)))
                .Select(method => $"{method.DeclaringType!.Name}.{method.Name}")
                .Order(StringComparer.Ordinal),
        ];
        string[] expected =
        [
            "RendererClipZwTests.TheClipZwLineHasTheRangeOfEachMeasuredDraw",
            "RendererFeatureTests.MsaaModesResolutionScaleAndAsyncShaders",
            "RendererFeatureTests.TheCaptureHasTheModuleOfEveryProgramDrawn",
            "RendererFetchRoundTripTests.TheFetchedPixelWrittenBackKeepsItsBits",
            "RendererOverlappingFetchTests.OverlappingPrimitivesOfOneDrawReadWhatTheEarlierOnesWrote",
            "RendererTileWordTests.ALaterProgramOfTheSceneReadsTheWordAnEarlierOneLeft",
            "ShaderPathReportTests.EveryShaderBuiltCountsAsLoadingWork",
            "ShaderPathReportTests.TheSessionLineAndTheCaptureSplitTheGpuThreadsShaders",
            "ShaderPathReportTests.TheSessionLineAndTheCaptureSplitTheWorkersShaders",
        ];

        Assert.Equal(expected, tests);
    }

    /// <summary>Without the library those tests are skipped, and the reason says what needs it.</summary>
    [Fact]
    public void TheTestsOfTheGlslPathSayThatTheyNeedShaderc()
    {
        using IDisposable without = ShadercAvailability.Without(Missing);
        const string Expected = "this test draws through the renderer's GLSL path, which needs shaderc: " + Missing;
        Assert.Equal(SoftwareVulkan.SkipReason ?? Expected, new GlslPathFactAttribute().Skip);
        Assert.Equal(SoftwareVulkan.SkipReason ?? Expected, new GlslPathTheoryAttribute().Skip);
        Assert.Equal(Expected, new GlslPathInlineDataAttribute(false).Skip);
    }
}
