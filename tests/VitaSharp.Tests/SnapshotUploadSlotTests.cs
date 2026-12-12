using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Memory;
using VitaSharp.Renderer.Vulkan;
using Buffer = Silk.NET.Vulkan.Buffer;

namespace VitaSharp.Tests;

/// <summary>
/// A held scene's geometry is uploaded once per copied range and frame slot (VITASHARP_SNAPSHOT_SLOTS,
/// VulkanRenderer.VertexCache.cs): every draw of a held scene uploaded its own bytes from the scene's snapshot, so the
/// draws sharing a vertex pool or a mesh uploaded it again and again (FIFA 13 on the phone, ~4-9 MB a frame on the GPU
/// worker). The table of uploaded ranges hits for the same snapshot and frame slot only; a reused snapshot object has a
/// new stamp, so a later scene never binds an earlier scene's upload.
/// </summary>
[Collection("guest")]
public sealed class SnapshotUploadSlotTests(GuestMemoryFixture fixture) : IDisposable
{
    private const ushort Stride = 16;
    private readonly HleHarness _h = new(fixture, "snapshot-upload-slots");
    private static readonly object s_sceneA = new(), s_sceneB = new();

    public void Dispose() => _h.Dispose();

    private static readonly GxmVertexProgram s_program = new()
    {
        Handle = 0x1235,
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

    /// <summary>Two draws reading parts of one vertex pool (indices 0-3 and 4-7) with one shared index buffer.</summary>
    private List<DrawCommand> SharedPoolDraws(out uint pool)
    {
        uint indices = _h.Alloc(0x10000);
        pool = indices + 0x100;
        for (int k = 0; k < 6; k++)
        {
            GuestMemory.Write(indices + (uint)k * 2, (ushort)(k % 4));
        }

        GuestMemory.Fill(pool, 0x5A, 8 * Stride + 64);
        var first = new DrawCommand { VertexProgram = s_program, IndexAddress = indices, IndexCount = 6 };
        first.Streams[0] = pool;
        var second = new DrawCommand { VertexProgram = s_program, IndexAddress = indices, IndexCount = 6 };
        second.Streams[0] = pool + 4 * Stride;
        return [first, second];
    }

    private static void Release(GeometrySnapshot snapshot, List<DrawCommand> draws)
    {
        foreach (DrawCommand draw in draws)
        {
            draw.Geometry = null;
            snapshot.Release();
        }
    }

    [Fact]
    public void TheSecondDrawOfASnapshotBindsTheRangeTheFirstUploaded()
    {
        var table = new SnapshotUploadSlots();
        var ring = new Buffer(0x77);
        Assert.False(table.TryGet(s_sceneA, stamp: 5, serial: 9, index: 0, out _, out _));
        table.Put(0, ring, 0x1100);
        Assert.True(table.TryGet(s_sceneA, 5, 9, 0, out Buffer buffer, out ulong offset), "the second draw of the scene uploaded the range again");
        Assert.Equal(ring.Handle, buffer.Handle);
        Assert.Equal(0x1100ul, offset);
        Assert.False(table.TryGet(s_sceneA, 5, 9, 1, out _, out _)); // another range of the same scene: not uploaded yet
    }

    [Fact]
    public void ANewFrameSlotOrANewSnapshotUploadsAgain()
    {
        var table = new SnapshotUploadSlots();
        Assert.False(table.TryGet(s_sceneA, 5, 9, 0, out _, out _));
        table.Put(0, new Buffer(0x77), 0x1100);
        Assert.False(table.TryGet(s_sceneA, 5, 10, 0, out _, out _)); // the frame slot's ring was reset
        table.Put(0, new Buffer(0x78), 0x40);
        Assert.False(table.TryGet(s_sceneA, 6, 10, 0, out _, out _)); // the object filled by a later kick
        table.Put(0, new Buffer(0x7A), 0x40);
        Assert.False(table.TryGet(s_sceneB, 6, 10, 0, out _, out _)); // another snapshot drawn after it, no kick between
        table.Put(200, new Buffer(0x79), 0x80); // a scene with many ranges: the table grows
        Assert.True(table.TryGet(s_sceneB, 6, 10, 200, out Buffer buffer, out _));
        Assert.Equal(0x79ul, buffer.Handle);
    }

    [Fact]
    public void ARangeKeepsTheGuestAlignmentOfItsAddresses()
    {
        Assert.Equal(0x1000ul + 0x48, SnapshotUploadSlots.RangeOffset(0x1000, 0x8100_0048u, 256));
        Assert.Equal(0ul, (SnapshotUploadSlots.RangeOffset(0x1000, 0x8100_0046u, 256) + 2) % 4); // address +2 of a 2-aligned start is 4-aligned in the ring too
    }

    [Fact]
    public void AReusedSnapshotObjectCountsAsANewTakeAndItsRangesHoldTheDraws()
    {
        List<DrawCommand> draws = SharedPoolDraws(out uint pool);
        GeometrySnapshot first = GeometrySnapshot.Take(draws)!;
        long firstTaken = GeometrySnapshot.Taken;
        Assert.True(first.TryGetRange(pool + 4 * Stride, 4 * Stride, out int index, out uint start, out ReadOnlySpan<byte> range));
        Assert.True(start <= pool && start + range.Length >= pool + 8 * Stride, "the range holding the second draw's vertices does not hold the pool");
        Assert.True(first.TryGetRange(pool, 4 * Stride, out int sameIndex, out uint sameStart, out _));
        Assert.Equal(index, sameIndex); // both draws read one range: uploaded once
        Assert.Equal(start, sameStart);
        Release(first, draws);
        GeometrySnapshot second = GeometrySnapshot.Take(draws)!;
        Assert.True(GeometrySnapshot.Taken > firstTaken, "filling a reused snapshot object again did not count as a new take");
        Release(second, draws);
    }

    [Fact]
    public void SnapshotSlotsAreOnByDefaultOnThePhoneOnly()
    {
        Assert.True(GpuWorkerDefaults.SnapshotSlots(null, phone: true));
        Assert.False(GpuWorkerDefaults.SnapshotSlots(null, phone: false)); // the desktop keeps the old path
        Assert.False(GpuWorkerDefaults.SnapshotSlots("0", phone: true)); // the A/B variant on the phone
        Assert.True(GpuWorkerDefaults.SnapshotSlots("1", phone: false));
    }
}
