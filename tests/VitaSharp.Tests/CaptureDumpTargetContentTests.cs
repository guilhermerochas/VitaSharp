using VitaSharp.Core.Capture;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// The F8 capture says which colour targets the GPU dump starts with hold a single value, and who rendered them last:
/// a surface the game renders once while loading (ModNation Racers: Road Trip's per-piece light maps and track maps,
/// 01/12/2026) is sampled for the whole dump, but the frames that rendered it are not in the capture, and the dump's
/// target images alone could not say whether the renderer ever drew into it.
/// </summary>
public sealed class CaptureDumpTargetContentTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vitasharp-dumptargets-" + Guid.NewGuid().ToString("N"));

    public CaptureDumpTargetContentTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public void UniformPixelsComparesWholePixels()
    {
        byte[] blank = new byte[64 * 4];
        Assert.True(VulkanRenderer.UniformPixels(blank, 4, out ulong zero));
        Assert.Equal(0UL, zero);

        byte[] opaqueBlack = new byte[16 * 4];
        for (int i = 3; i < opaqueBlack.Length; i += 4)
        {
            opaqueBlack[i] = 0xFF;
        }
        Assert.True(VulkanRenderer.UniformPixels(opaqueBlack, 4, out ulong black));
        Assert.Equal(0xFF000000UL, black);

        // the same byte value in every byte is not the same pixel (a two-byte pixel 0x00FF next to 0xFF00)
        byte[] mixed = [0x00, 0xFF, 0xFF, 0x00];
        Assert.False(VulkanRenderer.UniformPixels(mixed, 2, out _));
        byte[] oneComponent = [7, 7, 7, 8];
        Assert.False(VulkanRenderer.UniformPixels(oneComponent, 1, out _));
    }

    [Fact]
    public void BlankTargetsAreGroupedWithWhoRenderedThem()
    {
        var targets = new List<VulkanRenderer.TargetContent>
        {
            new(0x6256CC60, 32, 32, 0x80800000, 2250, 3, 0x89CABFD60CAA9C6CUL, true, 0),
            new(0x6256D060, 32, 32, 0x80800000, 2251, 5, 0x89CABFD60CAA9C6CUL, true, 0),
            new(0x634A4A80, 512, 512, 0x30100000, 2248, 0, 0, true, 0),
            new(0x63924A80, 512, 512, 0x00000000, 2247, 4, 0x1234UL, false, 0),
        };

        List<string> lines = VulkanRenderer.TargetContentLines(targets, 6349);

        Assert.Equal("[gpudump] target content at present 6349: 4 colour targets, 3 hold a single value, 1 vary", lines[0]);
        Assert.Equal(3, lines.Count);
        Assert.Equal("[gpudump]   2 x 32x32 fmt 0x80800000 all 0x0: first at 0x6256CC60, last scene at presents 2250-2251, 8 draws (0 never drawn into), last fragment program 89CABFD60CAA9C6C", lines[1]);
        Assert.Equal("[gpudump]   1 x 512x512 fmt 0x30100000 all 0x0: first at 0x634A4A80, last scene at present 2248, 0 draws (1 never drawn into)", lines[2]);
    }

    [Fact]
    public void TheReportCarriesTheLastSummaryOfTheLog()
    {
        File.WriteAllLines(Path.Combine(_dir, "log.txt"),
        [
            "[01:51:11.382] [Info ] [GPU worker] [gpudump] exported 554 render targets (25,7 MB)",
            "[01:51:11.382] [Info ] [GPU worker] [gpudump] target content at present 5169: 554 colour targets, 1 hold a single value, 553 vary",
            "[01:51:11.382] [Info ] [GPU worker] [gpudump]   1 x 64x64 fmt 0x80800000 all 0x0: first at 0x624998E0, last scene at present 2250, 2 draws (0 never drawn into), last fragment program 0000000000000001",
            "[01:51:51.356] [Info ] [GPU worker] [gpudump] exported 554 render targets (25,7 MB)",
            "[01:51:51.356] [Info ] [GPU worker] [gpudump] target content at present 6349: 554 colour targets, 535 hold a single value, 19 vary",
            "[01:51:51.356] [Info ] [GPU worker] [gpudump]   490 x 32x32 fmt 0x80800000 all 0x0: first at 0x6256CC60, last scene at presents 2250-2343, 980 draws (0 never drawn into), last fragment program 89CABFD60CAA9C6C",
            "[01:51:51.363] [Info ] [GPU worker] [gpudump] recording to <data>\\captures\\x\\gpu.vsgd from present #6349 for 5400 frames",
        ]);

        List<string> lines = CaptureAnalyzer.DumpTargetContentLines(_dir);

        Assert.Equal(2, lines.Count);
        Assert.Equal("  dump start, render targets: present 6349: 554 colour targets, 535 hold a single value, 19 vary", lines[0]);
        Assert.StartsWith("    490 x 32x32 fmt 0x80800000 all 0x0", lines[1]);
        Assert.Contains("dump start, render targets: present 6349", CaptureAnalyzer.Analyze(_dir, quiet: true));
    }
}
