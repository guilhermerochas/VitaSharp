using Silk.NET.Vulkan;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Util;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// Programmable blending through pixel interlock (VK_EXT_fragment_shader_interlock), on GPUs without
/// rasterization-order attachment access (desktop NVIDIA and Intel). On the Vita every fragment of a draw that reads the
/// framebuffer colour sees what earlier primitives of the same draw wrote. An input attachment read gives no such
/// order between overlapping fragments of one draw (undefined: results changed by ±1 between runs), so the fetch pass
/// (VulkanRenderer.SingleFetch.cs) draws small draws one primitive per piece with a barrier in between, and large draws
/// read a copy taken before the draw. Here, as in Vita3K's high-accuracy path (vulkan/renderer.cpp), the colour is a
/// storage image instead: the shader loads it, blends and stores it inside a
/// <c>beginInvocationInterlockARB</c>/<c>endInvocationInterlockARB</c> critical section ordered by primitive
/// (pixel_interlock_ordered; ShaderHints.FetchInterlock), and the draw renders whole, in a render pass with only the
/// depth/stencil attachment (no colour attachment writes the same image).
/// Covered: one-sample scenes at any internal resolution with the full colour mask and the colour in the host image's
/// own channels, on RGBA8 surfaces (also with surface gamma: the storage image is the UNORM view and the shader converts,
/// as Vita3K does with its separate UNORM view, ShaderHints.InterlockSrgb) and on unswizzled F16F16F16F16 surfaces
/// (rgba16f, or the rgba16ui view for a program that reads and writes the halves unconverted). These storage formats
/// need no shaderStorageImageExtendedFormats. Other draws keep the fetch pass. Not yet: other formats, supersampled
/// scenes and MSAA (sample interlock with a multisampled storage image).
/// </summary>
public sealed unsafe partial class VulkanRenderer
{
    /// <summary>The usage of every render-target image (STORAGE added by <see cref="InterlockSurfaceFormat"/>).</summary>
    private const ImageUsageFlags RtUsage = ImageUsageFlags.ColorAttachmentBit | ImageUsageFlags.SampledBit | ImageUsageFlags.TransferSrcBit
        | ImageUsageFlags.TransferDstBit | ImageUsageFlags.InputAttachmentBit;

    private long _statInterlockDraws, _statMsInterlockDraws;
    private DescriptorSet _interlockSet;
    private ImageView _interlockSetView;
    private long _interlockSetFrame = -1;
    private readonly Dictionary<Format, bool> _storageFormatOk = new();

    /// <summary>The format can be an optimal-tiling storage image on this GPU (cached).</summary>
    private bool StorageFormatSupported(Format format)
    {
        lock (_storageFormatOk)
        {
            if (!_storageFormatOk.TryGetValue(format, out bool ok))
            {
                _storageFormatOk[format] = ok = _core.SupportsOptimalFeature(format, FormatFeatureFlags.StorageImageBit);
            }

            return ok;
        }
    }

    /// <summary>A render target in <paramref name="format"/> gets STORAGE usage: pixel interlock is on and the format
    /// is one the interlock shaders declare (ShaderGenerator.InterlockImageFormat: rgba8, rgba16f).</summary>
    private bool InterlockSurfaceFormat(Format format) =>
        _core.PixelInterlock && format is Format.R8G8B8A8Unorm or Format.R16G16B16A16Sfloat && StorageFormatSupported(format);

    /// <summary>The usage of a view of <paramref name="rt"/> in <paramref name="viewFormat"/>: restricted to the
    /// non-storage usages when the image has STORAGE and the format cannot be a storage image (its sRGB twin), else 0
    /// (the image's usage).</summary>
    private ImageUsageFlags RtViewUsage(RenderTarget rt, Format viewFormat) => rt.Storage && !StorageFormatSupported(viewFormat) ? RtUsage : 0;

    /// <summary>A programmable-blending draw chosen for the one-sample fetch pass renders through pixel interlock
    /// instead (see the class summary for what is covered).</summary>
    /// <param name="mask">the draw's colour write mask (after the one-component surface remap)</param>
    /// <param name="gen">the draw's fragment shader (raw outputs: only the halves of an F16F16F16F16 surface)</param>
    private bool InterlockDraw(byte mask, GeneratedShader gen) => HalfTileOpen ? HalfTileInterlock(mask) :
        _core.PixelInterlock && _renderTarget is { } rt && !_supersampled && !_tw1Active && _depth != null
        // (raw-word programs of multisampled scenes keep the copy: their scene renders through the unsigned view, whose
        // resolve keeps the bits; the samples written through interlock are resolved as floats, NaN payloads lost)
        && (_multisampled ? gen.RawColorBits == 0 && MsaaInterlockTarget(rt) : rt.Storage)
        && mask == 0xF && GxmColorSurface.StoredComponent(rt.ColorFormat) == GxmColorSurface.Red && InterlockSurfaceCase(rt, gen);

    /// <summary>A natively multisampled scene (not render-to-single-sampled) whose multisampled image is a storage image:
    /// its programmable-blending draws run per sample in a sample-interlock critical section.</summary>
    private bool MsaaInterlockTarget(RenderTarget rt) => _core.SampleInterlock && !_msRtss && GetMsaaImage(rt, _msSamples).Storage;

    /// <summary>A multisampled image in <paramref name="format"/> with <paramref name="samples"/> gets STORAGE usage:
    /// sample interlock and multisampled storage images are on, and the format and sample count support storage.</summary>
    private bool MsaaInterlockFormat(Format format, SampleCountFlags samples) =>
        _core.SampleInterlock && format is Format.R8G8B8A8Unorm or Format.R16G16B16A16Sfloat && StorageFormatSupported(format)
        && (_core.ImageSampleCounts(format, MsaaImageUsage | ImageUsageFlags.StorageBit) & samples) != 0;

    /// <summary>The image interlock draws read and write: the surface, the scene's multisampled image, or the image of an
    /// open run of half-float draws (VulkanRenderer.HalfTile.cs).</summary>
    private Image InterlockImage() =>
        _multisampled ? GetMsaaImage(_renderTarget!, _msSamples).Image : HalfTileOpen ? _halfTileImage!.Image : _renderTarget!.Image;

    /// <summary>The scene's surface and the draw's outputs are a case the interlock shaders cover: RGBA8 (with or without
    /// gamma) with a converted colour, or unswizzled F16F16F16F16 with a converted colour or its halves unconverted.</summary>
    private bool InterlockSurfaceCase(RenderTarget rt, GeneratedShader gen) => rt.Format switch
    {
        Format.R8G8B8A8Unorm => gen.RawColorBits == 0 && (_rtAttachFormat == Format.R8G8B8A8Unorm || (_rtGamma && _rtAttachFormat == Format.R8G8B8A8Srgb)),
        Format.R16G16B16A16Sfloat => _rtAttachFormat == Format.R16G16B16A16Sfloat && ((rt.ColorFormat >> 20) & 3) == 0
            && (gen.RawColorBits == 0 || (gen.RawColorBits == 16 && gen.FetchesRawWords && rt.CanView(Format.R16G16B16A16Uint) && StorageFormatSupported(Format.R16G16B16A16Uint))),
        _ => false,
    };

    /// <summary>Program load and draw prefetch: a programmable-blending draw of a one-sample scene rendering into
    /// <paramref name="attach"/> with the colour mask <paramref name="mask"/> will take the interlock path (as
    /// <see cref="InterlockDraw"/> decides at the draw, from what a prediction knows).</summary>
    private bool InterlockPredicted(Format attach, byte mask) => _core.PixelInterlock && attach == Format.R8G8B8A8Unorm && mask == 0xF
        && StorageFormatSupported(attach);

    /// <summary>Set 3 with the surface as the storage image (binding <see cref="ShaderGenerator.InterlockColorBinding"/>):
    /// its own view (the UNORM one for a surface with gamma), or its 16-bit unsigned view for a raw-halves program.</summary>
    private DescriptorSet BuildInterlockSet(GeneratedShader gen)
    {
        Format raw = Format.R16G16B16A16Uint;
        ImageView view = HalfTileOpen ? _halfTileImage!.View : _multisampled ? MsaaView(GetMsaaImage(_renderTarget!, _msSamples), gen.RawColorBits == 16 ? raw : _renderTarget!.Format)
            : gen.RawColorBits == 16 ? RawAttachmentView(_renderTarget!, raw) : _renderTarget!.View;
        if (_interlockSet.Handle != 0 && _interlockSetView.Handle == view.Handle && _interlockSetFrame == _frameSerial)
        {
            return _interlockSet;
        }

        DescriptorSet set = AllocSet(_fbLayout);
        (_interlockSet, _interlockSetView, _interlockSetFrame) = (set, view, _frameSerial);
        var info = new DescriptorImageInfo(default, view, ImageLayout.General);
        var write = new WriteDescriptorSet
        {
            SType = StructureType.WriteDescriptorSet,
            DstSet = set,
            DstBinding = (uint)ShaderGenerator.InterlockColorBinding,
            DescriptorCount = 1,
            DescriptorType = DescriptorType.StorageImage,
            PImageInfo = &info,
        };
        _vk.UpdateDescriptorSets(_dev, 1, &write, 0, null);
        return set;
    }

    /// <summary>Ends the scene's rendering and begins a depth/stencil-only render pass (loaded and stored) for one
    /// interlock draw; returns the command buffer to record it into.</summary>
    private CommandBuffer BeginInterlockPass()
    {
        // (a multisampled scene keeps its samples: the rendering after the draw resolves them, EndInterlockPass)
        EndRendering(resolve: !_multisampled && !HalfTileOpen);
        // a pending depth clear (no rendering yet in this scene), and in a multisampled scene the load of the
        // scene-start content into the samples, happen in an empty rendering first
        if (_depthNeedsClear || (_multisampled && _msNeedsLoad))
        {
            BeginRendering();
            EndRendering(resolve: !_multisampled && !HalfTileOpen);
        }

        // the scene-break bookkeeping (VulkanRenderer.SceneBreaks.cs) sees this pass as a rendering of its own
        _renderingSerial++;
        _statRenderings++;
        RenderTarget rt = _renderTarget!;
        DepthTarget depth = _depth!;
        Extent2D area = SceneArea;
        // earlier renderings, copies and shader reads of the surface come before this draw's storage reads and writes
        Barrier(InterlockImage(), ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.ColorAttachmentOutputBit | PipelineStageFlags.TransferBit | PipelineStageFlags.FragmentShaderBit,
            PipelineStageFlags.FragmentShaderBit,
            AccessFlags.ColorAttachmentWriteBit | AccessFlags.TransferWriteBit | AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit,
            AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit);
        Barrier(depth.Image, ImageLayout.DepthStencilAttachmentOptimal, ImageLayout.DepthStencilAttachmentOptimal, ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit,
            PipelineStageFlags.LateFragmentTestsBit, PipelineStageFlags.EarlyFragmentTestsBit | PipelineStageFlags.LateFragmentTestsBit,
            AccessFlags.DepthStencilAttachmentWriteBit, AccessFlags.DepthStencilAttachmentReadBit | AccessFlags.DepthStencilAttachmentWriteBit);
        RenderPass pass = SinglePass(new SinglePassKey(Format.Undefined, false, AttachmentLoadOp.Load, AttachmentStoreOp.Store, Samples: SceneSamples));
        ImageView depthView = depth.View;
        var fci = new FramebufferCreateInfo
        {
            SType = StructureType.FramebufferCreateInfo,
            RenderPass = pass,
            AttachmentCount = 1,
            PAttachments = &depthView,
            Width = area.Width,
            Height = area.Height,
            Layers = 1,
        };
        _vk.CreateFramebuffer(_dev, in fci, null, out Framebuffer fb).Ok("interlock framebuffer");
        // the depth view may die with its surface: the framebuffer lives only as long as this frame's commands
        DestroyAfterGpu(() => _vk.DestroyFramebuffer(_dev, fb, null));
        var rbi = new RenderPassBeginInfo
        {
            SType = StructureType.RenderPassBeginInfo,
            RenderPass = pass,
            Framebuffer = fb,
            RenderArea = new Rect2D(new Offset2D(0, 0), area),
        };
        CommandBuffer cmd = Cmd;
        DevStampOp(cmd, "interlock-pass");
        PassTimeBegin(cmd, rt.Address, rt.Width, rt.Height, _multisampled ? (int)_msSamples : 1, PassKind.FetchPass);
        _vk.CmdBeginRenderPass(cmd, in rbi, SubpassContents.Inline);
        _boundPipeline = default;
        rt.Dirty = true;
        rt.Version++;
        rt.LastTouchedFrame = FrameCount;
        depth.Version++;
        if (_statInterlockDraws++ == 0)
        {
            Log.Info($"[gpu] programmable blending through pixel interlock: draws read and write render target 0x{rt.Address:X8} as a storage image in primitive order (whole draws, no pieces or copies)");
        }

        if (_multisampled && _statMsInterlockDraws++ == 0)
        {
            Log.Info($"[gpu] programmable blending in multisampled scenes through sample interlock: draws read and write the {_msSamples} samples of render target 0x{rt.Address:X8} as a storage image, per sample in primitive order");
        }

        return cmd;
    }

    /// <summary>Ends the interlock draw's render pass: later renderings, copies and samplings of the surface and depth
    /// come after its writes.</summary>
    private void EndInterlockPass()
    {
        CommandBuffer cmd = F.Cmd;
        _vk.CmdEndRenderPass(cmd);
        PassTimeEnd(cmd, false);
        _boundPipeline = default;
        Barrier(InterlockImage(), ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.FragmentShaderBit,
            PipelineStageFlags.ColorAttachmentOutputBit | PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.TransferBit,
            AccessFlags.ShaderWriteBit,
            AccessFlags.ColorAttachmentReadBit | AccessFlags.ColorAttachmentWriteBit | AccessFlags.InputAttachmentReadBit | AccessFlags.ShaderReadBit
            | AccessFlags.ShaderWriteBit | AccessFlags.TransferReadBit);
        Barrier(_depth!.Image, ImageLayout.DepthStencilAttachmentOptimal, ImageLayout.DepthStencilAttachmentOptimal, ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit,
            PipelineStageFlags.LateFragmentTestsBit, PipelineStageFlags.EarlyFragmentTestsBit | PipelineStageFlags.LateFragmentTestsBit,
            AccessFlags.DepthStencilAttachmentWriteBit, AccessFlags.DepthStencilAttachmentReadBit | AccessFlags.DepthStencilAttachmentWriteBit);
        if (_multisampled)
        {
            // the scene goes on in a multisampled rendering that loads the samples: its end (a later draw's, or the
            // scene's) resolves them into the surface
            BeginRendering();
        }
    }
}
