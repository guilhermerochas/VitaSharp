using Silk.NET.Vulkan;
using System.Globalization;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;
using Buffer = Silk.NET.Vulkan.Buffer;
using ShaderKind = Silk.NET.Shaderc.ShaderKind;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// Separate stencil planes (the S8 plane of the S8, DF32_S8 and DF32M_S8 depth/stencil surfaces) whose memory a program
/// stored to (USSE VLDST stores, VulkanRenderer.Mapped.cs). On the Vita the plane is plain memory: what a fragment
/// program stores there is what the next SCE_GXM_DEPTH_STENCIL_FORCE_LOAD scene loads into the tiles. Here the stores
/// land in the CDRAM mirror and the scene loads the plane's image, which never saw them. Killzone Mercenary classifies
/// its pixels this way (a value of 0-3 per pixel) and draws its light shafts with four full-screen quads that test the
/// stencil EQUAL to each class: with the image's zeros only the first quad drew.
/// <para>A store through a slot that starts inside a known plane makes the mirror the newest copy of that plane
/// (<see cref="MapStencilPlane"/>; the mirror starts with the image's stencil, so the bytes the program leaves keep
/// theirs). The next force-loading scene copies the plane into its image (<see cref="LoadStencilPlane"/>): a buffer
/// copy at native scale, through a compute pass that resamples it (nearest) at any other internal resolution. A stencil
/// texture of the plane reads the stores too. A scene that force-stores the surface makes that copy stale.</para>
/// <para>Guest memory written after the plane's last scene or store (a transfer, or whole pages by the CPU) is the
/// newest content of those bytes only: it is copied into the mirror there and the stores around it stay
/// (<see cref="RefreshStencilMirror"/>).</para>
/// <para>Linear planes in CDRAM and one-sample scenes; the others keep the image, with one warning.</para>
/// </summary>
public sealed unsafe partial class VulkanRenderer
{
    /// <summary>VITASHARP_STENCIL_MEMORY_LOAD=0 (A/B): force-loads keep the stencil image, as before.</summary>
    private static readonly bool s_stencilMemoryLoad = Environment.GetEnvironmentVariable(EnvVars.StencilMemoryLoad) != "0";

    /// <summary>Planes remembered at most (a game has a handful; past it the one used longest ago leaves, those with
    /// stores not loaded yet last).</summary>
    private const int MaxStencilPlanes = 64;

    /// <summary>Presents without a scene on the surface after which its memory is taken as reused for something else:
    /// what a program stores there is ordinary memory again.</summary>
    private const int StencilPlaneMaxPresents = 30;

    /// <summary>Transfers into one plane kept apart until the mirror takes them; more become one range.</summary>
    private const int MaxStencilGuestRanges = 16;

    private const PipelineStageFlags MirrorStages = PipelineStageFlags.VertexShaderBit | PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.TransferBit;
    private const AccessFlags MirrorWrites = AccessFlags.ShaderWriteBit | AccessFlags.TransferWriteBit;
    private const ImageAspectFlags DepthStencilAspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit;
    private const PipelineStageFlags DepthTestStages = PipelineStageFlags.EarlyFragmentTestsBit | PipelineStageFlags.LateFragmentTestsBit;

    /// <summary>Where a scene's stencil comes from (F8 scene lines, <see cref="StencilSourceName"/>).</summary>
    internal enum StencilSource : byte
    {
        /// <summary>The scene has no depth/stencil surface.</summary>
        None,
        /// <summary>No force load: the surface's background value.</summary>
        Background,
        /// <summary>The surface's image, as its last scenes left it.</summary>
        Image,
        /// <summary>No earlier content: zeros.</summary>
        Zero,
        /// <summary>Guest memory a transfer wrote (VulkanRenderer.DepthMemory.cs).</summary>
        Transfer,
        /// <summary>Memory a program stored to.</summary>
        Stores,
        /// <summary>The surface's image, although a program stored to its memory: that copy could not be loaded.</summary>
        StoresNotLoaded,
        /// <summary>The surface's image: a colour surface rendered over the plane's memory after the stores.</summary>
        StoresReplaced,
    }

    /// <summary>A separate stencil plane scenes used, by its guest address.</summary>
    private sealed class StencilPlane
    {
        public uint Address;
        /// <summary>Bytes per row (one byte per sample).</summary>
        public uint Stride;
        /// <summary>Sample rows of the tallest scene seen with this stride.</summary>
        public uint Rows;
        public bool Tiled;
        public long LastScene;
        /// <summary>Present count of <see cref="LastScene"/> (<see cref="StencilPlaneMaxPresents"/>).</summary>
        public long LastPresent;
        /// <summary>The memory is not CDRAM: the mirror has no place for it, stores there are reported and not loaded.</summary>
        public bool OutsideCdram;
        /// <summary>The mirror holds stores no image of the plane has.</summary>
        public bool Newer;
        /// <summary>Scene of the last store.</summary>
        public long StoreScene;
        /// <summary>The dirty-page epoch from which a CPU write is newer than the stores.</summary>
        public uint Stamp;
        /// <summary>The same for a CPU write after the last scene that force-stored the plane (<see cref="StampStencilPlane"/>).</summary>
        public uint SceneStamp;
        /// <summary>Dirty-page epoch up to which the marks on this memory are not a new CPU write: already in
        /// <see cref="GuestRanges"/> or in the mirror, or left by a transfer or the renderer's own writeback.</summary>
        public uint SeenEpoch;
        /// <summary>Scene the mirror last took the guest's writes in (<see cref="RefreshStencilMirror"/>).</summary>
        public long RefreshedScene = -1;
        /// <summary>Guest ranges transfers or the CPU wrote that neither the mirror nor an image has.</summary>
        public readonly List<GuestBlock> GuestRanges = new();

        public uint Bytes => Stride * Rows;
    }

    /// <summary>Guest bytes newer than the mirror's: <paramref name="Rows"/> runs of <paramref name="RowBytes"/> bytes,
    /// <paramref name="Stride"/> bytes apart (one run: a plain range).</summary>
    private readonly record struct GuestBlock(uint Start, uint RowBytes, uint Stride, uint Rows)
    {
        /// <summary>From the first byte to past the last one, the gaps between the runs included.</summary>
        public uint Span => (Rows - 1) * Stride + RowBytes;

        public uint Bytes => Rows * RowBytes;
    }

    /// <summary>
    /// The F8 capture's copy of each stencil plane a program stored to, as the mirror has it (what the next force-load
    /// reads): stencil_&lt;address&gt;_&lt;stride&gt;x&lt;rows&gt;.png, one grey level per sample value, and a targets.txt line with how
    /// many samples hold each value. Killzone Mercenary's light classes were stored in the wrong tiles, which no
    /// colour target showed. The GPU is idle.
    /// </summary>
    private void DumpStencilPlanes(string dir, CommandPool pool, System.Text.StringBuilder stats)
    {
        foreach (StencilPlane plane in _stencilPlanes)
        {
            if (plane.StoreScene == 0 || plane.OutsideCdram)
            {
                continue;
            }

            (Buffer buffer, DeviceMemory memory, nint pointer) = _core.CreateHostBuffer(plane.Bytes, BufferUsageFlags.TransferDstBit, MemCat.Readback);
            CommandBufferAllocateInfo allocation = new()
            {
                SType = StructureType.CommandBufferAllocateInfo,
                CommandPool = pool,
                Level = CommandBufferLevel.Primary,
                CommandBufferCount = 1,
            };
            _vk.AllocateCommandBuffers(_dev, in allocation, out CommandBuffer commands);
            CommandBufferBeginInfo begin = new() { SType = StructureType.CommandBufferBeginInfo, Flags = CommandBufferUsageFlags.OneTimeSubmitBit };
            _vk.BeginCommandBuffer(commands, in begin);
            BufferCopy region = new(plane.Address - GuestMemory.CdramStart, 0, plane.Bytes);
            _vk.CmdCopyBuffer(commands, _mirror, buffer, 1, in region);
            _vk.EndCommandBuffer(commands);
            SubmitInfo submit = new() { SType = StructureType.SubmitInfo, CommandBufferCount = 1, PCommandBuffers = &commands };
            _vk.QueueSubmit(_core.Queue, 1, in submit, default);
            _vk.QueueWaitIdle(_core.Queue);
            ReadOnlySpan<byte> samples = new((void*)pointer, (int)plane.Bytes);
            stats.AppendLine(StencilPlaneStats(plane.Address, plane.Stride, plane.Rows, samples));
            Png.Write(Path.Combine(dir, $"stencil_{plane.Address:X8}_{plane.Stride}x{plane.Rows}.png"), StencilPlanePicture(samples), (int)plane.Stride, (int)plane.Rows);
            _core.DestroyBuffer(buffer, memory);
        }
    }

    /// <summary>The targets.txt line of a stencil plane: its samples per value, the most frequent first.</summary>
    internal static string StencilPlaneStats(uint address, uint stride, uint rows, ReadOnlySpan<byte> samples)
    {
        const int MaxValues = 16;
        int[] counts = new int[256];
        foreach (byte sample in samples)
        {
            counts[sample]++;
        }

        int[] values = Enumerable.Range(0, counts.Length).Where(value => counts[value] != 0).OrderByDescending(value => counts[value]).ToArray();
        string text = string.Join(" ", values.Take(MaxValues).Select(value => $"{value}:{counts[value]}"));
        string more = values.Length > MaxValues ? $" (+{values.Length - MaxValues} values)" : "";
        return $"stencil plane 0x{address:X8} {stride}x{rows} stored by programs, samples per value: {text}{more}";
    }

    /// <summary>RGBA8 picture of a plane's samples: the values in use spread over the grey levels, so that 0-3 can be
    /// told apart.</summary>
    internal static byte[] StencilPlanePicture(ReadOnlySpan<byte> samples)
    {
        int highest = 1;
        foreach (byte sample in samples)
        {
            highest = Math.Max(highest, sample);
        }

        byte[] picture = new byte[samples.Length * 4];
        for (int index = 0; index < samples.Length; index++)
        {
            byte level = (byte)(samples[index] * 255 / highest);
            picture[index * 4] = level;
            picture[index * 4 + 1] = level;
            picture[index * 4 + 2] = level;
            picture[index * 4 + 3] = 255;
        }

        return picture;
    }

    private readonly List<StencilPlane> _stencilPlanes = new();
    /// <summary>How many of <see cref="_stencilPlanes"/> are <see cref="StencilPlane.Newer"/> (0: a scene's begin has nothing to load).</summary>
    private int _stencilPlanesNewer;

    /// <summary>The open scene's plane until its first draw gives it the scene's stamp (<see cref="StampStencilPlane"/>).</summary>
    private StencilPlane? _stencilPlaneToStamp;

    private long _statStencilStoreScenes, _statStencilStoreLoads, _statStencilStoreScaled, _statStencilStoreUnused, _statStencilStoreReplaced;
    /// <summary>Guest memory uploaded into planes of the mirror (what the surface's image covers is not).</summary>
    private long _statStencilGuestBytes;

    /// <summary>The name of a stencil source in the F8 scene lines (stsrc=).</summary>
    internal static string StencilSourceName(StencilSource source) => source switch
    {
        StencilSource.None => "none",
        StencilSource.Background => "background",
        StencilSource.Image => "image",
        StencilSource.Zero => "zero",
        StencilSource.Transfer => "transfer",
        StencilSource.Stores => "shader-stores",
        StencilSource.StoresNotLoaded => "image(shader-stores-NOT-loaded)",
        StencilSource.StoresReplaced => "image(shader-stores-replaced)",
        _ => "?",
    };

    /// <summary>"stencil planes programs stored to" for the PERF gpu line.</summary>
    private string StencilStoreReport() =>
        $"stencil planes programs stored to: {_statStencilStoreScenes} scenes stored, {_statStencilStoreLoads} loaded ({_statStencilStoreScaled} resampled), {_statStencilStoreUnused} not loaded, {_statStencilStoreReplaced} replaced, {_statStencilGuestBytes >> 10} KB of guest memory copied under them";

    /// <summary>The scene that begins takes its stencil from <paramref name="source"/>: the draw ring's scene entry
    /// (written before the load is decided) and the scene trace.</summary>
    private void NoteStencilSource(DepthSurfaceInfo? surface, StencilSource source)
    {
        if (_drawRing is { ScenesWritten: > 0, FrameDroppedScenes: 0 } ring)
        {
            ring.Scenes[(ring.ScenesWritten - 1) & (ScenePool - 1)].StencilFrom = source;
        }

        if (surface != null && TracingScenes)
        {
            TraceLine(string.Create(CultureInfo.InvariantCulture,
                $"[scene] stencil fmt=0x{surface.Format:X8} st=0x{surface.StencilData:X8} loadSt=0x{surface.LoadStencilData:X8} load={surface.ForceLoad} store={surface.ForceStore} stsrc={StencilSourceName(source)}"));
        }
    }

    // ------------------------------------------------------------------ the planes

    private StencilPlane? StencilPlaneAt(uint address)
    {
        for (int i = 0; i < _stencilPlanes.Count; i++)
        {
            if (_stencilPlanes[i].Address == address)
            {
                return _stencilPlanes[i];
            }
        }

        return null;
    }

    /// <summary>The plane whose memory holds <paramref name="address"/> (the one a scene used last when several do).</summary>
    private StencilPlane? StencilPlaneContaining(uint address)
    {
        StencilPlane? best = null;
        for (int i = 0; i < _stencilPlanes.Count; i++)
        {
            StencilPlane plane = _stencilPlanes[i];
            if (address < plane.Address || address - plane.Address >= plane.Bytes)
            {
                continue;
            }

            if (best == null || plane.LastScene > best.LastScene)
            {
                best = plane;
            }
        }

        return best;
    }

    /// <summary>No scene used the surface for <see cref="StencilPlaneMaxPresents"/> presents.</summary>
    private bool StencilPlaneAged(StencilPlane plane) => _presentCount - plane.LastPresent > StencilPlaneMaxPresents;

    /// <summary>Whether <paramref name="address"/> lies in a plane no scene uses any more.</summary>
    private bool InAgedStencilPlane(uint address) => StencilPlaneContaining(address) is { } plane && StencilPlaneAged(plane);

    /// <summary>Whether a plane in use holds <paramref name="address"/> and a scene used it after scene
    /// <paramref name="scene"/> (a colour surface's last one over the same memory).</summary>
    private bool StencilPlaneUsedAfter(uint address, long scene) =>
        StencilPlaneContaining(address) is { } plane && plane.LastScene > scene && !StencilPlaneAged(plane);

    private void SetStencilPlaneNewer(StencilPlane plane, bool newer)
    {
        if (plane.Newer == newer)
        {
            return;
        }

        plane.Newer = newer;
        _stencilPlanesNewer += newer ? 1 : -1;
        foreach (DepthTarget depthTarget in _depthTargets.Values)
        {
            if (depthTarget.StencilAddress != plane.Address)
            {
                continue;
            }

            // the mirror no longer holds what it held, and a stencil texture made from the image misses the stores
            _mirroredDepth.Remove((depthTarget, true));
            ForgetStencilTexture(depthTarget);
        }
    }

    /// <summary>The next read of the image's stencil texture fills it again.</summary>
    private void ForgetStencilTexture(DepthTarget depthTarget)
    {
        if (_stencilTextures.TryGetValue(depthTarget, out StencilTex? stencilTexture))
        {
            stencilTexture.Version = -1;
        }
    }

    private void ForgetStencilPlanes()
    {
        _stencilPlanes.Clear();
        _stencilPlanesNewer = 0;
        _stencilPlaneToStamp = null;
    }

    /// <summary>Makes room for one more plane: the one used longest ago leaves, one with stores not loaded yet only
    /// when every plane has some.</summary>
    private void DropOldestStencilPlane()
    {
        StencilPlane? oldest = null;
        for (int i = 0; i < _stencilPlanes.Count; i++)
        {
            StencilPlane plane = _stencilPlanes[i];
            if (oldest == null || (oldest.Newer && !plane.Newer) || (oldest.Newer == plane.Newer && plane.LastScene < oldest.LastScene))
            {
                oldest = plane;
            }
        }

        if (oldest == null)
        {
            return;
        }

        SetStencilPlaneNewer(oldest, false);
        _stencilPlanes.Remove(oldest);
    }

    /// <summary>A scene with a separate stencil plane begins: its memory is known from here on.</summary>
    private void NoteStencilPlane(DepthSurfaceInfo surface, uint rowsInSamples)
    {
        uint address = surface.StencilData;
        uint stride = surface.StrideInSamples;
        ulong end = address + (ulong)stride * rowsInSamples;
        if (stride == 0 || rowsInSamples == 0 || end > uint.MaxValue)
        {
            return;
        }

        bool tiled = (surface.Type & GuestDepthTiled) == GuestDepthTiled;
        StencilPlane? plane = StencilPlaneAt(address);
        if (plane == null)
        {
            if (_stencilPlanes.Count >= MaxStencilPlanes)
            {
                DropOldestStencilPlane();
            }

            plane = new StencilPlane { Address = address };
            _stencilPlanes.Add(plane);
        }

        if (plane.Stride != stride || plane.Tiled != tiled)
        {
            // another surface over the same memory: the stores were laid out for the old one
            SetStencilPlaneNewer(plane, false);
            plane.GuestRanges.Clear();
            plane.Stride = stride;
            plane.Tiled = tiled;
            plane.Rows = rowsInSamples;
        }
        else if (rowsInSamples > plane.Rows)
        {
            plane.Rows = rowsInSamples;
        }

        plane.OutsideCdram = address < GuestMemory.CdramStart || (ulong)address + plane.Bytes > GuestMemory.CdramEnd;
        plane.LastScene = _sceneSerial;
        plane.LastPresent = _presentCount;
        if (surface.ForceStore || plane.SceneStamp == 0)
        {
            // the scene's exact stamp needs its end, known from its first draw on; until then as a colour surface's
            plane.SceneStamp = DirtyPages.Epoch + 2;
            _stencilPlaneToStamp = plane;
        }

        if (surface.ForceStore && !plane.Newer)
        {
            plane.GuestRanges.Clear(); // the scene's tiles overwrite what was written there
        }
    }

    /// <summary>At the first draw of a scene with a plane (its end when it has none): the CPU writes swept after the
    /// guest ended the scene are newer than what the scene leaves in the image. Without that bound (no program stored to
    /// memory in this process yet, or a scene without draws) the plane's pages marked now are the writes made before the
    /// scene: they are swept here, because the epoch a later sweep gives them depends on how many of the renderer's
    /// writebacks land first (each fold takes one), and they counted as newer than the scene.</summary>
    private void StampStencilPlane()
    {
        StencilPlane plane = _stencilPlaneToStamp!;
        _stencilPlaneToStamp = null;
        uint bound = GpuQueue.ReadBound;
        if (bound == uint.MaxValue)
        {
            if (plane.OutsideCdram || !DirtyPages.Enabled)
            {
                return; // never loaded from the mirror, or no CPU write is told apart
            }

            // also the page before: a sweep marks the one after a written page
            const uint Page = 1u << DirtyPages.PageShift;
            if (DirtyPages.MarkedNow(plane.Address - Page, plane.Bytes + Page))
            {
                DirtyPages.Sweep();
            }

            bound = DirtyPages.Epoch;
        }

        plane.SceneStamp = bound + 1;
    }

    /// <summary>A transfer is about to write: the CPU's earlier writes to the planes it touches are taken now, while
    /// their page marks are the CPU's alone (afterwards the transfer's own marks are in the same pages).</summary>
    private void NoteCpuWritesBeforeTransfer(CallbackCommand transfer)
    {
        if (!DirtyPages.Enabled || transfer.WriteSize == 0)
        {
            return;
        }

        ulong writeEnd = (ulong)transfer.WriteAddress + transfer.WriteSize;
        bool swept = false;
        for (int i = 0; i < _stencilPlanes.Count; i++)
        {
            StencilPlane plane = _stencilPlanes[i];
            if (plane.OutsideCdram || transfer.WriteAddress >= (ulong)plane.Address + plane.Bytes || writeEnd <= plane.Address)
            {
                continue;
            }

            if (!swept && DirtyPages.MarkedNow(plane.Address, plane.Bytes))
            {
                DirtyPages.Sweep();
                swept = true;
            }

            CollectCpuWrites(plane, plane.Newer ? plane.Stamp : plane.SceneStamp, uint.MaxValue);
        }
    }

    /// <summary>A transfer wrote inside [<paramref name="address"/>, + <paramref name="size"/>), only
    /// <paramref name="rows"/> of it when known: guest memory is the newest content of those bytes of the planes, and the
    /// rest of each plane keeps its own. The transfer's page marks are folded, or the whole pages around a small transfer
    /// would count as written by the CPU (its writes before: <see cref="NoteCpuWritesBeforeTransfer"/>).</summary>
    private void NoteStencilTransfer(uint address, uint size, TransferRows rows)
    {
        GuestBlock written = new(address, size, size, 1);
        if (rows.Rows != 0 && rows.RowBytes != 0)
        {
            written = new GuestBlock(address + rows.Offset, rows.RowBytes, rows.Stride, rows.Rows);
            if (rows.RowBytes >= rows.Stride)
            {
                written = new GuestBlock(written.Start, written.Span, written.Span, 1); // no gap between the rows
            }
        }

        uint epoch = 0;
        for (int i = 0; i < _stencilPlanes.Count; i++)
        {
            StencilPlane plane = _stencilPlanes[i];
            if (plane.OutsideCdram || !InsidePlane(written, plane, out GuestBlock inside))
            {
                continue;
            }

            AddStencilGuestRange(plane, inside);
            if (DirtyPages.Enabled)
            {
                if (epoch == 0)
                {
                    // once: planes over the same memory would each take the other's fold for a CPU write
                    epoch = DirtyPages.FoldRange(GuestMemory.Base, written.Start, written.Span);
                }

                plane.SeenEpoch = epoch;
            }

            if (plane.Newer)
            {
                ForgetStencilTexturesOf(plane);
            }
        }
    }

    /// <summary>The part of <paramref name="block"/> that lies in the plane: its whole rows, or one run up to the plane's
    /// edge when a row crosses it. False when there is none.</summary>
    private static bool InsidePlane(GuestBlock block, StencilPlane plane, out GuestBlock inside)
    {
        ulong planeEnd = (ulong)plane.Address + plane.Bytes;
        ulong start = block.Start;
        uint rows = block.Rows;
        while (rows > 0 && start + block.RowBytes <= plane.Address)
        {
            start += block.Stride;
            rows--;
        }

        while (rows > 0 && start + (ulong)(rows - 1) * block.Stride >= planeEnd)
        {
            rows--;
        }

        if (rows == 0)
        {
            inside = default;
            return false;
        }

        ulong end = start + (ulong)(rows - 1) * block.Stride + block.RowBytes;
        if (start < plane.Address || end > planeEnd)
        {
            start = Math.Max(start, plane.Address);
            uint run = (uint)(Math.Min(end, planeEnd) - start);
            inside = new GuestBlock((uint)start, run, run, 1);
            return true;
        }

        inside = new GuestBlock((uint)start, block.RowBytes, block.Stride, rows);
        return true;
    }

    private static void AddStencilGuestRange(StencilPlane plane, uint start, uint end) =>
        AddStencilGuestRange(plane, new GuestBlock(start, end - start, end - start, 1));

    private static void AddStencilGuestRange(StencilPlane plane, GuestBlock block)
    {
        List<GuestBlock> ranges = plane.GuestRanges;
        if (ranges.Contains(block))
        {
            return; // the copy reads the memory as it is when the mirror takes it
        }

        if (ranges.Count >= MaxStencilGuestRanges)
        {
            uint start = block.Start;
            uint end = block.Start + block.Span;
            foreach (GuestBlock earlier in ranges)
            {
                start = Math.Min(start, earlier.Start);
                end = Math.Max(end, earlier.Start + earlier.Span);
            }

            ranges.Clear();
            block = new GuestBlock(start, end - start, end - start, 1);
        }

        ranges.Add(block);
    }

    /// <summary>Copies a block of guest memory into the plane's bytes of the mirror; the bytes between its rows keep
    /// theirs.</summary>
    private void CopyGuestBlockToMirror(GuestBlock block)
    {
        if (block.Rows == 1)
        {
            CopyGuestToMirror(block.Start, block.RowBytes, block.Start - GuestMemory.CdramStart);
            return;
        }

        (Buffer source, ulong sourceOffset) = UploadSpan(GuestMemory.ReadSpan(block.Start, (int)block.Span), 16);
        _statMirrorCopyBytes += block.Span;
        EndRendering();
        // the same order as CopyGuestToMirror: after the stores and reads of earlier draws
        BufferBarrier(_mirror, MirrorStages, PipelineStageFlags.TransferBit,
            AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit | AccessFlags.TransferWriteBit, AccessFlags.TransferWriteBit);
        const int MaxRegions = 64;
        BufferCopy* regions = stackalloc BufferCopy[MaxRegions];
        ulong mirrorOffset = block.Start - GuestMemory.CdramStart;
        for (uint first = 0; first < block.Rows;)
        {
            uint count = Math.Min(MaxRegions, block.Rows - first);
            for (uint index = 0; index < count; index++)
            {
                ulong rowOffset = (ulong)(first + index) * block.Stride;
                regions[index] = new BufferCopy(sourceOffset + rowOffset, mirrorOffset + rowOffset, block.RowBytes);
            }

            _vk.CmdCopyBuffer(Cmd, source, _mirror, count, regions);
            first += count;
        }

        CostCopyBytes((long)block.Bytes * 2);
        BufferBarrier(_mirror, PipelineStageFlags.TransferBit, MirrorStages,
            AccessFlags.TransferWriteBit, AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit | AccessFlags.TransferReadBit | AccessFlags.TransferWriteBit);
    }

    /// <summary>A colour writeback landed in guest memory over [<paramref name="start"/>, <paramref name="end"/>): its
    /// page marks are the renderer's (VulkanRenderer.CpuWrittenSurface.cs).</summary>
    private void NoteStencilWriteback(ulong start, ulong end, uint epoch)
    {
        for (int i = 0; i < _stencilPlanes.Count; i++)
        {
            StencilPlane plane = _stencilPlanes[i];
            if (plane.Address < end && start < (ulong)plane.Address + plane.Bytes)
            {
                plane.SeenEpoch = epoch;
            }
        }
    }

    private void ForgetStencilTexturesOf(StencilPlane plane)
    {
        foreach (DepthTarget depthTarget in _depthTargets.Values)
        {
            if (depthTarget.StencilAddress == plane.Address)
            {
                ForgetStencilTexture(depthTarget);
            }
        }
    }

    // ------------------------------------------------------------------ stores into a plane

    /// <summary>
    /// A mapped slot (<see cref="PrepareMapped"/>) starts at <paramref name="address"/>. True when that is inside a
    /// stencil plane and the mirror is ready there for the draw: the program stores (the mirror becomes the plane's
    /// newest copy), or an earlier one did and nothing replaced its stores. False: the slot is prepared as any other
    /// memory. The declared size says nothing about what is stored (Killzone declares 16 bytes and stores the plane).
    /// </summary>
    private bool MapStencilPlane(uint address, int declaredBytes, bool writes)
    {
        StencilPlane? plane = StencilPlaneContaining(address);
        if (plane == null || (!writes && !plane.Newer))
        {
            return false;
        }

        if (StencilPlaneAged(plane))
        {
            SetStencilPlaneNewer(plane, false);
            return false;
        }

        if (plane.Newer)
        {
            RefreshStencilMirror(plane, plane.Stamp); // before this scene's stores move the stamp
        }
        else
        {
            // the scene's own surface, force-stored: its tiles overwrite the plane when the scene ends
            bool replacedAtSceneEnd = _inScene && _scene?.Depth is { ForceStore: true } own && own.StencilData == plane.Address;
            if (!s_stencilMemoryLoad || replacedAtSceneEnd || !FillStencilMirror(plane))
            {
                return false;
            }

            SetStencilPlaneNewer(plane, true);
            plane.StoreScene = -1;
        }

        if (writes)
        {
            NoteStencilStore(plane);
        }

        if (DepthTargetContaining(address, out _) is { Scale: 1f })
        {
            return true; // as any read of a plane from its native image: nothing past it is copied
        }

        // the slot's bytes past the plane, and the stores the CPU reads back, as for any other memory
        uint size = (uint)Math.Min(Math.Min(declaredBytes, MappedWindowBytes), GuestMemory.CdramEnd - address);
        uint end = address + size;
        uint planeEnd = plane.Address + plane.Bytes;
        if (end > planeEnd)
        {
            CopyGuestToMirrorExceptGpuWritten(planeEnd, end - planeEnd);
        }

        if (writes)
        {
            NoteGpuWritten(address, end);
        }

        return true;
    }

    private void NoteStencilStore(StencilPlane plane)
    {
        _mirrorWritesPending = true;
        if (plane.StoreScene == _sceneSerial)
        {
            return;
        }

        // the CPU writes from here on are newer than the stores (the same stamp as NoteGpuWritten's)
        uint bound = GpuQueue.ReadBound;
        uint stamp = bound + 1;
        if (bound == uint.MaxValue)
        {
            DirtyPages.Sweep();
            stamp = DirtyPages.Epoch + 1;
        }

        plane.Stamp = stamp;
        plane.StoreScene = _sceneSerial;
        ForgetStencilTexturesOf(plane); // made from the plane before these stores
        GpuQueue.SceneEndSweeps = true;
        _statStencilStoreScenes++;
        if (_diagActive != null)
        {
            TraceLine($"[mirror] draw id={NextDrawId - 1} stores into the stencil plane 0x{plane.Address:X8}: the next scene that force-loads it reads the stores");
        }
    }

    /// <summary>Before the first store: the mirror takes the plane's current stencil (its newest image's, else guest
    /// memory's). False when the plane cannot be loaded back later (the stores then stay in the mirror only, as before).</summary>
    private bool FillStencilMirror(StencilPlane plane)
    {
        DepthTarget? image = null;
        foreach (DepthTarget depthTarget in _depthTargets.Values)
        {
            if (depthTarget.StencilAddress == plane.Address && depthTarget.LastScene != 0 && (image == null || depthTarget.LastScene > image.LastScene))
            {
                image = depthTarget;
            }
        }

        bool oneTexelPerSample = image == null
            || (image.Samples == SampleCountFlags.Count1Bit && image.TexelsPerSampleX == 1f && image.TexelsPerSampleY == 1f);
        if (plane.Tiled || !oneTexelPerSample)
        {
            WarnStencilStoresUnused(plane.Address, plane.Tiled ? "the plane is tiled" : "the surface is multisampled");
            _statStencilStoreUnused++;
            return false;
        }

        // guest memory only where no image covers the plane: it is half a megabyte, uploaded in every storing frame
        uint coveredWidth = image == null ? 0 : Math.Min(plane.Stride, (uint)MathF.Round(image.Width / image.Scale));
        uint coveredRows = image == null ? 0 : Math.Min(plane.Rows, (uint)MathF.Round(image.Height / image.Scale));
        uint firstRow = coveredWidth < plane.Stride ? 0 : coveredRows;
        if (firstRow < plane.Rows)
        {
            uint bytes = (plane.Rows - firstRow) * plane.Stride;
            CopyGuestToMirrorExceptGpuWritten(plane.Address + firstRow * plane.Stride, bytes);
            _statStencilGuestBytes += bytes;
        }

        if (image is { Scale: 1f })
        {
            // the mirror may still hold stores that were replaced since: copied again
            _mirroredDepth.Remove((image, true));
            image.EverRead = true; // a tiler keeps storing its stencil from here on, as for the scaled copy
            if (!MirrorDepthTarget(image, true))
            {
                return false;
            }
        }
        else if (image != null && !MirrorScaledStencil(image, plane))
        {
            return false;
        }

        plane.RefreshedScene = -1;
        RefreshStencilMirror(plane, plane.SceneStamp);
        return true;
    }

    /// <summary>
    /// The mirror's copy of the plane takes the guest memory written since, once per scene: the ranges transfers wrote
    /// and the pages the CPU wrote from dirty-page epoch <paramref name="stamp"/> on. The bytes around them keep the
    /// programs' stores.
    /// </summary>
    private void RefreshStencilMirror(StencilPlane plane, uint stamp)
    {
        if (plane.RefreshedScene != _sceneSerial)
        {
            plane.RefreshedScene = _sceneSerial;
            if (DirtyPages.Enabled && GpuQueue.ReadBound == uint.MaxValue)
            {
                DirtyPages.Sweep(); // the frame's own sweep may be older than the write; a bound was swept already
            }

            CollectCpuWrites(plane, stamp, GpuQueue.ReadBound);
        }

        foreach (GuestBlock block in plane.GuestRanges)
        {
            BeginFrameIfNeeded();
            CopyGuestBlockToMirror(block);
            _statStencilGuestBytes += block.Bytes;
        }

        plane.GuestRanges.Clear();
    }

    /// <summary>
    /// Adds the plane's pages the CPU wrote from epoch <paramref name="stamp"/> on, up to <paramref name="bound"/>
    /// (<see cref="uint.MaxValue"/>: all swept so far), to its guest ranges. The first and
    /// last pages of a plane of more than four pages do not count: they are shared with the memory around it. A sweep
    /// also marks the page after a written one (DirtyPages), so the last page of each run is left out.
    /// </summary>
    private static void CollectCpuWrites(StencilPlane plane, uint stamp, uint bound)
    {
        if (!DirtyPages.Enabled || stamp == 0)
        {
            return;
        }

        const uint Page = 1u << DirtyPages.PageShift;
        uint seen = Math.Min(bound, DirtyPages.Epoch); // before the check: the guest sweeps at its scenes' ends meanwhile
        uint from = CpuWriteStamp(stamp, plane.SeenEpoch);
        uint first = plane.Address;
        uint last = plane.Address + plane.Bytes;
        if (plane.Bytes > 4 * Page)
        {
            first = ((first + Page - 1) & ~(Page - 1)) + Page;
            last = (last & ~(Page - 1)) - Page;
        }

        if (last > first && DirtyPages.WrittenBetween(first, last - first, from, bound))
        {
            uint runStart = 0;
            bool inRun = false;
            for (uint at = first; at < last;)
            {
                uint next = Math.Min((at & ~(Page - 1)) + Page, last);
                bool written = DirtyPages.WrittenBetween(at, next - at, from, bound);
                if (written && !inRun)
                {
                    runStart = at;
                }
                else if (!written && inRun)
                {
                    uint runEnd = at - Page;
                    AddStencilGuestRange(plane, runStart, runEnd > runStart ? runEnd : at);
                }

                inRun = written;
                at = next;
            }

            if (inRun)
            {
                AddStencilGuestRange(plane, runStart, last);
            }
        }

        plane.SeenEpoch = Math.Max(plane.SeenEpoch, seen);
    }

    /// <summary>A program stores at <paramref name="address"/>, outside CDRAM: when that is a stencil plane, the scenes
    /// that load the surface do not see it (one warning, counted once per scene).</summary>
    private void NoteStencilStoreOutsideCdram(uint address)
    {
        if (StencilPlaneContaining(address) is not { OutsideCdram: true } plane || StencilPlaneAged(plane) || plane.StoreScene == _sceneSerial)
        {
            return;
        }

        plane.StoreScene = _sceneSerial;
        WarnStencilStoresUnused(plane.Address, "the plane is outside CDRAM");
        _statStencilStoreUnused++;
    }

    /// <summary>The stencil plane one of a storing draw's uniform buffers lies in (0: none), for the F8 draw lines.</summary>
    private uint StoredStencilPlane(uint[] addresses)
    {
        if (_stencilPlanes.Count == 0)
        {
            return 0;
        }

        foreach (uint address in addresses)
        {
            if (address != 0 && StencilPlaneContaining(address) is { } plane)
            {
                return plane.Address;
            }
        }

        return 0;
    }

    /// <summary>The mirror holds newer stencil than <paramref name="depthTarget"/>'s image: <see cref="MirrorDepthTarget"/>
    /// must not copy the image over it. A stencil texture of a scaled image takes the stores before it comes here
    /// (<see cref="CopyStencilStores"/>); without that pass the image is copied there in packed rows of its own size,
    /// which replaces the plane's bytes, and the stores are gone.</summary>
    private bool KeepStencilStores(DepthTarget depthTarget)
    {
        if (StencilPlaneAt(depthTarget.StencilAddress) is not { Newer: true } plane)
        {
            return false;
        }

        if (StencilStoresReplaced(plane))
        {
            return false;
        }

        if (depthTarget.Scale == 1f)
        {
            // a read in the scene that stores waits for the stores, as any mapped read does
            AwaitMirrorWrites(PipelineStageFlags.TransferBit, AccessFlags.TransferReadBit);
            return true;
        }

        WarnStencilStoresUnused(plane.Address, TextureWithoutResampling);
        _statStencilStoreUnused++;
        SetStencilPlaneNewer(plane, false);
        return false;
    }

    private const string TextureWithoutResampling = "the plane is sampled as a texture at another internal resolution and the resampling pass is unavailable";

    private static void WarnStencilStoresUnused(uint address, string reason) =>
        Log.WarnOnce($"stencil-stores-{address:X8}-{reason}", $"[gpu] a program stored into the stencil plane 0x{address:X8} and the scenes that load the surface do not see the stores: {reason}");

    // ------------------------------------------------------------------ loads

    /// <summary>
    /// A scene with a depth/stencil surface begins, after its depth seed and before its first rendering: a force load
    /// takes the stores programs left in the plane, then a force store ends them (the scene's tiles overwrite the
    /// plane). <paramref name="seedClearedInPass"/>: the seed is the first rendering's clear, which would erase the
    /// loaded stencil; it becomes a clear before the load.
    /// </summary>
    private StencilSource TakeStencilStores(BeginSceneCommand scene, DepthSurfaceInfo surface, DepthTarget depthTarget, float texelsPerSampleX, float texelsPerSampleY,
        ref bool seedClearedInPass, StencilSource source)
    {
        if (surface.ForceLoad && surface.LoadStencilData != 0 && StencilPlaneAt(surface.LoadStencilData) is { Newer: true } loaded)
        {
            string? unsupported = null;
            if (scene.Multisample != 0 || depthTarget.Samples != SampleCountFlags.Count1Bit || texelsPerSampleX != 1f || texelsPerSampleY != 1f)
            {
                unsupported = "the scene is multisampled";
            }
            else if (surface.StrideInSamples != loaded.Stride)
            {
                unsupported = "the scene's stride is another";
            }

            if (StencilStoresReplaced(loaded))
            {
                source = StencilSource.StoresReplaced;
            }
            else if (unsupported == null && LoadStencilPlane(scene, depthTarget, loaded, ref seedClearedInPass))
            {
                source = StencilSource.Stores;
            }
            else
            {
                WarnStencilStoresUnused(loaded.Address, unsupported ?? "the resampling pass is unavailable");
                _statStencilStoreUnused++;
                source = StencilSource.StoresNotLoaded;
            }
        }

        if (surface.ForceStore && StencilPlaneAt(surface.StencilData) is { Newer: true } stored)
        {
            stored.GuestRanges.Clear();
            SetStencilPlaneNewer(stored, false);
        }

        return source;
    }

    /// <summary>A colour surface rendered over the plane's memory after the stores (they are dropped). Otherwise the
    /// mirror takes what the CPU and transfers wrote since, and holds the plane's newest content.</summary>
    private bool StencilStoresReplaced(StencilPlane plane)
    {
        if (RenderTargetContaining(plane.Address) is { } target && target.LastScene > plane.StoreScene)
        {
            Log.InfoOnce($"stencil-stores-replaced-{plane.Address:X8}", $"[gpu] stencil plane 0x{plane.Address:X8}: a colour surface rendered there after a program stored to it; the surface keeps its image (present {_presentCount})");
            _statStencilStoreReplaced++;
            SetStencilPlaneNewer(plane, false);
            return true;
        }

        RefreshStencilMirror(plane, plane.Stamp);
        return false;
    }

    /// <summary>Copies the plane's stores from the mirror into the stencil aspect of <paramref name="depthTarget"/>.</summary>
    private bool LoadStencilPlane(BeginSceneCommand scene, DepthTarget depthTarget, StencilPlane plane, ref bool seedClearedInPass)
    {
        uint width = Math.Min(scene.Width, plane.Stride);
        uint height = Math.Min(scene.Height, plane.Rows);
        uint imageWidth = Math.Min(depthTarget.Width, ScaleDim(width, depthTarget.Scale));
        uint imageHeight = Math.Min(depthTarget.Height, ScaleDim(height, depthTarget.Scale));
        bool scaled = depthTarget.Scale != 1f;
        if (_mirror.Handle == 0 || imageWidth == 0 || imageHeight == 0 || (scaled && !EnsureStencilScale()))
        {
            return false;
        }

        BeginFrameIfNeeded();
        EndRendering();
        if (seedClearedInPass)
        {
            _statSeedInPass--;
            ClearDepthToZero(depthTarget);
            seedClearedInPass = false;
        }

        uint planeOffset = plane.Address - GuestMemory.CdramStart;
        Buffer rows = _mirror;
        ulong rowsOffset = planeOffset;
        uint rowLength = plane.Stride;
        if (scaled)
        {
            rowLength = ResampleStencilStores(plane, width, height, imageWidth, imageHeight, depthTarget.Scale);
            rows = _stencilRows;
            rowsOffset = 0;
            _statStencilStoreScaled++;
        }
        else
        {
            BufferBarrier(_mirror, MirrorStages, PipelineStageFlags.TransferBit, MirrorWrites, AccessFlags.TransferReadBit);
        }

        const AccessFlags AttachmentAccess = AccessFlags.DepthStencilAttachmentReadBit | AccessFlags.DepthStencilAttachmentWriteBit;
        Barrier(depthTarget.Image, ImageLayout.DepthStencilAttachmentOptimal, ImageLayout.TransferDstOptimal, DepthStencilAspect,
            DepthTestStages | PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit, AttachmentAccess | AccessFlags.TransferWriteBit, AccessFlags.TransferWriteBit);
        BufferImageCopy region = new()
        {
            BufferOffset = rowsOffset,
            BufferRowLength = rowLength,
            BufferImageHeight = imageHeight,
            ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.StencilBit, 0, 0, 1),
            ImageExtent = new Extent3D(imageWidth, imageHeight, 1),
        };
        DevStampOp();
        CostCopy(region.ImageExtent, Format.R8Uint);
        _vk.CmdCopyBufferToImage(Cmd, rows, depthTarget.Image, ImageLayout.TransferDstOptimal, 1, in region);
        Barrier(depthTarget.Image, ImageLayout.TransferDstOptimal, ImageLayout.DepthStencilAttachmentOptimal, DepthStencilAspect,
            PipelineStageFlags.TransferBit, DepthTestStages, AccessFlags.TransferWriteBit, AttachmentAccess);
        if (!scaled)
        {
            BufferBarrier(_mirror, PipelineStageFlags.TransferBit, MirrorStages, AccessFlags.TransferReadBit, AccessFlags.ShaderReadBit | MirrorWrites);
        }

        depthTarget.Version++;
        depthTarget.LastTouchedFrame = FrameCount;
        _statStencilStoreLoads++;
        Log.InfoOnce($"stencil-stores-loaded-{plane.Address:X8}-{depthTarget.Scale}", $"[gpu] stencil plane 0x{plane.Address:X8} force-loaded from the memory a program stored to: {width}x{height} samples into {imageWidth}x{imageHeight} at scale {depthTarget.Scale} (present {_presentCount})");
        return true;
    }

    /// <summary>Resamples the plane's first <paramref name="width"/> x <paramref name="height"/> bytes of the mirror into
    /// <see cref="_stencilRows"/> at the image's size, ready for a transfer out of it; returns its row length. Outside a
    /// rendering, once <see cref="EnsureStencilScale"/> returned true.</summary>
    private uint ResampleStencilStores(StencilPlane plane, uint width, uint height, uint imageWidth, uint imageHeight, float scale)
    {
        uint rowLength = Align(imageWidth, 4);
        EnsureStencilRows((ulong)rowLength * imageHeight);
        BufferBarrier(_mirror, MirrorStages, PipelineStageFlags.ComputeShaderBit, MirrorWrites, AccessFlags.ShaderReadBit);
        BufferBarrier(_stencilRows, PipelineStageFlags.TransferBit | PipelineStageFlags.ComputeShaderBit, PipelineStageFlags.ComputeShaderBit,
            AccessFlags.TransferWriteBit | AccessFlags.ShaderWriteBit, AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit);
        ResampleStencil(new StencilRegion(_mirror, plane.Address - GuestMemory.CdramStart, plane.Stride, width, height),
            new StencilRegion(_stencilRows, 0, rowLength, imageWidth, imageHeight), 1f / scale);
        BufferBarrier(_stencilRows, PipelineStageFlags.ComputeShaderBit, PipelineStageFlags.TransferBit, AccessFlags.ShaderWriteBit, AccessFlags.TransferReadBit);
        BufferBarrier(_mirror, PipelineStageFlags.ComputeShaderBit, MirrorStages, AccessFlags.ShaderReadBit, AccessFlags.ShaderReadBit | MirrorWrites);
        return rowLength;
    }

    /// <summary>
    /// The stencil texture of a scaled image whose plane a program stored to: <paramref name="stencilTexture"/>
    /// (<paramref name="width"/> x <paramref name="height"/> texels at the image's scale) takes the stores. False when
    /// the plane has none, or the resampling pass is unavailable.
    /// </summary>
    private bool CopyStencilStores(DepthTarget depthTarget, StencilTex stencilTexture, uint width, uint height)
    {
        if (StencilPlaneAt(depthTarget.StencilAddress) is not { Newer: true } plane || _mirror.Handle == 0 || StencilStoresReplaced(plane))
        {
            return false;
        }

        if (!EnsureStencilScale())
        {
            WarnStencilStoresUnused(plane.Address, TextureWithoutResampling);
            return false;
        }

        uint planeWidth = Math.Min(plane.Stride, (uint)MathF.Round(width / depthTarget.Scale));
        uint planeHeight = Math.Min(plane.Rows, (uint)MathF.Round(height / depthTarget.Scale));
        if (planeWidth == 0 || planeHeight == 0)
        {
            return false;
        }

        BeginFrameIfNeeded();
        EndRendering();
        uint rowLength = ResampleStencilStores(plane, planeWidth, planeHeight, width, height, depthTarget.Scale);
        Barrier(stencilTexture.Image, ImageLayout.ShaderReadOnlyOptimal, ImageLayout.TransferDstOptimal, ImageAspectFlags.ColorBit,
            PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.VertexShaderBit, PipelineStageFlags.TransferBit,
            AccessFlags.ShaderReadBit, AccessFlags.TransferWriteBit);
        BufferImageCopy region = new()
        {
            BufferRowLength = rowLength,
            BufferImageHeight = height,
            ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            ImageExtent = new Extent3D(width, height, 1),
        };
        CostCopy(region.ImageExtent, Format.R8Uint);
        _vk.CmdCopyBufferToImage(Cmd, _stencilRows, stencilTexture.Image, ImageLayout.TransferDstOptimal, 1, in region);
        Barrier(stencilTexture.Image, ImageLayout.TransferDstOptimal, ImageLayout.ShaderReadOnlyOptimal, ImageAspectFlags.ColorBit,
            PipelineStageFlags.TransferBit, PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.VertexShaderBit,
            AccessFlags.TransferWriteBit, AccessFlags.ShaderReadBit);
        return true;
    }

    // ------------------------------------------------------------------ resampling (internal resolution other than 1)

    /// <summary>A stencil plane in a buffer: one byte per sample, rows of <paramref name="Stride"/> bytes (a multiple of 4).</summary>
    private readonly record struct StencilRegion(Buffer Buffer, uint Offset, uint Stride, uint Width, uint Height);

    /// <summary>The push constants of <see cref="StencilScaleGlsl"/>.</summary>
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct StencilScalePush
    {
        public uint SourceOffset;
        public uint SourceStride;
        public uint SourceWidth;
        public uint SourceHeight;
        public uint DestinationOffset;
        public uint DestinationStride;
        public uint DestinationWidth;
        public uint DestinationHeight;
        public float SourcePerDestination;
    }

    /// <summary>Each destination sample takes the source sample under its centre (nearest); four samples per word, the
    /// bytes past the region's width keep theirs.</summary>
    internal const string StencilScaleGlsl = """
#version 450
layout(local_size_x = 8, local_size_y = 8) in;
layout(std430, set = 0, binding = 0) readonly buffer SourceRows { uint sourceWords[]; };
layout(std430, set = 0, binding = 1) buffer DestinationRows { uint destinationWords[]; };
layout(push_constant) uniform Regions
{
    uint sourceOffset;
    uint sourceStride;
    uint sourceWidth;
    uint sourceHeight;
    uint destinationOffset;
    uint destinationStride;
    uint destinationWidth;
    uint destinationHeight;
    float sourcePerDestination;
} regions;
uint stencilAt(uint column, uint row)
{
    uint sourceColumn = min(uint((float(column) + 0.5) * regions.sourcePerDestination), regions.sourceWidth - 1u);
    uint sourceRow = min(uint((float(row) + 0.5) * regions.sourcePerDestination), regions.sourceHeight - 1u);
    uint offset = regions.sourceOffset + sourceRow * regions.sourceStride + sourceColumn;
    return (sourceWords[offset >> 2] >> ((offset & 3u) * 8u)) & 0xFFu;
}
void main()
{
    uint firstColumn = gl_GlobalInvocationID.x * 4u;
    uint row = gl_GlobalInvocationID.y;
    if (firstColumn >= regions.destinationWidth || row >= regions.destinationHeight)
    {
        return;
    }
    uint wordIndex = (regions.destinationOffset + row * regions.destinationStride + firstColumn) >> 2;
    uint word = destinationWords[wordIndex];
    for (uint lane = 0u; lane < 4u; lane++)
    {
        uint column = firstColumn + lane;
        if (column < regions.destinationWidth)
        {
            uint shift = lane * 8u;
            word = (word & ~(0xFFu << shift)) | (stencilAt(column, row) << shift);
        }
    }
    destinationWords[wordIndex] = word;
}
""";

    private DescriptorSetLayout _stencilScaleSetLayout;
    private PipelineLayout _stencilScalePipelineLayout;
    private ShaderModule _stencilScaleModule;
    private Pipeline _stencilScalePipeline;
    private bool _stencilScaleFailed;
    private Buffer _stencilRows;
    private DeviceMemory _stencilRowsMem;
    private ulong _stencilRowsBytes;

    /// <summary>Creates the resampling pipeline at its first use; false when the device or compiler refused it.</summary>
    private bool EnsureStencilScale()
    {
        if (_stencilScalePipeline.Handle != 0)
        {
            return true;
        }

        if (_stencilScaleFailed)
        {
            return false;
        }

        try
        {
            DescriptorSetLayoutBinding* bindings = stackalloc DescriptorSetLayoutBinding[2];
            bindings[0] = new DescriptorSetLayoutBinding(0, DescriptorType.StorageBuffer, 1, ShaderStageFlags.ComputeBit);
            bindings[1] = new DescriptorSetLayoutBinding(1, DescriptorType.StorageBuffer, 1, ShaderStageFlags.ComputeBit);
            var setLayoutInfo = new DescriptorSetLayoutCreateInfo { SType = StructureType.DescriptorSetLayoutCreateInfo, BindingCount = 2, PBindings = bindings };
            _vk.CreateDescriptorSetLayout(_dev, in setLayoutInfo, null, out _stencilScaleSetLayout).Ok("stencil scale set layout");
            DescriptorSetLayout setLayout = _stencilScaleSetLayout;
            var pushRange = new PushConstantRange(ShaderStageFlags.ComputeBit, 0, (uint)sizeof(StencilScalePush));
            var layoutInfo = new PipelineLayoutCreateInfo
            {
                SType = StructureType.PipelineLayoutCreateInfo,
                SetLayoutCount = 1,
                PSetLayouts = &setLayout,
                PushConstantRangeCount = 1,
                PPushConstantRanges = &pushRange,
            };
            _vk.CreatePipelineLayout(_dev, in layoutInfo, null, out _stencilScalePipelineLayout).Ok("stencil scale pipeline layout");
            byte[] spirv = _compiler.CompileBuiltin(StencilScaleGlsl, ShaderKind.ComputeShader, out string? error) ?? throw new InvalidOperationException($"stencil scale shader: {error}");
            _stencilScaleModule = CreateShaderModule(spirv);
            byte* entry = stackalloc byte[5] { (byte)'m', (byte)'a', (byte)'i', (byte)'n', 0 };
            var pipelineInfo = new ComputePipelineCreateInfo
            {
                SType = StructureType.ComputePipelineCreateInfo,
                Stage = new PipelineShaderStageCreateInfo
                {
                    SType = StructureType.PipelineShaderStageCreateInfo,
                    Stage = ShaderStageFlags.ComputeBit,
                    Module = _stencilScaleModule,
                    PName = entry,
                },
                Layout = _stencilScalePipelineLayout,
            };
            _vk.CreateComputePipelines(_dev, default, 1, in pipelineInfo, null, out _stencilScalePipeline).Ok("stencil scale pipeline");
            return true;
        }
        catch (Exception exception)
        {
            _stencilScaleFailed = true;
            Log.Warn($"[gpu] stencil planes programs store to cannot be resampled ({exception.Message}): at another internal resolution than native they keep their image");
            return false;
        }
    }

    /// <summary>The buffer of packed rows at the image's size, at least <paramref name="bytes"/> long.</summary>
    private void EnsureStencilRows(ulong bytes)
    {
        if (_stencilRowsBytes >= bytes)
        {
            return;
        }

        if (_stencilRows.Handle != 0)
        {
            Buffer oldBuffer = _stencilRows;
            DeviceMemory oldMemory = _stencilRowsMem;
            DestroyAfterGpu(() => _core.DestroyBuffer(oldBuffer, oldMemory));
        }

        (_stencilRows, _stencilRowsMem) = _core.CreateDeviceBuffer(bytes,
            BufferUsageFlags.StorageBufferBit | BufferUsageFlags.TransferSrcBit | BufferUsageFlags.TransferDstBit, MemCat.Region);
        _stencilRowsBytes = bytes;
    }

    /// <summary>Copies the stencil of a scaled image into the plane's bytes of the mirror, at guest size.</summary>
    private bool MirrorScaledStencil(DepthTarget image, StencilPlane plane)
    {
        if (!EnsureStencilScale())
        {
            return false;
        }

        uint width = Math.Min(plane.Stride, (uint)MathF.Round(image.Width / image.Scale));
        uint height = Math.Min(plane.Rows, (uint)MathF.Round(image.Height / image.Scale));
        uint rowLength = Align(image.Width, 4);
        EnsureStencilRows((ulong)rowLength * image.Height);
        EndRendering();
        Barrier(image.Image, ImageLayout.DepthStencilAttachmentOptimal, ImageLayout.TransferSrcOptimal, DepthStencilAspect,
            DepthTestStages, PipelineStageFlags.TransferBit, AccessFlags.DepthStencilAttachmentWriteBit, AccessFlags.TransferReadBit);
        BufferBarrier(_stencilRows, PipelineStageFlags.TransferBit | PipelineStageFlags.ComputeShaderBit, PipelineStageFlags.TransferBit,
            AccessFlags.TransferWriteBit | AccessFlags.ShaderWriteBit, AccessFlags.TransferWriteBit);
        BufferImageCopy region = new()
        {
            BufferRowLength = rowLength,
            BufferImageHeight = image.Height,
            ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.StencilBit, 0, 0, 1),
            ImageExtent = new Extent3D(image.Width, image.Height, 1),
        };
        DevStampOp();
        CostCopy(region.ImageExtent, Format.R8Uint);
        _vk.CmdCopyImageToBuffer(Cmd, image.Image, ImageLayout.TransferSrcOptimal, _stencilRows, 1, in region);
        Barrier(image.Image, ImageLayout.TransferSrcOptimal, ImageLayout.DepthStencilAttachmentOptimal, DepthStencilAspect,
            PipelineStageFlags.TransferBit, DepthTestStages, AccessFlags.TransferReadBit, AccessFlags.DepthStencilAttachmentReadBit | AccessFlags.DepthStencilAttachmentWriteBit);
        BufferBarrier(_stencilRows, PipelineStageFlags.TransferBit, PipelineStageFlags.ComputeShaderBit, AccessFlags.TransferWriteBit, AccessFlags.ShaderReadBit);
        const AccessFlags MirrorAccess = MirrorWrites | AccessFlags.ShaderReadBit | AccessFlags.TransferReadBit;
        BufferBarrier(_mirror, MirrorStages, PipelineStageFlags.ComputeShaderBit, MirrorAccess, AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit);
        ResampleStencil(new StencilRegion(_stencilRows, 0, rowLength, image.Width, image.Height),
            new StencilRegion(_mirror, plane.Address - GuestMemory.CdramStart, plane.Stride, width, height), image.Scale);
        BufferBarrier(_mirror, PipelineStageFlags.ComputeShaderBit, MirrorStages, AccessFlags.ShaderWriteBit, MirrorAccess);
        image.LastTouchedFrame = FrameCount;
        image.EverRead = true;
        return true;
    }

    /// <summary>Records the resampling of <paramref name="source"/> into <paramref name="destination"/> (the caller
    /// orders both buffers and is outside a rendering).</summary>
    private void ResampleStencil(in StencilRegion source, in StencilRegion destination, float sourcePerDestination)
    {
        DescriptorSet set = AllocSet(_stencilScaleSetLayout);
        DescriptorBufferInfo* buffers = stackalloc DescriptorBufferInfo[2];
        buffers[0] = StencilWindow(source, out uint sourceOffset);
        buffers[1] = StencilWindow(destination, out uint destinationOffset);
        WriteDescriptorSet* writes = stackalloc WriteDescriptorSet[2];
        for (uint binding = 0; binding < 2; binding++)
        {
            writes[binding] = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = set,
                DstBinding = binding,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.StorageBuffer,
                PBufferInfo = &buffers[binding],
            };
        }

        _vk.UpdateDescriptorSets(_dev, 2, writes, 0, null);
        var push = new StencilScalePush
        {
            SourceOffset = sourceOffset,
            SourceStride = source.Stride,
            SourceWidth = source.Width,
            SourceHeight = source.Height,
            DestinationOffset = destinationOffset,
            DestinationStride = destination.Stride,
            DestinationWidth = destination.Width,
            DestinationHeight = destination.Height,
            SourcePerDestination = sourcePerDestination,
        };
        CommandBuffer commands = Cmd;
        _vk.CmdBindPipeline(commands, PipelineBindPoint.Compute, _stencilScalePipeline);
        _vk.CmdBindDescriptorSets(commands, PipelineBindPoint.Compute, _stencilScalePipelineLayout, 0, 1, &set, 0, null);
        _vk.CmdPushConstants(commands, _stencilScalePipelineLayout, ShaderStageFlags.ComputeBit, 0, (uint)sizeof(StencilScalePush), &push);
        // four samples per invocation across, 8x8 invocations per group
        _vk.CmdDispatch(commands, (destination.Width + 31) / 32, (destination.Height + 7) / 8, 1);
        // the push constants just written replace the draws': the next draw binds its pipeline and sets them again
        _boundPipeline = default;
    }

    /// <summary>The storage-buffer window that holds a region (the mirror is larger than some devices' maximum range):
    /// its start aligned for the device, <paramref name="offset"/> the region's bytes inside it.</summary>
    private DescriptorBufferInfo StencilWindow(in StencilRegion region, out uint offset)
    {
        ulong alignment = Math.Max(4, _core.Properties.Limits.MinStorageBufferOffsetAlignment);
        ulong start = region.Offset / alignment * alignment;
        offset = (uint)(region.Offset - start);
        return new DescriptorBufferInfo(region.Buffer, start, offset + (ulong)region.Stride * region.Height);
    }

    /// <summary>With the device idle (the renderer's end).</summary>
    private void DestroyStencilMemory()
    {
        ForgetStencilPlanes();
        if (_stencilRows.Handle != 0)
        {
            _core.DestroyBuffer(_stencilRows, _stencilRowsMem);
            _stencilRows = default;
            _stencilRowsBytes = 0;
        }

        if (_stencilScalePipeline.Handle != 0)
        {
            _vk.DestroyPipeline(_dev, _stencilScalePipeline, null);
        }

        if (_stencilScaleModule.Handle != 0)
        {
            _vk.DestroyShaderModule(_dev, _stencilScaleModule, null);
        }

        if (_stencilScalePipelineLayout.Handle != 0)
        {
            _vk.DestroyPipelineLayout(_dev, _stencilScalePipelineLayout, null);
        }

        if (_stencilScaleSetLayout.Handle != 0)
        {
            _vk.DestroyDescriptorSetLayout(_dev, _stencilScaleSetLayout, null);
        }
    }
}
