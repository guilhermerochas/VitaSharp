using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Hle.Modules;

/// <summary>
/// The reuse of uniform blocks: the uniform block of a draw's stage (every buffer the program reads, one after the other) is
/// often the block of the stage's previous draw again: a model drawn in many pieces binds one bone palette for all of
/// them. Split slots share such a copy per buffer (<see cref="CopySplit"/>), but not where the driver cannot bind them
/// (GpuQuirks.AvoidSplitUniformSlots). Here the draw points at the block already copied, whole, so it needs no binding
/// of its own.
/// The bound buffers (0-13) of both draws are read at one point, the end of their scene: at a held scene's kick, or on
/// the GPU worker after the scene ended. The same addresses and sizes are then the same bytes, also when the game wrote
/// the buffer between the two draw calls (both draws see it as it was at the scene's end, as on the console). Only the
/// default buffer (14) is read at the draw call: its bytes are compared there (<see cref="DefaultContent"/>).
/// </summary>
public sealed partial class Gxm
{
    /// <summary>On on every system; tests switch it off to compare with a copy per draw.</summary>
    internal static bool UbReuse = true;

    /// <summary>Stages whose bound buffers take fewer bytes are copied: the copy costs less than finding it again.</summary>
    internal const int ReuseMinBytes = 512;

    /// <summary>The last block one stage of a scene's draws copied, and what it was copied from.</summary>
    internal sealed class StageBlock(bool vertex)
    {
        private readonly uint[] _addrs = new uint[16];
        private readonly int[] _sizes = new int[16];
        private GxmProgramInfo? _info;
        private long _defaultContent;
        private UniformChunk? _chunk;
        private int _offset;

        /// <summary>Points the stage of <paramref name="draw"/> at the last block when its bytes are the same; else the
        /// draw's own slice, which the caller fills now, is the last block.</summary>
        public bool Reuse(DrawCommand draw, GxmProgramInfo info, int path)
        {
            long defaultContent = vertex ? draw.VertexDefaultContent : draw.FragmentDefaultContent;
            if (defaultContent == 0 || draw.UniformChunk is not { } own)
            {
                return false; // too small to look for, or with a header the renderer writes (the last block stays)
            }

            uint[] buffers = vertex ? draw.VertexUniformAddrs : draw.FragmentUniformAddrs;
            bool same = ReferenceEquals(_info, info) && _defaultContent == defaultContent && _chunk != null;
            int index = 0;
            foreach (UniformBufferSlot slot in info.UniformSlots)
            {
                if (slot.GuestIndex >= 14 || slot.IsSplit)
                {
                    continue;
                }

                uint addr = buffers[slot.GuestIndex];
                int size = addr == 0 ? 0 : SlotCopySize(info, slot, addr, buffers);
                same &= _addrs[index] == addr && _sizes[index] == size;
                _addrs[index] = addr;
                _sizes[index] = size;
                index++;
            }

            if (same)
            {
                if (vertex)
                {
                    draw.ReuseVertexBlock(_chunk!, _offset);
                }
                else
                {
                    draw.ReuseFragmentBlock(_chunk!, _offset);
                }

                DrawCopyStats.Reused[path] += info.DataBytes;
                return true;
            }

            UniformArena.AddRef(own); // the block outlives its draw, which the worker may have released already
            Clear();
            _info = info;
            _defaultContent = defaultContent;
            _chunk = own;
            GcRefWrites.Note(GcRefWrites.Site.UniformReuse, this);
            _offset = vertex ? draw.VertexUniformsOffset : draw.FragmentUniformsOffset;
            return false;
        }

        public void Clear()
        {
            if (_chunk is { } chunk)
            {
                _chunk = null;
                UniformArena.Release(chunk);
            }

            _info = null;
        }
    }

    /// <summary>The last blocks of one scene's draws. One thread's: the GPU worker's, or a held scene's kick.</summary>
    internal sealed class UniformBlockCache
    {
        public readonly StageBlock Vertex = new(vertex: true), Fragment = new(vertex: false);
        public SceneGate? Scene;

        public void Clear()
        {
            Vertex.Clear();
            Fragment.Clear();
            Scene = null;
        }
    }

    static readonly UniformBlockCache s_workerBlocks = new();

    [ThreadStatic]
    static UniformBlockCache? t_heldBlocks;

    /// <summary>GPU worker: the blocks of the draw's scene, null while the guest has not ended it (the buffers may still
    /// be written between two draws' copies).</summary>
    static UniformBlockCache? WorkerBlocks(DrawCommand draw)
    {
        if (draw.Scene is not { SceneEnded: true } scene)
        {
            s_workerBlocks.Clear();
            return null;
        }

        if (!ReferenceEquals(s_workerBlocks.Scene, scene))
        {
            s_workerBlocks.Clear();
            s_workerBlocks.Scene = scene;
        }

        return s_workerBlocks;
    }

    /// <summary>Guest thread, at the kick of a scene held behind a display release (<see cref="SnapshotHeldDraws"/>):
    /// copies the bound uniform buffers of every draw whose copy was left to the worker, all at this one instant.</summary>
    internal static void CopyHeldUniforms(List<DrawCommand> draws)
    {
        UniformBlockCache? blocks = UbReuse ? t_heldBlocks ??= new UniformBlockCache() : null;
        // the chunk spans are heap memory a renderer frees when it ends
        using (UniformArena.Access())
        {
            foreach (DrawCommand draw in draws)
            {
                if (draw.UniformsLate)
                {
                    CopyLateUniforms(draw, blocks, DrawCopyStats.HeldKick);
                    draw.UniformsLate = false;
                }
            }
        }

        blocks?.Clear();
    }

    /// <summary>A chunk of a shared held kick (<see cref="HeldKickShare"/>): draws [<paramref name="start"/>,
    /// <paramref name="end"/>) as <see cref="CopyHeldUniforms"/> copies them, on the game's thread or on the GPU worker
    /// (<paramref name="worker"/>), each with its own blocks: a draw reuses only a block of its own chunk.</summary>
    internal static void CopyHeldUniformChunk(List<DrawCommand> draws, int start, int end, bool worker)
    {
        long began = System.Diagnostics.Stopwatch.GetTimestamp();
        int path = worker ? DrawCopyStats.HeldWorker : DrawCopyStats.HeldKick;
        UniformBlockCache? blocks = UbReuse ? t_heldBlocks ??= new UniformBlockCache() : null;
        using (UniformArena.Access())
        {
            for (int i = start; i < end; i++)
            {
                DrawCommand draw = draws[i];
                if (draw.UniformsLate)
                {
                    CopyLateUniforms(draw, blocks, path);
                    draw.UniformsLate = false;
                }
            }
        }

        blocks?.Clear();
        Interlocked.Add(ref DrawCopyStats.UniformTicks[path], System.Diagnostics.Stopwatch.GetTimestamp() - began);
    }

    /// <summary>The default uniform buffer's bytes of a stage's last draw on this thread, and their id.</summary>
    internal struct DefaultBuffer
    {
        public byte[]? Bytes;
        public int Length;
        public long Id;
    }

    [ThreadStatic]
    static DefaultBuffer t_vertexDefault, t_fragmentDefault;

    static long s_defaultContents;

    /// <summary>Draw call: an id of the bytes the stage reads of its default uniform buffer, the last draw's when they are
    /// the same; 0 when the stage's block is not worth looking for, or holds a header the renderer writes per draw.</summary>
    internal static long DefaultContent(GxmProgramInfo info, uint[] buffers, ref DefaultBuffer last)
    {
        if (!info.ReusableBlock(ReuseMinBytes))
        {
            return 0;
        }

        ReadOnlySpan<byte> bytes = default;
        foreach (UniformBufferSlot slot in info.UniformSlots)
        {
            if (slot.GuestIndex >= 14 && buffers[14] is var addr and not 0)
            {
                bytes = GuestMemory.ReadSpan(addr, SlotCopySize(info, slot, addr, buffers));
                break;
            }
        }

        if (last.Id != 0 && bytes.SequenceEqual(last.Bytes.AsSpan(0, last.Length)))
        {
            return last.Id;
        }

        if (last.Bytes == null || last.Bytes.Length < bytes.Length)
        {
            last.Bytes = new byte[Math.Max(1024, bytes.Length)];
        }

        bytes.CopyTo(last.Bytes);
        last.Length = bytes.Length;
        last.Id = Interlocked.Increment(ref s_defaultContents);
        return last.Id;
    }
}
