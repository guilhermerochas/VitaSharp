using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Memory;

namespace VitaSharp.Tests;

/// <summary>
/// VITASHARP_GXM_HELD_PAGES=1: the geometry copy of a held scene starts from the copy an earlier scene left in the pool
/// and copies only the pages written since (FIFA 13 on the phone: 7.8 MB per held scene, 95 % of it the bytes of the
/// scene before). Whatever wrote the memory, and whenever the dirty pages were swept around the write, the draws read the
/// bytes a whole copy would hold. The renderer sweeps the marks every frame; here the tests do.
/// </summary>
[Collection("guest")]
public sealed class GeometrySnapshotDeltaTests : IDisposable
{
    private const uint Page = GuestMemory.PageSize;
    private const ushort Stride = 16;
    private readonly HleHarness _h;
    private readonly bool _pageCopies = GeometrySnapshot.PageCopies;

    public GeometrySnapshotDeltaTests(GuestMemoryFixture fixture)
    {
        GeometrySnapshot.PageCopies = true; // before the harness writes guest memory, as at the emulator's start
        _h = new HleHarness(fixture, "geometry-snapshot-delta");
    }

    public void Dispose()
    {
        _h.Dispose();
        GeometrySnapshot.PageCopies = _pageCopies;
    }

    private static readonly GxmVertexProgram s_program = new()
    {
        Handle = 0xDE17A,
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

    /// <summary>Page-aligned guest memory holding <paramref name="seed"/>'s pattern.</summary>
    private uint Buffer(uint pages, uint seed)
    {
        uint block = _h.Alloc((pages + 1) * Page);
        uint buffer = (block + Page - 1) & ~(Page - 1);
        for (uint offset = 0; offset < pages * Page; offset += 4)
        {
            GuestMemory.Write(buffer + offset, (seed * 0x01000193u) ^ offset);
        }

        return buffer;
    }

    /// <summary>A draw whose copied range is [<paramref name="vertices"/>, + <paramref name="bytes"/>) (and its own
    /// indices): 32-bit indices 0 and the last vertex, with the 32 bytes the snapshot reads from that vertex on.</summary>
    private DrawCommand Draw(uint vertices, uint bytes)
    {
        uint indices = _h.Alloc(4 * Page) + 2 * Page; // away from other ranges: never merged with one
        GuestMemory.Write(indices, 0u);
        GuestMemory.Write(indices + 4, (bytes - 32) / Stride);
        var draw = new DrawCommand { VertexProgram = s_program, IndexAddress = indices, IndexCount = 2, Index32 = true };
        draw.Streams[0] = vertices;
        return draw;
    }

    /// <summary>Two sweeps: the writes up to here are older than the grace of any copy made from now on.</summary>
    private static void Settle()
    {
        DirtyPages.Sweep();
        DirtyPages.Sweep();
    }

    private static void Release(GeometrySnapshot snapshot, List<DrawCommand> scene)
    {
        foreach (DrawCommand draw in scene)
        {
            draw.Geometry = null;
            snapshot.Release();
        }
    }

    /// <summary>A held scene: kicked, its copy compared with guest memory (what a whole copy holds), its draws run.
    /// Returns the bytes copied.</summary>
    private static long Kick(List<DrawCommand> scene)
    {
        long before = GeometrySnapshot.CopiedBytes;
        GeometrySnapshot snapshot = GeometrySnapshot.Take(scene)!;
        long copied = GeometrySnapshot.CopiedBytes - before;
        AssertWhole(snapshot, scene);
        Release(snapshot, scene);
        return copied;
    }

    private static void AssertWhole(GeometrySnapshot snapshot, List<DrawCommand> scene)
    {
        foreach (DrawCommand draw in scene)
        {
            Assert.True(snapshot.TryGet(draw.IndexAddress, 8, out ReadOnlySpan<byte> indices));
            Assert.True(indices.SequenceEqual(GuestMemory.ReadSpan(draw.IndexAddress, 8)), "the indices are not the kick's");
            int length = (int)(GuestMemory.Read<uint>(draw.IndexAddress + 4) * Stride) + 32;
            Assert.True(snapshot.TryGet(draw.Streams[0], length, out ReadOnlySpan<byte> vertices));
            int same = vertices.CommonPrefixLength(GuestMemory.ReadSpan(draw.Streams[0], length));
            Assert.True(same == length, $"the copy differs from guest memory at byte 0x{same:X} of 0x{length:X}");
        }
    }

    [Fact]
    public void OnlyTheWrittenPagesOfAHeldSceneAreCopiedAgain()
    {
        uint buffer = Buffer(64, 1);
        List<DrawCommand> scene = [Draw(buffer, 64 * Page)];
        Settle();
        long first = Kick(scene);
        Assert.True(first >= 64 * Page, $"the first held scene copied {first} bytes");
        DirtyPages.Sweep();
        GuestMemory.Fill(buffer + 20 * Page + 64, 0x5A, 1024);
        long second = Kick(scene);
        Assert.True(second <= 3 * Page, $"one page of 64 written: {second / 1024} KB copied, the first scene {first / 1024} KB");
        Assert.True(second >= Page);
        Settle();
        Kick(scene); // the write is as recent as the copy before (one sweep of grace)
        Settle();
        Assert.Equal(0, Kick(scene));
    }
}
