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
/// programs that had a fully clipped draw (VulkanRenderer.ClipStats.cs). The software devices differ there: SwiftShader
/// (Windows) has no pipeline statistics, so no draw is ever named and the tests measure every draw
/// (<see cref="VulkanRendererOptions.ClipZwAllDraws"/>); Mesa's lavapipe (Linux CI) has them, so the draws of a vertex
/// program are measured once a fully clipped draw of that program was counted.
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
        (string? line, long measured, _, _) = Run("clipzw-on", clipStats: true, allDraws: true);
        output.WriteLine(line ?? "(no line)");

        Assert.Equal(2L, measured);
        Assert.NotNull(line);
        Assert.StartsWith("[clip-zw] presents #1-#2: 2 draws measured", line);
        Assert.Contains("z [1.5,1.5] w [1,1] z/w [1.5,1.5]", line);
        Assert.Contains("z [-0.5,-0.5] w [1,1] z/w [-0.5,-0.5]", line);
    }

    /// <summary>A triangle whose vertices differ (w 1, 2 and 4 at z 0.5, then w 1, 0.5 and 0.25 at z -0.5): each range
    /// is that of all three vertices, the same words a fold on every vertex gives (the variant's guard reads the word
    /// and runs the atomic only when the vertex changes it).</summary>
    [SoftwareVulkanFact]
    public void TheRangeOfAMeasuredDrawCoversEveryVertex()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        (string? line, long measured, _, _) = Run("clipzw-spread", clipStats: true, allDraws: true, scenes: [(0.5f, [1f, 2f, 4f]), (-0.5f, [1f, 0.5f, 0.25f])]);
        output.WriteLine(line ?? "(no line)");

        Assert.Equal(2L, measured);
        Assert.NotNull(line);
        Assert.Contains("z [0.5,0.5] w [1,4] z/w [0.125,0.5]", line);
        Assert.Contains("z [-0.5,-0.5] w [0.25,1] z/w [-2,-0.5]", line);
    }

    /// <summary>The capture's own GPU cost: the line gives the time the measuring draws added per frame (timestamps
    /// around each one), which the report's "Capture cost" adds up. SwiftShader has timestamps.</summary>
    [SoftwareVulkanFact]
    public void TheClipZwLineGivesTheGpuTimeOfTheMeasuringDraws()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        (string? line, long measured, _, _) = Run("clipzw-time", clipStats: true, allDraws: true);
        output.WriteLine(line ?? "(no line)");

        Assert.Equal(2L, measured);
        Assert.NotNull(line);
        Assert.Matches(@"^\[clip-zw\] presents #1-#2: 2 draws measured \(every draw\), measuring draws \d+\.\d\d ms of GPU per frame: p", line);
    }

    /// <summary>Without the capture's statistics nothing is measured (no variant, no line), and with them only the
    /// draws of vertex programs that had a fully clipped draw are. Both scenes draw with the same vertex program and
    /// each ends with sceGxmFinish, so the statistics of present #1 are read before present #2 is recorded. On a device
    /// without pipeline statistics (SwiftShader) no draw is known to be fully clipped: nothing is measured, and the
    /// "[clip]" line says why. On a device with them (lavapipe, the Linux CI) the draw of present #1 (z = 1.5, past the
    /// far plane) is counted fully clipped and names the program: only its draw of present #2 (z = -0.5) is measured,
    /// never the draw of present #1, which ran before the program was named.</summary>
    [SoftwareVulkanFact]
    public void OnlyTheCaptureMeasuresAndOnlyTheDrawsItNamed()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        (string? offLine, long offMeasured, _, _) = Run("clipzw-off", clipStats: false, allDraws: true);
        Assert.Null(offLine);
        Assert.Equal(0L, offMeasured);

        (string? namedLine, long namedMeasured, bool statistics, string? clipLine) = Run("clipzw-named", clipStats: true, allDraws: false);
        output.WriteLine($"pipeline statistics: {statistics}");
        output.WriteLine(clipLine ?? "(no clip line)");
        output.WriteLine(namedLine ?? "(no clip-zw line)");
        if (!statistics)
        {
            Assert.NotNull(clipLine);
            Assert.StartsWith("[clip] not measured: the GPU driver has no pipeline statistics queries", clipLine);
            Assert.Null(namedLine);
            Assert.Equal(0L, namedMeasured);
            return;
        }

        Assert.NotNull(clipLine);
        Assert.Matches(@"fully clipped \d+: p1#1@", clipLine);
        Assert.Equal(1L, namedMeasured);
        Assert.NotNull(namedLine);
        // the parts of the line this contract is about: the count, the selection and the one draw named with its z/w
        // range; what the line adds between them (the measuring draws' GPU time) and after each range (x/w, y/w,
        // viewport) has tests of its own
        Assert.StartsWith("[clip-zw] presents #1-#2: 1 draws measured (vertex programs with a fully clipped draw)", namedLine);
        Assert.Contains(": p2#", namedLine);
        Assert.Contains("z [-0.5,-0.5] w [1,1] z/w [-0.5,-0.5]", namedLine);
        Assert.DoesNotContain("p1#", namedLine);
        Assert.DoesNotContain("z [1.5,1.5]", namedLine);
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
        (string? line, long measured, bool, string?) result;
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
            Assert.DoesNotContain(lines, l => l.Contains("Capture cost", StringComparison.Ordinal)); // a build without the timestamps

            File.WriteAllLines(log, ["[I] 00:00:01 nothing here"]);
            Assert.Empty(Core.Capture.CaptureAnalyzer.ClipZwLines(dir));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    /// <summary>The report's "Capture cost" of the measuring draws: the windows' ms per frame weighted by their presents
    /// (60 at 2 ms and 30 at 5 ms: 3 ms per frame), right under the section's title.</summary>
    [Fact]
    public void TheCaptureReportGivesTheGpuCostOfTheMeasuringDraws()
    {
        string dir = Path.Combine(Path.GetTempPath(), "vitasharp-clipzw-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllLines(Path.Combine(dir, "log.txt"),
            [
                "[I] 00:00:01 [clip-zw] presents #1-#60: 233 draws measured (vertex programs with a fully clipped draw), measuring draws 2.00 ms of GPU per frame: p3#7@0x81000000 vs 0123456789ABCDEF z [-0.5,-0.5] w [1,1] z/w [-0.5,-0.5]",
                "[I] 00:00:02 [clip-zw] presents #61-#90: 100 draws measured (vertex programs with a fully clipped draw), measuring draws 5.00 ms of GPU per frame: p61#2@0x81000000 vs 0123456789ABCDEF z [1,1] w [1,1] z/w [1,1]",
            ]);
            List<string> lines = Core.Capture.CaptureAnalyzer.ClipZwLines(dir);
            foreach (string l in lines)
            {
                output.WriteLine(l);
            }

            Assert.StartsWith("Vertex z/w range of the measured draws", lines[1]);
            Assert.StartsWith("  Capture cost: clip z/w measuring draws 3.00 ms/frame on the GPU", lines[2]);
            Assert.Equal(5, lines.Count);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    /// <summary>The run's "[clip-zw]" line and measured draws, whether the device counts pipeline statistics, and its
    /// "[clip]" line (the window flushed at the end, or the notice of a device without statistics).</summary>
    private (string? Line, long Measured, bool Statistics, string? ClipLine) Run(string tag, bool clipStats, bool allDraws, bool validation = false,
        (float Z, float[] Ws)[]? scenes = null)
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
                foreach ((float z, float[] ws) in scenes ?? [(1.5f, [1, 1, 1]), (-0.5f, [1, 1, 1])])
                {
                    RendererNearPlaneTests.Scene(harness, workload, gxm, (workload.Fp, RendererNearPlaneTests.Triangle(harness, z, ws), texture));
                }
                harness.Emu.Gpu.WaitIdle();
            }
            finally
            {
                workload.Terminate();
            }

            harness.Emu.Gpu.WaitIdle();
            harness.Emu.Gpu.Backend = null;
            renderer.FlushClipZw();
            renderer.FlushClipStats();
            return (renderer.LastClipZwLine, renderer.ClipZwDrawsMeasured, renderer.ClipStatsSupported, renderer.LastClipLine);
        }
        finally
        {
            harness.Emu.Gpu.WaitIdle();
            harness.Emu.Gpu.Backend = null;
            renderer.Dispose();
        }
    }
}
