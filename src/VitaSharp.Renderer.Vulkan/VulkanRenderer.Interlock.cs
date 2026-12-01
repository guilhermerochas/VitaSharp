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
/// Covered: one-sample scenes at any internal resolution on RGBA8 surfaces (a storage format every desktop GPU has)
/// without surface gamma, with the full colour mask and the colour in the host image's own channels. Other draws keep
/// the fetch pass. Not yet: sRGB surfaces (an UNORM storage view with the conversion in the shader), other formats,
/// supersampled scenes and MSAA (sample interlock with a multisampled storage image).
/// </summary>
public sealed unsafe partial class VulkanRenderer
{
    /// <summary>The usage of every render-target image (STORAGE added by <see cref="InterlockSurfaceFormat"/>).</summary>
    private const ImageUsageFlags RtUsage = ImageUsageFlags.ColorAttachmentBit | ImageUsageFlags.SampledBit | ImageUsageFlags.TransferSrcBit
        | ImageUsageFlags.TransferDstBit | ImageUsageFlags.InputAttachmentBit;

    private long _statInterlockDraws;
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
    /// is the one the interlock shaders declare (rgba8).</summary>
    private bool InterlockSurfaceFormat(Format format) => _core.PixelInterlock && format == Format.R8G8B8A8Unorm && StorageFormatSupported(format);

    /// <summary>The usage of a view of <paramref name="rt"/> in <paramref name="viewFormat"/>: restricted to the
    /// non-storage usages when the image has STORAGE and the format cannot be a storage image (its sRGB twin), else 0
    /// (the image's usage).</summary>
    private ImageUsageFlags RtViewUsage(RenderTarget rt, Format viewFormat) => rt.Storage && !StorageFormatSupported(viewFormat) ? RtUsage : 0;

    /// <summary>A programmable-blending draw chosen for the one-sample fetch pass renders through pixel interlock
    /// instead (see the class summary for what is covered).</summary>
    /// <param name="mask">the draw's colour write mask (after the one-component surface remap)</param>
    private bool InterlockDraw(byte mask) =>
        _core.PixelInterlock && _renderTarget is { Storage: true } rt && !_supersampled && !_multisampled && !_rtGamma && !_tw1Active && _depth != null
        && _rtAttachFormat == Format.R8G8B8A8Unorm && mask == 0xF && GxmColorSurface.StoredComponent(rt.ColorFormat) == GxmColorSurface.Red;

    /// <summary>Program load and draw prefetch: a programmable-blending draw of a one-sample scene rendering into
    /// <paramref name="attach"/> with the colour mask <paramref name="mask"/> will take the interlock path (as
    /// <see cref="InterlockDraw"/> decides at the draw, from what a prediction knows).</summary>
    private bool InterlockPredicted(Format attach, byte mask) => _core.PixelInterlock && attach == Format.R8G8B8A8Unorm && mask == 0xF
        && StorageFormatSupported(attach);

    /// <summary>Set 3 with the surface as the storage image (binding <see cref="ShaderGenerator.InterlockColorBinding"/>).</summary>
    private DescriptorSet BuildInterlockSet()
    {
        ImageView view = _renderTarget!.View;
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
        EndRendering(resolve: true);
        // a pending depth clear (no rendering yet in this scene) happens in an empty rendering first
        if (_depthNeedsClear)
        {
            BeginRendering();
            EndRendering(resolve: true);
        }

        // the scene-break bookkeeping (VulkanRenderer.SceneBreaks.cs) sees this pass as a rendering of its own
        _renderingSerial++;
        _statRenderings++;
        RenderTarget rt = _renderTarget!;
        DepthTarget depth = _depth!;
        Extent2D area = SceneArea;
        // earlier renderings, copies and shader reads of the surface come before this draw's storage reads and writes
        Barrier(rt.Image, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.ColorAttachmentOutputBit | PipelineStageFlags.TransferBit | PipelineStageFlags.FragmentShaderBit,
            PipelineStageFlags.FragmentShaderBit,
            AccessFlags.ColorAttachmentWriteBit | AccessFlags.TransferWriteBit | AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit,
            AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit);
        Barrier(depth.Image, ImageLayout.DepthStencilAttachmentOptimal, ImageLayout.DepthStencilAttachmentOptimal, ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit,
            PipelineStageFlags.LateFragmentTestsBit, PipelineStageFlags.EarlyFragmentTestsBit | PipelineStageFlags.LateFragmentTestsBit,
            AccessFlags.DepthStencilAttachmentWriteBit, AccessFlags.DepthStencilAttachmentReadBit | AccessFlags.DepthStencilAttachmentWriteBit);
        RenderPass pass = SinglePass(new SinglePassKey(Format.Undefined, false, AttachmentLoadOp.Load, AttachmentStoreOp.Store));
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
        PassTimeBegin(cmd, rt.Address, rt.Width, rt.Height, 1, PassKind.FetchPass);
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
        Barrier(_renderTarget!.Image, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.FragmentShaderBit,
            PipelineStageFlags.ColorAttachmentOutputBit | PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.TransferBit,
            AccessFlags.ShaderWriteBit,
            AccessFlags.ColorAttachmentReadBit | AccessFlags.ColorAttachmentWriteBit | AccessFlags.InputAttachmentReadBit | AccessFlags.ShaderReadBit
            | AccessFlags.ShaderWriteBit | AccessFlags.TransferReadBit);
        Barrier(_depth!.Image, ImageLayout.DepthStencilAttachmentOptimal, ImageLayout.DepthStencilAttachmentOptimal, ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit,
            PipelineStageFlags.LateFragmentTestsBit, PipelineStageFlags.EarlyFragmentTestsBit | PipelineStageFlags.LateFragmentTestsBit,
            AccessFlags.DepthStencilAttachmentWriteBit, AccessFlags.DepthStencilAttachmentReadBit | AccessFlags.DepthStencilAttachmentWriteBit);
    }
}
