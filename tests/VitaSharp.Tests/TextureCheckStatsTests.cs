using VitaSharp.Core.Gpu;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// VITASHARP_TEXHASH_STATS=1, the reason of each texture hash: told from the page versions the renderer decides with, on
/// writes and sweeps in a fixed order.
/// </summary>
[Collection("guest")]
public sealed class TextureCheckStatsTests(GuestMemoryFixture fixture) : IDisposable
{
    private const uint Page = GuestMemory.PageSize;
    private readonly HleHarness _h = new(fixture, "texture-check-stats");

    public void Dispose() => _h.Dispose();

    private uint Pages(uint pages) => (_h.Alloc((pages + 3) * Page) + 2 * Page - 1) & ~(Page - 1);

    private static TextureCheckReason Reason(uint address, uint length, uint stamp, bool known = true, bool forced = false, bool otherProcess = false, uint palette = 0)
    {
        DirtyPages.Writes texture = DirtyPages.Describe(address, length, stamp);
        DirtyPages.Writes colours = palette == 0 ? default : DirtyPages.Describe(palette, 64, stamp);
        return TextureCheckStats.Classify(known, forced, otherProcess, in texture, in colours);
    }

    [Fact]
    public void AWriteIsHashedOnceForItselfAndOnceForTheGrace()
    {
        uint texture = Pages(4);
        GuestMemory.W32(texture + Page, 1);
        uint stamp = DirtyPages.Sweep(); // the check: the texture is read here
        Assert.True(DirtyPages.WrittenSince(texture, 4 * Page, stamp));
        Assert.Equal(TextureCheckReason.Grace, Reason(texture, 4 * Page, stamp));
        stamp = DirtyPages.Sweep();
        Assert.False(DirtyPages.WrittenSince(texture, 4 * Page, stamp));
        Assert.Equal(TextureCheckReason.Verify, Reason(texture, 4 * Page, stamp));
    }

    [Fact]
    public void AWriteInsideIsToldFromOneAtAnEdgePage()
    {
        uint texture = Pages(5);
        DirtyPages.Sweep();
        uint stamp = DirtyPages.Sweep();
        GuestMemory.W32(texture + 2 * Page, 1);
        DirtyPages.Sweep();
        DirtyPages.Writes writes = DirtyPages.Describe(texture, 5 * Page, stamp);
        Assert.Equal((5, 2, true), (writes.Pages, writes.Later, writes.Inside)); // the page and the one after it
        Assert.Equal(TextureCheckReason.PageWritten, Reason(texture, 5 * Page, stamp));

        stamp = DirtyPages.Sweep();
        GuestMemory.W32(texture + 4 * Page + 8, 1); // the last page, whose rest may be other data
        DirtyPages.Sweep();
        Assert.Equal(TextureCheckReason.EdgePage, Reason(texture, 4 * Page + 4, stamp));

        stamp = DirtyPages.Sweep();
        GuestMemory.W32(texture - 8, 1); // the page before: its sweep marks the first page too
        DirtyPages.Sweep();
        Assert.Equal(TextureCheckReason.EdgePage, Reason(texture, 4 * Page, stamp));
        Assert.Equal(TextureCheckReason.PageWritten, Reason(texture, Page, stamp)); // a single page has no inside to tell
    }

    [Fact]
    public void TheOtherReasonsComeInTheRenderersOrder()
    {
        uint texture = Pages(4), palette = Pages(1);
        DirtyPages.Sweep();
        uint stamp = DirtyPages.Sweep();
        GuestMemory.W32(palette, 1);
        DirtyPages.Sweep();
        Assert.Equal(TextureCheckReason.Palette, Reason(texture, 4 * Page, stamp, palette: palette));
        GuestMemory.W32(texture + Page, 1);
        DirtyPages.Sweep();
        Assert.Equal(TextureCheckReason.PageWritten, Reason(texture, 4 * Page, stamp, palette: palette));
        Assert.Equal(TextureCheckReason.OtherProcess, Reason(texture, 4 * Page, stamp, otherProcess: true));
        Assert.Equal(TextureCheckReason.Forced, Reason(texture, 4 * Page, stamp, forced: true, otherProcess: true));
        Assert.Equal(TextureCheckReason.FirstTime, Reason(texture, 4 * Page, 0, known: false, forced: true));
    }

    [Fact]
    public void TheLineSaysTheFramesSinceTheLastOne()
    {
        var stats = new TextureCheckStats();
        var writes = new DirtyPages.Writes(8, 2, 0, true);
        for (int i = 0; i < 20; i++)
        {
            stats.Hashed(TextureCheckReason.PageWritten, 10240, in writes);
        }

        stats.Changed(TextureCheckReason.PageWritten, fromCache: false);
        stats.Hashed(TextureCheckReason.Grace, 1024, in writes);
        stats.Changed(TextureCheckReason.Grace, fromCache: true);
        string line = stats.Line(10);
        Assert.Contains($"last 10 frames): {2.1:F2} hashes, 20 KB, {0.1:F2} uploaded, {0.1:F2} taken back", line);
        Assert.Contains($" page written {2.0:F2} / 20 / {0.1:F2}, {4.0:F1} of {16.0:F1};", line);
        Assert.DoesNotContain("first time", line);
        Assert.Contains($"last 5 frames): {0.0:F2} hashes", stats.Line(15));
        Assert.Equal((20L, 1L), (stats.HashesFor(TextureCheckReason.PageWritten), stats.UploadsFor(TextureCheckReason.PageWritten)));
    }

    [Fact]
    public void CountingAllocatesNothing()
    {
        uint texture = Pages(4);
        var stats = new TextureCheckStats();
        long before = 0;
        for (int i = 0; i < 200; i++)
        {
            if (i == 100)
            {
                before = GC.GetAllocatedBytesForCurrentThread();
            }

            DirtyPages.Writes writes = DirtyPages.Describe(texture, 4 * Page, 1);
            TextureCheckReason reason = TextureCheckStats.Classify(true, false, false, in writes, default);
            stats.Hashed(reason, 4 * Page, in writes);
            stats.Changed(reason, fromCache: false);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void TheMeasureLineSaysTheState()
    {
        Assert.Contains($"{EnvVars.TexhashStats} {(TextureCheckStats.Enabled ? "on" : "off")}", MeasureKeys.Line(null));
        Assert.Equal(Environment.GetEnvironmentVariable(EnvVars.TexhashStats)?.Trim() == "1", TextureCheckStats.Enabled); // off unless asked
    }
}
