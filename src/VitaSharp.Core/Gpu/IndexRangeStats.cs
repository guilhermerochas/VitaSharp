using VitaSharp.Core.Util;

namespace VitaSharp.Core.Gpu;

/// <summary>
/// The PERF index range line (log and F8 report): how many draws the GPU worker looked for the lowest and highest index
/// of, and how many brought them from the kick of their held scene (VITASHARP_INDEX_RANGE_CARRY,
/// GeometrySnapshot.IndexRange.cs). The worker counts its side, the kicking thread the draws it could not vouch for.
/// </summary>
public static class IndexRangeStats
{
    private static long s_scannedDraws, s_scannedIndices, s_carriedDraws, s_carriedIndices, s_writtenDraws;

    /// <summary>Draws whose indices the worker read to find the range.</summary>
    public static long ScannedDraws => Interlocked.Read(ref s_scannedDraws);

    /// <summary>Draws that brought the range with them.</summary>
    public static long CarriedDraws => Interlocked.Read(ref s_carriedDraws);

    /// <summary>Draws of held scenes left to the worker because their index pages may have been written around the kick.</summary>
    public static long WrittenDraws => Interlocked.Read(ref s_writtenDraws);

    public static void Scanned(uint indices)
    {
        Interlocked.Increment(ref s_scannedDraws);
        Interlocked.Add(ref s_scannedIndices, indices);
    }

    public static void Carried(uint indices)
    {
        Interlocked.Increment(ref s_carriedDraws);
        Interlocked.Add(ref s_carriedIndices, indices);
    }

    internal static void Written(int draws) => Interlocked.Add(ref s_writtenDraws, draws);

    public static string Line(long frames)
    {
        double perFrame = 1.0 / Math.Max(frames, 1);
        return $"PERF index range (lowest and highest index per draw): the GPU worker read {ScannedDraws * perFrame:F1} draws/frame "
            + $"({Interlocked.Read(ref s_scannedIndices) * perFrame / 1000:F1} thousand indices), {CarriedDraws * perFrame:F1} draws/frame brought it from their scene's kick "
            + $"({Interlocked.Read(ref s_carriedIndices) * perFrame / 1000:F1} thousand indices), {WrittenDraws * perFrame:F1} draws/frame of held scenes had index pages written around the kick "
            + $"({EnvVars.IndexRangeCarry} {(GeometrySnapshot.CarryIndexRanges ? "on" : "off")})";
    }
}
