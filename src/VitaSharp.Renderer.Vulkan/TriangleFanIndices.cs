using System.Buffers.Binary;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// Triangle fans drawn as triangle lists, for devices that cannot draw fans natively. Metal has no fan primitive: a
/// portability-subset implementation (MoltenVK) either reports <c>triangleFans = VK_FALSE</c> or emulates fans by
/// rewriting the index buffer in a compute pass of its own, which drew nothing on the macOS CI runner's Apple
/// paravirtual GPU. Ryujinx does the same rewrite (<c>PortabilitySubsetFlags.NoTriangleFans</c> plus a fan-to-triangles
/// index pattern); here the GXM index buffer is rewritten on the CPU while it is uploaded.
/// </summary>
public static class TriangleFanIndices
{
    /// <summary>
    /// True when fans are drawn as lists on this device: it reports no fan support, or it is a portability-subset
    /// implementation (a layer over another API, where fans are always an emulation).
    /// </summary>
    public static bool DrawAsLists(bool portabilitySubset, bool triangleFansFeature)
    {
        return portabilitySubset || !triangleFansFeature;
    }

    /// <summary>Number of list indices for a fan of <paramref name="fanIndexCount"/> indices (3 per triangle).</summary>
    public static uint ListIndexCount(uint fanIndexCount)
    {
        return fanIndexCount < 3 ? 0 : (fanIndexCount - 2) * 3;
    }

    /// <summary>
    /// Writes the fan's triangles as a list into <paramref name="destination"/> (same index size). Triangle i of a fan
    /// is (i + 1, i + 2, 0) in the Vulkan spec ("Triangle Fans"): kept in that order, so the winding and the provoking
    /// (first) vertex of every triangle are the ones the fan had.
    /// </summary>
    /// <returns>The number of indices written.</returns>
    public static int ToList(ReadOnlySpan<byte> fan, bool index32, Span<byte> destination)
    {
        int indexSize = index32 ? 4 : 2;
        int fanCount = fan.Length / indexSize;
        int listCount = (int)ListIndexCount((uint)fanCount);
        if (destination.Length < listCount * indexSize)
        {
            throw new ArgumentException("destination too small for the triangle list", nameof(destination));
        }

        int written = 0;
        for (int i = 0; i + 2 < fanCount; i++)
        {
            CopyIndex(fan, i + 1, destination, written, indexSize);
            CopyIndex(fan, i + 2, destination, written + 1, indexSize);
            CopyIndex(fan, 0, destination, written + 2, indexSize);
            written += 3;
        }

        return written;
    }

    private static void CopyIndex(ReadOnlySpan<byte> source, int sourceIndex, Span<byte> destination, int destinationIndex, int indexSize)
    {
        if (indexSize == 4)
        {
            uint value = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(sourceIndex * 4, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(destinationIndex * 4, 4), value);
        }
        else
        {
            ushort value = BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(sourceIndex * 2, 2));
            BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(destinationIndex * 2, 2), value);
        }
    }
}
