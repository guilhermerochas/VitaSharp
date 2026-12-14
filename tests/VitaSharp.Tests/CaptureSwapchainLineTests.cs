using VitaSharp.Core.Capture;

namespace VitaSharp.Tests;

/// <summary>An F8 capture's report.txt says how many swapchains were made and why the last one, and the steps of the
/// phone's clock: both were at most in context.txt.</summary>
public sealed class CaptureSwapchainLineTests : IDisposable
{
    private const string Caps = "PERF clock caps: policy0 2000 of 2000 MHz, policy6 1500 of 2200 MHz; 1 changes: 22:05:07 policy6 2200 -> 1500 MHz";

    private readonly string _dir = Directory.CreateTempSubdirectory("vitasharp-swapchainline-").FullName;

    public void Dispose()
    {
        Directory.Delete(_dir, recursive: true);
    }

    private string Report(string start, string stop)
    {
        File.WriteAllText(Path.Combine(_dir, "session.txt"), "title-id: TEST00000\ntitle: Test\nstart-ns: 0\n");
        File.WriteAllText(Path.Combine(_dir, "context.txt"), $"[start of the recording]\nwhere: x\n{start}\n\n[stop of the recording]\nwhere: x\n{stop}\n");
        return CaptureAnalyzer.Analyze(_dir, quiet: true).Replace("\r\n", "\n");
    }

    /// <summary>Fails without the fix. The stop's line: it has what happened during the recording.</summary>
    [Fact]
    public void TheReportSaysHowManySwapchainsWereMadeAndWhy()
    {
        string report = Report("gpu: swapchain 1 made, the last one: the renderer's first", "gpu: swapchain 4 made, the last one: OUT_OF_DATE");
        Assert.Contains("  swapchain: 4 made, the last one: OUT_OF_DATE\n", report);
        Assert.DoesNotContain("  swapchain: 1 made", report);
    }

    /// <summary>Fails without the fix.</summary>
    [Fact]
    public void TheReportHasTheClockSteps()
    {
        Assert.Contains("  " + Caps + "\n", Report("", Caps));
    }

    /// <summary>Neighbour: a capture without the lines (a desktop, an older build) says nothing of them.</summary>
    [Fact]
    public void WithoutTheLinesTheReportSaysNothing()
    {
        string report = Report("", "");
        Assert.DoesNotContain("  swapchain: ", report);
        Assert.DoesNotContain("PERF clock caps", report);
    }
}
