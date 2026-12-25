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
    private const string PhoneGpu = "mali";

    [GeneratedRegex(@"shader path: direct \(2 direct, 0 not translated\), direct emit ([\d.]+) ms \([\d.]+/shader, in translate\); translate ([\d.]+) ms \(([\d.]+)/shader\), (\d+) shaders, driver pipelines ([\d.]+) ms \(all threads\); translator per shader p50 [\d.]+ ms, p90 [\d.]+ ms, worst ([\d.]+) ms; (\d+) translated on the GPU thread, (\d+) by the shader workers; frames stalled >= 16\.7 ms by a new shader: \d+")]
    private static partial Regex ShaderPathText();

    [SoftwareVulkanFact]
    public void TheSessionLineAndTheCaptureSplitTheGpuThreadsShaders() => CheckSplit(async: false);

    [SoftwareVulkanFact]
    public void TheSessionLineAndTheCaptureSplitTheWorkersShaders() => CheckSplit(async: true);

    /// <summary>The switch that sent the shaders through GLSL is accepted and changes nothing, on a computer and with a phone's
    /// GPU: the values that asked for GLSL are named in the log once for each renderer, the others are not.</summary>
    [SoftwareVulkanTheory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("0", null)]
    [InlineData("1", null)]
    [InlineData("off", null)]
    [InlineData(null, PhoneGpu)]
    [InlineData("", PhoneGpu)]
    [InlineData("0", PhoneGpu)]
    [InlineData("1", PhoneGpu)]
    [InlineData("off", PhoneGpu)]
    public void ZeroNoLongerTurnsTheDirectPathOff(string? setting, string? gpuProfile)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        string? before = Environment.GetEnvironmentVariable(EnvVars.ShaderSpirvDirect);
        Environment.SetEnvironmentVariable(EnvVars.ShaderSpirvDirect, setting);
        try
        {
            string description = "";
            // the renderer warns about a switch that changes nothing (VulkanRenderer.cs, RetiredShaderSwitches)
            List<string> lines = LogCapture.Lines(LogLevel.Warn, () => description = DrawWithTwoShaders(async: false, gpuProfile));
            AssertSplit(description);
            string[] notes = [.. lines.Where(line => line.Contains(EnvVars.ShaderSpirvDirect, StringComparison.Ordinal))];
            if (setting is "0" or "off")
            {
                Assert.Contains($"{EnvVars.ShaderSpirvDirect}={setting} has no effect", Assert.Single(notes), StringComparison.Ordinal);
            }
            else
            {
                Assert.Empty(notes);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(EnvVars.ShaderSpirvDirect, before);
        }
    }

    /// <summary>A shader the translator writes is loading work: the detector of a game that waits for input and the
    /// phone's start screen count them.</summary>
    [SoftwareVulkanFact]
    public void EveryShaderBuiltCountsAsLoadingWork()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        long built = TranslatedShaders.Count;
        string description = DrawWithTwoShaders(async: false);
        Assert.True(TranslatedShaders.Count - built >= 2, $"{TranslatedShaders.Count - built} shaders built: {description}");
        Assert.Contains("shader path: direct (2 direct, 0 not translated", description);
    }

    private void CheckSplit(bool async)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        string description = "";
        List<string> lines = LogCapture.Lines(LogLevel.Info, () => description = DrawWithTwoShaders(async));

        AssertSplit(description);
        AssertSplit(Assert.Single(lines, line => line.Contains("[shadercache] session PCSA00083", StringComparison.Ordinal)));
        // the F8 report classes every pipeline the GPU thread built itself (GpuThreadPipelineLogTests); without the
        // workers no draw is predicted, so the draw's pipeline is "not reached"
        string gpuThread = Assert.Single(description.Split('\n'), line => line.StartsWith("Pipelines built on the GPU thread, by the workers' prediction: ", StringComparison.Ordinal));
        if (!async)
        {
            Assert.Contains("not reached by a worker", gpuThread);
        }
    }

    /// <summary>One draw (a vertex and a fragment program, nothing cached); returns the F8 renderer description.</summary>
    private string DrawWithTwoShaders(bool async, string? gpuProfile = null)
    {
        using var h = new HleHarness(fx, "shaderpath");
        string cache = Path.Combine(h.Root, "shadercache-" + Guid.NewGuid().ToString("N"));
        var renderer = new VulkanRenderer(new VulkanRendererOptions
        {
            VSync = false,
            AsyncShaders = async,
            AsyncPipelines = async,
            CompileOnProgramLoad = false,
            GpuProfile = gpuProfile,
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
        // the two shaders are counted once, on the GPU thread or by a worker
        Assert.Equal(2, int.Parse(match.Groups[7].Value, CultureInfo.InvariantCulture) + int.Parse(match.Groups[8].Value, CultureInfo.InvariantCulture));
        foreach (int group in new[] { 2, 3, 5, 6 })
        {
            Assert.True(double.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture) > 0, match.Value);
        }
    }
}
