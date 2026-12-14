using Silk.NET.Vulkan;
using VitaSharp.Core.Capture;
using VitaSharp.Core.Gpu;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// The line of an F8 capture's context.txt that says how the frames reach the display: the images, the window, and who
/// turns the picture on a turned display. How report.txt shows it is in <see cref="SessionCaptureTests"/>.
/// </summary>
[Collection("guest")]
public sealed class CapturePresentationLineTests(GuestMemoryFixture fixture)
{
    private sealed class Display(string? line) : IGpuBackend
    {
        public long PresentCount => 0;

        public string? PresentationLine => line;

        public byte[]? ExportDumpState() => null;

        public void Execute(GpuCommand command)
        {
        }

        public void Dispose()
        {
        }
    }

    private string[] PresentationLines(IGpuBackend? backend)
    {
        using var harness = new HleHarness(fixture, "capturepresentation");
        harness.Emu.Gpu.Backend = backend;
        try
        {
            return CaptureContext.Describe(harness.Emu, "start").Split('\n').Select(l => l.TrimEnd('\r'))
                .Where(l => l.StartsWith("gpu: presentation", StringComparison.Ordinal)).ToArray();
        }
        finally
        {
            harness.Emu.Gpu.Backend = null;
        }
    }

    [Fact]
    public void TheContextSaysHowTheFramesReachTheDisplay()
    {
        const string Line = "1080x2400 images, window 2400x1080, preTransform X, surface X: turned 90 degrees by the renderer";
        Assert.Equal("gpu: presentation " + Line, Assert.Single(PresentationLines(new Display(Line))));
    }

    /// <summary>Without a window (headless, or the surface detached) and without a renderer there is no such line.</summary>
    [Fact]
    public void WithoutAWindowTheContextHasNoPresentationLine()
    {
        Assert.Empty(PresentationLines(new Display(null)));
        Assert.Empty(PresentationLines(null));
    }

    [Fact]
    public void TheLineSaysWhoTurnsThePicture()
    {
        const SurfaceTransformFlagsKHR Identity = SurfaceTransformFlagsKHR.IdentityBitKhr;
        const SurfaceTransformFlagsKHR Rotate90 = SurfaceTransformFlagsKHR.Rotate90BitKhr;
        var window = new Extent2D(2400, 1080);
        var panel = new Extent2D(1080, 2400);

        Assert.Equal($"1080x2400 images, window 2400x1080, preTransform {Rotate90}, surface {Rotate90}: turned 90 degrees by the renderer",
            VulkanRenderer.DescribePresentation(new PresentOrientation(window, panel, Rotate90, PresentRotation.Clockwise90, false), Rotate90));
        Assert.Equal($"2400x1080 images, window 2400x1080, preTransform {Identity}, surface {Rotate90}: the compositor rotates",
            VulkanRenderer.DescribePresentation(new PresentOrientation(window, window, Identity, PresentRotation.None, true), Rotate90));
        Assert.Equal($"2400x1080 images, window 2400x1080, preTransform {Identity}, surface {Identity}",
            VulkanRenderer.DescribePresentation(new PresentOrientation(window, window, Identity, PresentRotation.None, false), Identity));
    }
}
