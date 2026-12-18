using Silk.NET.Vulkan;
using System.Collections.Concurrent;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Util;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// GXM MSAA on downscale surfaces (SCE_GXM_MULTISAMPLE_2X/4X render target, SCE_GXM_COLOR_SURFACE_SCALE_MSAA_DOWNSCALE
/// colour surface) emulated with real Vulkan multisampling: the scene renders into a 2- or 4-sample colour image
/// (and a multisampled depth/stencil image) and resolves into the 1x surface with an in-pass resolve attachment
/// (average; SAMPLE_ZERO through integer views in scenes with raw integer outputs, which must keep their bits). On tile-based GPUs
/// this stays on chip; on desktop it costs the samples instead of the 4x fill of the old 2x2 supersampling, which
/// remains available as VITASHARP_MSAA=ss (and is the fallback for a format/sample count the device cannot
/// multisample). VITASHARP_MSAA=off renders such scenes with one sample, as Vita3K does.
/// <para>
/// Hardware behaviour reproduced:
/// <list type="bullet">
/// <item>scene start: the tile loads the surface into every sample. The first rendering of the scene starts with
/// undefined samples (DONT_CARE) and draws a full-screen copy of the scene-start copy of the surface (the copy, not
/// the surface: the surface is this rendering's resolve target);</item>
/// <item>the renderer has to interrupt a scene for copies, texture syncs and integer-view switches. Each rendering is
/// recorded into a secondary command buffer and only begun in the primary when it ends, so its store operations are
/// chosen knowing what follows: STORE when the scene continues (the next rendering loads the samples), DONT_CARE when
/// the scene ends here. Depth/stencil are kept past the scene only with SCE_GXM_DEPTH_STENCIL_FORCE_STORE (GXM
/// stores depth/stencil only when forced);</item>
/// <item>everything that reads the surface (textures, mid-scene flushes, writeback, the CDRAM mirror, the display)
/// ends the rendering first, which resolves it. Renderings interrupted only for a programmable-blending copy or an
/// integer-view switch skip the resolve (the next one resolves; a pending resolve runs as an empty rendering when
/// something reads the surface first);</item>
/// <item>programmable blending reads a multisampled copy of the samples per sample (sample-rate shading through
/// gl_SampleID), so each sample blends with its own value; without sampleRateShading they read sample 0.</item>
/// </list>
/// </para>
/// </summary>
public sealed unsafe partial class VulkanRenderer
{
    private enum MsaaEmulation
    {
        Native, Supersample, Off
    }

    private static MsaaEmulation ParseMsaa(string? s) => (s ?? "").Trim().ToLowerInvariant() switch
    {
        "ss" or "supersample" or "supersampling" => MsaaEmulation.Supersample,
        "off" or "none" or "1x" or "0" => MsaaEmulation.Off,
        _ => MsaaEmulation.Native,
    };

    /// <summary>This renderer's MSAA mode: <see cref="VulkanRendererOptions.Msaa"/> when set, else VITASHARP_MSAA. Fixed
    /// for the renderer's life (pipelines and render targets depend on it): the F3 hotkey replaces the renderer.</summary>
    private readonly MsaaEmulation _msaaSetting;

    /// <summary>The MSAA mode name ("native", "ss", "off") of this renderer.</summary>
    public string MsaaMode => _msaaSetting switch { MsaaEmulation.Supersample => "ss", MsaaEmulation.Off => "off", _ => "native" };

    /// <summary>
    /// Programmable blending in multisampled scenes reads the colour attachment as an input attachment (render pass
    /// with a subpass self-dependency, a by-region barrier before each such draw), unless VITASHARP_MSAA_FETCH=copy:
    /// then, like raw integer renderings always, the samples are copied for every such draw
    /// (<see cref="VulkanRendererOptions.MsaaFetch"/>).
    /// </summary>
    private readonly bool _msaaInputFetch;

    private sealed class MsaaImage
    {
        public Image Image;
        public ImageMemoryPool.Allocation Mem;
        public SampleCountFlags Samples;
        public uint Width, Height;
        /// <summary>Created with STORAGE usage: sample-interlock draws read and write it (VulkanRenderer.Interlock.cs).</summary>
        public bool Storage;
        public readonly Dictionary<Format, ImageView> Views = new();
        /// <summary>Framebuffers per (colour view, depth view, resolve view); they live as long as the image (the
        /// surface views die with it, depth targets are never destroyed before shutdown).</summary>
        public readonly Dictionary<(ulong, ulong, ulong, ulong), Framebuffer> Framebuffers = new();
    }

    /// <summary>Attachments of the open multisampled rendering; begun in the primary command buffer when it ends.</summary>
    private struct MsaaPass
    {
        public MsaaImage Image;
        public Image DepthImage;
        public Format Format;
        public ImageView Color, Depth;
        /// <summary>The scene's tile-word attachment (default: none).</summary>
        public ImageView Word;
        public Image WordImage;
        public bool Raw;
        public AttachmentLoadOp ColorLoad, DepthLoad;
        public ClearValue DepthClear;
        public Extent2D Area;
    }

    // =================================================================== render passes

    /// <param name="TileWord1">the scene's tile-word attachment (VulkanRenderer.TileWord1.cs) is colour/input attachment 1</param>
    private readonly record struct MsaaPassKey(Format Format, SampleCountFlags Samples, AttachmentLoadOp ColorLoad, AttachmentStoreOp ColorStore,
        AttachmentLoadOp DepthLoad, AttachmentStoreOp DepthStore, bool Resolve, bool TileWord1 = false, bool DepthReadOnly = false, bool Rtss = false);

    /// <summary>Render passes of multisampled renderings (shared with the pipeline prewarm thread, hence the lock).</summary>
    private readonly Dictionary<MsaaPassKey, RenderPass> _msRenderPasses = new();

    /// <summary>The render pass multisampled pipelines and secondary command buffers are created against: one
    /// subpass, so any pass of the same format/sample count is compatible whatever its load/store ops and resolve.</summary>
    private RenderPass MsaaCompatPass(Format format, SampleCountFlags samples, bool tileWord1 = false, bool rtss = false) =>
        MsaaRenderPass(new MsaaPassKey(format, samples, AttachmentLoadOp.Load, AttachmentStoreOp.Store, AttachmentLoadOp.Load, AttachmentStoreOp.Store, false, tileWord1, Rtss: rtss));

    /// <summary>
    /// One subpass: attachment 0 = the samples (colour AND input attachment, GENERAL layout, self-dependency for
    /// programmable blending), 1 = multisampled depth/stencil, 2 = optional resolve into the surface. With the
    /// tile-word attachment: 2 = the word (colour and input attachment 1, never resolved), 3 = the optional resolve.
    /// </summary>
    private RenderPass MsaaRenderPass(MsaaPassKey k)
    {
        lock (_msRenderPasses)
        {
            if (_msRenderPasses.TryGetValue(k, out RenderPass renderPass))
            {
                return renderPass;
            }

            if (k.Rtss)
            {
                return _msRenderPasses[k] = CreateRtssRenderPass(k);
            }

            AttachmentDescription* att = stackalloc AttachmentDescription[4];
            att[0] = new AttachmentDescription(0, k.Format, k.Samples, k.ColorLoad, k.ColorStore, AttachmentLoadOp.DontCare, AttachmentStoreOp.DontCare,
                ImageLayout.General, ImageLayout.General);
            // read-only depth (one-sample fetch passes whose draws sample it, VulkanRenderer.SingleFetch.cs): the image
            // is moved to that layout by a barrier before the pass and back after it
            ImageLayout depthLayout = k.DepthReadOnly ? ImageLayout.DepthReadOnlyStencilAttachmentOptimal : ImageLayout.DepthStencilAttachmentOptimal;
            att[1] = new AttachmentDescription(0, _core.DepthFormat, k.Samples, k.DepthLoad, k.DepthStore, k.DepthLoad, k.DepthStore,
                depthLayout, depthLayout);
            uint resolveIndex = k.TileWord1 ? 3u : 2u;
            att[resolveIndex] = new AttachmentDescription(0, k.Format, SampleCountFlags.Count1Bit, AttachmentLoadOp.DontCare, AttachmentStoreOp.Store,
                AttachmentLoadOp.DontCare, AttachmentStoreOp.DontCare, ImageLayout.General, ImageLayout.General);
            if (k.TileWord1)
            {
                att[2] = new AttachmentDescription(0, TileWord1Format, k.Samples, AttachmentLoadOp.Load, AttachmentStoreOp.Store, AttachmentLoadOp.DontCare, AttachmentStoreOp.DontCare,
                    ImageLayout.General, ImageLayout.General);
            }

            AttachmentReference* colors = stackalloc AttachmentReference[2] { new(0, ImageLayout.General), new(2, ImageLayout.General) };
            var depth = new AttachmentReference(1, depthLayout);
            AttachmentReference* resolves = stackalloc AttachmentReference[2] { new(resolveIndex, ImageLayout.General), new(Vk.AttachmentUnused, ImageLayout.General) };
            uint colorCount = k.TileWord1 ? 2u : 1u;
            var sub = new SubpassDescription
            {
                PipelineBindPoint = PipelineBindPoint.Graphics,
                InputAttachmentCount = colorCount,
                PInputAttachments = colors,
                ColorAttachmentCount = colorCount,
                PColorAttachments = colors,
                PResolveAttachments = k.Resolve ? resolves : null,
                PDepthStencilAttachment = &depth,
                // rasterization-order attachment access (Adreno/Mali): input attachment reads of the colour are
                // ordered against earlier fragments' writes, no per-draw barrier needed
                Flags = _core.RasterizationOrderColor ? SubpassDescriptionFlags.RasterizationOrderAttachmentColorAccessBitExt : 0,
            };
            // programmable blending: earlier fragments' colour writes become visible to input attachment reads of
            // later draws (by region: each fragment reads only its own pixel)
            var self = new SubpassDependency(0, 0, PipelineStageFlags.ColorAttachmentOutputBit, PipelineStageFlags.FragmentShaderBit,
                AccessFlags.ColorAttachmentWriteBit, AccessFlags.InputAttachmentReadBit, DependencyFlags.ByRegionBit);
            var ci = new RenderPassCreateInfo
            {
                SType = StructureType.RenderPassCreateInfo,
                AttachmentCount = (k.Resolve ? 3u : 2u) + (k.TileWord1 ? 1u : 0u),
                PAttachments = att,
                SubpassCount = 1,
                PSubpasses = &sub,
                DependencyCount = 1,
                PDependencies = &self,
            };
            _vk.CreateRenderPass(_dev, in ci, null, out renderPass).Ok("MSAA render pass");
            return _msRenderPasses[k] = renderPass;
        }
    }

    /// <param name="word">the tile-word attachment, or none (see <see cref="MsaaRenderPass"/> for the order)</param>
    private Framebuffer MsaaFramebuffer(MsaaImage msaaImage, RenderPass pass, ImageView color, ImageView depth, ImageView resolve, ImageView word = default)
    {
        (ulong, ulong, ulong, ulong) key = (color.Handle, depth.Handle, resolve.Handle, word.Handle);
        if (msaaImage.Framebuffers.TryGetValue(key, out Framebuffer fb))
        {
            return fb;
        }

        ImageView* views = stackalloc ImageView[4] { color, depth, word.Handle != 0 ? word : resolve, resolve };
        var ci = new FramebufferCreateInfo
        {
            SType = StructureType.FramebufferCreateInfo,
            RenderPass = pass,
            AttachmentCount = (resolve.Handle != 0 ? 3u : 2u) + (word.Handle != 0 ? 1u : 0u),
            PAttachments = views,
            Width = msaaImage.Width,
            Height = msaaImage.Height,
            Layers = 1,
        };
        _vk.CreateFramebuffer(_dev, in ci, null, out fb).Ok("MSAA framebuffer");
        return msaaImage.Framebuffers[key] = fb;
    }

    /// <summary>The samples hold rendering not resolved into the surface yet (renderings interrupted only to copy the
    /// samples for programmable blending, or to switch to/from an integer view, skip the resolve).</summary>
    private bool _msUnresolved;
    /// <summary>The scene wrote raw integer bits: its resolves go through the integer views with SAMPLE_ZERO, since
    /// averaging (in any float view) would canonicalise NaN payloads and flush denormals in the packed data.</summary>
    private bool _msSceneRaw;
    private long _statMsResolves;

    private readonly Dictionary<RenderTarget, MsaaImage> _msImages = new();
    /// <summary>The current scene renders with real multisampling.</summary>
    private bool _multisampled;
    private SampleCountFlags _msSamples = SampleCountFlags.Count1Bit;
    /// <summary>The next rendering is the scene's first: its samples are loaded from the surface.</summary>
    private bool _msNeedsLoad;
    private CommandBuffer _msCmd;

    /// <summary>The open multisampled rendering was begun directly in the primary (<see cref="MsaaDirect"/>).</summary>
    private bool _msDirect;

    /// <summary>
    /// Multisampled scene renderings are begun directly in the primary on desktop GPUs with dynamic rendering, as the
    /// single-sampled ones are (<see cref="DefersSingleSampledRenderings"/>): recorded into secondaries and begun at
    /// their end, a Metal Gear Solid HD Collection scene with native MSAA lost a strip of its later draws for one frame
    /// in about one replay of five (a light band at the lower left of the cockpit, frame 2787 of the 010709 capture),
    /// as the single-sampled ones did before. Tile-based GPUs and the render-pass path keep the secondaries (their
    /// load/store ops are chosen when the rendering ends); VITASHARP_SCENE_BREAKS=defer keeps them on desktop too.
    /// A direct rendering stores its samples and resolves afterwards (<see cref="ResolveMsaa"/>): the store and
    /// resolve choice is not known when it begins, and a desktop GPU keeps nothing in tile memory.
    /// </summary>
    private bool MsaaDirect => !DeferredRenderings;
    private MsaaPass _msPass;
    private readonly HashSet<(uint, SampleCountFlags)> _msLogged = new();
    private long _statMsScenes, _statMsPasses, _statMsDiscards, _statMsFetchCopies, _statMsDirect;

    /// <summary>Multisampled renderings begun directly in the primary so far (<see cref="MsaaDirect"/>; tests).</summary>
    public long MsaaDirectRenderings => _statMsDirect;

    /// <summary>This device begins multisampled renderings in the primary (<see cref="MsaaDirect"/>; tests).</summary>
    public bool BeginsMsaaRenderingsDirectly => MsaaDirect;

    /// <summary>This device records scene renderings into secondaries: tile-based (<see cref="GpuQuirk.TileBased"/>) or
    /// on the render-pass path (tests: the expected <see cref="BeginsMsaaRenderingsDirectly"/> is the opposite).</summary>
    public bool DefersRenderingsByDevice => TiledRenderings || UseRenderPasses;

    /// <summary>Rasterization samples of the current scene's pipelines.</summary>
    private SampleCountFlags SceneSamples => _multisampled ? _msSamples : SampleCountFlags.Count1Bit;

    /// <summary>SceGxmMultisampleMode (1 = 2X, 2 = 4X) to a sample count.
    /// Devices without 2-sample framebuffers but with 4 (Mali) render 2X scenes with 4 samples (<see cref="Core.Gpu.GpuQuirk.Msaa2xAs4x"/>);
    /// when the count is not supported at all the scene falls back to supersampling (<see cref="SupportsNativeMsaa"/>).</summary>
    private SampleCountFlags GxmSamples(uint mode)
    {
        int gxm = mode == 1 ? 2 : 4;
        int s = _core.Caps.MsaaSamples(gxm);
        return (SampleCountFlags)(s == 0 ? gxm : s);
    }

    private readonly Dictionary<(Format, SampleCountFlags), bool> _msFormatOk = new();

    private bool SupportsNativeMsaa(Format f, SampleCountFlags sampleCountFlags)
    {
        if (_msFormatOk.TryGetValue((f, sampleCountFlags), out bool ok))
        {
            return ok;
        }

        PhysicalDeviceLimits physicalDeviceLimits = _core.Properties.Limits;
        var why = new List<string>();
        if ((physicalDeviceLimits.FramebufferColorSampleCounts & sampleCountFlags) == 0)
        {
            why.Add("framebufferColorSampleCounts");
        }

        if ((physicalDeviceLimits.FramebufferDepthSampleCounts & sampleCountFlags) == 0 || (physicalDeviceLimits.FramebufferStencilSampleCounts & sampleCountFlags) == 0)
        {
            why.Add("framebufferDepth/StencilSampleCounts");
        }

        if ((physicalDeviceLimits.SampledImageColorSampleCounts & sampleCountFlags) == 0)
        {
            why.Add("sampledImageColorSampleCounts");
        }

        if ((_core.ImageSampleCounts(f, MsaaImageUsage) & sampleCountFlags) == 0)
        {
            why.Add($"{f} attachment");
        }

        if ((_core.ImageSampleCounts(f, ImageUsageFlags.SampledBit | ImageUsageFlags.TransferDstBit, 0) & sampleCountFlags) == 0)
        {
            why.Add($"{f} sampled");
        }

        if ((_core.ImageSampleCounts(_core.DepthFormat, ImageUsageFlags.DepthStencilAttachmentBit, 0) & sampleCountFlags) == 0)
        {
            why.Add($"{_core.DepthFormat} attachment");
        }

        ok = why.Count == 0;
        if (!ok)
        {
            Log.Warn($"[gpu] {sampleCountFlags} multisampling of {f} unsupported on {_core.DeviceName} ({string.Join(", ", why)}): falling back to supersampling");
        }

        return _msFormatOk[(f, sampleCountFlags)] = ok;
    }

    private MsaaImage GetMsaaImage(RenderTarget rt, SampleCountFlags samples)
    {
        if (_msImages.TryGetValue(rt, out MsaaImage? msaaImage))
        {
            if (msaaImage.Samples == samples)
            {
                return msaaImage;
            }

            DestroyMsaaLater(rt);
        }
        // storage: programmable-blending draws read and write it in a sample-interlock critical section (VulkanRenderer.Interlock.cs)
        bool storage = MsaaInterlockFormat(rt.Format, samples);
        msaaImage = new MsaaImage { Samples = samples, Width = rt.ImgW, Height = rt.ImgH, Storage = storage };
        ImageView view;
        (msaaImage.Image, view, msaaImage.Mem) = CreateImage(MemCat.Msaa, rt.ImgW, rt.ImgH, rt.Format, MsaaImageUsage | (storage ? ImageUsageFlags.StorageBit : 0), ImageAspectFlags.ColorBit,
            mutable: true, samples: samples);
        msaaImage.Views[rt.Format] = view;
        _msImages[rt] = msaaImage;
        if (samples == SampleCountFlags.Count2Bit)
        {
            _ms2xImages++;
        }

        Barrier(msaaImage.Image, ImageLayout.Undefined, ImageLayout.General, ImageAspectFlags.ColorBit, PipelineStageFlags.TopOfPipeBit,
            PipelineStageFlags.ColorAttachmentOutputBit, 0, AccessFlags.ColorAttachmentReadBit | AccessFlags.ColorAttachmentWriteBit);
        return msaaImage;
    }

    private ImageView MsaaView(MsaaImage msaaImage, Format format)
    {
        if (msaaImage.Views.TryGetValue(format, out ImageView v))
        {
            return v;
        }

        // (a view in a format without storage support leaves the STORAGE usage of the image out)
        ImageUsageFlags usage = msaaImage.Storage && !StorageFormatSupported(format) ? MsaaImageUsage : 0;
        return msaaImage.Views[format] = CreateView(msaaImage.Image, format, ImageAspectFlags.ColorBit, 1, 1, false, default, usage);
    }

    private void DestroyMsaaLater(RenderTarget rt, bool now = false)
    {
        DestroyRtssLater(rt, now);
        if (!_msImages.Remove(rt, out MsaaImage? msaaImage))
        {
            return;
        }

        if (msaaImage.Samples == SampleCountFlags.Count2Bit)
        {
            _ms2xImages--;
        }

        Release(() => DestroyMsaaImage(msaaImage), now);
    }

    private void DestroyMsaaImage(MsaaImage msaaImage)
    {
        foreach (Framebuffer fb in msaaImage.Framebuffers.Values)
        {
            _vk.DestroyFramebuffer(_dev, fb, null);
        }

        foreach (ImageView v in msaaImage.Views.Values)
        {
            _vk.DestroyImageView(_dev, v, null);
        }

        _vk.DestroyImage(_dev, msaaImage.Image, null);
        _imagePool.Free(msaaImage.Mem);
    }

    private const ImageUsageFlags MsaaImageUsage = ImageUsageFlags.ColorAttachmentBit | ImageUsageFlags.InputAttachmentBit | ImageUsageFlags.TransferSrcBit;

    /// <summary>Scene start: decides how an MSAA scene is emulated (real multisampling, supersampling or one sample).</summary>
    private void ChooseMsaaPath(BeginSceneCommand beginSceneCommand)
    {
        _multisampled = _supersampled = _msaaNoDownscale = _msRtss = false;
        if (_renderTarget == null || beginSceneCommand.Multisample == 0)
        {
            return;
        }

        if (!beginSceneCommand.Color!.Downscale)
        {
            // the surface stores the samples (see VulkanRenderer.Msaa.cs)
            _msaaNoDownscale = _msaaSetting != MsaaEmulation.Off;
            if (_msaaNoDownscale && _msaaNoDownscaleLogged.Add(_renderTarget.Address))
            {
                Log.Info($"[gpu] render target 0x{_renderTarget.Address:X8} {beginSceneCommand.Width}x{beginSceneCommand.Height} MSAA {(beginSceneCommand.Multisample == 2 ? "4X" : "2X")} without downscale: rendering at 2x into the {_renderTarget.Width}x{_renderTarget.Height} sample surface");
            }

            return;
        }
        SampleCountFlags samples = GxmSamples(beginSceneCommand.Multisample);
        if (_msaaSetting == MsaaEmulation.Native && SupportsNativeMsaa(_renderTarget.Format, samples))
        {
            _multisampled = true;
            _msSamples = samples;
            _msNeedsLoad = true;
            _msUnresolved = _msSceneRaw = false;
            _statMsScenes++;
            _msRtss = RtssPossible && !_rtssBlocked.Contains(_renderTarget);
            if (_msRtss)
            {
                _statRtssScenes++;
            }
            else
            {
                EnsureSceneStartCopy(_renderTarget);
            }
            if (_msLogged.Add((_renderTarget.Address, samples)))
            {
                Log.Info($"[gpu] render target 0x{_renderTarget.Address:X8} {_renderTarget.Width}x{_renderTarget.Height} fmt 0x{_renderTarget.ColorFormat:X8}: MSAA downscale scene, rendering with {(samples == SampleCountFlags.Count4Bit ? 4 : 2)} samples and resolving into the surface");
            }
        }
        else if (_msaaSetting != MsaaEmulation.Off && SupportsSupersample(_renderTarget.Format))
        {
            _supersampled = true;
        }
    }

    // =================================================================== renderings

    private CommandBuffer AllocSecondary()
    {
        Frame f = F;
        if (f.SecondaryIndex < f.Secondaries.Count)
        {
            return f.Secondaries[f.SecondaryIndex++];
        }

        var ai = new CommandBufferAllocateInfo { SType = StructureType.CommandBufferAllocateInfo, CommandPool = f.Pool, Level = CommandBufferLevel.Secondary, CommandBufferCount = 1 };
        _vk.AllocateCommandBuffers(_dev, in ai, out CommandBuffer cb).Ok("vkAllocateCommandBuffers(secondary)");
        f.Secondaries.Add(cb);
        f.SecondaryIndex++;
        return cb;
    }

    private void BeginMsaaRendering()
    {
        if (_msRtss)
        {
            BeginRtssRendering();
            return;
        }

        RenderTarget rt = _renderTarget!;
        MsaaImage msaaImage = GetMsaaImage(rt, _msSamples);
        Format format = _renderRaw ? _rawFormat : _rtAttachFormat;
        if (_renderRaw)
        {
            CheckRawFormat(rt, format);
        }

        _msPass = new MsaaPass
        {
            Image = msaaImage,
            DepthImage = _depth!.Image,
            Format = format,
            Color = MsaaView(msaaImage, format),
            Raw = _renderRaw,
            // the scene's first rendering starts from undefined samples and draws the scene-start content into them
            ColorLoad = _msNeedsLoad ? AttachmentLoadOp.DontCare : AttachmentLoadOp.Load,
            Depth = _depth.View,
            DepthLoad = _depthNeedsClear ? AttachmentLoadOp.Clear : AttachmentLoadOp.Load,
            DepthClear = new ClearValue(depthStencil: _depthClearValue),
            Area = SceneArea,
            Word = _tw1Active ? _tileWord1!.View : default,
            WordImage = _tw1Active ? _tileWord1!.Image : default,
        };
        _depthNeedsClear = false;
        if (_renderRaw)
        {
            _msSceneRaw = true;
        }

        if (MsaaDirect)
        {
            BeginMsaaRenderingDirect(format, rt);
            return;
        }

        // the draws go into a secondary command buffer that inherits a render pass compatible with the one begun
        // when the rendering ends (load/store ops and the resolve attachment do not affect compatibility)
        CommandBuffer cb = AllocSecondary();
        var ii = new CommandBufferInheritanceInfo { SType = StructureType.CommandBufferInheritanceInfo, RenderPass = MsaaCompatPass(format, _msSamples, _tw1Active), Subpass = 0 };
        var bi = new CommandBufferBeginInfo
        {
            SType = StructureType.CommandBufferBeginInfo,
            Flags = CommandBufferUsageFlags.RenderPassContinueBit | CommandBufferUsageFlags.OneTimeSubmitBit,
            PInheritanceInfo = &ii,
        };
        _vk.BeginCommandBuffer(cb, in bi).Ok("vkBeginCommandBuffer(secondary)");
        _msCmd = cb;
        _boundPipeline = default;
        _rendering = true;
        _statMsPasses++;
        rt.Dirty = true;
        rt.Version++;
        _depth.Version++;
        if (_msNeedsLoad)
        {
            _msNeedsLoad = false;
            RecordMsaaLoad(format, _tw1Active);
        }
    }

    /// <summary>The direct form of <see cref="BeginMsaaRendering"/>: the render pass begins now in the primary, storing
    /// its samples and depth (the resolve, if any, comes after it ends).</summary>
    private void BeginMsaaRenderingDirect(Format format, RenderTarget rt)
    {
        MsaaPass msaaPass = _msPass;
        MsaaRenderingBarriers(msaaPass);
        CountOps(true, msaaPass.ColorLoad, AttachmentStoreOp.Store, true, msaaPass.DepthLoad, AttachmentStoreOp.Store, msaaPass.Area, msaaPass.Format, (int)_msSamples);
        RenderPass pass = MsaaRenderPass(new MsaaPassKey(msaaPass.Format, _msSamples, msaaPass.ColorLoad, AttachmentStoreOp.Store,
            msaaPass.DepthLoad, AttachmentStoreOp.Store, false, msaaPass.Word.Handle != 0));
        Framebuffer fb = MsaaFramebuffer(msaaPass.Image, pass, msaaPass.Color, msaaPass.Depth, default, msaaPass.Word);
        ClearValue* clears = stackalloc ClearValue[3] { default, msaaPass.DepthClear, default };
        var rbi = new RenderPassBeginInfo
        {
            SType = StructureType.RenderPassBeginInfo,
            RenderPass = pass,
            Framebuffer = fb,
            RenderArea = new Rect2D(new Offset2D(0, 0), msaaPass.Area),
            ClearValueCount = 2,
            PClearValues = clears,
        };
        PassTimeBegin(F.Cmd, rt.Address, rt.Width, rt.Height, (int)_msSamples, PassKind.Scene);
        _vk.CmdBeginRenderPass(F.Cmd, in rbi, SubpassContents.Inline);
        _msCmd = F.Cmd;
        _msDirect = true;
        _statMsDirect++;
        _boundPipeline = default;
        _rendering = true;
        _statMsPasses++;
        rt.Dirty = true;
        rt.Version++;
        _depth!.Version++;
        if (_msNeedsLoad)
        {
            _msNeedsLoad = false;
            RecordMsaaLoad(format, _tw1Active);
        }
    }

    /// <summary>The previous rendering's sample, depth and tile-word writes come before this one's loads (render pass
    /// instances are not ordered against each other without a dependency).</summary>
    private void MsaaRenderingBarriers(MsaaPass msaaPass)
    {
        Barrier(msaaPass.Image.Image, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.ColorAttachmentOutputBit | PipelineStageFlags.TransferBit, PipelineStageFlags.ColorAttachmentOutputBit | PipelineStageFlags.FragmentShaderBit,
            AccessFlags.ColorAttachmentWriteBit | AccessFlags.TransferReadBit, AccessFlags.ColorAttachmentReadBit | AccessFlags.ColorAttachmentWriteBit | AccessFlags.InputAttachmentReadBit);
        Barrier(msaaPass.DepthImage, ImageLayout.DepthStencilAttachmentOptimal, ImageLayout.DepthStencilAttachmentOptimal, ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit,
            PipelineStageFlags.LateFragmentTestsBit, PipelineStageFlags.EarlyFragmentTestsBit | PipelineStageFlags.LateFragmentTestsBit,
            AccessFlags.DepthStencilAttachmentWriteBit, AccessFlags.DepthStencilAttachmentReadBit | AccessFlags.DepthStencilAttachmentWriteBit);
        if (msaaPass.WordImage.Handle != 0)
        {
            Barrier(msaaPass.WordImage, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit,
                PipelineStageFlags.ColorAttachmentOutputBit | PipelineStageFlags.TransferBit, PipelineStageFlags.ColorAttachmentOutputBit | PipelineStageFlags.FragmentShaderBit,
                AccessFlags.ColorAttachmentWriteBit | AccessFlags.TransferWriteBit, AccessFlags.ColorAttachmentReadBit | AccessFlags.ColorAttachmentWriteBit | AccessFlags.InputAttachmentReadBit);
        }
    }

    /// <param name="final">the scene ends with this rendering: its samples (and transient depth) are not needed again</param>
    /// <param name="resolve">false: the scene goes on and nothing reads the surface before its next rendering, which
    /// resolves (programmable-blending copies, integer-view switches)</param>
    private void EndMsaaRendering(bool final, bool resolve)
    {
        if (_msRtss)
        {
            EndRtssRendering(final);
            return;
        }

        if (_msDirect)
        {
            _vk.CmdEndRenderPass(F.Cmd);
            PassTimeEnd(F.Cmd, !final);
            _msCmd = default;
            _msDirect = false;
            _boundPipeline = default;
            if (final)
            {
                _statMsDiscards++;
            }

            _msUnresolved = true;
            if (resolve || final)
            {
                ResolveMsaa(final);
            }

            return;
        }

        CommandBuffer cb = _msCmd;
        _vk.EndCommandBuffer(cb).Ok("vkEndCommandBuffer(secondary)");
        _msCmd = default;
        _boundPipeline = default;
        MsaaPass msaaPass = _msPass;
        bool keepDepth = !final || _scene?.Depth is { ForceStore: true };
        if (final)
        {
            _statMsDiscards++;
        }

        resolve |= final;
        // float renderings of scenes without raw outputs resolve in the render pass (average); scenes with raw
        // integer outputs resolve afterwards through the integer views (SAMPLE_ZERO, exact bits)
        bool inline = resolve && !_msSceneRaw;
        bool after = resolve && !inline;
        _msUnresolved = !resolve;
        // the previous rendering's sample and depth writes come before this one's loads (render pass instances are
        // not ordered against each other without a dependency)
        Barrier(msaaPass.Image.Image, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.ColorAttachmentOutputBit | PipelineStageFlags.TransferBit, PipelineStageFlags.ColorAttachmentOutputBit | PipelineStageFlags.FragmentShaderBit,
            AccessFlags.ColorAttachmentWriteBit | AccessFlags.TransferReadBit, AccessFlags.ColorAttachmentReadBit | AccessFlags.ColorAttachmentWriteBit | AccessFlags.InputAttachmentReadBit);
        Barrier(msaaPass.DepthImage, ImageLayout.DepthStencilAttachmentOptimal, ImageLayout.DepthStencilAttachmentOptimal, ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit,
            PipelineStageFlags.LateFragmentTestsBit, PipelineStageFlags.EarlyFragmentTestsBit | PipelineStageFlags.LateFragmentTestsBit,
            AccessFlags.DepthStencilAttachmentWriteBit, AccessFlags.DepthStencilAttachmentReadBit | AccessFlags.DepthStencilAttachmentWriteBit);
        if (msaaPass.WordImage.Handle != 0)
        {
            Barrier(msaaPass.WordImage, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit,
                PipelineStageFlags.ColorAttachmentOutputBit | PipelineStageFlags.TransferBit, PipelineStageFlags.ColorAttachmentOutputBit | PipelineStageFlags.FragmentShaderBit,
                AccessFlags.ColorAttachmentWriteBit | AccessFlags.TransferWriteBit, AccessFlags.ColorAttachmentReadBit | AccessFlags.ColorAttachmentWriteBit | AccessFlags.InputAttachmentReadBit);
        }

        ImageView resolveView = default;
        if (inline)
        {
            ResolveTargetBarrier();
            resolveView = _rtGamma ? _renderTarget!.SrgbView : _renderTarget!.View;
            _statMsResolves++;
        }
        AttachmentStoreOp colorStore = final && !after ? AttachmentStoreOp.DontCare : AttachmentStoreOp.Store;
        AttachmentStoreOp depthStore = keepDepth ? AttachmentStoreOp.Store : AttachmentStoreOp.DontCare;
        CountOps(true, msaaPass.ColorLoad, colorStore, true, msaaPass.DepthLoad, depthStore, msaaPass.Area, msaaPass.Format, (int)_msSamples, inline);
        RenderPass pass = MsaaRenderPass(new MsaaPassKey(msaaPass.Format, _msSamples, msaaPass.ColorLoad,
            colorStore,
            msaaPass.DepthLoad, depthStore, inline, msaaPass.Word.Handle != 0));
        Framebuffer fb = MsaaFramebuffer(msaaPass.Image, pass, msaaPass.Color, msaaPass.Depth, resolveView, msaaPass.Word);
        ClearValue* clears = stackalloc ClearValue[3] { default, msaaPass.DepthClear, default };
        var rbi = new RenderPassBeginInfo
        {
            SType = StructureType.RenderPassBeginInfo,
            RenderPass = pass,
            Framebuffer = fb,
            RenderArea = new Rect2D(new Offset2D(0, 0), msaaPass.Area),
            ClearValueCount = 2,
            PClearValues = clears,
        };
        CommandBuffer cmd = F.Cmd;
        PassTimeBegin(cmd, _renderTarget?.Address ?? 0, _renderTarget?.Width ?? 0, _renderTarget?.Height ?? 0, (int)_msSamples, PassKind.Scene);
        _vk.CmdBeginRenderPass(cmd, in rbi, SubpassContents.SecondaryCommandBuffers);
        _vk.CmdExecuteCommands(cmd, 1, in cb);
        _vk.CmdEndRenderPass(cmd);
        PassTimeEnd(cmd, !final);
        if (after)
        {
            ResolveMsaa(final);
        }
    }

    /// <summary>Resolve settings of a rendering: average into the surface view the scene renders with, or (scenes with
    /// raw integer outputs) sample 0 through the integer views, which keeps the bits exact.</summary>
    private void SetResolve(ref RenderingAttachmentInfo color, bool raw)
    {
        color.ResolveMode = raw ? ResolveModeFlags.SampleZeroBit : ResolveModeFlags.AverageBit;
        color.ResolveImageView = raw ? RawAttachmentView(_renderTarget!) : _rtGamma ? _renderTarget!.SrgbView : _renderTarget!.View;
        color.ResolveImageLayout = ImageLayout.General;
        _statMsResolves++;
    }

    /// <summary>The resolve overwrites the surface: earlier reads of it (textures, copies, writeback) must be done.</summary>
    private void ResolveTargetBarrier() =>
        Barrier(_renderTarget!.Image, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.TransferBit | PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.VertexShaderBit | PipelineStageFlags.ColorAttachmentOutputBit,
            PipelineStageFlags.ColorAttachmentOutputBit, AccessFlags.ShaderReadBit | AccessFlags.TransferReadBit | AccessFlags.ColorAttachmentWriteBit | AccessFlags.TransferWriteBit,
            AccessFlags.ColorAttachmentReadBit | AccessFlags.ColorAttachmentWriteBit);

    /// <summary>
    /// Resolves the samples into the surface outside a rendering of draws: an empty rendering whose only work is
    /// the resolve (the samples are kept unless the scene ends here).
    /// </summary>
    private void ResolveMsaa(bool final)
    {
        _msUnresolved = false;
        RenderTarget rt = _renderTarget!;
        MsaaImage msaaImage = GetMsaaImage(rt, _msSamples);
        var color = new RenderingAttachmentInfo
        {
            SType = StructureType.RenderingAttachmentInfo,
            ImageView = MsaaView(msaaImage, _msSceneRaw ? _rawFormat : _rtAttachFormat),
            ImageLayout = ImageLayout.General,
            LoadOp = AttachmentLoadOp.Load,
            StoreOp = final ? AttachmentStoreOp.DontCare : AttachmentStoreOp.Store,
        };
        SetResolve(ref color, _msSceneRaw);
        Barrier(msaaImage.Image, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.ColorAttachmentOutputBit | PipelineStageFlags.TransferBit, PipelineStageFlags.ColorAttachmentOutputBit,
            AccessFlags.ColorAttachmentWriteBit | AccessFlags.TransferReadBit, AccessFlags.ColorAttachmentReadBit | AccessFlags.ColorAttachmentWriteBit);
        ResolveTargetBarrier();
        var ri = new RenderingInfo
        {
            SType = StructureType.RenderingInfo,
            RenderArea = new Rect2D(new Offset2D(0, 0), SceneArea),
            LayerCount = 1,
            ColorAttachmentCount = 1,
            PColorAttachments = &color,
        };
        CountOps(true, color.LoadOp, color.StoreOp, false, default, default, SceneArea, _msSceneRaw ? _rawFormat : _rtAttachFormat, (int)_msSamples, true);
        if (UseRenderPasses)
        {
            // Vulkan 1.1 path: an empty MSAA render pass whose resolve attachment is the surface (integer views of
            // raw scenes resolve one sample, as SAMPLE_ZERO does); depth is loaded and stored unchanged
            Format format = _msSceneRaw ? _rawFormat : _rtAttachFormat;
            RenderPass pass = MsaaRenderPass(new MsaaPassKey(format, _msSamples, AttachmentLoadOp.Load, color.StoreOp,
                AttachmentLoadOp.Load, AttachmentStoreOp.Store, true));
            Framebuffer fb = MsaaFramebuffer(msaaImage, pass, color.ImageView, _depth!.View, color.ResolveImageView);
            ClearValue* clears = stackalloc ClearValue[3];
            var rbi = new RenderPassBeginInfo
            {
                SType = StructureType.RenderPassBeginInfo,
                RenderPass = pass,
                Framebuffer = fb,
                RenderArea = ri.RenderArea,
                ClearValueCount = 3,
                PClearValues = clears,
            };
            PassTimeBegin(F.Cmd, _renderTarget?.Address ?? 0, _renderTarget?.Width ?? 0, _renderTarget?.Height ?? 0, (int)_msSamples, PassKind.Resolve);
            _vk.CmdBeginRenderPass(F.Cmd, in rbi, SubpassContents.Inline);
            _vk.CmdEndRenderPass(F.Cmd);
            PassTimeEnd(F.Cmd, !final);
            return;
        }
        PassTimeBegin(F.Cmd, _renderTarget?.Address ?? 0, _renderTarget?.Width ?? 0, _renderTarget?.Height ?? 0, (int)_msSamples, PassKind.Resolve);
        _vk.CmdBeginRendering(F.Cmd, in ri);
        _vk.CmdEndRendering(F.Cmd);
        PassTimeEnd(F.Cmd, !final);
    }


    // =================================================================== scene-start load

    private DescriptorSetLayout _msLoadSetLayout;
    private PipelineLayout _msLoadLayout;
    private ShaderModule _msLoadVs, _msLoadFsFloat, _msLoadFsUint;
    private readonly Dictionary<(Format, SampleCountFlags, bool), Pipeline> _msLoadPipelines = new();

    private static bool IsUintFormat(Format f) => f is Format.R8G8B8A8Uint or Format.R16G16B16A16Uint or Format.R16G16Uint or Format.R32G32Uint or Format.R32Uint;

    internal const string LoadVs = """
#version 450
void main() {
    vec2 p = vec2((gl_VertexIndex << 1) & 2, gl_VertexIndex & 2);
    gl_Position = vec4(p * 2.0 - 1.0, 0.0, 1.0);
}
""";
    internal const string LoadFsFloat = """
#version 450
layout(set = 0, binding = 0) uniform sampler2D src;
layout(location = 0) out vec4 o;
void main() { o = texelFetch(src, ivec2(gl_FragCoord.xy), 0); }
""";
    internal const string LoadFsUint = """
#version 450
layout(set = 0, binding = 0) uniform usampler2D src;
layout(location = 0) out uvec4 o;
void main() { o = texelFetch(src, ivec2(gl_FragCoord.xy), 0); }
""";

    private ShaderModule CompileBuiltin(string glsl, bool vertex)
    {
        byte[] spv = _compiler.CompileBuiltin(glsl, vertex, out string? err) ?? throw new InvalidOperationException($"built-in shader: {err}");
        return CreateShaderModule(spv);
    }

    /// <summary>Layout of the built-in full-screen passes (one combined image sampler) and their shared shaders.</summary>
    /// <summary>Guards the lazy creation of the load layout and shaders: a shader worker may build an MSAA load pipeline
    /// ahead of the GPU thread (<see cref="PrebuildMsaaLoad"/>).</summary>
    private readonly object _msLoadLock = new();

    private DescriptorSetLayout EnsureLoadLayout()
    {
        lock (_msLoadLock)
        {
            if (_msLoadLayout.Handle != 0)
            {
                return _msLoadSetLayout;
            }

            var b = new DescriptorSetLayoutBinding(0, DescriptorType.CombinedImageSampler, 1, ShaderStageFlags.FragmentBit);
            var ci = new DescriptorSetLayoutCreateInfo { SType = StructureType.DescriptorSetLayoutCreateInfo, BindingCount = 1, PBindings = &b };
            _vk.CreateDescriptorSetLayout(_dev, in ci, null, out _msLoadSetLayout).Ok("load set layout");
            DescriptorSetLayout descriptorSetLayout = _msLoadSetLayout;
            var pli = new PipelineLayoutCreateInfo { SType = StructureType.PipelineLayoutCreateInfo, SetLayoutCount = 1, PSetLayouts = &descriptorSetLayout };
            _msLoadVs = CompileBuiltin(LoadVs, true);
            _msLoadFsFloat = CompileBuiltin(LoadFsFloat, false);
            _msLoadFsUint = CompileBuiltin(LoadFsUint, false);
            // the layout last: it is what the check above reads
            _vk.CreatePipelineLayout(_dev, in pli, null, out _msLoadLayout).Ok("load pipeline layout");
            return _msLoadSetLayout;
        }
    }

    /// <summary>MSAA load pipelines a shader worker built before the GPU thread needed them (<see cref="PrebuildMsaaLoad"/>).</summary>
    private readonly ConcurrentDictionary<(Format, SampleCountFlags, bool), Pipeline> _msLoadPrebuilt = new();
    /// <summary>MSAA load pipelines queued to the shader workers (each once per renderer).</summary>
    private readonly ConcurrentDictionary<(Format, SampleCountFlags, bool), byte> _msLoadQueued = new();
    private readonly ConcurrentQueue<(Format, SampleCountFlags, bool)> _msLoadJobs = new();
    private int _statMsLoadPrebuilt, _statMsLoadPrebuiltUsed;

    /// <summary>
    /// A multisampled scene is predicted (a scene the prefetch sees, a surface the game makes known): the pipeline of
    /// its scene-start load (<see cref="RecordMsaaLoad"/>) is built on a shader worker, so the first such scene does not
    /// build it on the GPU thread. It was the only pipeline left there in the cold replays of 4 of the 13 dumps (12-27 ms,
    /// one frame each). Only the colour attachment format and the sample count decide it; the tile-word and
    /// integer-view renderings, which the prediction cannot see, keep building theirs on first use.
    /// </summary>
    private void PrebuildMsaaLoad(PredictedScene scene)
    {
        if (!scene.HasColor || scene.Samples == SampleCountFlags.Count1Bit || !_asyncShaders)
        {
            return;
        }

        (Format, SampleCountFlags, bool) key = (scene.Attach, scene.Samples, false);
        if (_msLoadQueued.ContainsKey(key) || !_msLoadQueued.TryAdd(key, 0) || !EnsureShaderWorkers())
        {
            return;
        }

        _msLoadJobs.Enqueue(key);
        _workAvailable.Release();
    }

    /// <summary>Worker: builds one queued MSAA load pipeline (false when none is queued).</summary>
    private bool RunMsaaLoadJob()
    {
        if (!_msLoadJobs.TryDequeue(out (Format Format, SampleCountFlags Samples, bool TileWord1) key))
        {
            return false;
        }

        if (_stopShaderJobs || _deviceLost)
        {
            return true;
        }

        Pipeline pipeline = CreateMsaaLoadPipeline(key.Format, key.Samples, key.TileWord1);
        if (!_msLoadPrebuilt.TryAdd(key, pipeline))
        {
            _vk.DestroyPipeline(_dev, pipeline, null);
            return true;
        }

        Interlocked.Increment(ref _statMsLoadPrebuilt);
        return true;
    }

    /// <param name="tileWord1">for a render pass with the tile-word attachment (left unwritten)</param>
    private Pipeline MsaaLoadPipeline(Format format, SampleCountFlags samples, bool tileWord1)
    {
        if (_msLoadPipelines.TryGetValue((format, samples, tileWord1), out Pipeline p))
        {
            return p;
        }

        if (_msLoadPrebuilt.TryRemove((format, samples, tileWord1), out p))
        {
            _statMsLoadPrebuiltUsed++;
            return _msLoadPipelines[(format, samples, tileWord1)] = p;
        }

        long builtinStart = System.Diagnostics.Stopwatch.GetTimestamp();
        p = CreateMsaaLoadPipeline(format, samples, tileWord1);
        NoteBuiltinPipeline(builtinStart, "MSAA load");
        return _msLoadPipelines[(format, samples, tileWord1)] = p;
    }

    /// <summary>Builds an MSAA load pipeline (GPU thread or shader worker: the layout and render pass caches lock).</summary>
    private Pipeline CreateMsaaLoadPipeline(Format format, SampleCountFlags samples, bool tileWord1)
    {
        EnsureLoadLayout();
        byte* entry = stackalloc byte[5] { (byte)'m', (byte)'a', (byte)'i', (byte)'n', 0 };
        PipelineShaderStageCreateInfo* stages = stackalloc PipelineShaderStageCreateInfo[2];
        stages[0] = new PipelineShaderStageCreateInfo { SType = StructureType.PipelineShaderStageCreateInfo, Stage = ShaderStageFlags.VertexBit, Module = _msLoadVs, PName = entry };
        stages[1] = new PipelineShaderStageCreateInfo { SType = StructureType.PipelineShaderStageCreateInfo, Stage = ShaderStageFlags.FragmentBit, Module = IsUintFormat(format) ? _msLoadFsUint : _msLoadFsFloat, PName = entry };
        var vi = new PipelineVertexInputStateCreateInfo { SType = StructureType.PipelineVertexInputStateCreateInfo };
        var ia = new PipelineInputAssemblyStateCreateInfo { SType = StructureType.PipelineInputAssemblyStateCreateInfo, Topology = PrimitiveTopology.TriangleList };
        var vp = new PipelineViewportStateCreateInfo { SType = StructureType.PipelineViewportStateCreateInfo, ViewportCount = 1, ScissorCount = 1 };
        var rs = new PipelineRasterizationStateCreateInfo { SType = StructureType.PipelineRasterizationStateCreateInfo, PolygonMode = PolygonMode.Fill, CullMode = CullModeFlags.None, LineWidth = 1 };
        var ms = new PipelineMultisampleStateCreateInfo { SType = StructureType.PipelineMultisampleStateCreateInfo, RasterizationSamples = samples };
        var ds = new PipelineDepthStencilStateCreateInfo { SType = StructureType.PipelineDepthStencilStateCreateInfo };
        PipelineColorBlendAttachmentState* att = stackalloc PipelineColorBlendAttachmentState[2]
        {
            new() { ColorWriteMask = ColorComponentFlags.RBit | ColorComponentFlags.GBit | ColorComponentFlags.BBit | ColorComponentFlags.ABit },
            new() { ColorWriteMask = 0 },
        };
        var cb = new PipelineColorBlendStateCreateInfo { SType = StructureType.PipelineColorBlendStateCreateInfo, AttachmentCount = tileWord1 ? 2u : 1u, PAttachments = att };
        DynamicState* dyn = stackalloc DynamicState[] { DynamicState.Viewport, DynamicState.Scissor };
        var dsi = new PipelineDynamicStateCreateInfo { SType = StructureType.PipelineDynamicStateCreateInfo, DynamicStateCount = 2, PDynamicStates = dyn };
        var gci = new GraphicsPipelineCreateInfo
        {
            SType = StructureType.GraphicsPipelineCreateInfo,
            RenderPass = MsaaCompatPass(format, samples, tileWord1),
            Subpass = 0,
            StageCount = 2,
            PStages = stages,
            PVertexInputState = &vi,
            PInputAssemblyState = &ia,
            PViewportState = &vp,
            PRasterizationState = &rs,
            PMultisampleState = &ms,
            PDepthStencilState = &ds,
            PColorBlendState = &cb,
            PDynamicState = &dsi,
            Layout = _msLoadLayout,
        };
        _vk.CreateGraphicsPipelines(_dev, _vkPipelineCache, 1, in gci, null, out Pipeline pipeline).Ok("MSAA load pipeline");
        return pipeline;
    }

    /// <summary>
    /// First draw of a scene's first rendering: every sample takes the surface's pixel, read from the scene-start
    /// copy through a view of the attachment's format (raw integer views copy the bits exactly).
    /// </summary>
    /// <summary>VITASHARP_MSAA_LOAD_SKIP=1 (measurement only, wrong picture): no scene-start load draw in MSAA scenes.</summary>
    private static readonly bool s_msaaLoadSkip = Environment.GetEnvironmentVariable(EnvVars.MsaaLoadSkip) == "1";

    private void RecordMsaaLoad(Format format, bool tileWord1)
    {
        if (s_msaaLoadSkip)
        {
            return;
        }

        ImageView src = SceneStartCopyView(_renderTarget!, format);
        CommandBuffer cmd = _msCmd;
        Pipeline pipeline = MsaaLoadPipeline(format, _msSamples, tileWord1);
        DescriptorSet set = AllocSet(_msLoadSetLayout);
        var info = new DescriptorImageInfo(_dummySampler, src, ImageLayout.General);
        var w = new WriteDescriptorSet { SType = StructureType.WriteDescriptorSet, DstSet = set, DstBinding = 0, DescriptorCount = 1, DescriptorType = DescriptorType.CombinedImageSampler, PImageInfo = &info };
        _vk.UpdateDescriptorSets(_dev, 1, &w, 0, null);
        _vk.CmdBindPipeline(cmd, PipelineBindPoint.Graphics, pipeline);
        _vk.CmdBindDescriptorSets(cmd, PipelineBindPoint.Graphics, _msLoadLayout, 0, 1, &set, 0, null);
        Extent2D area = SceneArea;
        var vp = new Viewport(0, 0, area.Width, area.Height, 0, 1);
        var sc = new Rect2D(new Offset2D(0, 0), area);
        _vk.CmdSetViewport(cmd, 0, 1, in vp);
        _vk.CmdSetScissor(cmd, 0, 1, in sc);
        _vk.CmdDraw(cmd, 3, 1, 0, 0);
        _boundPipeline = default;
    }

    // =================================================================== programmable blending

    /// <summary>Multisampled copies of the samples for framebuffer fetch, per size/format/sample count.</summary>
    private readonly Dictionary<(uint W, uint H, Format F, SampleCountFlags S), (Image Image, ImageView View, ImageMemoryPool.Allocation Mem)> _msFetchCopies = new();
    private Image _dummyMsImage;
    private ImageView _dummyMsView;
    private ImageMemoryPool.Allocation _dummyMsMem;

    /// <summary>1x1 four-sample image bound to the multisampled framebuffer-fetch binding when the scene has none.</summary>
    private ImageView DummyMsView()
    {
        if (_dummyMsView.Handle != 0)
        {
            return _dummyMsView;
        }

        (_dummyMsImage, _dummyMsView, _dummyMsMem) = CreateImage(MemCat.Other, 1, 1, Format.R8G8B8A8Unorm, ImageUsageFlags.SampledBit | ImageUsageFlags.ColorAttachmentBit,
            ImageAspectFlags.ColorBit, samples: SampleCountFlags.Count4Bit);
        EndRendering();
        Barrier(_dummyMsImage, ImageLayout.Undefined, ImageLayout.General, ImageAspectFlags.ColorBit, PipelineStageFlags.TopOfPipeBit, PipelineStageFlags.FragmentShaderBit, 0, AccessFlags.ShaderReadBit);
        return _dummyMsView;
    }

    private long _statMsInputFetches;
    /// <summary>Serial of the frame recording (bumped when a frame slot's descriptor pools are reset).</summary>
    private long _frameSerial;
    private DescriptorSet _msInputSet;
    private ImageView _msInputSetView, _msInputSetWord;
    private long _msInputSetFrame = -1;

    /// <summary>
    /// Programmable blending in a multisampled render pass: the shader reads the colour attachment itself as an input
    /// attachment (set 3 binding 2), per sample. No copy and no interruption of the rendering.
    /// </summary>
    /// <param name="tileWord1">the shader also reads the scene's tile-word attachment (input attachment, binding 3)</param>
    private DescriptorSet BuildMsaaInputFetchSet(bool tileWord1 = false)
    {
        MsaaImage msaaImage = GetMsaaImage(_renderTarget!, _msSamples);
        ImageView view = MsaaView(msaaImage, _rtAttachFormat);
        ImageView word = tileWord1 && _tileWord1 != null ? _tileWord1.View : default;
        // the set only names the attachment views: reused by every such draw of the frame (lighting passes issue many)
        if (_msInputSet.Handle != 0 && _msInputSetView.Handle == view.Handle && _msInputSetWord.Handle == word.Handle && _msInputSetFrame == _frameSerial)
        {
            return _msInputSet;
        }

        DescriptorSet set = AllocSet(_fbLayout);
        (_msInputSet, _msInputSetView, _msInputSetWord, _msInputSetFrame) = (set, view, word, _frameSerial);
        DescriptorImageInfo* info = stackalloc DescriptorImageInfo[4]
        {
            new(_dummySampler, _dummyView, ImageLayout.ShaderReadOnlyOptimal),
            new(_dummySampler, DummyMsView(), ImageLayout.General),
            new(default, view, ImageLayout.General),
            new(default, word, ImageLayout.General),
        };
        uint count = word.Handle != 0 ? 4u : 3u;
        WriteDescriptorSet* w = stackalloc WriteDescriptorSet[4];
        for (int i = 0; i < count; i++)
        {
            w[i] = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = set,
                DstBinding = (uint)i,
                DescriptorCount = 1,
                DescriptorType = i >= 2 ? DescriptorType.InputAttachment : DescriptorType.CombinedImageSampler,
                PImageInfo = &info[i],
            };
        }

        _vk.UpdateDescriptorSets(_dev, count, w, 0, null);
        if (_statMsInputFetches++ == 0)
        {
            Log.Info($"[gpu] programmable blending in multisampled scenes reads the colour attachment as an input attachment{(_core.SampleRateShading ? " per sample" : " (sample 0: no sampleRateShading)")}");
        }

        return set;
    }

    /// <summary>Before a programmable-blending draw in a multisampled render pass: the colour writes of earlier draws
    /// become visible to its input attachment reads (the render pass's by-region self-dependency).</summary>
    private void InputFetchBarrier(CommandBuffer cmd)
    {
        var mb = new MemoryBarrier { SType = StructureType.MemoryBarrier, SrcAccessMask = AccessFlags.ColorAttachmentWriteBit, DstAccessMask = AccessFlags.InputAttachmentReadBit };
        _vk.CmdPipelineBarrier(cmd, PipelineStageFlags.ColorAttachmentOutputBit, PipelineStageFlags.FragmentShaderBit, DependencyFlags.ByRegionBit, 1, in mb, 0, null, 0, null);
    }

    /// <summary>Programmable blending in a multisampled scene: the shaders read a copy of the samples, per sample.</summary>
    /// <param name="rawWords">the shader reads the pixel's raw words: the copy has the surface's integer format of the
    /// same texel size (bit-exact copy; through the float copy a signalling NaN came back quiet, NaN halves canonical)</param>
    private DescriptorSet BuildMsaaFetchSet(bool rawWords = false)
    {
        RenderTarget rt = _renderTarget!;
        // the scene's first rendering loads the samples (draws the scene-start content into them): when the scene
        // starts with a programmable-blending draw that rendering has not happened yet, and the copy read undefined
        // samples (Soul Sacrifice's heat-haze quad, the first draw of a scene, became a triangle of coloured dots)
        Format copyFormat = rawWords ? FetchWordsFormat(rt) : _rtAttachFormat;
        if (_msNeedsLoad)
        {
            // a raw-word draw renders through the surface's integer view: its scene-start load copies the pixels'
            // bits through that view too. Loaded through the float view first, NaN halves and signalling NaNs reached
            // the samples canonicalised before the draw read them (RendererFetchRoundTripTests, 4X)
            if (rawWords && copyFormat != _rtAttachFormat && _core.SupportsUnblendedColorAttachment(copyFormat)
                && (_core.ImageSampleCounts(copyFormat, ImageUsageFlags.ColorAttachmentBit) & _msSamples) != 0)
            {
                _renderRaw = true;
                _rawFormat = copyFormat;
            }

            BeginRendering();
        }

        EndRendering(resolve: false); // stores the samples (the scene goes on); the next rendering resolves
        MsaaImage msaaImage = GetMsaaImage(rt, _msSamples);
        // the shader's one-sample binding is unsigned too in a raw-word shader: its dummy is an unsigned image
        ImageView singleDummy = rawWords ? TileWord1DummyView(multisampled: false) : _dummyView;
        ImageLayout singleDummyLayout = rawWords ? ImageLayout.General : ImageLayout.ShaderReadOnlyOptimal;
        (uint ImgW, uint ImgH, Format CopyFormat, SampleCountFlags _msSamples) key = (rt.ImgW, rt.ImgH, copyFormat, _msSamples);
        if (!_msFetchCopies.TryGetValue(key, out (Image Image, ImageView View, ImageMemoryPool.Allocation Mem) copy))
        {
            copy = CreateImage(MemCat.Region, rt.ImgW, rt.ImgH, copyFormat, ImageUsageFlags.SampledBit | ImageUsageFlags.TransferDstBit, ImageAspectFlags.ColorBit, samples: _msSamples);
            _msFetchCopies[key] = copy;
            Barrier(copy.Image, ImageLayout.Undefined, ImageLayout.General, ImageAspectFlags.ColorBit, PipelineStageFlags.TopOfPipeBit, PipelineStageFlags.TransferBit, 0, AccessFlags.TransferWriteBit);
            Log.Info($"[gpu] programmable blending in multisampled scene 0x{rt.Address:X8}: shaders read the {_msSamples} samples{(_core.SampleRateShading ? " per sample" : " (sample 0: no sampleRateShading)")}");
        }
        _statMsFetchCopies++;
        if (FetchRegion(RtScale, rt.ImgW, rt.ImgH) is not (var offset, var extent))
        {
            return BuildFetchSet(singleDummy, singleDummyLayout, copy.View, ImageLayout.General);
        }

        Barrier(msaaImage.Image, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.ColorAttachmentOutputBit, PipelineStageFlags.TransferBit, AccessFlags.ColorAttachmentWriteBit, AccessFlags.TransferReadBit);
        Barrier(copy.Image, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit, PipelineStageFlags.FragmentShaderBit, PipelineStageFlags.TransferBit,
            AccessFlags.ShaderReadBit, AccessFlags.TransferWriteBit);
        var region = new ImageCopy
        {
            SrcSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            DstSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            SrcOffset = offset,
            DstOffset = offset,
            Extent = extent,
        };
        CostCopy((long)region.Extent.Width * region.Extent.Height * (int)_msSamples, Format.Undefined);
        _vk.CmdCopyImage(Cmd, msaaImage.Image, ImageLayout.General, copy.Image, ImageLayout.General, 1, in region);
        Barrier(copy.Image, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit, PipelineStageFlags.TransferBit, PipelineStageFlags.FragmentShaderBit,
            AccessFlags.TransferWriteBit, AccessFlags.ShaderReadBit);
        // the copy must finish before the scene renders into the samples again
        Barrier(msaaImage.Image, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit, PipelineStageFlags.TransferBit, PipelineStageFlags.ColorAttachmentOutputBit,
            AccessFlags.TransferReadBit, AccessFlags.ColorAttachmentReadBit | AccessFlags.ColorAttachmentWriteBit);
        return BuildFetchSet(singleDummy, singleDummyLayout, copy.View, ImageLayout.General);
    }

    private long _statFetchPixels, _statFetchFullPixels;

    /// <summary>
    /// Part of the framebuffer a programmable-blending draw can read, in pixels of the copied image
    /// (<paramref name="scale"/> = image pixels per render-target pixel): shaders fetch only at their own fragment, so
    /// only the draw's region clip within the scene area needs copying. Null when the draw covers no pixel.
    /// </summary>
    private (Offset3D, Extent3D)? FetchRegion(float scale, uint imageW, uint imageH)
    {
        long x0 = Math.Clamp(_drawMinX, 0, _sceneW), y0 = Math.Clamp(_drawMinY, 0, _sceneH);
        long x1 = Math.Clamp((long)_drawMaxX + 1, x0, _sceneW), y1 = Math.Clamp((long)_drawMaxY + 1, y0, _sceneH);
        x0 = Math.Min(ScaledLo(x0, scale), imageW);
        y0 = Math.Min(ScaledLo(y0, scale), imageH);
        x1 = Math.Min(ScaledHi(x1, scale), imageW);
        y1 = Math.Min(ScaledHi(y1, scale), imageH);
        _statFetchFullPixels += (long)imageW * imageH;
        if (x1 <= x0 || y1 <= y0)
        {
            return null;
        }

        _statFetchPixels += (x1 - x0) * (y1 - y0);
        return (new Offset3D((int)x0, (int)y0, 0), new Extent3D((uint)(x1 - x0), (uint)(y1 - y0), 1));
    }

    /// <summary>
    /// A depth texture or a mapped (CDRAM mirror) read hits the depth/stencil surface of a multisampled scene. Its
    /// samples are not stored to memory unless the scene forces the store, so the read sees guest memory, like on
    /// hardware: warned once, and true is returned. A forced-stored 2X / 4X depth read as a depth texture is served by
    /// unpacking the samples instead (<see cref="UnpackedDepthTexture"/>; <paramref name="unpack"/>).
    /// </summary>
    private bool MultisampledDepthRead(DepthTarget dt, bool stencil, bool unpack = false)
    {
        dt.EverRead = true;
        if (dt.Samples == SampleCountFlags.Count1Bit)
        {
            return false;
        }

        if (unpack && !stencil && dt.ForceStored)
        {
            return false;
        }

        Log.WarnOnce($"msdepth-read-{dt.Address:X8}-{stencil}", $"[gpu] {(stencil ? "stencil" : "depth")} surface 0x{(stencil ? dt.StencilAddress : dt.Address):X8} of a multisampled scene is read: " +
            "the samples are not stored (read from guest memory)" + (dt.ForceStored ? "; the scene forces the store, but only depth read as a texture is unpacked" : ""));
        return true;
    }

    private string MsaaReport() => (_msaaSetting switch
    {
        MsaaEmulation.Supersample => "supersampled (VITASHARP_MSAA=ss)",
        MsaaEmulation.Off => "off (VITASHARP_MSAA=off)",
        _ => $"native: {_statMsScenes} scenes, {_statMsPasses} renderings ({_statMsDiscards} discarding their samples at scene end), {_statMsResolves} resolves, {_statMsInputFetches} input-attachment fetches, {_statMsFetchCopies} multisampled framebuffer-fetch copies",
    }) + $"; framebuffer-fetch copies moved {_statFetchPixels / 1e6:F1} M of {_statFetchFullPixels / 1e6:F1} M pixels; {_statFetchSplitDraws} programmable-blending draws split into pieces" + RtssReport();

    private void DestroyMsaa()
    {
        DestroyRtss();
        foreach (MsaaImage msaaImage in _msImages.Values)
        {
            DestroyMsaaImage(msaaImage);
        }

        _msImages.Clear();
        foreach (RenderPass renderPass in _msRenderPasses.Values)
        {
            _vk.DestroyRenderPass(_dev, renderPass, null);
        }

        _msRenderPasses.Clear();
        foreach ((Image Image, ImageView View, ImageMemoryPool.Allocation Mem) c in _msFetchCopies.Values)
        {
            _vk.DestroyImageView(_dev, c.View, null);
            _vk.DestroyImage(_dev, c.Image, null);
        }
        _msFetchCopies.Clear();
        if (_dummyMsView.Handle != 0)
        {
            _vk.DestroyImageView(_dev, _dummyMsView, null);
            _vk.DestroyImage(_dev, _dummyMsImage, null);
        }
        foreach (Pipeline p in _msLoadPipelines.Values)
        {
            _vk.DestroyPipeline(_dev, p, null);
        }

        _msLoadPipelines.Clear();
        // built ahead by a worker and never used (the workers stopped before this)
        foreach (Pipeline p in _msLoadPrebuilt.Values)
        {
            _vk.DestroyPipeline(_dev, p, null);
        }

        _msLoadPrebuilt.Clear();
        for (int i = 0; i < _depthUnpackPipelines.Length; i++)
        {
            if (_depthUnpackPipelines[i].Handle != 0)
            {
                _vk.DestroyPipeline(_dev, _depthUnpackPipelines[i], null);
                _vk.DestroyShaderModule(_dev, _depthUnpackFs[i], null);
                _depthUnpackPipelines[i] = default;
                _depthUnpackFs[i] = default;
            }
        }

        DestroyDepthPackPipelines();

        if (_msLoadLayout.Handle != 0)
        {
            _vk.DestroyPipelineLayout(_dev, _msLoadLayout, null);
            _vk.DestroyDescriptorSetLayout(_dev, _msLoadSetLayout, null);
            _vk.DestroyShaderModule(_dev, _msLoadVs, null);
            _vk.DestroyShaderModule(_dev, _msLoadFsFloat, null);
            _vk.DestroyShaderModule(_dev, _msLoadFsUint, null);
        }
    }
}
