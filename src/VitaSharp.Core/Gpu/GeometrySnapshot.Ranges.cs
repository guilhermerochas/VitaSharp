namespace VitaSharp.Core.Gpu;

/// <summary>
/// What a renderer needs to upload a held scene's geometry once (VulkanRenderer.VertexCache.cs, VITASHARP_SNAPSHOT_SLOTS):
/// which copied range a draw reads from. A snapshot object is reused by a later kick once its draws ran, so the object
/// alone does not tell two scenes apart: together with <see cref="Taken"/> (every kick that fills one counts) it does.
/// </summary>
public sealed partial class GeometrySnapshot
{
    /// <summary>The copied range holding all of [<paramref name="addr"/>, +<paramref name="length"/>): its index in this
    /// snapshot, its guest start address and its whole copy. False when no single range holds it.</summary>
    public bool TryGetRange(uint addr, long length, out int index, out uint start, out ReadOnlySpan<byte> range)
    {
        ulong end = (ulong)addr + (ulong)Math.Max(length, 0);
        int lo = 0;
        int hi = _count - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            if (_starts[mid] > addr)
            {
                hi = mid - 1;
            }
            else if (_ends[mid] <= addr)
            {
                lo = mid + 1;
            }
            else
            {
                if (end > _ends[mid] || !TryGet(_starts[mid], _ends[mid] - _starts[mid], out range))
                {
                    break;
                }

                index = mid;
                start = _starts[mid];
                return true;
            }
        }

        index = -1;
        start = 0;
        range = default;
        return false;
    }
}
