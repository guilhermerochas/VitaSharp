using Silk.NET.Vulkan;
using VitaSharp.Core.Gpu;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// The Vulkan 1.1 path (<see cref="GpuQuirk.RenderPasses"/>): devices without dynamic rendering (Adreno 6xx on old
/// drivers, Vulkan 1.1/1.2 devices) and drivers whose dynamic rendering is suspect render every single-sampled scene
/// rendering, the empty MSAA resolve rendering and the depth unpack pass in a VkRenderPass with a VkFramebuffer.
/// Multisampled scenes always used render passes (VulkanRenderer.MsaaNative.cs); single-sampled ones get the same
/// treatment here:
/// <list type="bullet">
/// <item>scene renderings are always deferred into secondaries (VulkanRenderer.Tiler.cs), which inherit the
/// compatible pass of their attachment formats; the pass with the real load/store ops and a framebuffer of the
/// rendering's views is begun when the rendering ends;</item>
/// <item>one subpass: colour (attachment 0, GENERAL), the scene's tile word (1, GENERAL) when it has one, depth/stencil
/// last; colour and tile word always LOAD/STORE, depth/stencil with the rendering's ops (the same ops as dynamic
/// rendering, so tile-based devices keep their per-scene DONT_CARE stores);</item>
/// <item>framebuffers are created for one rendering and destroyed once the frame retires (a few dozen per frame;
/// no cache to invalidate when render targets and their views are destroyed);</item>
/// <item>pipelines of single-sampled scenes are created against the compatible pass instead of
/// VkPipelineRenderingCreateInfo.</item>
/// </list>
/// The device is then created without the Vulkan 1.3 features (and, on a 1.1 device or the adreno-vk11 profile,
/// without any 1.2/1.3 feature struct); extended dynamic state is baked into the pipelines when it is missing.
/// </summary>
public sealed unsafe partial class VulkanRenderer
{
    /// <summary>Renderings are render passes instead of dynamic rendering.</summary>
    private bool UseRenderPasses => !_core.UsesDynamicRendering;

    /// <param name="Color">colour attachment format, Undefined = depth/stencil only</param>
    /// <param name="Samples">sample count of the attachments (multisampled only for the depth-only sample pack pass)</param>
    private readonly record struct SinglePassKey(Format Color, bool Word, AttachmentLoadOp DepthLoad, AttachmentStoreOp DepthStore, AttachmentStoreOp ColorStore = AttachmentStoreOp.Store,
        SampleCountFlags Samples = SampleCountFlags.Count1Bit);

    private readonly Dictionary<SinglePassKey, RenderPass> _singlePasses = new();
    private long _statRenderPasses, _statFramebuffers;

    /// <summary>The pass pipelines and secondaries of single-sampled renderings are created against.</summary>
    private RenderPass SingleCompatPass(Format color, bool word) =>
        SinglePass(new SinglePassKey(color, word && color != Format.Undefined, AttachmentLoadOp.Load, AttachmentStoreOp.Store));

    /// <summary>At dispose: the one-sample render passes (render-pass devices, and the depth-only passes of
    /// pixel-interlock draws, VulkanRenderer.Interlock.cs).</summary>
    private void DestroySinglePasses()
    {
        lock (_singlePasses)
        {
            foreach (RenderPass renderPass in _singlePasses.Values)
            {
                _vk.DestroyRenderPass(_dev, renderPass, null);
            }

            _singlePasses.Clear();
        }
    }

    private RenderPass SinglePass(SinglePassKey k)
    {
        lock (_singlePasses)
        {
            if (_singlePasses.TryGetValue(k, out RenderPass renderPass))
            {
                return renderPass;
            }

            AttachmentDescription* att = stackalloc AttachmentDescription[3];
            uint n = 0;
            bool color = k.Color != Format.Undefined;
            if (color)
            {
                att[n++] = new AttachmentDescription(0, k.Color, SampleCountFlags.Count1Bit, AttachmentLoadOp.Load, k.ColorStore,
                    AttachmentLoadOp.DontCare, AttachmentStoreOp.DontCare, ImageLayout.General, ImageLayout.General);
                if (k.Word)
                {
                    att[n++] = new AttachmentDescription(0, TileWord1Format, SampleCountFlags.Count1Bit, AttachmentLoadOp.Load, AttachmentStoreOp.Store,
                        AttachmentLoadOp.DontCare, AttachmentStoreOp.DontCare, ImageLayout.General, ImageLayout.General);
                }
            }
            uint depthIndex = n;
            att[n++] = new AttachmentDescription(0, _core.DepthFormat, k.Samples, k.DepthLoad, k.DepthStore, k.DepthLoad, k.DepthStore,
                ImageLayout.DepthStencilAttachmentOptimal, ImageLayout.DepthStencilAttachmentOptimal);
            AttachmentReference* colors = stackalloc AttachmentReference[2] { new(0, ImageLayout.General), new(1, ImageLayout.General) };
            var depth = new AttachmentReference(depthIndex, ImageLayout.DepthStencilAttachmentOptimal);
            var sub = new SubpassDescription
            {
                PipelineBindPoint = PipelineBindPoint.Graphics,
                ColorAttachmentCount = depthIndex,
                PColorAttachments = colors,
                PDepthStencilAttachment = &depth,
            };
            var ci = new RenderPassCreateInfo { SType = StructureType.RenderPassCreateInfo, AttachmentCount = n, PAttachments = att, SubpassCount = 1, PSubpasses = &sub };
            _vk.CreateRenderPass(_dev, in ci, null, out renderPass).Ok("render pass");
            _statRenderPasses++;
            return _singlePasses[k] = renderPass;
        }
    }

    /// <summary>A framebuffer for one rendering, destroyed once the frame that uses it retires.</summary>
    private Framebuffer TransientFramebuffer(RenderPass pass, Extent2D area, ImageView a0, ImageView a1 = default, ImageView a2 = default)
    {
        ImageView* views = stackalloc ImageView[3] { a0, a1, a2 };
        uint n = a2.Handle != 0 ? 3u : a1.Handle != 0 ? 2u : 1u;
        var ci = new FramebufferCreateInfo
        {
            SType = StructureType.FramebufferCreateInfo,
            RenderPass = pass,
            AttachmentCount = n,
            PAttachments = views,
            Width = Math.Max(area.Width, 1),
            Height = Math.Max(area.Height, 1),
            Layers = 1,
        };
        _vk.CreateFramebuffer(_dev, in ci, null, out Framebuffer fb).Ok("vkCreateFramebuffer");
        _statFramebuffers++;
        DestroyAfterGpu(() => _vk.DestroyFramebuffer(_dev, fb, null));
        return fb;
    }

    /// <summary>Begins a scene rendering as a render pass in the primary (its draws are in secondaries).</summary>
    private void BeginSingleRenderPass(CommandBuffer cmd, in TilePass tilePass, AttachmentStoreOp depthStore, Rect2D area)
    {
        Format colorFormat = tilePass.HasColor ? tilePass.ColorFormat : Format.Undefined;
        bool word = tilePass.HasColor && tilePass.Word.Handle != 0;
        RenderPass pass = SinglePass(new SinglePassKey(colorFormat, word, tilePass.DepthLoad, depthStore));
        Framebuffer fb = !tilePass.HasColor ? TransientFramebuffer(pass, tilePass.Area, tilePass.Depth)
            : word ? TransientFramebuffer(pass, tilePass.Area, tilePass.Color, tilePass.Word, tilePass.Depth)
            : TransientFramebuffer(pass, tilePass.Area, tilePass.Color, tilePass.Depth);
        // clear values are indexed by attachment: depth/stencil is the last one
        ClearValue* clears = stackalloc ClearValue[3] { tilePass.DepthClear, tilePass.DepthClear, tilePass.DepthClear };
        var rbi = new RenderPassBeginInfo
        {
            SType = StructureType.RenderPassBeginInfo,
            RenderPass = pass,
            Framebuffer = fb,
            RenderArea = area,
            ClearValueCount = 3,
            PClearValues = clears,
        };
        DevStampOp(cmd, word ? "pass+word" : tilePass.HasColor ? "pass" : "pass-depth");
        _vk.CmdBeginRenderPass(cmd, in rbi, SubpassContents.SecondaryCommandBuffers);
    }

    /// <summary>Depth-only pass with the depth unpack's ops (DONT_CARE load, STORE).</summary>
    private RenderPass DepthUnpackPass() => SinglePass(new SinglePassKey(Format.Undefined, false, AttachmentLoadOp.DontCare, AttachmentStoreOp.Store));

    /// <summary>Depth-only pass of the sample pack (VulkanRenderer.DepthTextures.cs): the multisampled depth/stencil is
    /// loaded (one sample is written per draw, stencil kept) and stored.</summary>
    private RenderPass DepthPackPass(SampleCountFlags samples) => SinglePass(new SinglePassKey(Format.Undefined, false, AttachmentLoadOp.Load, AttachmentStoreOp.Store, Samples: samples));

    private string RenderPassReport() => UseRenderPasses ? $"render passes (no dynamic rendering): {_singlePasses.Count} single-sampled passes, {_statFramebuffers} framebuffers" : "dynamic rendering";
}
