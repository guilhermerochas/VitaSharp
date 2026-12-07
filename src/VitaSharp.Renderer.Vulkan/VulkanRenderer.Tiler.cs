using Silk.NET.Vulkan;
using VitaSharp.Core.Gpu;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// Tile-based GPUs (<see cref="GpuQuirk.TileBased"/>: Adreno, Mali, PowerVR, Apple): what a rendering loads into
/// the tiles and stores back is chosen per scene, so tile memory is not written out when the Vita would not have
/// written it either.
/// <list type="bullet">
/// <item>Single-sampled renderings are recorded into a secondary command buffer and begun in the primary only when
/// they end (as multisampled ones always are, VulkanRenderer.MsaaNative.cs), so the store ops are chosen knowing
/// whether the scene goes on. Depth/stencil: CLEAR when the scene does not force-load it, else LOAD; at the end of
/// the scene DONT_CARE unless SCE_GXM_DEPTH_STENCIL_FORCE_STORE is set (GXM stores depth/stencil only when forced)
/// or the surface was ever read back as a texture / mapped memory (kept conservatively).</item>
/// <item>Colour always LOADs and STOREs: the colour surface is guest memory and the Vita loads it into the tiles at
/// scene start. Multisampled scenes start from DONT_CARE samples (the scene-start copy is drawn into them), resolve
/// inside the render pass and discard their samples at the scene end.</item>
/// </list>
/// Desktop GPUs defer their renderings the same way (so texture uploads and copies can be recorded before them,
/// VulkanRenderer.SceneBreaks.cs) but always store depth/stencil (VITASHARP_SCENE_BREAKS=strict: begun directly, as
/// before). The load and store ops of every scene rendering are counted for the PERF gpu line.
/// </summary>
public sealed unsafe partial class VulkanRenderer
{
    /// <summary>Tile-based GPU: depth/stencil store ops of scene renderings can be DONT_CARE at the scene end.</summary>
    private bool TiledRenderings => _core.Caps.Has(GpuQuirk.TileBased);

    private struct TilePass
    {
        public ImageView Color, Depth;
        /// <summary>The scene's tile-word attachment (colour attachment 1), default = none.</summary>
        public ImageView Word;
        /// <summary>The images behind the views (VulkanRenderer.AttachmentSync.cs: a rendering waits for the writes of
        /// an earlier one to the same images, whatever view it used).</summary>
        public Image ColorImage, DepthImage, WordImage;
        public Format ColorFormat;
        public AttachmentLoadOp DepthLoad;
        public ClearValue DepthClear;
        public Extent2D Area;
        /// <summary>Attachment pixels per guest pixel (<see cref="SceneScale"/>: the resolution scale of
        /// VulkanRenderer.ResScale.cs, doubled for a supersampled or MSAA-without-downscale scene). The render area is
        /// trimmed with it: with the resolution scale alone a supersampled scene's renderings began over the guest-pixel
        /// rectangle of its 2x image, and the samples outside it were never drawn (MoltenVK on macOS).</summary>
        public float Scale;
        public bool HasColor;
        /// <summary>The colour surface (guest address and size; 0 without one), for the GPU time per surface
        /// (VulkanRenderer.PassTime.cs).</summary>
        public uint SurfaceAddress, SurfaceWidth, SurfaceHeight;
    }

    private CommandBuffer _tileCmd;
    private TilePass _tilePass;

    // counters (scene renderings): [0] load, [1] clear, [2] dont care / [0] store, [1] dont care
    private readonly long[] _colorLoads = new long[3], _depthLoads = new long[3], _colorStores = new long[2], _depthStores = new long[2];
    private long _tileDeferred;

    /// <summary>Developer builds: a GPU timestamp before a pass or copy of a timed bench frame (bench stamps=1,
    /// Developer/VulkanRenderer.Bench.cs); <paramref name="cb"/> default = <see cref="Cmd"/>, which the caller records
    /// into next anyway. Without VITASHARP_DEVELOPER the calls compile to nothing.</summary>
    partial void DevStampOp(CommandBuffer cb = default, [System.Runtime.CompilerServices.CallerMemberName] string label = "");

    private static int LoadIndex(AttachmentLoadOp op) => op switch { AttachmentLoadOp.Load => 0, AttachmentLoadOp.Clear => 1, _ => 2 };

    /// <param name="colorFormat">the colour attachment's format (cost estimate; Undefined = the surface's)</param>
    /// <param name="samples">samples per pixel of the attachments (cost estimate)</param>
    /// <param name="resolve">the rendering resolves its samples into the surface (cost estimate)</param>
    /// <param name="colorSamples">samples per pixel of the colour attachment when it differs (render to single-sampled: 1)</param>
    private void CountOps(bool color, AttachmentLoadOp colorLoad, AttachmentStoreOp colorStore, bool depth, AttachmentLoadOp depthLoad, AttachmentStoreOp depthStore, Extent2D area = default,
        Format colorFormat = Format.Undefined, int samples = 1, bool resolve = false, int colorSamples = 0, [System.Runtime.CompilerServices.CallerMemberName] string site = "")
    {
        CostNoteOps(color, colorLoad, colorStore, depth, depthLoad, depthStore, area, colorFormat, samples, resolve, colorSamples, site);
        NotePassOps(color, colorLoad, depth, depthLoad, depthStore);
        if (color)
        {
            _colorLoads[LoadIndex(colorLoad)]++;
            _colorStores[colorStore == AttachmentStoreOp.Store ? 0 : 1]++;
        }
        if (depth)
        {
            _depthLoads[LoadIndex(depthLoad)]++;
            _depthStores[depthStore == AttachmentStoreOp.Store ? 0 : 1]++;
        }
    }

    /// <summary>
    /// "per presented frame: renderings R, mid-scene breaks B, depth stores S, depth loads L" for the PERF gpu line: the
    /// tile traffic of a frame on a tile-based GPU at a glance (FIFA 13's match: 5 renderings, 3 breaks and 3 depth
    /// stores and loads per frame, from the breaks for its own depth sampled as a texture).
    /// </summary>
    public static string PerFrameTileTraffic(long presents, long renderings, long breaks, long depthStores, long depthLoads)
    {
        double frames = Math.Max(1, presents);
        return string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"per presented frame: renderings {renderings / frames:F2}, mid-scene breaks {breaks / frames:F2}, depth stores {depthStores / frames:F2}, depth loads {depthLoads / frames:F2}");
    }

    private long BreakCount()
    {
        long total = 0;
        foreach (long count in _breakReasons.Values)
        {
            total += count;
        }

        return total;
    }

    /// <summary>"load/store: colour L/C/D a/b/c S/D d/e, depth ..." for the PERF gpu line.</summary>
    private string LoadStoreReport() =>
        $"load/store ops{(TiledRenderings ? " (tile-based" : " (desktop")}, {_tileDeferred} deferred single-sampled renderings{(RenderAreaTrim ? $", {_statTrimmed} begun over {100 * _statTrimFraction / Math.Max(1, _statTrimmed):F0}% of their surface on average" : "")}): colour load {_colorLoads[0]}/clear {_colorLoads[1]}/dont-care {_colorLoads[2]}, store {_colorStores[0]}/dont-care {_colorStores[1]}; " +
        $"depth load {_depthLoads[0]}/clear {_depthLoads[1]}/dont-care {_depthLoads[2]}, store {_depthStores[0]}/dont-care {_depthStores[1]}" +
        (DepthOpsNone ? $" (NONE: {_statDepthNone} untouched, {_statDepthReadOnly} read-only)" : "") +
        $"; {PerFrameTileTraffic(_presentCount - Math.Max(0, _options.FirstPresent), _statRenderings - _statMerged, BreakCount(), _depthStores[0], _depthLoads[0])}; region copies {_statRegionOwn} of the scene's surface, {_statRegionOther} of others; {SceneBreakReport()}; region copies reused {_statRegionReused}; renderings waiting for an earlier one's attachment writes {_statAttachmentBarriers}; scene-start mirrors kept {_statMirrorKept}; {SelfSampleReport(_presentCount - Math.Max(0, _options.FirstPresent), _statMixedSelfSamples, _statSceneStartSelfSamples)}; {DepthSeedReport()}";

    /// <summary>Opens a single-sampled scene rendering in a secondary command buffer.</summary>
    /// <param name="wordView">the scene's tile-word attachment (colour attachment 1), default = none</param>
    private void BeginTiledRendering(ImageView colorView, ImageView wordView, Format colorFormat, AttachmentLoadOp depthLoad, ClearValue depthClear)
    {
        _tilePass = new TilePass
        {
            Color = colorView,
            Word = wordView,
            ColorFormat = colorFormat,
            HasColor = _renderTarget != null,
            Depth = _depth!.View,
            ColorImage = _renderTarget != null ? SingleFetchImage() : default,
            DepthImage = _depth.Image,
            WordImage = wordView.Handle != 0 ? _tileWord1!.Image : default,
            DepthLoad = depthLoad,
            DepthClear = depthClear,
            Area = SceneArea,
            Scale = SceneScale,
            SurfaceAddress = _renderTarget?.Address ?? 0,
            SurfaceWidth = _renderTarget?.Width ?? _depth.Width,
            SurfaceHeight = _renderTarget?.Height ?? _depth.Height,
        };
        // merge: the renderings ended since the primary was last touched continue on the same attachments
        if (_chain.Count > 0 && !(_chainScene == _sceneSerial && SameAttachments(in _chainPass, in _tilePass)))
        {
            FlushChain(false);
        }

        if (_chain.Count > 0)
        {
            _statMerged++;
        }
        else
        {
            _chainStartSerial = _renderingSerial;
            ResetDrawn();
            _chainDepthUse = _chainDepthWrite = false;
        }
        CommandBuffer cb = AllocSecondary();
        Format* fmt = stackalloc Format[2] { colorFormat, TileWord1Format };
        var rii = new CommandBufferInheritanceRenderingInfo
        {
            SType = StructureType.CommandBufferInheritanceRenderingInfo,
            ColorAttachmentCount = _tilePass.HasColor ? wordView.Handle != 0 ? 2u : 1u : 0u,
            PColorAttachmentFormats = fmt,
            DepthAttachmentFormat = _core.DepthFormat,
            StencilAttachmentFormat = _core.DepthFormat,
            RasterizationSamples = SampleCountFlags.Count1Bit,
        };
        // render-pass path (VulkanRenderer.RenderPasses.cs): the secondary inherits the compatible pass instead
        CommandBufferInheritanceInfo commandBufferInheritanceInfo = UseRenderPasses
            ? new CommandBufferInheritanceInfo { SType = StructureType.CommandBufferInheritanceInfo, RenderPass = SingleCompatPass(_tilePass.HasColor ? colorFormat : Format.Undefined, wordView.Handle != 0), Subpass = 0 }
            : new CommandBufferInheritanceInfo { SType = StructureType.CommandBufferInheritanceInfo, PNext = &rii };
        var bi = new CommandBufferBeginInfo
        {
            SType = StructureType.CommandBufferBeginInfo,
            Flags = CommandBufferUsageFlags.RenderPassContinueBit | CommandBufferUsageFlags.OneTimeSubmitBit,
            PInheritanceInfo = &commandBufferInheritanceInfo,
        };
        _vk.BeginCommandBuffer(cb, in bi).Ok("vkBeginCommandBuffer(tiled secondary)");
        _tileCmd = cb;
        _boundPipeline = default;
        _tileDeferred++;
    }

    /// <param name="final">the scene ends here: depth/stencil are discarded unless the scene forces the store</param>
    private void EndTiledRendering(bool final)
    {
        CommandBuffer cb = _tileCmd;
        _vk.EndCommandBuffer(cb).Ok("vkEndCommandBuffer(tiled secondary)");
        _tileCmd = default;
        _boundPipeline = default;
        if (_chain.Count == 0)
        {
            _chainPass = _tilePass;
            _chainScene = _sceneSerial;
        }
        _chain.Add(cb);
        // not begun yet: the next rendering may continue it (merge) unless something is recorded into the primary first
        if (final || s_strictSceneBreaks)
        {
            FlushChain(final);
        }
    }

    /// <summary>Ended renderings not yet begun in the primary (same attachments; the first one's load ops).</summary>
    private readonly List<CommandBuffer> _chain = new();
    private TilePass _chainPass;
    private long _chainScene, _chainStartSerial, _statMerged;

    private static bool SameAttachments(in TilePass a, in TilePass b) =>
        a.Color.Handle == b.Color.Handle && a.Word.Handle == b.Word.Handle && a.Depth.Handle == b.Depth.Handle && a.ColorFormat == b.ColorFormat
        && a.HasColor == b.HasColor && a.Area.Width == b.Area.Width && a.Area.Height == b.Area.Height;

    /// <summary>Begins the pending renderings in the primary as one rendering executing their secondaries.</summary>
    /// <param name="final">the scene ends with them: depth/stencil are discarded unless the scene forces the store</param>
    private void FlushChain(bool final)
    {
        if (_fetchPassOpen)
        {
            EndSingleFetchPass();
        }

        if (_chain.Count == 0)
        {
            return;
        }

        TilePass tilePass = _chainPass;
        // desktop GPUs store depth/stencil as before (no tile memory to save)
        bool keepDepth = !TiledRenderings || !final || _scene?.Depth is { ForceStore: true } || _depth is { EverRead: true };
        RenderingAttachmentInfo* colors = stackalloc RenderingAttachmentInfo[2];
        colors[0] = new RenderingAttachmentInfo
        {
            SType = StructureType.RenderingAttachmentInfo,
            ImageView = tilePass.Color,
            ImageLayout = ImageLayout.General,
            LoadOp = AttachmentLoadOp.Load,
            StoreOp = AttachmentStoreOp.Store,
        };
        colors[1] = new RenderingAttachmentInfo
        {
            SType = StructureType.RenderingAttachmentInfo,
            ImageView = tilePass.Word,
            ImageLayout = ImageLayout.General,
            LoadOp = AttachmentLoadOp.Load,
            StoreOp = AttachmentStoreOp.Store,
        };
        AttachmentStoreOp depthStore = keepDepth ? AttachmentStoreOp.Store : AttachmentStoreOp.DontCare;
        // VITASHARP_DEPTH_OPS_NONE: depth/stencil that no draw of these renderings tests or writes is neither loaded nor
        // stored (NONE keeps the image's memory as it is); one that is only tested is loaded but not stored. Post-processing
        // passes over a surface (Killzone: ~25 per frame) loaded and stored the whole depth/stencil buffer each time.
        if (DepthOpsNone && TiledRenderings && _core.LoadStoreOpNone && tilePass.DepthLoad == AttachmentLoadOp.Load)
        {
            if (!_chainDepthUse)
            {
                tilePass.DepthLoad = LoadOpNone;
                depthStore = StoreOpNone;
                _statDepthNone++;
            }
            else if (!_chainDepthWrite && keepDepth)
            {
                depthStore = StoreOpNone;
                _statDepthReadOnly++;
            }
        }
        _chainDepthUse = _chainDepthWrite = false;
#if VITASHARP_DEVELOPER
        DevRenderingOps(ref tilePass.DepthLoad, ref depthStore);
#endif
        Rect2D area = ChainRenderArea(in tilePass);
        var depth = new RenderingAttachmentInfo
        {
            SType = StructureType.RenderingAttachmentInfo,
            ImageView = tilePass.Depth,
            ImageLayout = ImageLayout.DepthStencilAttachmentOptimal,
            LoadOp = tilePass.DepthLoad,
            StoreOp = depthStore,
            ClearValue = tilePass.DepthClear,
        };
        var ri = new RenderingInfo
        {
            SType = StructureType.RenderingInfo,
            Flags = RenderingFlags.ContentsSecondaryCommandBuffersBit,
            RenderArea = area,
            LayerCount = 1,
            ColorAttachmentCount = tilePass.HasColor ? tilePass.Word.Handle != 0 ? 2u : 1u : 0u,
            PColorAttachments = colors,
            PDepthAttachment = &depth,
            PStencilAttachment = &depth,
        };
        CountOps(tilePass.HasColor, AttachmentLoadOp.Load, AttachmentStoreOp.Store, true, tilePass.DepthLoad, depthStore, area.Extent, tilePass.ColorFormat);
        CommandBuffer cmd = F.Cmd;
        CommandBuffer* cbs = stackalloc CommandBuffer[_chain.Count];
        for (int i = 0; i < _chain.Count; i++)
        {
            cbs[i] = _chain[i];
        }

        uint n = (uint)_chain.Count;
        _chain.Clear();
        SyncAttachmentsBeforeRendering(cmd, tilePass.ColorImage, tilePass.DepthImage, tilePass.WordImage);
        NoteAttachmentsWritten(tilePass.HasColor ? tilePass.ColorImage : default, tilePass.DepthImage, tilePass.WordImage);
        if (UseRenderPasses)
        {
            PassTimeBegin(cmd, tilePass.SurfaceAddress, tilePass.SurfaceWidth, tilePass.SurfaceHeight, 1, PassKind.Scene);
            BeginSingleRenderPass(cmd, in tilePass, depthStore, area);
            _vk.CmdExecuteCommands(cmd, n, cbs);
            _vk.CmdEndRenderPass(cmd);
            PassTimeEnd(cmd, !final);
        }
        else
        {
            DevStampOp(cmd, "rendering");
            PassTimeBegin(cmd, tilePass.SurfaceAddress, tilePass.SurfaceWidth, tilePass.SurfaceHeight, 1, PassKind.Scene);
            _vk.CmdBeginRendering(cmd, in ri);
            _vk.CmdExecuteCommands(cmd, n, cbs);
            _vk.CmdEndRendering(cmd);
            PassTimeEnd(cmd, !final);
        }
        if (s_poison && depthStore == AttachmentStoreOp.DontCare && _depth != null)
        {
            PoisonDepth(cmd, _depth.Image);
        }
#if VITASHARP_DEVELOPER
        DevAfterRendering(cmd, final);
#endif
    }


    /// <summary>VITASHARP_DEPTH_OPS_NONE=1 (A/B): see <see cref="FlushChain"/>.</summary>
    private static readonly bool? s_depthOpsNoneEnv = Environment.GetEnvironmentVariable(Core.Util.EnvVars.DepthOpsNone)?.Trim() switch { "1" => true, "0" => false, _ => null };
    /// <summary>On by default on tile-based GPUs with the extension (pixel-identical on 9 dumps, 5,782 frames).</summary>
    private bool DepthOpsNone => s_depthOpsNoneEnv ?? TiledRenderings;
    private const AttachmentLoadOp LoadOpNone = (AttachmentLoadOp)1000400000;
    private const AttachmentStoreOp StoreOpNone = (AttachmentStoreOp)1000301000;
    /// <summary>A draw of the pending renderings tests (or writes) depth/stencil (set in SetDynamicState).</summary>
    private bool _chainDepthUse, _chainDepthWrite;
    private long _statDepthNone, _statDepthReadOnly;

    /// <summary>VITASHARP_RENDER_AREA_TRIM=1: see <see cref="ChainRenderArea"/>.</summary>
    private static readonly bool? s_renderAreaTrimEnv = Environment.GetEnvironmentVariable(Core.Util.EnvVars.RenderAreaTrim)?.Trim() switch { "1" => true, "0" => false, _ => null };
    /// <summary>On by default on tile-based GPUs (Mali bench of the Killzone frame: 49.7 -> 45.3 ms GPU, same picture).</summary>
    private bool RenderAreaTrim => s_renderAreaTrimEnv ?? TiledRenderings;

    private long _statTrimmed;
    private double _statTrimFraction;

    /// <summary>
    /// The render area of the pending renderings: the whole surface, or (VITASHARP_RENDER_AREA_TRIM=1) the tiles their
    /// draws can write (in attachment pixels: the rectangles are guest pixels, scaled by the scene's
    /// <see cref="SceneScale"/>: resolution scale, times 2 when supersampled or MSAA without downscale). Every draw of a scene rendering is clipped to its region clip and viewport
    /// (<see cref="NoteDrawn"/> keeps their union since the chain began), so the tiles outside are neither drawn nor
    /// changed: loading and storing them is bandwidth for nothing on a tiler, and Vulkan leaves an attachment untouched
    /// outside the render area. Kept whole when a draw had no bounds, when the rendering has no colour surface
    /// (depth-only draws are not tracked) and when depth/stencil is cleared at the start (a clear covers the render area
    /// only, and later renderings of the scene load the rest). The rectangle is grown to 32-pixel tiles plus one tile of
    /// margin (points and wide lines may rasterize a little outside the viewport).
    /// </summary>
    private Rect2D ChainRenderArea(in TilePass tilePass)
    {
        var full = new Rect2D(new Offset2D(0, 0), tilePass.Area);
        if (!RenderAreaTrim || _drawnAll || _drawnRects.Count == 0 || !tilePass.HasColor || tilePass.DepthLoad is not (AttachmentLoadOp.Load or LoadOpNone))
        {
            return full;
        }

        long x0 = long.MaxValue, y0 = long.MaxValue, x1 = long.MinValue, y1 = long.MinValue;
        foreach ((int X0, int Y0, int X1, int Y1) r in _drawnRects)
        {
            x0 = Math.Min(x0, r.X0);
            y0 = Math.Min(y0, r.Y0);
            x1 = Math.Max(x1, r.X1);
            y1 = Math.Max(y1, r.Y1);
        }
        // guest pixels -> attachment pixels
        x0 = ScaledLo(x0, tilePass.Scale);
        y0 = ScaledLo(y0, tilePass.Scale);
        x1 = ScaledHi(x1 + 1, tilePass.Scale) - 1;
        y1 = ScaledHi(y1 + 1, tilePass.Scale) - 1;
        const long Tile = 32;
        x0 = Math.Max(0, (x0 - Tile) / Tile * Tile);
        y0 = Math.Max(0, (y0 - Tile) / Tile * Tile);
        x1 = Math.Min(tilePass.Area.Width, (x1 + 1 + 2 * Tile - 1) / Tile * Tile);
        y1 = Math.Min(tilePass.Area.Height, (y1 + 1 + 2 * Tile - 1) / Tile * Tile);
        if (x1 <= x0 || y1 <= y0)
        {
            return full;
        }

        var area = new Rect2D(new Offset2D((int)x0, (int)y0), new Extent2D((uint)(x1 - x0), (uint)(y1 - y0)));
        if (area.Extent.Width == tilePass.Area.Width && area.Extent.Height == tilePass.Area.Height)
        {
            return full;
        }

        _statTrimmed++;
        _statTrimFraction += (double)area.Extent.Width * area.Extent.Height / Math.Max(1.0, (double)tilePass.Area.Width * tilePass.Area.Height);
        return area;
    }

    /// <summary>
    /// VITASHARP_GPU_POISON=1 (debugging, mainly for replay-gpu on a desktop GPU): what Vulkan leaves undefined gets a
    /// loud value instead of whatever the driver keeps. A desktop GPU usually keeps the old content, so a scene that
    /// wrongly relies on it looks right there and only flickers on a tiler (Mali, Adreno) that really drops it. New render
    /// targets the guest never wrote start magenta, and a depth/stencil buffer discarded at a scene's end (DONT_CARE
    /// store) is cleared to depth 0 / stencil 0xFF: a later scene that loads it draws nothing where it depended on it.
    /// </summary>
    private static readonly bool s_poison = Environment.GetEnvironmentVariable(Core.Util.EnvVars.GpuPoison) == "1";

    private void PoisonDepth(CommandBuffer cmd, Image image)
    {
        const ImageAspectFlags Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit;
        PipelineStageFlags all = PipelineStageFlags.AllCommandsBit;
        AccessFlags accessFlags = AccessFlags.MemoryReadBit | AccessFlags.MemoryWriteBit;
        Barrier(image, ImageLayout.DepthStencilAttachmentOptimal, ImageLayout.TransferDstOptimal, Aspect, all, PipelineStageFlags.TransferBit, accessFlags, AccessFlags.TransferWriteBit);
        var clear = new ClearDepthStencilValue(0f, 0xFF);
        var range = new ImageSubresourceRange(Aspect, 0, 1, 0, 1);
        _vk.CmdClearDepthStencilImage(cmd, image, ImageLayout.TransferDstOptimal, in clear, 1, in range);
        Barrier(image, ImageLayout.TransferDstOptimal, ImageLayout.DepthStencilAttachmentOptimal, Aspect, PipelineStageFlags.TransferBit, all, AccessFlags.TransferWriteBit, accessFlags);
    }
}
