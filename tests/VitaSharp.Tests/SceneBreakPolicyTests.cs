using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// Where single-sampled scene renderings are recorded (VulkanRenderer.SceneBreaks.cs): deferred into secondaries on
/// tile-based GPUs and on the render-pass path, begun directly on desktop GPUs with dynamic rendering. Recorded through
/// secondaries, a Metal Gear Solid HD Collection cockpit scene lost a strip of its later draws on a GTX 1650 (the red
/// and dark-blue wedges at the left edge, timing dependent); the replay of the dump recorded directly was right.
/// </summary>
public sealed class SceneBreakPolicyTests
{
    [Fact]
    public void DesktopGpusBeginSingleSampledRenderingsDirectly()
    {
        bool deferred = VulkanRenderer.DefersSingleSampledRenderings(tiledRenderings: false, renderPasses: false, strict: false, deferOnDesktop: false);

        Assert.False(deferred);
    }

    [Fact]
    public void TileBasedGpusAndTheRenderPassPathKeepDeferring()
    {
        Assert.True(VulkanRenderer.DefersSingleSampledRenderings(tiledRenderings: true, renderPasses: false, strict: false, deferOnDesktop: false));
        Assert.True(VulkanRenderer.DefersSingleSampledRenderings(tiledRenderings: false, renderPasses: true, strict: false, deferOnDesktop: false));
        // strict ends renderings for every upload but tile-based GPUs still record them into secondaries
        Assert.True(VulkanRenderer.DefersSingleSampledRenderings(tiledRenderings: true, renderPasses: false, strict: true, deferOnDesktop: false));
    }

    [Fact]
    public void DeferOnDesktopIsAnOptInThatStrictOverrides()
    {
        Assert.True(VulkanRenderer.DefersSingleSampledRenderings(tiledRenderings: false, renderPasses: false, strict: false, deferOnDesktop: true));
        Assert.False(VulkanRenderer.DefersSingleSampledRenderings(tiledRenderings: false, renderPasses: false, strict: true, deferOnDesktop: true));
    }

    /// <summary>The cause of each break that is not hoisted, in the order BeginOutside checks them. A read of the part
    /// of the scene's own surface that the open rendering drew (Killzone Mercenary's post-processing atlas: each draw
    /// samples the rectangle the previous one rendered) is a feedback loop no sampling trick removes; the PERF gpu line
    /// and the F8 capture tell it apart from the breaks that could be hoisted.</summary>
    [Fact]
    public void BreaksAreClassifiedByWhatTheyRead()
    {
        Assert.Equal(VulkanRenderer.BreakCause.NotDeferred, VulkanRenderer.ClassifyBreak(hoistable: false, readsOwn: true, ownRectDrawn: true, readsDepth: false));
        Assert.Equal(VulkanRenderer.BreakCause.OwnDrawn, VulkanRenderer.ClassifyBreak(hoistable: true, readsOwn: true, ownRectDrawn: true, readsDepth: false));
        Assert.Equal(VulkanRenderer.BreakCause.OwnSurface, VulkanRenderer.ClassifyBreak(hoistable: true, readsOwn: true, ownRectDrawn: false, readsDepth: false));
        Assert.Equal(VulkanRenderer.BreakCause.OwnDepth, VulkanRenderer.ClassifyBreak(hoistable: true, readsOwn: false, ownRectDrawn: false, readsDepth: true));
        Assert.Equal(VulkanRenderer.BreakCause.RewritesSampledView, VulkanRenderer.ClassifyBreak(hoistable: true, readsOwn: false, ownRectDrawn: false, readsDepth: false));
    }

    [Fact]
    public void PerfLineGivesTheBreakCausesPerCaller()
    {
        var causes = new Dictionary<string, long[]>();
        Assert.Equal("", VulkanRenderer.FormatBreakCauses(causes));
        for (int i = 0; i < 12; i++)
        {
            VulkanRenderer.CountBreakCause(causes, "RenderTargetRegion", VulkanRenderer.BreakCause.OwnDrawn);
        }

        VulkanRenderer.CountBreakCause(causes, "RenderTargetRegion", VulkanRenderer.BreakCause.RewritesSampledView);
        VulkanRenderer.CountBreakCause(causes, "MirrorDepthTarget", VulkanRenderer.BreakCause.OwnDepth);

        Assert.Equal("; break causes: RenderTargetRegion own-drawn 12 rewrites-sampled-view 1, MirrorDepthTarget own-depth 1", VulkanRenderer.FormatBreakCauses(causes));
    }
}
