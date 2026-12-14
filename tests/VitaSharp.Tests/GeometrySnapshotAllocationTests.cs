using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Memory;

namespace VitaSharp.Tests;

/// <summary>
/// The geometry copy of a held scene's draws at its kick (GeometrySnapshot.Take, sceGxmEndScene when the worker waits
/// for a display release): what it allocates does not grow with the scene. Two new lists sized for the draws per
/// kicked scene were Dead Space's largest allocation in gameplay (sceGxmEndScene ~6.5 KB per frame on the PERF
/// allocators line); the lists are now the guest thread's, and the snapshot with its arrays is reused once its draws
/// ran (it used ArrayPool.Shared and a new snapshot object per kick: God of War's trace showed new arrays from the
/// pool's Rent, rented on the guest thread and returned on the GPU worker). The copy still serves the ranges it holds
/// and nothing else.
/// </summary>
[Collection("guest")]
public sealed class GeometrySnapshotAllocationTests(GuestMemoryFixture fixture) : IDisposable
{
    private const int IndicesPerDraw = 6;
    private const int VerticesPerDraw = 4;
    private const ushort Stride = 16;
    private const int SettleRounds = 16;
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

    /// <summary>Takes a snapshot of <paramref name="draws"/> (the bytes it allocated), its range count, and releases it.</summary>
    private static long TakeAndRelease(List<DrawCommand> draws, out int ranges)
    {
        long before = ThreadAllocations.Start();
        var snapshot = GeometrySnapshot.Take(draws);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        ranges = snapshot?.RangeCount ?? 0;
        foreach (DrawCommand draw in draws)
        {
            draw.Geometry = null;
            snapshot?.Release();
        }

        return allocated;
    }

    [Fact]
    public void AKickedSceneAllocatesNothingWhateverItsSize()
    {
        List<DrawCommand> small = Draws(4);
        List<DrawCommand> large = Draws(200);
        TakeAndRelease(large, out _); // warm-up: the thread's lists grow to the largest scene once, and the pool
        TakeAndRelease(small, out _); // has arrays of both sizes
        long smallBytes = 0;
        long largeBytes = 0;
        // the pool is the process's: a smaller snapshot another test left there grows once when it is picked, so the
        // rounds go on until one takes both scenes without allocating; a Take that allocates every time never has one
        for (int round = 0; round < SettleRounds; round++)
        {
            smallBytes = TakeAndRelease(small, out int smallRanges);
            largeBytes = TakeAndRelease(large, out int largeRanges);
            Assert.Equal(4, smallRanges); // a draw's indices and vertices merge into one range
            Assert.Equal(200, largeRanges);
            if (smallBytes == 0 && largeBytes == 0)
            {
                break;
            }
        }

        Assert.Equal(0, smallBytes);
        Assert.Equal(0, largeBytes);
    }

    /// <summary>As in the emulator: the guest thread takes the snapshot at the kick and the GPU worker releases it once
    /// the draws ran. A steady stream of held scenes allocates nothing on the guest thread (no new snapshot, no new arrays).</summary>
    [Fact]
    public void SnapshotsReleasedOnAnotherThreadAreReused()
    {
        List<DrawCommand> draws = Draws(16);
        void ReleaseOnWorker(GeometrySnapshot snapshot)
        {
            var worker = new Thread(() =>
            {
                foreach (DrawCommand draw in draws)
                {
                    draw.Geometry = null;
                    snapshot.Release();
                }
            });
            worker.Start();
            worker.Join();
        }

        for (int i = 0; i < 4; i++)
        {
            ReleaseOnWorker(GeometrySnapshot.Take(draws)!);
        }

        long allocated = 0, made = GeometrySnapshot.Made;
        for (int i = 0; i < 50; i++)
        {
            long before = ThreadAllocations.Start();
            GeometrySnapshot snapshot = GeometrySnapshot.Take(draws)!;
            allocated += GC.GetAllocatedBytesForCurrentThread() - before;
            ReleaseOnWorker(snapshot);
        }

        Assert.Equal(0, allocated);
        Assert.Equal(made, GeometrySnapshot.Made); // the PERF held scenes line's count
    }

    /// <summary>One draw reading <paramref name="vertexBytes"/> bytes of one vertex stream (32-bit indices 0 and the
    /// last vertex), so a held scene's copy is about that large.</summary>
    private DrawCommand LargeDraw(uint vertexBytes)
    {
        uint lastIndex = vertexBytes / Stride;
        uint indices = _h.Alloc(16);
        GuestMemory.Write(indices, 0u);
        GuestMemory.Write(indices + 4, lastIndex);
        uint vertices = _h.Alloc(vertexBytes + 64);
        var draw = new DrawCommand { VertexProgram = s_program, IndexAddress = indices, IndexCount = 2, Index32 = true };
        draw.Streams[0] = vertices;
        return draw;
    }

    /// <summary>
    /// FIFA 13 in a match (Android, 11/12): the held scenes' geometry copies were ~7-9 MB each, and the guest takes the
    /// next scene's snapshot while the GPU worker still holds the last ones. A copy array larger than the 8 MB the pool
    /// used to keep was dropped when its draws ran and made again at the next large scene: sceGxmEndScene allocated
    /// 3.7-4.4 MB a frame (large object heap) for ~10 s of every session, the gen 2 collections behind its 44-160 ms
    /// pauses. Scenes on both sides of that size, two of them alive at a time, allocate nothing once the pool is warm.
    /// </summary>
    [Fact]
    public void HeldScenesAroundTheKeptCopySizeAllocateNothingOnceWarm()
    {
        List<DrawCommand> nineMegabytes = [LargeDraw(9u << 20)];
        List<DrawCommand> sevenMegabytes = [LargeDraw(7u << 20)];
        var alive = new Queue<(GeometrySnapshot Snapshot, List<DrawCommand> Draws)>();
        long allocated = 0;
        for (int scene = 0; scene < 24; scene++)
        {
            List<DrawCommand> draws = scene % 2 == 0 ? nineMegabytes : sevenMegabytes;
            long before = ThreadAllocations.Start();
            GeometrySnapshot snapshot = GeometrySnapshot.Take(draws)!;
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            if (scene >= 8)
            {
                allocated += bytes; // after the warm-up scenes
            }

            alive.Enqueue((snapshot, draws));
            if (alive.Count > 2)
            {
                // the worker runs the oldest held scene's draws while the guest kicks the next ones
                (GeometrySnapshot done, List<DrawCommand> doneDraws) = alive.Dequeue();
                foreach (DrawCommand draw in doneDraws)
                {
                    draw.Geometry = null;
                    done.Release();
                }
            }
        }

        while (alive.Count > 0)
        {
            (GeometrySnapshot done, List<DrawCommand> doneDraws) = alive.Dequeue();
            foreach (DrawCommand draw in doneDraws)
            {
                draw.Geometry = null;
                done.Release();
            }
        }

        Assert.True(allocated == 0, $"16 held scenes of 7 and 9 MB allocated {allocated / 1024} KB of copy arrays after the warm-up");
    }

    /// <summary>F8 (PERF held scenes): a scene copied into an array the pool kept counts its bytes as reused and makes no
    /// array; a scene larger than every kept array makes one, counted with its size.</summary>
    [Fact]
    public void TheHeldScenesLineCountsCopyArraysMadeAndReused()
    {
        List<DrawCommand> draws = [LargeDraw(3u << 20)];
        TakeAndRelease(draws, out _); // warm: the pool keeps an array of at least 4 MB
        long made = GeometrySnapshot.NewArrays, madeBytes = GeometrySnapshot.NewArrayBytes, reused = GeometrySnapshot.ReusedBytes;
        TakeAndRelease(draws, out _);
        Assert.Equal(made, GeometrySnapshot.NewArrays);
        Assert.Equal(madeBytes, GeometrySnapshot.NewArrayBytes);
        Assert.True(GeometrySnapshot.ReusedBytes - reused >= 3 << 20, $"reused {GeometrySnapshot.ReusedBytes - reused} bytes");

        List<DrawCommand> larger = [LargeDraw(40u << 20)]; // larger than any array a test kept
        TakeAndRelease(larger, out _);
        Assert.Equal(made + 1, GeometrySnapshot.NewArrays);
        Assert.Equal(madeBytes + (64 << 20), GeometrySnapshot.NewArrayBytes); // 40 MB rounded up to a power of two
        Assert.Contains($"copy arrays made {GeometrySnapshot.NewArrays} (", GeometrySnapshot.PoolText());
        Assert.Contains("best fit, kept", GeometrySnapshot.PoolText());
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
