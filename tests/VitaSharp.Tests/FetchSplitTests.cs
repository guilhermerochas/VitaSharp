using VitaSharp.Core.Gpu;

namespace VitaSharp.Tests;

/// <summary>
/// Programmable-blending draws split into pieces (Core/Gpu/FetchSplit.cs): triangle lists per triangle, triangle
/// strips per pair of triangles from an even index, degenerate triangles left out.
/// </summary>
public sealed class FetchSplitTests
{
    private static byte[] U16(params ushort[] v)
    {
        byte[] b = new byte[v.Length * 2];
        for (int i = 0; i < v.Length; i++)
        {
            BitConverter.TryWriteBytes(b.AsSpan(i * 2), v[i]);
        }

        return b;
    }

    private static byte[] U32(params uint[] v)
    {
        byte[] b = new byte[v.Length * 4];
        for (int i = 0; i < v.Length; i++)
        {
            BitConverter.TryWriteBytes(b.AsSpan(i * 4), v[i]);
        }

        return b;
    }

    [Fact]
    public void List_OneTrianglePerPiece_SkipsDegenerates()
    {
        var pieces = new List<(uint, uint)>();
        Assert.True(FetchSplit.Pieces(U16(0, 1, 2, 2, 1, 3, 4, 4, 5, 4, 5, 6), false, false, pieces, 256));
        Assert.Equal([(0u, 3u), (3u, 3u), (9u, 3u)], pieces);
    }

    [Fact]
    public void Strip_OfQuadsJoinedByDegenerates_OnePiecePerQuad()
    {
        // three quads (0-3, 4-7, 8-11) joined by repeated indices, as particle systems emit them
        var pieces = new List<(uint, uint)>();
        Assert.True(FetchSplit.Pieces(U32(0, 1, 2, 3, 3, 4, 4, 5, 6, 7, 7, 8, 8, 9, 10, 11), true, true, pieces, 256));
        Assert.Equal([(0u, 4u), (6u, 4u), (12u, 4u)], pieces);
    }

    [Fact]
    public void Strip_PiecesStartAtEvenIndices_OddTailIsOneTriangle()
    {
        var pieces = new List<(uint, uint)>();
        Assert.True(FetchSplit.Pieces(U16(0, 1, 2, 3, 4, 5, 6), false, true, pieces, 256));
        Assert.Equal([(0u, 4u), (2u, 4u), (4u, 3u)], pieces);
    }

    [Fact]
    public void Strip_PieceWithOneRealTriangleIsKept()
    {
        // triangle 0 (0,0,1) is degenerate, triangle 1 (0,1,2) is not: the piece keeps its even start
        var pieces = new List<(uint, uint)>();
        Assert.True(FetchSplit.Pieces(U16(0, 0, 1, 2, 3, 4), false, true, pieces, 256));
        Assert.Equal([(0u, 4u), (2u, 4u)], pieces);
    }

    /// <summary>The renderer's cap of 1024 pieces: 1024 triangles are split; at the 1025th the scan stops (the pieces
    /// found are the cap, not the 3000 of the draw) and the draw is not split.</summary>
    [Fact]
    public void List_AtTheCapSplit_PastItStopsScanning()
    {
        static byte[] Triangles(int count)
        {
            ushort[] v = new ushort[count * 3];
            for (int i = 0; i < v.Length; i++)
            {
                v[i] = (ushort)(i % 3);
            }

            return U16(v);
        }

        var pieces = new List<(uint, uint)>();
        Assert.True(FetchSplit.Pieces(Triangles(1024), false, false, pieces, 1024));
        Assert.Equal(1024, pieces.Count);
        Assert.False(FetchSplit.Pieces(Triangles(1025), false, false, pieces, 1024));
        Assert.Equal(1024, pieces.Count);
        Assert.False(FetchSplit.Pieces(Triangles(3000), false, false, pieces, 1024));
        Assert.Equal(1024, pieces.Count);
    }

    [Fact]
    public void SinglePieceOrTooManyPieces_DrawnWhole()
    {
        var pieces = new List<(uint, uint)>();
        Assert.False(FetchSplit.Pieces(U16(0, 1, 2, 3), false, true, pieces, 256)); // one quad
        Assert.False(FetchSplit.Pieces(U16(0, 1, 2, 3, 4, 5, 6, 7, 8), false, false, pieces, 2)); // three triangles, max 2
    }
}
