using Silk.NET.Vulkan;
using VitaSharp.Core.Memory;
using Buffer = Silk.NET.Vulkan.Buffer;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// VITASHARP_MEASURE_GEOMETRY_ONCE=1, a measurement only (the picture is wrong: what moves stays where it was first
/// drawn): every vertex and index range is uploaded the first time a draw reads it and never again. The GPU worker's
/// time against the same scene without the key is the most that keeping unchanged geometry on the GPU can save.
/// </summary>
public sealed unsafe partial class VulkanRenderer
{
    private static readonly bool s_geometryOnce = Environment.GetEnvironmentVariable(Core.Util.EnvVars.MeasureGeometryOnce) == "1";

    public bool GeometryOnce => s_geometryOnce;

    private const ulong OnceChunkBytes = 32ul << 20;
    /// <summary>Left free at the end of a chunk: an old index may point past the end of its vertices.</summary>
    private const ulong OnceChunkTail = 2ul << 20;
    private const int OnceMaxChunks = 12;
    private readonly Dictionary<(uint Address, uint Length, int Space), (Buffer Buffer, ulong Offset)> _onceRanges = [];
    private readonly List<(Buffer Buffer, DeviceMemory Memory, nint Pointer)> _onceChunks = [];
    private ulong _onceUsed;
    private long _onceHitBytes, _onceMissBytes, _onceFullBytes;

    private bool TryUploadOnce(uint address, uint length, out Buffer buffer, out ulong offset)
    {
        (uint Address, uint Length, int Space) key = (address, length, SpaceIdOf(address));
        if (_onceRanges.TryGetValue(key, out (Buffer Buffer, ulong Offset) kept))
        {
            _onceHitBytes += length;
            (buffer, offset) = kept;
            return true;
        }

        (buffer, offset) = (default, 0);
        ulong start = ((_onceUsed + 255) & ~255ul) + (address & 255);
        if (_onceChunks.Count == 0 || start + length > OnceChunkBytes - OnceChunkTail)
        {
            if (_onceChunks.Count == OnceMaxChunks || length > OnceChunkBytes - OnceChunkTail - 512)
            {
                _onceFullBytes += length;
                return false;
            }

            _onceChunks.Add(_core.CreateHostBuffer(OnceChunkBytes, BufferUsageFlags.VertexBufferBit | BufferUsageFlags.IndexBufferBit, MemCat.UploadRing));
            start = address & 255;
        }

        (Buffer Buffer, DeviceMemory Memory, nint Pointer) chunk = _onceChunks[^1];
        Core.Util.FastCopy.Copy(GuestMemory.ReadSpan(address, (int)length), new Span<byte>((void*)(chunk.Pointer + (nint)start), (int)length));
        _onceUsed = start + length;
        _onceMissBytes += length;
        (buffer, offset) = (chunk.Buffer, start);
        _onceRanges[key] = (buffer, offset);
        return true;
    }

    private string GeometryOnceReport() => s_geometryOnce
        ? $"; MEASURE geometry once: {_onceRanges.Count} ranges in {_onceChunks.Count} chunks, {_onceHitBytes >> 20} MB not uploaded again, {_onceMissBytes >> 20} MB uploaded, {_onceFullBytes >> 20} MB past the limit"
        : "";
}
