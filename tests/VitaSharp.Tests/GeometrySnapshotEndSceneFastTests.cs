using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Memory;

namespace VitaSharp.Tests;

/// <summary>
/// The copy by page (<see cref="GeometrySnapshot.PageCopies"/>): the held scenes' geometry snapshot keeps the unchanged pages of an earlier copy. Every draw
/// reads the same bytes as with the switch off (every range copied whole), in a stream of kicks where the game rewrites
/// vertices and indices between and after them; the vector scan finds the same lowest and highest index; with the switch
/// off every kick copies everything.
/// </summary>
[Collection("guest")]
public sealed class GeometrySnapshotEndSceneFastTests(GuestMemoryFixture fixture) : IDisposable
{
    private const ushort Stride = 16;
    private readonly HleHarness _h = new(fixture, "geometry-snapshot-fast");
    private readonly bool _pageCopies = GeometrySnapshot.PageCopies;

    public void Dispose()
    {
        _h.Dispose();
        GeometrySnapshot.PageCopies = _pageCopies;
    }

    private static readonly GxmVertexProgram s_program = new()
    {
        Handle = 0x9ABC,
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

    /// <summary>Draws over shared buffers: 16-bit and 32-bit indices, neighbouring draws merged into one range.</summary>
    private List<DrawCommand> Scene(int draws, uint seed)
    {
        var rng = new Random((int)seed);
        var list = new List<DrawCommand>(draws);
        uint vertices = _h.Alloc(0x8000);
        GuestMemory.Fill(vertices, (byte)seed, 0x8000);
        for (int i = 0; i < draws; i++)
        {
            bool index32 = i % 3 == 2;
            int count = 3 + rng.Next(60);
            uint indices = _h.Alloc((uint)count * 4 + 16);
            for (int k = 0; k < count; k++)
            {
                uint index = (uint)rng.Next(1000);
                if (index32)
                {
                    GuestMemory.Write(indices + (uint)k * 4, index);
                }
                else
                {
                    GuestMemory.Write(indices + (uint)k * 2, (ushort)index);
                }
            }

            var draw = new DrawCommand { VertexProgram = s_program, IndexAddress = indices, IndexCount = (uint)count, Index32 = index32 };
            draw.Streams[0] = vertices;
            list.Add(draw);
        }

        return list;
    }

    /// <summary>What every draw of <paramref name="scene"/> reads from a snapshot (its indices, then its vertices from the
    /// lowest index to the highest).</summary>
    private static byte[] ReadThrough(GeometrySnapshot snapshot, List<DrawCommand> scene)
    {
        var bytes = new List<byte>();
        foreach (DrawCommand draw in scene)
        {
            int indexBytes = (int)draw.IndexCount * (draw.Index32 ? 4 : 2);
            Assert.True(snapshot.TryGet(draw.IndexAddress, indexBytes, out ReadOnlySpan<byte> indices));
            bytes.AddRange(indices.ToArray());
            uint min = uint.MaxValue, max = 0;
            for (int k = 0; k < draw.IndexCount; k++)
            {
                uint index = draw.Index32 ? BitConverter.ToUInt32(indices.Slice(k * 4, 4)) : BitConverter.ToUInt16(indices.Slice(k * 2, 2));
                min = Math.Min(min, index);
                max = Math.Max(max, index);
            }

            Assert.True(snapshot.TryGet(draw.Streams[0] + min * Stride, (max - min + 1) * Stride, out ReadOnlySpan<byte> vertices));
            bytes.AddRange(vertices.ToArray());
        }

        return bytes.ToArray();
    }

    /// <summary>What a whole copy made now serves the same reads: guest memory itself.</summary>
    private static byte[] ReadMemory(List<DrawCommand> scene)
    {
        var bytes = new List<byte>();
        foreach (DrawCommand draw in scene)
        {
            int indexBytes = (int)draw.IndexCount * (draw.Index32 ? 4 : 2);
            ReadOnlySpan<byte> indices = GuestMemory.ReadSpan(draw.IndexAddress, indexBytes);
            bytes.AddRange(indices.ToArray());
            uint min = uint.MaxValue, max = 0;
            for (int k = 0; k < draw.IndexCount; k++)
            {
                uint index = draw.Index32 ? BitConverter.ToUInt32(indices.Slice(k * 4, 4)) : BitConverter.ToUInt16(indices.Slice(k * 2, 2));
                min = Math.Min(min, index);
                max = Math.Max(max, index);
            }

            bytes.AddRange(GuestMemory.ReadSpan(draw.Streams[0] + min * Stride, (int)((max - min + 1) * Stride)).ToArray());
        }

        return bytes.ToArray();
    }

    /// <summary>
    /// Ten frames of two held scenes over the same buffers, the game writing between and after the kicks (a vertex
    /// here, an index there, every third frame nothing): each kick's draws read, with the fast path, exactly what a
    /// whole copy holds, also after the game rewrote the memory behind the snapshot.
    /// </summary>
    [Fact]
    public void DrawsReadTheSameBytesAsTheOldPathWhileTheGameRewrites()
    {
        GeometrySnapshot.PageCopies = true;
        long kept = GeometrySnapshot.KeptBytes;
        List<DrawCommand> first = Scene(12, 7);
        List<DrawCommand> second = Scene(9, 11);
        var rng = new Random(3);
        var frames = new System.Text.StringBuilder();
        for (int frame = 0; frame < 10; frame++)
        {
            foreach (List<DrawCommand> scene in new[] { first, second })
            {
                DirtyPages.Sweep();
                GeometrySnapshot fast = GeometrySnapshot.Take(scene)!;
                byte[] whole = ReadMemory(scene);
                frames.Append($" [{frame}: kept {GeometrySnapshot.KeptBytes - kept}, written {GeometrySnapshot.WrittenBytes}, handed out {GeometrySnapshot.HandedOutBytes}, unmatched {GeometrySnapshot.UnmatchedBytes}]");
                Assert.Equal(whole, ReadThrough(fast, scene));
                if (frame % 3 != 2)
                {
                    DrawCommand draw = scene[rng.Next(scene.Count)];
                    GuestMemory.Write(draw.Streams[0] + (uint)rng.Next(900) * Stride, (uint)rng.Next());
                    GuestMemory.Write(draw.IndexAddress, draw.Index32 ? (uint)rng.Next(1000) : (ushort)rng.Next(1000));
                }

                // the game rewrote memory after the kick: the snapshot still serves the kick's bytes
                Assert.Equal(whole, ReadThrough(fast, scene));
                foreach (DrawCommand draw in scene)
                {
                    draw.Geometry = null;
                    fast.Release();
                }
            }
        }

        Assert.True(GeometrySnapshot.KeptBytes > kept, $"nothing was kept: the frames did not test the copy by page:{frames}");
    }

    [Fact]
    public void TheOldPathCopiesEveryKick()
    {
        GeometrySnapshot.PageCopies = false;
        List<DrawCommand> scene = Scene(4, 5);
        for (int kick = 0; kick < 4; kick++)
        {
            long before = GeometrySnapshot.CopiedBytes, kept = GeometrySnapshot.KeptBytes;
            GeometrySnapshot snapshot = GeometrySnapshot.Take(scene)!;
            Assert.True(GeometrySnapshot.CopiedBytes > before);
            Assert.Equal(kept, GeometrySnapshot.KeptBytes);
            foreach (DrawCommand draw in scene)
            {
                draw.Geometry = null;
                snapshot.Release();
            }
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(33)]
    [InlineData(1000)]
    public void TheVectorScanFindsTheSameLowestAndHighestIndex(int length)
    {
        var rng = new Random(length);
        ushort[] small = new ushort[length];
        uint[] large = new uint[length];
        for (int i = 0; i < length; i++)
        {
            small[i] = (ushort)rng.Next(1, 65535);
            large[i] = (uint)rng.NextInt64(1, uint.MaxValue);
        }

        small[rng.Next(length)] = 65535; // the extremes anywhere, also in the scalar tail
        large[length - 1] = uint.MaxValue;
        Assert.Equal((small.Min(), small.Max()), GeometrySnapshot.MinMax<ushort>(small));
        Assert.Equal((large.Min(), large.Max()), GeometrySnapshot.MinMax<uint>(large));
    }
}
