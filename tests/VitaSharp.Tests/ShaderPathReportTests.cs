using System.Globalization;
using System.Text.RegularExpressions;
using VitaSharp.Core.Util;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// The log's session line and the F8 capture's renderer description tell our translation (USSE to GLSL), shaderc (GLSL
/// to SPIR-V) and the driver (pipeline creation) apart, with the shaders compiled on the GPU thread and on the workers
/// alike. Before, the workers charged translation and shaderc to one category and neither text had the split. Read as
/// text only, so the test also builds against the code without the split.
/// </summary>
[Collection("guest")]
public sealed partial class ShaderPathReportTests(GuestMemoryFixture fx)
{
    [GeneratedRegex(@"shader path: glsl; translate ([\d.]+) ms \(([\d.]+)/shader\), shaderc ([\d.]+) ms \(([\d.]+)/shader\), (\d+) shaders, driver pipelines ([\d.]+) ms \(all threads\); frames stalled >= 16\.7 ms by a new shader: \d+")]
    private static partial Regex ShaderPathText();

    [SoftwareVulkanFact]
    public void TheSessionLineAndTheCaptureSplitTheGpuThreadsShaders() => CheckSplit(async: false);

    [SoftwareVulkanFact]
    public void TheSessionLineAndTheCaptureSplitTheWorkersShaders() => CheckSplit(async: true);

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
        Assert.Equal("2", match.Groups[5].Value);
        foreach (int group in new[] { 1, 2, 3, 4, 6 })
        {
            Assert.True(double.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture) > 0, match.Value);
        }
    }
}
