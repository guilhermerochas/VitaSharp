using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// The translucent side overlay (the "Ambiente AR virtual" panel of "Ativar cartas VR"): the renderer blends the panel
/// over the game at <see cref="VulkanRenderer.SideOverlayOpacity"/>, so each window pixel under the panel is the
/// expected mix of the game's and the panel's colour, and everything outside the panel is the game untouched. Rendered
/// on the software Vulkan driver into an image like the window's.
/// </summary>
[Collection("guest")]
public sealed class SideOverlayBlendTests(GuestMemoryFixture fx)
{
    private const uint Width = 100, Height = 60;
    private const int PanelWidth = 40, PanelHeight = 30, PanelX = 50, PanelY = 20;

    private static byte[] Solid(int pixels, byte b, byte g, byte r)
    {
        byte[] bgra = new byte[pixels * 4];
        for (int i = 0; i < bgra.Length; i += 4)
        {
            bgra[i] = b;
            bgra[i + 1] = g;
            bgra[i + 2] = r;
            bgra[i + 3] = 255;
        }

        return bgra;
    }

    [Fact]
    public void TheOpacityIsEightyFivePercentAndTheMixIsTheUsualOne()
    {
        Assert.Equal(217, VulkanRenderer.SideOverlayAlpha);
        Assert.Equal(255, VulkanRenderer.BlendChannel(255, 255));
        Assert.Equal(0, VulkanRenderer.BlendChannel(0, 0));
        Assert.Equal(38, VulkanRenderer.BlendChannel(255, 0)); // 15% of the game shows through a black panel
        Assert.Equal(217, VulkanRenderer.BlendChannel(0, 255));
    }

    [SoftwareVulkanFact]
    public void ThePanelIsBlendedOverTheGameAndTheRestIsUntouched()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        using var harness = new HleHarness(fx, "sideblend");
        using var renderer = new VulkanRenderer(new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false });
        byte[] game = Solid((int)(Width * Height), 200, 100, 50);
        byte[] panel = Solid(PanelWidth * PanelHeight, 10, 20, 250);

        byte[] result = renderer.BlendSideOverlayForTest(game, Width, Height, panel, PanelWidth, PanelHeight, PanelX, PanelY);

        (byte B, byte G, byte R) At(int x, int y)
        {
            int o = (int)((y * Width + x) * 4);
            return (result[o], result[o + 1], result[o + 2]);
        }

        // under the panel: the mix (within one step of rounding)
        foreach ((int x, int y) in new[] { (PanelX, PanelY), (PanelX + PanelWidth - 1, PanelY + PanelHeight - 1), (PanelX + 20, PanelY + 15) })
        {
            (byte b, byte g, byte r) = At(x, y);
            Assert.InRange(b, VulkanRenderer.BlendChannel(200, 10) - 1, VulkanRenderer.BlendChannel(200, 10) + 1);
            Assert.InRange(g, VulkanRenderer.BlendChannel(100, 20) - 1, VulkanRenderer.BlendChannel(100, 20) + 1);
            Assert.InRange(r, VulkanRenderer.BlendChannel(50, 250) - 1, VulkanRenderer.BlendChannel(50, 250) + 1);
        }

        // the game is not hidden: a translucent panel is not the panel's own colour
        Assert.NotEqual((byte)10, At(PanelX + 20, PanelY + 15).B);

        // outside the panel: the game, exactly
        foreach ((int x, int y) in new[] { (0, 0), (PanelX - 1, PanelY), (PanelX, PanelY - 1), (PanelX + PanelWidth, PanelY + 5), (99, 59) })
        {
            Assert.Equal(((byte)200, (byte)100, (byte)50), At(x, y));
        }

        // the same panel again (no re-upload) and a new one: still the mix
        result = renderer.BlendSideOverlayForTest(game, Width, Height, Solid(PanelWidth * PanelHeight, 0, 0, 0), PanelWidth, PanelHeight, PanelX, PanelY);
        Assert.InRange(At(PanelX + 1, PanelY + 1).B, VulkanRenderer.BlendChannel(200, 0) - 1, VulkanRenderer.BlendChannel(200, 0) + 1);
    }
}
