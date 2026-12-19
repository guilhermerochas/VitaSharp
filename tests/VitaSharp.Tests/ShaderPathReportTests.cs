using System.Globalization;
using System.Text.RegularExpressions;
using VitaSharp.Core.Util;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// The log's session line and the F8 capture's renderer description tell our translation (USSE to SPIR-V) and the driver
/// (pipeline creation) apart, with the shaders translated on the GPU thread and on the workers alike.
/// </summary>
[Collection("guest")]
public sealed partial class ShaderPathReportTests(GuestMemoryFixture fx)
{
    [GeneratedRegex(@"shader path: direct \(2 direct, 0 by GLSL\), direct emit ([\d.]+) ms \([\d.]+/shader, in translate\); translate ([\d.]+) ms \(([\d.]+)/shader\), shaderc 0\.00 ms \(0\.00/shader\), (\d+) shaders, driver pipelines ([\d.]+) ms \(all threads\); frames stalled >= 16\.7 ms by a new shader: \d+")]
    private static partial Regex ShaderPathText();

    [SoftwareVulkanFact]
    public void TheSessionLineAndTheCaptureSplitTheGpuThreadsShaders() => CheckSplit(async: false);

    [SoftwareVulkanFact]
    public void TheSessionLineAndTheCaptureSplitTheWorkersShaders() => CheckSplit(async: true);

    /// <summary>On a computer the translator writes the shaders without a setting; 0 gives them to shaderc, and the phone
    /// waits for its own measure.</summary>
    [Theory]
    [InlineData(null, false, true)]
    [InlineData("", false, true)]
    [InlineData("0", false, false)]
    [InlineData("off", false, false)]
    [InlineData("1", false, true)]
    [InlineData(null, true, false)]
    [InlineData("1", true, true)]
    [InlineData("0", true, false)]
    public void TheDirectPathIsTheDefaultAndZeroTurnsItOff(string? setting, bool phone, bool direct) =>
        Assert.Equal(direct, VulkanRenderer.WritesSpirv(setting, phone));

    /// <summary>A shader the translator writes is loading work: the detector of a game that waits for input and the
    /// phone's start screen count them.</summary>
    [SoftwareVulkanFact]
    public void EveryShaderBuiltCountsAsLoadingWork()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        long built = ShaderCompiler.Built;
        string description = DrawWithTwoShaders(async: false);
        Assert.True(ShaderCompiler.Built - built >= 2, $"{ShaderCompiler.Built - built} shaders built: {description}");
        Assert.Contains("shader path: direct (2 direct, 0 by GLSL", description);
    }

    private void CheckSplit(bool async)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        string description = "";
        List<string> lines = LogCapture.Lines(LogLevel.Info, () => description = DrawWithTwoShaders(async));

        AssertSplit(description);
        AssertSplit(Assert.Single(lines, line => line.Contains("[shadercache] session PCSA00083", StringComparison.Ordinal)));
    }

    /// <summary>One draw (a vertex and a fragment program, nothing cached); returns the F8 renderer description.</summary>
    private string DrawWithTwoShaders(bool async)
    {
        using var h = new HleHarness(fx, "shaderpath");
        string cache = Path.Combine(h.Root, "shadercache-" + Guid.NewGuid().ToString("N"));
        var renderer = new VulkanRenderer(new VulkanRendererOptions
        {
            VSync = false,
            AsyncShaders = async,
            AsyncPipelines = async,
            CompileOnProgramLoad = false,
            ShaderCacheDir = cache,
        });
        try
        {
            h.Emu.Gpu.Backend = renderer;
            renderer.BeginTitle("PCSA00083");
            var workload = new RendererTextureTests.Workload(h);
            workload.RunWith(workload.Fp, workload.Textures[0]);
            h.Emu.Gpu.WaitIdle();
            Assert.True(renderer.WaitForBackgroundCompiles(CancellationToken.None));
            string description = renderer.DescribeForDiagnostics();
            workload.Terminate();
            return description;
        }
        finally
        {
            h.Emu.Gpu.WaitIdle();
            h.Emu.Gpu.Backend = null;
            renderer.Dispose();
        }
    }

    private static void AssertSplit(string text)
    {
        Match match = ShaderPathText().Match(text);
        Assert.True(match.Success, "no shader path split in: " + text);
        Assert.Equal("2", match.Groups[4].Value);
        foreach (int group in new[] { 2, 3, 5 })
        {
            Assert.True(double.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture) > 0, match.Value);
        }
    }
}
