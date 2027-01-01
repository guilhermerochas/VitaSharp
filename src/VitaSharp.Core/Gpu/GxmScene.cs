using VitaSharp.Core.Gxm;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Gpu;

public abstract class GpuCommand
{
    public long Sequence;
    /// <summary>The address space of the process that submitted the command: the guest addresses it holds are that
    /// process's (the GPU worker reads and writes guest memory there while it executes the command).</summary>
    public Memory.AddressSpace? Space;
    /// <summary>The submitting process, set once a second process shares the GPU (0: host work, or a single process):
    /// the backend keeps an open scene per process (<see cref="GpuQueue.InterleaveScenes"/>).</summary>
    public int Pid;
}

public sealed record ColorSurfaceInfo(uint Data, uint Width, uint Height, uint StrideInPixels, uint ColorFormat, uint SurfaceType, bool Downscale, uint GammaMode)
{
    /// <summary>SceGxmOutputRegisterSize of sceGxmColorSurfaceInit: 0 = 32 bits, 1 = 64 bits per pixel in the tile buffer,
    /// whatever the colour format. Null: not known (a GPU dump older than
    /// version 5, a surface the host made).</summary>
    public uint? OutputRegisterSize { get; init; }

    /// <summary>sceGxmColorSurfaceSetDitherMode: the tile's store dithers (not applied; diagnostics only). Null: not known.</summary>
    public bool? Dither { get; init; }

    /// <summary>Both in a byte, for the GPU dump and the draw ring: bit 0 known, bit 1 64-bit registers, bit 2 dither.</summary>
    public byte RegisterBits => OutputRegisterSize is { } size && Dither is { } dither ? (byte)(1 | (size != 0 ? 2 : 0) | (dither ? 4 : 0)) : (byte)0;
}

/// <summary>
/// The scene's depth/stencil surface as the hardware gets it. <see cref="DepthData"/>/<see cref="StencilData"/> are
/// where the scene stores; a scene begun with sceGxmBeginSceneEx loads from another surface
/// (<see cref="LoadDepthData"/>/<see cref="LoadStencilData"/>, the same addresses otherwise). libgxm merges the two
/// surfaces' control words: the force-load bit and the background come from the load surface, the force-store bit from
/// the store surface.
/// </summary>
public sealed record DepthSurfaceInfo(uint DepthData, uint StencilData, uint StrideInSamples, uint Format, uint Type,
    float BackgroundDepth, byte BackgroundStencil, bool ForceLoad, bool ForceStore)
{
    /// <summary>Where a <see cref="ForceLoad"/> scene reads its depth from (default: <see cref="DepthData"/>).</summary>
    public uint LoadDepthData { get; init; } = DepthData;

    /// <summary>Where a <see cref="ForceLoad"/> scene reads its stencil from (default: <see cref="StencilData"/>).</summary>
    public uint LoadStencilData { get; init; } = StencilData;

    /// <summary>The scene loads from another surface than the one it stores to.</summary>
    public bool LoadsFromOtherSurface => LoadDepthData != DepthData || LoadStencilData != StencilData;
}

/// <summary>Starts a scene (render pass) on a render target.</summary>
public sealed class BeginSceneCommand : GpuCommand
{
    public required uint Width, Height;
    /// <summary>SceGxmMultisampleMode of the render target: 0 = none, 1 = 2X, 2 = 4X.</summary>
    public uint Multisample;
    public ColorSurfaceInfo? Color;
    public DepthSurfaceInfo? Depth;
    /// <summary>The SceGxmYuvProfile of the two colour space converters (CSC0, CSC1) for the scene's YUV textures: the
    /// context's sceGxmSetYuvProfile values, latched by sceGxmBeginScene (libgxm 3.74 copies them into the scene's
    /// state there, and the setter is refused inside a scene). Defaults of sceGxmCreateContext: BT.601 standard and
    /// BT.709 standard.</summary>
    public GxmYuvProfiles YuvProfiles = GxmYuvProfiles.Default;
}

public sealed class EndSceneCommand : GpuCommand
{
    public (uint Address, uint Value)[] Notifications = [];
    /// <summary>Set by the backend when it signals the notifications itself, once the GPU work and its memory results completed.</summary>
    public bool NotificationsDeferred;
}

/// <summary>sceGxmFinish: the backend completes every submitted GPU operation, including render-target writebacks, before retiring it.</summary>
public sealed class FinishCommand : GpuCommand;

/// <summary>sceGxmMidSceneFlush: the scene's vertex work so far goes to the hardware (libgxm, FW 3.74); its colour and
/// depth/stencil are not stored or reloaded, the scene goes on as one.</summary>
public sealed class MidSceneFlushCommand : GpuCommand;

/// <summary>Process <see cref="GpuCommand.Pid"/> ended: the backend drops the scene it left open (when
/// <see cref="HadOpenScene"/>) and what it holds of the process (its surfaces, the textures of its memory).</summary>
public sealed class ProcessEndedCommand : GpuCommand
{
    /// <summary>The process had a scene open in the GPU queue's interleaved mode, which the backend must close.</summary>
    public bool HadOpenScene;
    /// <summary>The blocks the process held in the shared regions (CDRAM, kernel memory), freed with it: what the
    /// backend made of that memory (surfaces, textures, vertex copies) goes too, whichever process used it last. Its
    /// private memory is <see cref="GpuCommand.Space"/>.</summary>
    public (uint Address, uint Size)[] SharedMemory = [];
}

public sealed class PresentCommand : GpuCommand
{
    public required DisplayFrame Frame;
    /// <summary>The shell's overlay plane, blended over <see cref="Frame"/> with its alpha (the on-screen keyboard over an
    /// application that shows its own frames). Not part of GPU dumps.</summary>
    public DisplayFrame? Overlay;
    /// <summary>Where <see cref="Frame"/> goes on the screen when sceDisplaySetFrameBufForCompat set it: scaled into a
    /// rectangle, black around it, under <see cref="Overlay"/> (plane 1 over plane 0). Null: the frame fills the screen,
    /// at no cost. Not part of GPU dumps.</summary>
    public DisplayPlacement? Placement;
    /// <summary>The guest flip that queued it (frames presented by the display before it; -1 = a present of the
    /// emulator's own, e.g. the process coming back to the front), the vblank count, the guest clock and the host
    /// time (Stopwatch ticks) of that sceDisplaySetFrameBuf. Not part of GPU dumps.</summary>
    public long Flip = -1, VBlank, GuestUs, HostTicks;
    /// <summary>When the game last read its input before it queued this frame (<see cref="Input.InputLatency"/>; 0: not
    /// known). Not part of GPU dumps.</summary>
    public long InputReadUs;
    /// <summary>A GXM display queue flip (<see cref="GpuQueue.SubmitFlip"/>): the worker may run it ahead of its queue
    /// position, and then skips it there (<see cref="FlipRan"/>, worker only). Not part of GPU dumps.</summary>
    public bool IsFlip;
    public bool FlipRan;
}

/// <summary>Arbitrary work that must happen in GPU order (transfers done on the CPU, sync points…).</summary>
/// <summary>
/// A sync point the guest (or the display queue) observes: runs once every earlier GPU operation completed and its
/// results (render-target writebacks, visibility test results, earlier notifications) are in guest memory.
/// </summary>
public sealed class SignalCommand : GpuCommand
{
    public required Action Signal;
    /// <summary>Fires once the worker executed every earlier command (recorded and submitted), without waiting for the
    /// GPU to finish them: for sync points whose waiter reads no GPU result (the display queue's flip callback).</summary>
    public bool Immediate;
}

public sealed class CallbackCommand : GpuCommand
{
    public required Action Action;
    /// <summary>Guest memory range the action writes (backends must invalidate cached copies of it).</summary>
    public uint WriteAddress, WriteSize;
    /// <summary>The bytes of that range a linear transfer really writes: the range starts at the destination surface, not
    /// at the transfer's rectangle. Default: unknown, the whole range.</summary>
    public TransferRows WriteRows;
    /// <summary>Guest memory range the action reads (backends write rendered surfaces in it back first).</summary>
    public uint ReadAddress, ReadSize;
    /// <summary>Set by the backend when it runs the action later itself (<see cref="IGpuBackend.DeferCallback"/>).</summary>
    public bool Deferred;
    /// <summary>The action waits until this holds (a scene's sync object). With several processes on the GPU the worker
    /// puts the process's commands aside until then instead of waiting inside the action (<see cref="GpuQueue"/>, held
    /// lanes). Null: the action waits for nothing.</summary>
    public Func<bool>? Ready;
    /// <summary>GPU worker: the process's commands were put aside for <see cref="Ready"/> and the time limit passed; the
    /// action waits no longer.</summary>
    public bool ReadyExpired;
    /// <summary>How long the process's commands were put aside, when <see cref="ReadyExpired"/>.</summary>
    internal HoldTime ReadyWaited { get; set; }
    /// <summary>What the action does when it is a GXM transfer the GPU can also do (a plain copy or a 2x2 downscale of
    /// linear pixels): a backend that runs the action late can produce the result on the GPU in command order, so draws
    /// recorded before the action ran read the right data.</summary>
    public GpuTransfer? Transfer;
}

/// <summary>The destination rectangle of a transfer into linear memory: <see cref="Rows"/> rows of
/// <see cref="RowBytes"/> bytes, <see cref="Stride"/> bytes apart, the first <see cref="Offset"/> bytes past
/// <see cref="CallbackCommand.WriteAddress"/>.</summary>
public readonly record struct TransferRows(uint Offset, uint RowBytes, uint Stride, uint Rows);

/// <summary>A sceGxmTransferCopy (no colour key) or sceGxmTransferDownscale: <see cref="Width"/> x <see cref="Height"/>
/// source pixels at (<see cref="SrcX"/>, <see cref="SrcY"/>) into the destination at (<see cref="DstX"/>,
/// <see cref="DstY"/>), half as large each way for a downscale. Strides in bytes; formats and types as GXM gives
/// them (SceGxmTransferFormat, SceGxmTransferType).</summary>
public readonly record struct GpuTransfer(bool Downscale, uint Format, uint BytesPerPixel, uint Width, uint Height,
    uint SrcAddress, uint SrcType, uint SrcX, uint SrcY, uint SrcStride,
    uint DstAddress, uint DstType, uint DstX, uint DstY, uint DstStride)
{
    public uint DstWidth => Downscale ? Width / 2 : Width;
    public uint DstHeight => Downscale ? Height / 2 : Height;
}

public struct StencilState
{
    public byte Func, StencilFail, DepthFail, DepthPass, CompareMask, WriteMask, Ref;
    public static StencilState Default => new() { Func = 7, CompareMask = 0xFF, WriteMask = 0xFF };
}

public struct SideState
{
    public byte DepthFunc;       // SceGxmDepthFunc >> 22 (0 never .. 7 always)
    public bool DepthWrite;
    public StencilState Stencil;
    public byte PolygonMode;     // 0 fill, 1 line, 2 point, 3 triangle point
    public bool FragmentEnabled;
    public int DepthBiasFactor, DepthBiasUnits;
    public byte PointLineWidth;
    /// <summary>sceGxmSet*LineFillLastPixelEnable: rasterize the last pixel of line segments (not expressible in Vulkan; kept for completeness).</summary>
    public bool LineFillLastPixel;
    public static SideState Default => new() { DepthFunc = 3, DepthWrite = true, Stencil = StencilState.Default, FragmentEnabled = true, PointLineWidth = 1 };
}

/// <summary>Fixed-function state captured at draw time.</summary>
public struct DrawState
{
    public byte CullMode;        // 0 none, 1 cw, 2 ccw
    public bool TwoSided;
    public SideState Front, Back;
    public bool ViewportEnabled;
    public float VpOffX, VpOffY, VpOffZ, VpScaleX, VpScaleY, VpScaleZ;
    public byte RegionClipMode;  // 0 none, 1 all, 2 outside, 3 inside
    public int ClipMinX, ClipMinY, ClipMaxX, ClipMaxY;
    /// <summary>sceGxmSetWBufferEnable: depth uses the vertex W instead of Z/W. Depth ordering is the same under a perspective
    /// projection, so the renderer may ignore it.</summary>
    public bool WBuffer;
    /// <summary>sceGxmSetWClampEnable/Value: clamp of the transformed vertex W (renderer support pending).</summary>
    public bool WClampEnabled;
    public float WClampValue;
}

/// <summary>Raw 16-byte SceGxmTexture control words.</summary>
public readonly record struct GxmTextureDesc(uint W0, uint W1, uint W2, uint W3)
{
    public bool IsNull => W2 == 0 && W1 == 0;
    public uint DataAddress => W2 & ~3u;
    public uint PaletteAddress => (W3 & 0x03FFFFFF) << 6;
    public uint Type => (W1 >> 29) & 7;            // << 29 gives SceGxmTextureType
    public uint Swizzle => (W3 >> 28) & 7;
    public uint Format => (((W0 >> 31) & 1) << 31) | (((W1 >> 24) & 0x1F) << 24) | (Swizzle << 12);
    public uint UAddr => (W0 >> 6) & 7;
    public uint VAddr => (W0 >> 3) & 7;
    public uint MipFilter => (W0 >> 9) & 1;
    public uint MinFilter => (W0 >> 10) & 3;
    public uint MagFilter => (W0 >> 12) & 3;
    public uint MipCountRaw => (W0 >> 17) & 0xF;
    public uint LodBias => (W0 >> 21) & 0x3F;
    public uint GammaMode => (W0 >> 27) & 3;
    /// <summary>
    /// Minimum LOD (4 bits). Word 2 bits 0-1 hold the UPPER two bits (lod_min0) and word 3 bits 26-27 the lower two
    /// (lod_min1), as in the VitaSDK SceGxmTexture layout and Vita3K 50c3e835.
    /// </summary>
    public uint LodMin => ((W2 & 3) << 2) | ((W3 >> 26) & 3);

    public uint TextureType => Type << 29;
    public const uint TypeSwizzled = 0x00000000, TypeCube = 0x40000000, TypeLinear = 0x60000000, TypeTiled = 0x80000000,
        TypeSwizzledArbitrary = 0xA0000000, TypeLinearStrided = 0xC0000000, TypeCubeArbitrary = 0xE0000000;

    public uint Width => TextureType is TypeSwizzled or TypeCube ? 1u << (int)((W1 >> 16) & 0xF) : ((W1 >> 12) & 0xFFF) + 1;
    public uint Height => TextureType is TypeSwizzled or TypeCube ? 1u << (int)(W1 & 0xF) : (W1 & 0xFFF) + 1;

    public uint MipCount
    {
        get
        {
            if (TextureType == TypeLinearStrided)
            {
                return 1;
            }

            uint c = (MipCountRaw + 1) & 15;
            return c == 0 ? 1 : c;
        }
    }

    /// <summary>Byte stride for linear strided textures (encoded across several fields).</summary>
    public uint StrideBytes
    {
        get
        {
            uint s = MipFilter | (MinFilter << 1) | (MipCountRaw << 3) | (LodBias << 7);
            return (s + 1) << 2;
        }
    }

    public static GxmTextureDesc Read(uint addr) => new(Memory.GuestMemory.R32(addr), Memory.GuestMemory.R32(addr + 4),
        Memory.GuestMemory.R32(addr + 8), Memory.GuestMemory.R32(addr + 12));
}

/// <summary>
/// Opened by sceGxmBeginScene and closed by sceGxmEndScene or sceGxmMidSceneFlush: the points where the hardware gets
/// the scene's vertex work, and so the earliest the GPU reads its draws' uniform buffers. Games may fill a buffer after
/// the draw call that uses it, until then.
/// </summary>
public sealed class SceneGate
{
    private volatile bool _ended, _sceneEnded;
    public bool Ended => _ended;
    /// <summary>The guest ended (or flushed) the scene. With VITASHARP_UB_SCENE_END=frame the gate stays closed until the
    /// frame's display-queue entry (<see cref="End"/>), the latest the hardware would have executed the scene.</summary>
    public bool SceneEnded => _sceneEnded || _ended;

    /// <summary>With <see cref="GpuQueue.SceneEndSweeps"/>: the dirty-page sweep taken when the guest ended (or flushed)
    /// the scene (0: none). The guest's memory writes up to there are the ones the scene's draws may see.</summary>
    public volatile uint SweepEpoch;

    /// <summary>Takes the scene-end sweep (<see cref="SweepEpoch"/>) when the renderer asked for it. Before the scene
    /// is marked ended, so the worker sees the epoch with the end.</summary>
    public void TakeSweep()
    {
        if (GpuQueue.SceneEndSweeps && SweepEpoch == 0)
        {
            SweepEpoch = Memory.DirtyPages.Sweep();
        }
    }

    /// <summary>The scene-end sweep once the scene ended, else <see cref="uint.MaxValue"/> (no bound yet).</summary>
    public uint ReadBound => SceneEnded && SweepEpoch is var e and not 0 ? e : uint.MaxValue;

    /// <summary>The display-release hold the scene's draws are queued behind (its own fragment sync object wait, or an
    /// earlier scene's the worker has not passed yet); null: none.</summary>
    public DisplayHold? Hold;

    /// <summary>The use of <see cref="Hold"/> the scene is queued behind (holds are reused: <see cref="DisplayHold.Passed"/>).</summary>
    public int HoldGeneration;

    /// <summary>With <see cref="Hold"/>: the draws submitted into this scene, snapshot at its kick (guest thread only).</summary>
    public List<DrawCommand>? HeldDraws;

    public void End()
    {
        if (_ended)
        {
            return;
        }

        lock (this)
        {
            _ended = true;
            _sceneEnded = true;
            Monitor.PulseAll(this);
        }
    }

    /// <summary>Frame mode: marks the scene's end without opening the gate.</summary>
    public void MarkSceneEnded() => _sceneEnded = true;

    /// <summary>Waits up to <paramref name="timeoutMs"/> for <see cref="End"/>; false on a timeout.</summary>
    public bool Wait(int timeoutMs)
    {
        if (_ended)
        {
            return true;
        }

        lock (this)
        {
            long until = Environment.TickCount64 + timeoutMs;
            while (!_ended)
            {
                long left = until - Environment.TickCount64;
                if (left <= 0)
                {
                    return false;
                }

                Monitor.Wait(this, (int)Math.Min(left, 20));
            }
        }
        return true;
    }
}

/// <summary>
/// One draw call. Instances are pooled by <see cref="GpuQueue"/> (thousands per frame); the uniform data lives in a
/// shared arena slice, so readers must use the uniform spans, never the arrays directly.
/// </summary>
public sealed partial class DrawCommand : GpuCommand
{
    public GxmVertexProgram VertexProgram = null!;
    public GxmFragmentProgram FragmentProgram = null!;
    public DrawState State;
    /// <summary>Uniform data of this draw: a slice of a shared <see cref="UniformArena"/> chunk (vertex block, then fragment
    /// block), owned by the command until the GPU worker executed it. Use the spans, never the whole arrays.</summary>
    public byte[] VertexUniforms = [];
    public byte[] FragmentUniforms = [];
    public int VertexUniformsOffset, FragmentUniformsOffset;
    public int VertexUniformsLength, FragmentUniformsLength;
    public UniformChunk? UniformChunk;
    public Span<byte> VertexUniformSpan => (ReusedVertexBlock ?? UniformChunk) is { } c ? c.Span.Slice(VertexUniformsOffset, VertexUniformsLength) : VertexUniforms.AsSpan(VertexUniformsOffset, VertexUniformsLength);
    public Span<byte> FragmentUniformSpan => (ReusedFragmentBlock ?? UniformChunk) is { } c ? c.Span.Slice(FragmentUniformsOffset, FragmentUniformsLength) : FragmentUniforms.AsSpan(FragmentUniformsOffset, FragmentUniformsLength);

    /// <summary>The stage's uniform block is the one an earlier draw of the scene copied (the same bytes:
    /// Hle/Modules/Gxm.UniformReuse), in this chunk at the stage's offset; the draw holds a reference on it and its own slice of
    /// <see cref="UniformChunk"/> stays unwritten. Null: the block is in <see cref="UniformChunk"/>.</summary>
    public UniformChunk? ReusedVertexBlock { get; private set; }

    /// <inheritdoc cref="ReusedVertexBlock"/>
    public UniformChunk? ReusedFragmentBlock { get; private set; }

    /// <summary>What the stage's default uniform buffer held when the draw was submitted: two draws with the same id
    /// and program have the same bytes there (0: not known, the block is never reused).</summary>
    public long VertexDefaultContent, FragmentDefaultContent;

    /// <summary>Reads the vertex stage's uniform block at <paramref name="offset"/> of <paramref name="chunk"/>.</summary>
    public void ReuseVertexBlock(UniformChunk chunk, int offset)
    {
        UniformArena.AddRef(chunk);
        ReusedVertexBlock = chunk;
        GcRefWrites.Note(GcRefWrites.Site.UniformReuse, this);
        VertexUniformsOffset = offset;
    }

    /// <summary>Reads the fragment stage's uniform block at <paramref name="offset"/> of <paramref name="chunk"/>.</summary>
    public void ReuseFragmentBlock(UniformChunk chunk, int offset)
    {
        UniformArena.AddRef(chunk);
        ReusedFragmentBlock = chunk;
        GcRefWrites.Note(GcRefWrites.Site.UniformReuse, this);
        FragmentUniformsOffset = offset;
    }

    /// <summary>The bytes of the split uniform slots (UniformBufferSlot.Split): vertex 0/1,
    /// fragment 0/1. Each is a slot-sized arena slice the draw holds a reference on, often shared by the draws of a scene
    /// that bind the same buffer (null: the stage has no such slot).</summary>
    public readonly UniformChunk?[] SplitChunks = new UniformChunk?[4];
    public readonly int[] SplitOffsets = new int[4], SplitSizes = new int[4];

    /// <summary>Holds <paramref name="chunk"/> (one more reference) as the bytes of split slot <paramref name="i"/>.</summary>
    public void SetSplit(int i, UniformChunk chunk, int offset, int size)
    {
        UniformArena.AddRef(chunk);
        if (SplitChunks[i] is { } old)
        {
            UniformArena.Release(old);
        }

        SplitChunks[i] = chunk;
        GcRefWrites.Note(GcRefWrites.Site.DrawFields, SplitChunks);
        SplitOffsets[i] = offset;
        SplitSizes[i] = size;
    }

    public Span<byte> SplitSpan(int i) => SplitChunks[i] is { } c ? c.Span.Slice(SplitOffsets[i], SplitSizes[i]) : default;

    /// <summary>Gives the uniform slice back to the arena (GPU worker, after the backend executed the draw).</summary>
    public void ReleaseUniforms()
    {
        if (UniformChunk is { } c)
        {
            UniformChunk = null;
            UniformArena.Release(c);
        }
        if (ReusedVertexBlock is { } vertexBlock)
        {
            ReusedVertexBlock = null;
            UniformArena.Release(vertexBlock);
        }
        if (ReusedFragmentBlock is { } fragmentBlock)
        {
            ReusedFragmentBlock = null;
            UniformArena.Release(fragmentBlock);
        }
        for (int i = 0; i < 4; i++)
        {
            if (SplitChunks[i] is { } s)
            {
                SplitChunks[i] = null;
                UniformArena.Release(s);
            }
        }

        VertexUniforms = FragmentUniforms = [];
        VertexUniformsOffset = FragmentUniformsOffset = 0;
        if (Geometry is { } geometry)
        {
            Geometry = null;
            geometry.Release();
        }
    }

    /// <summary>The geometry this draw reads, copied when the guest kicked its scene while the GPU worker was held
    /// (<see cref="DisplayHold"/>); null: the draw reads guest memory.</summary>
    public GeometrySnapshot? Geometry;
    /// <summary>Guest addresses of the uniform buffers (index 0-14) bound for this draw.</summary>
    public readonly uint[] VertexUniformAddrs = new uint[15], FragmentUniformAddrs = new uint[15];
    /// <summary>The bound uniform buffers (0-13) are still to be copied from guest memory, by the GPU worker right
    /// before it executes the draw (live draws only; replayed draws carry their recorded data).</summary>
    public bool UniformsLate;
    /// <summary>With <see cref="UniformsLate"/>: the scene the draw belongs to. The worker copies the bound buffers only
    /// once the guest ended (or flushed) that scene, the earliest point the hardware reads them.</summary>
    public SceneGate? Gate;
    /// <summary>The scene the draw belongs to (its end bounds the guest writes the draw sees: <see cref="SceneGate.ReadBound"/>).</summary>
    public SceneGate? Scene;

    /// <summary>Clears per-draw state before the command is reused.</summary>
    public void Reset()
    {
        VertexUniformsLength = FragmentUniformsLength = 0;
        VertexDefaultContent = FragmentDefaultContent = 0;
        UniformsLate = false;
        Gate = null;
        Scene = null;
        VisAddress = 0;
        VisIncrement = false;
        InstanceCount = 1;
        ForgetIndexRange();
        if (Geometry is { } geometry)
        {
            Geometry = null;
            geometry.Release();
        }
    }
    public readonly GxmTextureDesc[] VertexTextures = new GxmTextureDesc[16];
    public readonly GxmTextureDesc[] FragmentTextures = new GxmTextureDesc[16];
    public readonly uint[] Streams = new uint[16];
    public byte PrimitiveType;   // 0 tris, 1 lines, 2 points, 3 strip, 4 fan, 5 triangle edges
    public bool Index32;
    public uint IndexAddress;
    public uint IndexCount;
    public uint InstanceCount = 1;
    /// <summary>Visibility test: guest address of this draw's result word (0 = test disabled); INCREMENT counts samples, SET
    /// stores 1 when any sample passes.</summary>
    public uint VisAddress;
    public bool VisIncrement;
}
