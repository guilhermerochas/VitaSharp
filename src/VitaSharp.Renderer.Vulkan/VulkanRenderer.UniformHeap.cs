using Silk.NET.Vulkan;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm.Shader;
using Buffer = Silk.NET.Vulkan.Buffer;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// The uniform arena's chunks live in one host-visible buffer of the renderer: a draw's uniform blocks are bound where
/// the guest side wrote them (dynamic offsets), instead of being copied into the upload ring on the GPU worker (most
/// of F1 2011's ~15 MB of uploads per race frame). A recorded frame holds a reference on each chunk it reads until
/// its fence retires; with the heap full, chunks are managed memory again and their blocks are copied as before.
/// </summary>
public sealed unsafe partial class VulkanRenderer
{
    private const int UniformHeapChunks = 48;

    private sealed class UniformHeap(Buffer buffer, DeviceMemory memory, nint ptr) : IUniformHeap
    {
        public readonly Buffer Buffer = buffer;
        public readonly DeviceMemory Memory = memory;
        private int _next;

        public nint Alloc(out int id)
        {
            id = _next;
            if (_next >= UniformHeapChunks)
            {
                return 0;
            }

            _next++;
            return ptr + (nint)id * UniformArena.ChunkSize;
        }
    }

    private UniformHeap? _uniformHeap;
    /// <summary>Statistics (PERF sync): draws whose uniform blocks were bound in the heap / copied into the ring.</summary>
    private long _statUniformInHeap, _statUniformCopied;

    private void CreateUniformHeap()
    {
        (Buffer b, DeviceMemory m, nint p) = _core.CreateHostBuffer((ulong)UniformHeapChunks * UniformArena.ChunkSize, BufferUsageFlags.StorageBufferBit, MemCat.UploadRing);
        _uniformHeap = new UniformHeap(b, m, p);
        UniformArena.Attach(_uniformHeap, (int)Math.Max(_core.Properties.Limits.MinStorageBufferOffsetAlignment, 16));
    }

    private void DestroyUniformHeap()
    {
        if (_uniformHeap is not { } h)
        {
            return;
        }

        UniformArena.Detach(h);
        _core.DestroyBuffer(h.Buffer, h.Memory);
        _uniformHeap = null;
    }

    /// <summary>The draw's uniform bindings 0/1: in place in the uniform heap, else copied into the upload ring.</summary>
    private void DrawUniformInfos(DrawCommand d, DescriptorBufferInfo* infos)
    {
        if (_generatorOptions.SplitUniformSlots)
        {
            SplitInfos(d, infos + 4);
        }

        if (d.ReusedVertexBlock != null || d.ReusedFragmentBlock != null)
        {
            infos[0] = BlockInfo(d.ReusedVertexBlock ?? d.UniformChunk, d.ReusedVertexBlock != null, d.VertexUniformsOffset, d.VertexUniformsLength, ref _lastVertexBlock);
            infos[1] = BlockInfo(d.ReusedFragmentBlock ?? d.UniformChunk, d.ReusedFragmentBlock != null, d.FragmentUniformsOffset, d.FragmentUniformsLength, ref _lastFragmentBlock);
            return;
        }

        if (d.UniformChunk is { } c && _uniformHeap is { } h && ReferenceEquals(c.Heap, h))
        {
            HoldForFrame(c);
            _statUniformInHeap++;
            ulong chunkOff = (ulong)c.HeapId * UniformArena.ChunkSize;
            infos[0] = d.VertexUniformsLength == 0 ? new DescriptorBufferInfo(_dummyBuffer, 0, 256) : new DescriptorBufferInfo(h.Buffer, chunkOff + (ulong)d.VertexUniformsOffset, (ulong)d.VertexUniformsLength);
            infos[1] = d.FragmentUniformsLength == 0 ? new DescriptorBufferInfo(_dummyBuffer, 0, 256) : new DescriptorBufferInfo(h.Buffer, chunkOff + (ulong)d.FragmentUniformsOffset, (ulong)d.FragmentUniformsLength);
            return;
        }
        if (d.VertexUniformsLength + d.FragmentUniformsLength > 0)
        {
            _statUniformCopied++; // (only split slots: nothing to bind here)
        }

        infos[0] = UniformInfo(d.VertexUniformSpan);
        infos[1] = UniformInfo(d.FragmentUniformSpan);
        if (d.UniformChunk is { } managed)
        {
            _lastVertexBlock = new UploadedBlock(managed, managed.Generation, d.VertexUniformsOffset, _frameSerial, infos[0]);
            _lastFragmentBlock = new UploadedBlock(managed, managed.Generation, d.FragmentUniformsOffset, _frameSerial, infos[1]);
        }
    }

    /// <summary>A stage's block outside the heap that was copied into the upload ring, and where it is there.</summary>
    private readonly record struct UploadedBlock(UniformChunk Chunk, int Generation, int Offset, long Frame, DescriptorBufferInfo Info);

    private UploadedBlock _lastVertexBlock, _lastFragmentBlock;

    /// <summary>One stage's block of a draw that reads a block of an earlier draw (<see cref="DrawCommand.ReusedVertexBlock"/>):
    /// in place in the heap; outside it, the copy in the upload ring the stage's last block has already when it is the
    /// same one (<paramref name="reused"/>), else a new copy.</summary>
    private DescriptorBufferInfo BlockInfo(UniformChunk? chunk, bool reused, int offset, int length, ref UploadedBlock last)
    {
        if (chunk == null || length == 0)
        {
            return new DescriptorBufferInfo(_dummyBuffer, 0, 256);
        }

        if (_uniformHeap is { } heap && ReferenceEquals(chunk.Heap, heap))
        {
            HoldForFrame(chunk);
            return new DescriptorBufferInfo(heap.Buffer, (ulong)chunk.HeapId * UniformArena.ChunkSize + (ulong)offset, (ulong)length);
        }

        if (reused && ReferenceEquals(last.Chunk, chunk) && last.Generation == chunk.Generation && last.Offset == offset && last.Frame == _frameSerial)
        {
            return last.Info;
        }

        DescriptorBufferInfo info = UniformInfo(chunk.Span.Slice(offset, length));
        last = new UploadedBlock(chunk, chunk.Generation, offset, _frameSerial, info);
        return info;
    }

    /// <summary>The frame reads the heap chunk until its fence retires (Deferred runs then).</summary>
    private void HoldForFrame(UniformChunk uniformChunk)
    {
        if (uniformChunk.BackendTag == _frameSerial)
        {
            return;
        }

        uniformChunk.BackendTag = _frameSerial;
        UniformArena.AddRef(uniformChunk);
        // the action is cached on the chunk: a lambda here captured the parameter, and C# allocates such a closure at
        // the method's entry, so every draw paid for it even when its chunk was already held (God of War: ~10 KB per
        // frame on the GPU worker in gameplay)
        F.Deferred.Add(uniformChunk.BackendRelease ??= ReleaseAction(uniformChunk));
    }

    private static Action ReleaseAction(UniformChunk uniformChunk) => () => UniformArena.Release(uniformChunk);

    /// <summary>Bindings 5-8 (<paramref name="infos"/> 0-3): the draw's split uniform slots, in place in the heap (several
    /// draws may share one), else copied into the upload ring; the dummy buffer where the stage has none.</summary>
    private void SplitInfos(DrawCommand d, DescriptorBufferInfo* infos)
    {
        for (int i = 0; i < 4; i++)
        {
            if (d.SplitChunks[i] is not { } c)
            {
                infos[i] = new DescriptorBufferInfo(_dummyBuffer, 0, DummyBufferBytes);
                continue;
            }
            if (_uniformHeap is { } h && ReferenceEquals(c.Heap, h))
            {
                HoldForFrame(c);
                infos[i] = new DescriptorBufferInfo(h.Buffer, (ulong)c.HeapId * UniformArena.ChunkSize + (ulong)d.SplitOffsets[i], (ulong)d.SplitSizes[i]);
            }
            else
            {
                infos[i] = UniformInfo(d.SplitSpan(i));
            }
        }
    }
}
