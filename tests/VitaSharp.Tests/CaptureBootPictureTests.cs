using VitaSharp.Core.Capture;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// The window shows the launched app's boot picture (its sce_sys/pic0.png, VulkanRenderer.BootSplash.cs) in place of
/// the guest's frames while they are all black, up to a minute. Front Wars showed the Unity logo of its runtime's
/// pic0 over black frames, and the F8 report said only "black for N frames": nothing told the picture on the screen
/// was not the game's. context.txt now has a "window:" line while the picture covers frames of the guest, and the
/// report a finding "boot-picture"; with the picture up and no frame of the guest yet (the process still starting),
/// there is neither.
/// </summary>
public sealed class CaptureBootPictureTests
{
    private static readonly DateTime s_now = new(2026, 12, 6, 4, 14, 0, DateTimeKind.Local);

    [Fact]
    public void ThePictureOverTheGuestsFramesIsALineOfTheContext()
    {
        string? line = CaptureContext.BootPictureLine("PCSI00010 'Runtime'", 7.5, 20, s_now);

        Assert.NotNull(line);
        Assert.StartsWith("window: boot picture of PCSI00010 'Runtime' (its sce_sys/pic0.png) shown over the frames since +12.5 s (04:13:52), 7.5 s so far", line, StringComparison.Ordinal);
    }

    [Fact]
    public void NoLineWhileNoFrameOfTheGuestCameUnderThePicture()
    {
        Assert.Null(CaptureContext.BootPictureLine("PCSI00010 'Runtime'", null, 20, s_now));
    }

    [Fact]
    public void TheContextAsksTheFrontEndsPicture()
    {
        CaptureContext.BootPictureSource? before = CaptureContext.BootPicture;
        try
        {
            CaptureContext.BootPicture = null;
            Assert.Null(CaptureContext.CurrentBootPictureLine());
            CaptureContext.BootPicture = new("PCSI00010 'Runtime'", () => null);
            Assert.Null(CaptureContext.CurrentBootPictureLine());
            CaptureContext.BootPicture = new("PCSI00010 'Runtime'", () => 3.0);
            Assert.StartsWith("window: boot picture of PCSI00010 'Runtime'", CaptureContext.CurrentBootPictureLine(), StringComparison.Ordinal);
        }
        finally
        {
            CaptureContext.BootPicture = before;
        }
    }

    [Fact]
    public void TheReportFindsThePictureOverTheFrames()
    {
        string line = CaptureContext.BootPictureLine("PCSI00010 'Runtime'", 7.5, 20, s_now)!;
        var findings = new List<CaptureAnalyzer.Finding>();

        CaptureAnalyzer.FindBootPicture(["where: game", line], ["where: game"], 334, 41, findings);

        CaptureAnalyzer.Finding finding = Assert.Single(findings);
        Assert.Equal("boot-picture", finding.Kind);
        Assert.Equal(0, finding.Index);
        Assert.Equal(334, finding.Count);
        Assert.Equal(41, finding.Present);
        Assert.StartsWith("boot picture of PCSI00010 'Runtime' (its sce_sys/pic0.png) shown over the frames since +12.5 s", finding.Detail, StringComparison.Ordinal);
        Assert.False(finding.Info);
    }

    [Fact]
    public void ThePictureGoneAtTheStopIsSaidFromTheStart()
    {
        string line = CaptureContext.BootPictureLine("PCSI00010 'Runtime'", 2, 5, s_now)!;
        var findings = new List<CaptureAnalyzer.Finding>();

        CaptureAnalyzer.FindBootPicture(["where: game"], [line], 10, 1, findings);

        Assert.EndsWith("(at the start of the recording; it was gone at the stop)", Assert.Single(findings).Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void NoFindingWithoutThePicture()
    {
        var findings = new List<CaptureAnalyzer.Finding>();

        CaptureAnalyzer.FindBootPicture(["where: game", "screen: WAITING FOR INPUT"], ["where: game"], 334, 41, findings);

        Assert.Empty(findings);
    }
}
