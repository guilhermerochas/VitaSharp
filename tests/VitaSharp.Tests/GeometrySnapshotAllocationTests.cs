using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Memory;

namespace VitaSharp.Tests;

/// <summary>
/// The geometry copy of a held scene's draws at its kick (GeometrySnapshot.Take, sceGxmEndScene when the worker waits
/// for a display release): what it allocates does not grow with the scene. Two new lists sized for the draws per
/// kicked scene were Dead Space's largest allocation in gameplay (sceGxmEndScene ~6.5 KB per frame on the PERF
/// allocators line); the lists are now the guest thread's and the range arrays come from the pool, given back with the
/// copy. What is left is the snapshot object itself. The copy still serves the ranges it holds and nothing else.
/// </summary>
[Collection("guest")]
public sealed class GeometrySnapshotAllocationTests(GuestMemoryFixture fixture) : IDisposable
{
    private const int IndicesPerDraw = 6;
    private const int VerticesPerDraw = 4;
    private const ushort Stride = 16;
    private readonly HleHarness _h = new(fixture, "geometry-snapshot-alloc");

    public void Dispose() => _h.Dispose();

    private static readonly GxmVertexProgram s_program = new()
    {
        Handle = 0x1234,
        Info = Info(),
        Attributes = [new GxmVertexAttribute(0, 0, 3, 3, 0)],
        Streams = [new GxmVertexStream(Stride, 0)],
    };

    private static GxmProgramInfo Info()
    {
        byte[] data = new byte[0xC0];
        var program = new GxpProgram(data, 0x81000000u);
        (List<UniformBufferSlot>? slots, int bytes) = ShaderGenerator.UniformLayout(program);
        return new GxmProgramInfo { Address = 0x81000000u, Program = program, UniformSlots = slots, UniformBytes = bytes, TexturesUsed = 0, CubeSamplers = 0 };
    }

    /// <summary><paramref name="count"/> draws, each with its own index buffer and, 256 bytes after it, its vertex stream,
    /// 64 KB apart from the next draw's (one range per draw after the merge of neighbouring ones).</summary>
    private List<DrawCommand> Draws(int count)
    {
        var draws = new List<DrawCommand>(count);
        for (int i = 0; i < count; i++)
        {
            uint indices = _h.Alloc(0x10000);
            uint vertices = indices + 0x100;
            for (int k = 0; k < IndicesPerDraw; k++)
            {
                GuestMemory.Write(indices + (uint)k * 2, (ushort)(k % VerticesPerDraw));
            }

            GuestMemory.Fill(vertices, (byte)(i + 1), VerticesPerDraw * Stride + 64);
            var draw = new DrawCommand { VertexProgram = s_program, IndexAddress = indices, IndexCount = IndicesPerDraw };
            draw.Streams[0] = vertices;
            draws.Add(draw);
        }

        return draws;
    }

    private static long TakeAndRelease(List<DrawCommand> draws, out GeometrySnapshot? snapshot)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        snapshot = GeometrySnapshot.Take(draws);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        foreach (DrawCommand draw in draws)
        {
            draw.Geometry = null;
            snapshot?.Release();
        }

        return allocated;
    }

    [Fact]
    public void AKickedSceneAllocatesOnlyItsSnapshotWhateverItsSize()
    {
        List<DrawCommand> small = Draws(4);
        List<DrawCommand> large = Draws(200);
        TakeAndRelease(large, out _); // warm-up: the thread's lists grow to the largest scene once, and the pool
        TakeAndRelease(small, out _); // has arrays of both sizes
        long smallBytes = TakeAndRelease(small, out GeometrySnapshot? smallSnapshot);
        long largeBytes = TakeAndRelease(large, out GeometrySnapshot? largeSnapshot);
        Assert.Equal(4, smallSnapshot!.RangeCount); // a draw's indices and vertices merge into one range
        Assert.Equal(200, largeSnapshot!.RangeCount);
        Assert.Equal(smallBytes, largeBytes); // nothing sized by the scene
        Assert.InRange(largeBytes, 1, 128); // the snapshot object
    }

    /// <summary>The pooled range arrays are longer than the ranges: a read past the last range, between two ranges or
    /// before the first is not served from the copy, and a read inside one is the guest memory of the kick.</summary>
    [Fact]
    public void TheCopyServesItsRangesAndNothingElse()
    {
        List<DrawCommand> draws = Draws(3);
        GeometrySnapshot snapshot = GeometrySnapshot.Take(draws)!;
        try
        {
            Assert.Equal(3, snapshot.RangeCount);
            uint vertices = draws[1].Streams[0];
            GuestMemory.Fill(vertices, 0xEE, Stride); // the game rewrites the vertices after the kick
            Assert.True(snapshot.TryGet(vertices, Stride, out ReadOnlySpan<byte> copy));
            Assert.Equal(2, copy[0]); // the bytes of the kick
            Assert.True(snapshot.TryGet(draws[2].IndexAddress, IndicesPerDraw * 2, out _));
            Assert.False(snapshot.TryGet(draws[0].IndexAddress - 4, 2, out _)); // before the first range
            Assert.False(snapshot.TryGet(draws[0].IndexAddress + 0x8000, 4, out _)); // between two draws
            Assert.False(snapshot.TryGet(draws[2].Streams[0] + 0x4000, 4, out _)); // past the last range
        }
        finally
        {
            foreach (DrawCommand draw in draws)
            {
                draw.Geometry = null;
                snapshot.Release();
            }
        }
    }
}
