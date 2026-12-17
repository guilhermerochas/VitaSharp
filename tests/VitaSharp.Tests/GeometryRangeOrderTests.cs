using VitaSharp.Core.Gpu;

namespace VitaSharp.Tests;

/// <summary>The ranges of a held scene's geometry sorted as numbers (<see cref="GeometrySnapshot.MergeRanges"/>): the ranges to
/// copy are the ones the sort by start with a comparison delegate gave, whatever the order the draws came in.</summary>
public sealed class GeometryRangeOrderTests
{
    private const uint MergeGap = 4096;

    /// <summary>The merge as it was: sorted by start only, through a delegate.</summary>
    private static List<(uint Start, uint End)> Reference(List<(uint Start, uint End)> ranges)
    {
        var sorted = new List<(uint Start, uint End)>(ranges);
        sorted.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        var merged = new List<(uint Start, uint End)>();
        foreach ((uint start, uint end) in sorted)
        {
            if (merged.Count > 0 && start <= merged[^1].End + MergeGap)
            {
                merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, end));
            }
            else
            {
                merged.Add((start, end));
            }
        }

        return merged;
    }

    private static List<(uint Start, uint End)> Merge(List<(uint Start, uint End)> ranges)
    {
        var merged = new List<(uint Start, uint End)>();
        GeometrySnapshot.MergeRanges(ranges.ConvertAll(static range => GeometrySnapshot.PackRange(range.Start, range.End)), merged);
        return merged;
    }

    /// <summary>Equal starts, one range inside another, a gap of exactly the limit and one byte more, addresses on both sides
    /// of 2 GB and the last ones below 4 GB.</summary>
    [Fact]
    public void TheEdgesMergeAsBefore()
    {
        List<(uint Start, uint End)> ranges =
        [
            (0x9000_0000, 0x9000_0100), (0x8100_0000, 0x8100_0010), (0x8100_0000, 0x8100_4000), (0x8100_0000, 0x8100_0020),
            (0x8100_1000, 0x8100_1004), (0x8100_5000, 0x8100_5004), (0x8100_6005, 0x8100_6010), (0x7FFF_F000, 0x7FFF_FFFF),
            (0x6000_0000, 0x6000_0001), (0xFFFF_0000, 0xFFFF_FFFF), (0xFFFE_0000, 0xFFFE_0010),
        ];
        List<(uint Start, uint End)> merged = Merge(ranges);
        Assert.Equal(Reference(ranges), merged);
        Assert.Contains((0x8100_0000u, 0x8100_5004u), merged);
        Assert.Contains((0x8100_6005u, 0x8100_6010u), merged);
    }

    /// <summary>Scenes of a game's size, the ranges in any order, many of them sharing a start.</summary>
    [Fact]
    public void AnyOrderGivesTheRangesOfTheSortByStart()
    {
        var random = new Random(13);
        for (int scene = 0; scene < 300; scene++)
        {
            var ranges = new List<(uint Start, uint End)>();
            int count = random.Next(1, 2000);
            uint spread = (uint)random.Next(1, 4000) * 1024;
            for (int i = 0; i < count; i++)
            {
                uint start = 0x7FF0_0000u + (uint)random.NextInt64(spread) / 64 * 64;
                ranges.Add((start, start + (uint)random.Next(1, 20000)));
            }

            Assert.Equal(Reference(ranges), Merge(ranges));
        }
    }

    [Fact]
    public void TheMergeAllocatesNothing()
    {
        var ranges = new List<ulong>();
        var merged = new List<(uint Start, uint End)>(2000);
        for (uint i = 0; i < 2000; i++)
        {
            ranges.Add(GeometrySnapshot.PackRange((i * 7919) % 2000 * 8192, (i * 7919) % 2000 * 8192 + 64));
        }

        GeometrySnapshot.MergeRanges(ranges, merged);
        merged.Clear();
        long before = GC.GetAllocatedBytesForCurrentThread();
        GeometrySnapshot.MergeRanges(ranges, merged);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(2000, merged.Count);
    }
}
