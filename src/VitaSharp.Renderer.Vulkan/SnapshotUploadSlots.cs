using Buffer = Silk.NET.Vulkan.Buffer;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// Where the copied ranges of the held scene being drawn were uploaded in the current frame slot (VITASHARP_SNAPSHOT_SLOTS,
/// VulkanRenderer.VertexCache.cs). Every draw of a held scene uploaded its own indices and vertices from the scene's
/// snapshot, so draws sharing a mesh or a vertex pool uploaded the same bytes again (FIFA 13 on the phone: ~4-9 MB a frame
/// on the GPU worker). A range is now uploaded once and later draws bind it at their offset, as the stream buffers of
/// Dolphin's VertexManager and Ryujinx's buffer cache hand out one upload to every draw that reads it. Entries live while
/// the snapshot object, the count of snapshots taken (<see cref="Core.Gpu.GeometrySnapshot.Taken"/>: a snapshot object is
/// only filled again by a later kick, which counts) and the frame slot's upload ring (the renderer's frame serial,
/// bumped when a slot is reset) are all the same; a change of any forgets them all. A kick of another scene while the
/// worker draws this one forgets them too: the next draws upload their range again (correct, one more copy).
/// </summary>
internal sealed class SnapshotUploadSlots
{
    private object? _owner;
    private long _stamp = -1;
    private long _serial = -1;
    private int _mark = 1;
    private Buffer[] _buffers = new Buffer[64];
    private ulong[] _offsets = new ulong[64];
    private int[] _marks = new int[64];

    /// <summary>Range <paramref name="index"/> of the snapshot <paramref name="owner"/>, filled when
    /// <paramref name="stamp"/> snapshots had been taken, uploaded in the frame <paramref name="serial"/>: the buffer and the
    /// offset of the range's first byte.</summary>
    public bool TryGet(object owner, long stamp, long serial, int index, out Buffer buffer, out ulong offset)
    {
        if (!ReferenceEquals(owner, _owner) || stamp != _stamp || serial != _serial)
        {
            _owner = owner;
            _stamp = stamp;
            _serial = serial;
            _mark++;
        }

        if (index < 0 && (uint)index < (uint)_marks.Length && _marks[index] == _mark)
        {
            buffer = _buffers[index];
            offset = _offsets[index];
            return true;
        }

        buffer = default;
        offset = 0;
        return false;
    }

    /// <summary>Notes the upload of range <paramref name="index"/> of the snapshot and frame of the last <see cref="TryGet"/>.</summary>
    public void Put(int index, Buffer buffer, ulong offset)
    {
        if (index < 0)
        {
            return;
        }

        if (index >= _marks.Length)
        {
            int length = (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)index + 1);
            Array.Resize(ref _buffers, length);
            Array.Resize(ref _offsets, length);
            Array.Resize(ref _marks, length);
        }

        _buffers[index] = buffer;
        _offsets[index] = offset;
        _marks[index] = _mark;
    }

    /// <summary>The offset of the range's first byte in a block uploaded at <paramref name="blockOffset"/> (aligned to
    /// <paramref name="align"/>): the range's guest start modulo <paramref name="align"/>, so every address in the range
    /// keeps its guest alignment up to <paramref name="align"/> bytes (an index buffer's 2 or 4).</summary>
    public static ulong RangeOffset(ulong blockOffset, uint rangeStart, ulong align) => blockOffset + (rangeStart & (align - 1));
}
