using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Util;
using VitaSharp.Renderer.Vulkan;
using Xunit.Abstractions;

namespace VitaSharp.Tests;

/// <summary>
/// F8 capture: the z/w range of the vertices of the draws it measures (VulkanRenderer.ClipZw.cs), on the software
/// Vulkan device. A measured draw runs the <see cref="Core.Gxm.Shader.ShaderHints.PositionRange"/> variant of its
/// vertex shader, which folds every clip-space z, w and z/w into its slot of the frame's position range buffer; the
/// "[clip-zw]" line names the draw with the ranges read back. In a capture the measured draws are those of vertex
/// programs that had a fully clipped draw (VulkanRenderer.ClipStats.cs); the software device has no pipeline
/// statistics, so the test measures every draw (<see cref="VulkanRendererOptions.ClipZwAllDraws"/>).
/// </summary>
[Collection("guest")]
public sealed class RendererClipZwTests(GuestMemoryFixture fx, ITestOutputHelper output)
{
    /// <summary>The far-plane case (z = 1.5, w = 1: z/w past 1) and the Zero Time Dilemma case (z = -0.5, w = 1: in
    /// front of the near plane) of RendererNearPlaneTests, at zOffset 0 and zScale 1 (clip z = vertex z): the line
    /// gives each draw the z, w and z/w its three vertices had.</summary>
    [SoftwareVulkanFact]
    public void TheClipZwLineHasTheRangeOfEachMeasuredDraw()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        (string? line, long measured) = Run("clipzw-on", clipStats: true, allDraws: true);
        output.WriteLine(line ?? "(no line)");

        Assert.Equal(2L, measured);
        Assert.NotNull(line);
        Assert.StartsWith("[clip-zw] presents #1-#2: 2 draws measured", line);
        Assert.Contains("z [1.5,1.5] w [1,1] z/w [1.5,1.5]", line);
        Assert.Contains("z [-0.5,-0.5] w [1,1] z/w [-0.5,-0.5]", line);
    }

    /// <summary>Without the capture's statistics nothing is measured (no variant, no line), and with them only the
    /// draws of vertex programs that had a fully clipped draw are: none in a run where every draw is new.</summary>
    [SoftwareVulkanFact]
    public void OnlyTheCaptureMeasuresAndOnlyTheDrawsItNamed()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        (string? offLine, long offMeasured) = Run("clipzw-off", clipStats: false, allDraws: true);
        Assert.Null(offLine);
        Assert.Equal(0L, offMeasured);

        (string? namedLine, long namedMeasured) = Run("clipzw-named", clipStats: true, allDraws: false);
        Assert.Null(namedLine);
        Assert.Equal(0L, namedMeasured);
    }

    /// <summary>The measuring run under the Khronos validation layer with synchronization validation (binding 9 in the
    /// set layout, the buffer written only in the sets of measuring frames, the variant's stores): no validation error.
    /// Opt-in like <see cref="RendererValidationTests"/> (Category Slow; skipped without the layer).</summary>
    [RendererValidationTests.ValidationFact]
    [Trait("Category", "Slow")]
    public void TheMeasuringRunHasNoValidationError()
    {
        using IDisposable driver = SoftwareVulkan.UseThroughLoader();
        string? savedMode = Environment.GetEnvironmentVariable(EnvVars.VkValidation);
        Environment.SetEnvironmentVariable(EnvVars.VkValidation, "sync");
        var sink = new ValidationSink();
        ILogSink? savedSink = Log.Sink;
        Log.Sink = sink;
        (string? line, long measured) result;
        try
        {
            result = Run("clipzw-valid", clipStats: true, allDraws: true, validation: true);
        }
        finally
        {
            Log.Sink = savedSink;
            Environment.SetEnvironmentVariable(EnvVars.VkValidation, savedMode);
        }

        string[] errors;
        lock (sink.Lines)
        {
            Assert.DoesNotContain(sink.Lines, l => l.Contains("WITHOUT validation"));
            errors = sink.Lines.Where(l => l.Contains("Validation Error", StringComparison.OrdinalIgnoreCase) || l.Contains("SYNC-HAZARD")).ToArray();
        }

        Assert.Equal(2L, result.measured);
        Assert.True(errors.Length == 0, $"{errors.Length} validation errors:\n" + string.Join("\n", errors.Take(30)));
    }

    private sealed class ValidationSink : ILogSink
    {
        public readonly List<string> Lines = [];

        public void Write(LogLevel level, string thread, string message)
        {
            if (message.StartsWith("[Vulkan]", StringComparison.Ordinal) || message.Contains("WITHOUT validation", StringComparison.Ordinal))
            {
                lock (Lines)
                {
                    Lines.Add(message);
                }
            }
        }
    }

    /// <summary>The F8 report lists the [clip-zw] lines under the clipping section; a log without them adds nothing.</summary>
    [Fact]
    public void TheCaptureReportListsTheRanges()
    {
        string dir = Path.Combine(Path.GetTempPath(), "vitasharp-clipzw-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string log = Path.Combine(dir, "log.txt");
            const string Line = "[clip-zw] presents #1-#60: 1 draws measured (vertex programs with a fully clipped draw): p3#7@0x81000000 vs 0123456789ABCDEF z [-0.5,-0.5] w [1,1] z/w [-0.5,-0.5]";
            File.WriteAllLines(log, ["[I] 00:00:01 " + Line]);
            List<string> lines = Core.Capture.CaptureAnalyzer.ClipZwLines(dir);
            Assert.Contains(lines, l => l.StartsWith("Vertex z/w range of the measured draws", StringComparison.Ordinal));
            Assert.Contains("  " + Line["[clip-zw] ".Length..], lines);

            File.WriteAllLines(log, ["[I] 00:00:01 nothing here"]);
            Assert.Empty(Core.Capture.CaptureAnalyzer.ClipZwLines(dir));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private (string? Line, long Measured) Run(string tag, bool clipStats, bool allDraws, bool validation = false)
    {
        VulkanRenderer renderer = new(new VulkanRendererOptions
        {
            VSync = false,
            AsyncShaders = false,
            AsyncPipelines = false,
            ClipStats = clipStats,
            ClipZwAllDraws = allDraws,
            Validation = validation,
        });
        using HleHarness harness = new(fx, tag);
        try
        {
            harness.Emu.Gpu.Backend = renderer;
            RendererTextureTests.Workload workload = new(harness);
            try
            {
                Gxm gxm = harness.Module<Gxm>();
                uint texture = workload.Textures[workload.TextureFormats.IndexOf(TexBase.U8U8U8U8)];
                RendererNearPlaneTests.Scene(harness, workload, gxm, (workload.Fp, RendererNearPlaneTests.Triangle(harness, 1.5f, [1, 1, 1]), texture));
                RendererNearPlaneTests.Scene(harness, workload, gxm, (workload.Fp, RendererNearPlaneTests.Triangle(harness, -0.5f, [1, 1, 1]), texture));
                harness.Emu.Gpu.WaitIdle();
            }
            finally
            {
                workload.Terminate();
            }

            harness.Emu.Gpu.WaitIdle();
            harness.Emu.Gpu.Backend = null;
            renderer.FlushClipZw();
            return (renderer.LastClipZwLine, renderer.ClipZwDrawsMeasured);
        }
        finally
        {
            harness.Emu.Gpu.WaitIdle();
            harness.Emu.Gpu.Backend = null;
            renderer.Dispose();
        }
    }
}
