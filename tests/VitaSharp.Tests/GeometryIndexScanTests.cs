using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>The vector index scan (VITASHARP_GXM_INDEX_SCAN): a held scene's geometry ranges come from the lowest and highest index of
/// each draw, found a vector at a time. They must be the ones the index-by-index scan finds, whatever the length, the
/// alignment and the place of the extremes: a range too short leaves a draw reading rewritten memory.</summary>
[Collection("guest")]
public sealed class GeometryIndexScanTests(GuestMemoryFixture fx)
{
    private static (T Min, T Max) Scalar<T>(ReadOnlySpan<T> values)
        where T : unmanaged, System.Numerics.INumber<T>, System.Numerics.IMinMaxValue<T>
    {
        (T min, T max) = (T.MaxValue, T.MinValue);
        foreach (T value in values)
        {
            min = T.Min(min, value);
            max = T.Max(max, value);
        }

        return (min, max);
    }

    [Fact]
    public void VectorScanFindsTheSameExtremes()
    {
        var random = new Random(11);
        ushort[] small = new ushort[200];
        uint[] large = new uint[200];
        for (int round = 0; round < 4000; round++)
        {
            for (int i = 0; i < small.Length; i++)
            {
                small[i] = (ushort)random.Next(100, 65000);
                large[i] = (uint)random.NextInt64(100, uint.MaxValue - 100);
            }

            int start = random.Next(0, 20), length = random.Next(1, small.Length - start + 1);
            // the extremes at any place, the first and the last element included; the types' own limits too
            small[start + random.Next(length)] = round % 3 == 0 ? ushort.MaxValue : (ushort)65001;
            small[start + random.Next(length)] = round % 5 == 0 ? (ushort)0 : (ushort)99;
            large[start + random.Next(length)] = uint.MaxValue;
            large[start + random.Next(length)] = 0;
            Assert.Equal(Scalar<ushort>(small.AsSpan(start, length)), GeometrySnapshot.MinMax<ushort>(small.AsSpan(start, length)));
            Assert.Equal(Scalar<uint>(large.AsSpan(start, length)), GeometrySnapshot.MinMax<uint>(large.AsSpan(start, length)));
        }
    }

    /// <summary>Every length from none to several vectors and a rest, with each extreme at each place in turn.</summary>
    [Fact]
    public void EveryShortLengthAndPlaceOfTheExtremes()
    {
        for (int length = 0; length <= 70; length++)
        {
            ushort[] small = new ushort[length];
            uint[] large = new uint[length];
            for (int place = 0; place < Math.Max(length, 1); place++)
            {
                Array.Fill(small, (ushort)0x8000);
                Array.Fill(large, 0x80000000u);
                if (length > 0)
                {
                    small[place] = 3;
                    large[place] = 3;
                    small[^(place + 1)] = length == 1 ? (ushort)3 : (ushort)0xFFF0;
                    large[^(place + 1)] = length == 1 ? 3u : 0xFFFFFFF0u;
                }

                Assert.Equal(Scalar<ushort>(small), GeometrySnapshot.MinMax<ushort>(small));
                Assert.Equal(Scalar<uint>(large), GeometrySnapshot.MinMax<uint>(large));
            }
        }
    }

    /// <summary>A primitive restart index (all bits set) counts as an index, as the scalar scan counts it.</summary>
    [Fact]
    public void RestartIndexCountsAsTheScalarScanCountsIt()
    {
        ushort[] small = [.. Enumerable.Range(0, 37).Select(i => i % 5 == 4 ? ushort.MaxValue : (ushort)(i + 10))];
        uint[] large = [.. Enumerable.Range(0, 37).Select(i => i % 5 == 4 ? uint.MaxValue : (uint)(i + 10))];
        Assert.Equal(((ushort)10, ushort.MaxValue), GeometrySnapshot.MinMax<ushort>(small));
        Assert.Equal((10u, uint.MaxValue), GeometrySnapshot.MinMax<uint>(large));
        Assert.Equal(Scalar<ushort>(small), GeometrySnapshot.MinMax<ushort>(small));
        Assert.Equal(Scalar<uint>(large), GeometrySnapshot.MinMax<uint>(large));
    }

    /// <summary>Guest index buffers at any 2-byte address, the last ones ending with their memory block: a read past the
    /// end would fault, or find the marker that lies before the start.</summary>
    [Fact]
    public void UnalignedBuffersUpToTheEndOfTheBlockAreReadExactly()
    {
        const uint BlockBytes = 0x1000;
        uint block = fx.Memory.Alloc(BlockBytes, "indexscanend");
        GuestMemory.Span(block, (int)BlockBytes).Fill(0xFF); // indices outside the range read: the highest value
        for (uint count = 1; count <= 40; count++)
        {
            for (uint shift = 0; shift < 8; shift++)
            {
                uint start16 = block + BlockBytes - count * 2 - shift * 2;
                uint start32 = start16 - count * 2;
                for (uint i = 0; i < count; i++)
                {
                    GuestMemory.Write(start16 + i * 2, (ushort)(500 + (i * 7 % 40)));
                }

                ReadOnlySpan<ushort> small = GuestMemory.ReadSpan<ushort>(start16, (int)count);
                Assert.Equal(Scalar(small), GeometrySnapshot.MinMax(small));
                Assert.InRange(GeometrySnapshot.MinMax(small).Max, (ushort)500, (ushort)539);
                GuestMemory.Span(block, (int)BlockBytes).Fill(0xFF);
                for (uint i = 0; i < count; i++)
                {
                    GuestMemory.W32(start32 + i * 4, 70000 + (i * 7 % 40));
                }

                ReadOnlySpan<uint> large = GuestMemory.ReadSpan<uint>(start32, (int)count);
                Assert.Equal(Scalar(large), GeometrySnapshot.MinMax(large));
                Assert.InRange(GeometrySnapshot.MinMax(large).Max, 70000u, 70039u);
                GuestMemory.Span(block, (int)BlockBytes).Fill(0xFF);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SnapshotHoldsTheSameBytesWithBothScans(bool index32)
    {
        uint memory = fx.Memory.Alloc(0x20000, "indexscan");
        uint indices = memory, vertices = memory + 0x8000;
        GuestMemory.Span(vertices, 0x10000).Fill(0x3C);
        const uint Count = 301, Stride = 32, Lowest = 40, Highest = 900;
        for (uint i = 0; i < Count; i++)
        {
            uint index = i == 100 ? Highest : i == 7 ? Lowest : 41 + (i * 37 % 800); // both extremes among the whole vectors
            if (index32)
            {
                GuestMemory.W32(indices + i * 4, index);
            }
            else
            {
                GuestMemory.Write(indices + i * 2, (ushort)index);
            }
        }

        bool saved = GeometrySnapshot.VectorIndexScan;
        try
        {
            foreach (bool vector in new[] { false, true })
            {
                GeometrySnapshot.VectorIndexScan = vector;
                var info = new GxmProgramInfo
                {
                    Address = 0x81000000u,
                    Program = new GxpProgram(new byte[0xC0], 0x81000000u),
                    UniformSlots = [],
                    UniformBytes = 0,
                    TexturesUsed = 0,
                };
                var draw = new DrawCommand
                {
                    VertexProgram = new GxmVertexProgram
                    {
                        Handle = 1,
                        Info = info,
                        Attributes = [new GxmVertexAttribute { StreamIndex = 0, Offset = 0, ComponentCount = 3 }],
                        Streams = [new GxmVertexStream { Stride = (ushort)Stride }],
                    },
                    FragmentProgram = new GxmFragmentProgram { Handle = 2, Info = info },
                    IndexAddress = indices,
                    IndexCount = Count,
                    Index32 = index32,
                };
                draw.Streams[0] = vertices;
                var snapshot = GeometrySnapshot.Take([draw]);
                Assert.NotNull(snapshot);
                Assert.True(snapshot.TryGet(indices, Count * (index32 ? 4 : 2), out _));
                Assert.True(snapshot.TryGet(vertices + Lowest * Stride, (Highest - Lowest) * Stride + 12, out ReadOnlySpan<byte> bytes));
                Assert.Equal(-1, bytes.IndexOfAnyExcept((byte)0x3C));
                Assert.False(snapshot.TryGet(vertices + (Highest + 8) * Stride, Stride, out _)); // and no more than that
                draw.ReleaseUniforms();
            }
        }
        finally
        {
            GeometrySnapshot.VectorIndexScan = saved;
        }
    }

    [Fact]
    public void TheVectorScanIsOnUnlessTheVariableIsScalar()
    {
        Assert.Equal(Environment.GetEnvironmentVariable(EnvVars.GxmIndexScan) != "scalar", GeometrySnapshot.VectorIndexScan);
    }
}
