using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Memory;

namespace VitaSharp.Tests;

/// <summary>
/// The geometry copy of a held scene at its kick (GeometrySnapshot.Take, sceGxmEndScene while the GPU worker waits for
/// a display release) copies only what the game wrote since an earlier copy. FIFA 13 in a match (Android, 11/12):
/// ~8 MB per held scene, 3.2 MB a frame, the stadium's and players' static vertex buffers copied again at every held
/// scene, part of sceGxmEndScene's 3.27 ms a frame. On the console nothing is copied: the vertex phase reads guest
/// memory when the scene is kicked. A range no page of which was written since an earlier snapshot copied it is served
/// from that copy; a written page is copied again; and every draw still reads the bytes of its own kick, also when the
/// game rewrites the memory right after (vita2d resets its vertex pool every frame: the reason for the snapshot).
/// The copy by page (VITASHARP_GXM_HELD_PAGES=1) does not sweep the dirty pages itself: the renderer does, every frame,
/// and here each kick (<see cref="Take"/>).
/// </summary>
[Collection("guest")]
public sealed class GeometrySnapshotReuseTests(GuestMemoryFixture fixture) : IDisposable
{
    private const int IndicesPerDraw = 6;
    private const int VerticesPerDraw = 4;
    private const ushort Stride = 16;
    private readonly bool _pageCopies = TurnOn();
    private readonly HleHarness _h = new(fixture, "geometry-snapshot-reuse");

    private static bool TurnOn()
    {
        bool before = GeometrySnapshot.PageCopies;
        GeometrySnapshot.PageCopies = true;
        return before;
    }

    public void Dispose()
    {
        _h.Dispose();
        GeometrySnapshot.PageCopies = _pageCopies;
    }

    private static readonly GxmVertexProgram s_program = new()
    {
        Handle = 0x5678,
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

    /// <summary><paramref name="count"/> draws, each with its own index buffer and its vertex stream 256 bytes after it,
    /// 64 KB apart (one range per draw).</summary>
    private List<DrawCommand> Draws(int count, byte fill)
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

            GuestMemory.Fill(vertices, (byte)(fill + i), VerticesPerDraw * Stride + 64);
            var draw = new DrawCommand { VertexProgram = s_program, IndexAddress = indices, IndexCount = IndicesPerDraw };
            draw.Streams[0] = vertices;
            draws.Add(draw);
        }

        return draws;
    }

    private static void ReleaseAll(GeometrySnapshot snapshot, List<DrawCommand> draws)
    {
        foreach (DrawCommand draw in draws)
        {
            draw.Geometry = null;
            snapshot.Release();
        }
    }

    private static GeometrySnapshot Take(List<DrawCommand> draws)
    {
        DirtyPages.Sweep();
        return GeometrySnapshot.Take(draws)!;
    }

    /// <summary>Takes and releases a snapshot of <paramref name="draws"/>; returns the bytes it copied.</summary>
    private static long Kick(List<DrawCommand> draws)
    {
        long before = GeometrySnapshot.CopiedBytes;
        GeometrySnapshot snapshot = Take(draws);
        AssertServesGuestMemory(snapshot, draws);
        ReleaseAll(snapshot, draws);
        return GeometrySnapshot.CopiedBytes - before;
    }

    /// <summary>The snapshot serves every draw's indices and vertices with the bytes guest memory has now (the kick's).</summary>
    private static void AssertServesGuestMemory(GeometrySnapshot snapshot, List<DrawCommand> draws)
    {
        foreach (DrawCommand draw in draws)
        {
            Assert.True(snapshot.TryGet(draw.IndexAddress, IndicesPerDraw * 2, out ReadOnlySpan<byte> indices));
            Assert.True(indices.SequenceEqual(GuestMemory.ReadSpan(draw.IndexAddress, IndicesPerDraw * 2)));
            Assert.True(snapshot.TryGet(draw.Streams[0], VerticesPerDraw * Stride, out ReadOnlySpan<byte> vertices));
            Assert.True(vertices.SequenceEqual(GuestMemory.ReadSpan(draw.Streams[0], VerticesPerDraw * Stride)));
        }
    }

    [Fact]
    public void StaticGeometryOfHeldScenesIsNotCopiedAgain()
    {
        List<DrawCommand> draws = Draws(8, 0x10);
        long first = Kick(draws);
        Kick(draws); // the writes that made the buffers are as recent as the first copy (one sweep of grace)
        long third = Kick(draws);
        long fourth = Kick(draws);
        Assert.True(first > 0);
        Assert.True(third == 0, $"the third kick of an unchanged scene copied {third} bytes (the first: {first})");
        Assert.Equal(0, fourth);
    }

    /// <summary>Two held scenes a frame (a shadow pass and the main pass): each one's static geometry is copied once.</summary>
    [Fact]
    public void TwoAlternatingScenesAreEachCopiedOnce()
    {
        List<DrawCommand> shadow = Draws(4, 0x30);
        List<DrawCommand> main = Draws(6, 0x50);
        long late = 0;
        for (int frame = 0; frame < 6; frame++)
        {
            long copied = Kick(shadow) + Kick(main);
            if (frame >= 2)
            {
                late += copied;
            }
        }

        Assert.True(late == 0, $"frames 2-5 copied {late} bytes of unchanged geometry");
    }

    [Fact]
    public void AVertexBufferWrittenBetweenKicksIsCopiedAgain()
    {
        List<DrawCommand> draws = Draws(8, 0x70);
        long whole = Kick(draws);
        Kick(draws);
        Kick(draws);
        GuestMemory.Fill(draws[3].Streams[0], 0xC3, VerticesPerDraw * Stride); // the game updates one draw's vertices
        long before = GeometrySnapshot.CopiedBytes;
        GeometrySnapshot snapshot = Take(draws);
        long copied = GeometrySnapshot.CopiedBytes - before;
        try
        {
            AssertServesGuestMemory(snapshot, draws);
            Assert.True(snapshot.TryGet(draws[3].Streams[0], Stride, out ReadOnlySpan<byte> vertex));
            Assert.Equal(0xC3, vertex[0]);
            Assert.True(copied > 0, "the written range was not copied again");
            Assert.True(copied < whole, $"one draw written, {copied} of the scene's {whole} bytes copied");
        }
        finally
        {
            ReleaseAll(snapshot, draws);
        }
    }

    /// <summary>The reason for the snapshot: a draw reads the bytes of its kick, also when served from an earlier copy
    /// and the game rewrites the memory before the worker runs it; the next kick sees the new bytes.</summary>
    [Fact]
    public void ADrawReadsTheBytesOfItsKickWhenTheGameRewritesThemAfter()
    {
        List<DrawCommand> draws = Draws(4, 0x90);
        Kick(draws);
        Kick(draws);
        GeometrySnapshot held = Take(draws);
        try
        {
            GuestMemory.Fill(draws[1].Streams[0], 0xEE, VerticesPerDraw * Stride); // vita2d: the pool is reset
            GuestMemory.Write(draws[2].IndexAddress, (ushort)3);
            Assert.True(held.TryGet(draws[1].Streams[0], Stride, out ReadOnlySpan<byte> vertex));
            Assert.Equal(0x91, vertex[0]);
            Assert.True(held.TryGet(draws[2].IndexAddress, 2, out ReadOnlySpan<byte> index));
            Assert.Equal(0, index[0]);
        }
        finally
        {
            ReleaseAll(held, draws);
        }

        GeometrySnapshot next = Take(draws);
        try
        {
            AssertServesGuestMemory(next, draws);
            Assert.True(next.TryGet(draws[1].Streams[0], Stride, out ReadOnlySpan<byte> rewritten));
            Assert.Equal(0xEE, rewritten[0]);
        }
        finally
        {
            ReleaseAll(next, draws);
        }
    }

    /// <summary>Indices rewritten to reach further into the vertex buffer: the new range is served whole.</summary>
    [Fact]
    public void IndicesReachingFurtherAreServedWhole()
    {
        List<DrawCommand> draws = Draws(2, 0xB0);
        Kick(draws);
        Kick(draws);
        Kick(draws);
        uint far = 40;
        GuestMemory.Fill(draws[0].Streams[0] + far * Stride, 0xAB, Stride);
        GuestMemory.Write(draws[0].IndexAddress + 2, (ushort)far);
        GeometrySnapshot snapshot = Take(draws);
        try
        {
            Assert.True(snapshot.TryGet(draws[0].Streams[0] + far * Stride, Stride, out ReadOnlySpan<byte> vertex));
            Assert.Equal(0xAB, vertex[0]);
            AssertServesGuestMemory(snapshot, draws);
        }
        finally
        {
            ReleaseAll(snapshot, draws);
        }
    }
}
