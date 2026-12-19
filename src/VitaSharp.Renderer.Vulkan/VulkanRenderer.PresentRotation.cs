using Silk.NET.Vulkan;
using System.Runtime.InteropServices;
using VitaSharp.Core.Util;
using Buffer = Silk.NET.Vulkan.Buffer;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>How far, clockwise, the window's picture is turned to lie in the display panel's own orientation.</summary>
internal enum PresentRotation
{
    None = 0,
    Clockwise90 = 90,
    Clockwise180 = 180,
    Clockwise270 = 270,
}

/// <summary>The swapchain a surface gets: the window as the user sees it, the images as the panel scans them, and the
/// turn between both.</summary>
internal readonly record struct PresentOrientation(Extent2D Window, Extent2D Image, SurfaceTransformFlagsKHR PreTransform,
    PresentRotation Rotation, bool SuboptimalExpected);

/// <summary>Push constants of the turned present: the source texel of a fragment is
/// (dot(SourceX.xy, fragment) + SourceX.z, dot(SourceY.xy, fragment) + SourceY.z), clamped to the last texel's centre.</summary>
[StructLayout(LayoutKind.Sequential)]
internal readonly record struct PresentMapping(
    float SourceXPerX, float SourceXPerY, float SourceXOffset, float SourceXMax,
    float SourceYPerX, float SourceYPerY, float SourceYOffset, float SourceYMax,
    float TexelWidth, float TexelHeight);

/// <summary>Tests (<see cref="VulkanRenderer.PresentForTest"/>): the presented target where it is not a plain B8G8R8A8 one
/// shown whole; a zero means exactly that.</summary>
/// <param name="ShownWidth">the frame's width, when smaller than the target's</param>
/// <param name="ShownHeight">the frame's height, when smaller than the target's</param>
/// <param name="Scale">the target's internal resolution (VulkanRenderer.ResScale.cs)</param>
/// <param name="GameFormat">the target's format</param>
/// <param name="WindowFormat">the swapchain's format</param>
internal readonly record struct PresentTestTarget(uint ShownWidth = 0, uint ShownHeight = 0, float Scale = 0,
    Format GameFormat = Format.Undefined, Format WindowFormat = Format.Undefined);

/// <summary>The only place that knows how window coordinates become panel coordinates (pure functions).</summary>
internal static class PresentRotationMath
{
    /// <summary>
    /// The swapchain's extent and transform. Without <paramref name="prerotate"/>, or on a surface that is not turned:
    /// IDENTITY in the window's orientation (the compositor turns the picture). With it, on a surface turned by 90, 180
    /// or 270 degrees: the surface's own transform, with the images in the panel's orientation.
    /// </summary>
    internal static PresentOrientation Choose(SurfaceTransformFlagsKHR current, SurfaceTransformFlagsKHR supported,
        Extent2D surfaceExtent, int windowWidth, int windowHeight, bool prerotate)
    {
        if (current == SurfaceTransformFlagsKHR.IdentityBitKhr)
        {
            return new PresentOrientation(surfaceExtent, surfaceExtent, current, PresentRotation.None, false);
        }

        Extent2D window = surfaceExtent;
        bool sideways = (current & (SurfaceTransformFlagsKHR.Rotate90BitKhr | SurfaceTransformFlagsKHR.Rotate270BitKhr)) != 0;
        // currentExtent may be in the panel's orientation (or still the one from before a turn): the front end's size decides
        if (sideways && windowWidth > 0 && windowHeight > 0 && (windowWidth > windowHeight) != (surfaceExtent.Width > surfaceExtent.Height))
        {
            window = Transposed(surfaceExtent);
        }

        PresentRotation rotation = current switch
        {
            SurfaceTransformFlagsKHR.Rotate90BitKhr => PresentRotation.Clockwise90,
            SurfaceTransformFlagsKHR.Rotate180BitKhr => PresentRotation.Clockwise180,
            SurfaceTransformFlagsKHR.Rotate270BitKhr => PresentRotation.Clockwise270,
            _ => PresentRotation.None, // mirrored or inherited: left to the compositor
        };
        if (prerotate && rotation != PresentRotation.None)
        {
            return new PresentOrientation(window, sideways ? Transposed(window) : window, current, rotation, false);
        }

        if ((supported & SurfaceTransformFlagsKHR.IdentityBitKhr) == 0)
        {
            return new PresentOrientation(surfaceExtent, surfaceExtent, current, PresentRotation.None, false);
        }

        return new PresentOrientation(window, window, SurfaceTransformFlagsKHR.IdentityBitKhr, PresentRotation.None, true);
    }

    internal static Extent2D Transposed(Extent2D extent) => new(extent.Height, extent.Width);

    /// <summary>Where the picture goes in the window, keeping its proportions (the same rounding as the blit).</summary>
    internal static Rect2D Letterbox(uint pictureWidth, uint pictureHeight, Extent2D window)
    {
        float scale = Math.Min((float)window.Width / pictureWidth, (float)window.Height / pictureHeight);
        int width = (int)(pictureWidth * scale);
        int height = (int)(pictureHeight * scale);
        int left = ((int)window.Width - width) / 2;
        int top = ((int)window.Height - height) / 2;
        return new Rect2D(new Offset2D(left, top), new Extent2D((uint)width, (uint)height));
    }

    /// <summary>A rectangle of the window in the panel's image.</summary>
    internal static Rect2D MapRect(Rect2D area, Extent2D window, PresentRotation rotation)
    {
        int left = area.Offset.X;
        int top = area.Offset.Y;
        int right = (int)window.Width - left - (int)area.Extent.Width;
        int bottom = (int)window.Height - top - (int)area.Extent.Height;
        return rotation switch
        {
            PresentRotation.Clockwise90 => new Rect2D(new Offset2D(bottom, left), Transposed(area.Extent)),
            PresentRotation.Clockwise180 => new Rect2D(new Offset2D(right, bottom), area.Extent),
            PresentRotation.Clockwise270 => new Rect2D(new Offset2D(top, right), Transposed(area.Extent)),
            _ => area,
        };
    }

    /// <summary>The source texel each fragment of the panel's image samples. <paramref name="picture"/> is the
    /// letterbox in the window, <paramref name="sourceWidth"/> x <paramref name="sourceHeight"/> the part of the image
    /// of <paramref name="imageWidth"/> x <paramref name="imageHeight"/> that is shown.</summary>
    internal static PresentMapping SourceMapping(Rect2D picture, Extent2D window, PresentRotation rotation,
        uint sourceWidth, uint sourceHeight, uint imageWidth, uint imageHeight)
    {
        float scaleX = (float)sourceWidth / picture.Extent.Width;
        float scaleY = (float)sourceHeight / picture.Extent.Height;
        float left = picture.Offset.X;
        float top = picture.Offset.Y;
        float maxX = sourceWidth - 0.5f;
        float maxY = sourceHeight - 0.5f;
        float texelWidth = 1f / imageWidth;
        float texelHeight = 1f / imageHeight;
        return rotation switch
        {
            // window x = fragment y, window y = height - fragment x
            PresentRotation.Clockwise90 => new PresentMapping(
                0, scaleX, -left * scaleX, maxX,
                -scaleY, 0, (window.Height - top) * scaleY, maxY, texelWidth, texelHeight),
            // window x = width - fragment x, window y = height - fragment y
            PresentRotation.Clockwise180 => new PresentMapping(
                -scaleX, 0, (window.Width - left) * scaleX, maxX,
                0, -scaleY, (window.Height - top) * scaleY, maxY, texelWidth, texelHeight),
            // window x = width - fragment y, window y = fragment x
            PresentRotation.Clockwise270 => new PresentMapping(
                0, -scaleX, (window.Width - left) * scaleX, maxX,
                scaleY, 0, -top * scaleY, maxY, texelWidth, texelHeight),
            _ => new PresentMapping(
                scaleX, 0, -left * scaleX, maxX,
                0, scaleY, -top * scaleY, maxY, texelWidth, texelHeight),
        };
    }

    /// <summary>The top-left <paramref name="width"/> x <paramref name="height"/> of a picture of
    /// <paramref name="stridePixels"/> pixels per row, turned (4 bytes per pixel, rows without padding).</summary>
    internal static byte[] RotatePixels(ReadOnlySpan<byte> pixels, int stridePixels, int width, int height, PresentRotation rotation)
    {
        byte[] turned = new byte[width * height * 4];
        ReadOnlySpan<uint> source = MemoryMarshal.Cast<byte, uint>(pixels);
        Span<uint> target = MemoryMarshal.Cast<byte, uint>(turned.AsSpan());
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int index = rotation switch
                {
                    PresentRotation.Clockwise90 => x * height + (height - 1 - y),
                    PresentRotation.Clockwise180 => (height - 1 - y) * width + (width - 1 - x),
                    PresentRotation.Clockwise270 => (width - 1 - x) * height + y,
                    _ => y * width + x,
                };
                target[index] = source[y * stridePixels + x];
            }
        }

        return turned;
    }
}

/// <summary>
/// VITASHARP_PRESENT_PREROTATE=1: on a display that is turned (a landscape game on a portrait phone) the swapchain has
/// the panel's orientation and the last pass draws the frame already turned, so the display hardware can scan the image
/// out as it is. Without it the system's compositor turns every frame, with the GPU where the display controller cannot
/// read an image sideways. vkCmdBlitImage cannot turn a picture: a render pass that clears (the black bars) and samples
/// the frame replaces the clear and the blit. The window's coordinates stay the ones the rest of the renderer uses
/// (<see cref="_swapExtent"/>); only <see cref="PresentRotationMath"/> turns them.
/// </summary>
public sealed unsafe partial class VulkanRenderer
{
    internal const string RotatedPresentFs = """
#version 450
layout(set = 0, binding = 0) uniform sampler2D picture;
layout(push_constant) uniform Mapping {
    vec4 sourceX;
    vec4 sourceY;
    vec2 texel;
} mapping;
layout(location = 0) out vec4 color;
void main() {
    vec2 position = vec2(
        dot(mapping.sourceX.xy, gl_FragCoord.xy) + mapping.sourceX.z,
        dot(mapping.sourceY.xy, gl_FragCoord.xy) + mapping.sourceY.z);
    position = clamp(position, vec2(0.5), vec2(mapping.sourceX.w, mapping.sourceY.w));
    color = textureLod(picture, position * mapping.texel, 0.0);
}
""";

    /// <summary>GXM sampler word of a linear, clamp-to-edge sampler without lod bias (<see cref="GetSampler"/>).</summary>
    private const uint LinearClampSamplerWord = (31u << 21) | (1u << 12) | (1u << 10) | (2u << 6) | (2u << 3);

    /// <summary>Read per renderer (not static): tests compare both in one process.</summary>
    private readonly bool _presentPrerotate = Environment.GetEnvironmentVariable(EnvVars.PresentPrerotate)?.Trim() == "1";

    /// <summary>The size of the swapchain's images (<see cref="_swapExtent"/> is the window's, as the user sees it).</summary>
    private Extent2D _swapImageExtent;
    private PresentRotation _swapRotation;
    private SurfaceTransformFlagsKHR _swapSurfaceTransform;
    private string? _presentationLine;

    private ImageView[] _rotatedViews = [];
    private Framebuffer[] _rotatedFramebuffers = [];
    private RenderPass _rotatedPass;
    private Pipeline _rotatedPipeline;
    private PipelineLayout _rotatedLayout;
    private ShaderModule _rotatedFs;
    private Format _rotatedFormat;

    /// <summary>How the frames reach the display, for the log and context.txt of a capture; null without a window.</summary>
    public string? PresentationLine => Volatile.Read(ref _presentationLine);

    private string? _presentTurn;

    public string? PresentTurn => Volatile.Read(ref _presentTurn);

    private string DescribeTurn(PresentRotation rotation, SurfaceTransformFlagsKHR surfaceTransform)
    {
        if (!_presentPrerotate)
        {
            return "off";
        }

        if (rotation != PresentRotation.None)
        {
            return $"on, {(int)rotation} degrees";
        }

        return surfaceTransform == SurfaceTransformFlagsKHR.IdentityBitKhr ? "off: the display is not turned" : "off: not a plain turn";
    }

    /// <summary>The text of <see cref="PresentationLine"/>.</summary>
    internal static string DescribePresentation(in PresentOrientation orientation, SurfaceTransformFlagsKHR surfaceTransform)
    {
        string images = $"{orientation.Image.Width}x{orientation.Image.Height} images, window {orientation.Window.Width}x{orientation.Window.Height}, "
            + $"preTransform {orientation.PreTransform}, surface {surfaceTransform}";
        if (orientation.Rotation != PresentRotation.None)
        {
            return images + $": turned {(int)orientation.Rotation} degrees by the renderer";
        }

        return orientation.SuboptimalExpected ? images + ": the compositor rotates" : images;
    }

    /// <summary>Whether a SUBOPTIMAL result asks for a new swapchain. With the renderer turning the picture, only when the
    /// surface's transform is another one now: the same transform again would recreate it every frame for nothing.</summary>
    private bool SuboptimalNeedsNewSwapchain()
    {
        if (_suboptimalExpected)
        {
            return false;
        }

        if (_swapRotation == PresentRotation.None)
        {
            return true;
        }

        Result result = ReadSurfaceCapabilities(out SurfaceCapabilitiesKHR capabilities);
        return result != Result.Success || capabilities.CurrentTransform != _swapSurfaceTransform;
    }

    private bool AnyOverlayShown => Volatile.Read(ref _statusOverlay) != null || Volatile.Read(ref _centerOverlay) != null
        || Volatile.Read(ref _sideOverlay) != null || Volatile.Read(ref _overlay) != null;

    /// <summary>The single point where an overlay is turned: its visible part and its place, from the window to the
    /// swapchain image. Nothing changes without rotation. The turned pixels are kept with the overlay (one turn per
    /// change, none per frame).</summary>
    private void MapOverlay(ref OverlayImage overlayImage, ref int x, ref int y)
    {
        if (_swapRotation == PresentRotation.None)
        {
            return;
        }

        int width = Math.Min(overlayImage.Width, (int)_swapExtent.Width - x);
        int height = Math.Min(overlayImage.Height, (int)_swapExtent.Height - y);
        if (width <= 0 || height <= 0)
        {
            // outside the window: outside the image too (the callers draw nothing there)
            x = (int)_swapImageExtent.Width;
            y = (int)_swapImageExtent.Height;
            return;
        }

        var area = new Rect2D(new Offset2D(x, y), new Extent2D((uint)width, (uint)height));
        Rect2D place = PresentRotationMath.MapRect(area, _swapExtent, _swapRotation);
        int turnedWidth = (int)place.Extent.Width;
        int turnedHeight = (int)place.Extent.Height;
        OverlayImage? turned = overlayImage.Turned;
        if (turned == null || overlayImage.TurnedBy != _swapRotation || turned.Width != turnedWidth || turned.Height != turnedHeight)
        {
            byte[] pixels = PresentRotationMath.RotatePixels(overlayImage.Bgra, overlayImage.Width, width, height, _swapRotation);
            turned = new OverlayImage(pixels, turnedWidth, turnedHeight);
            overlayImage.Turned = turned;
            overlayImage.TurnedBy = _swapRotation;
        }

        overlayImage = turned;
        x = place.Offset.X;
        y = place.Offset.Y;
    }

    /// <summary>Draws the frame turned into the swapchain image <paramref name="dst"/>, with black bars; the image is
    /// left in COLOR_ATTACHMENT_OPTIMAL.</summary>
    private void DrawRotatedFrame(RenderTarget src, uint width, uint height, Image dst, uint index)
    {
        EnsureRotatedPipeline(_swapFormat);
        Framebuffer framebuffer = RotatedFramebuffer(dst, index);
        width = Math.Min(width, src.Width);
        height = Math.Min(height, src.Height);
        Rect2D picture = PresentRotationMath.Letterbox(width, height, _swapExtent);
        uint sourceWidth = width;
        uint sourceHeight = height;
        uint imageWidth = src.Width;
        uint imageHeight = src.Height;
        // a target at another internal resolution is scaled from its image (VulkanRenderer.ResScale.cs)
        if (src.Scale != 1f)
        {
            sourceWidth = Math.Min(ScaleDim(width, src.Scale), src.ImgW);
            sourceHeight = Math.Min(ScaleDim(height, src.Scale), src.ImgH);
            imageWidth = src.ImgW;
            imageHeight = src.ImgH;
        }

        PresentMapping mapping = PresentRotationMath.SourceMapping(picture, _swapExtent, _swapRotation, sourceWidth, sourceHeight, imageWidth, imageHeight);
        CommandBuffer cmd = Cmd;
        // TRANSFER as the source stage: the stage in which the submit waits for the acquired image (SubmitFrame)
        Barrier(dst, ImageLayout.Undefined, ImageLayout.ColorAttachmentOptimal, ImageAspectFlags.ColorBit,
            PipelineStageFlags.TransferBit, PipelineStageFlags.ColorAttachmentOutputBit, 0, AccessFlags.ColorAttachmentWriteBit);
        Barrier(src.Image, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.ColorAttachmentOutputBit | PipelineStageFlags.TransferBit, PipelineStageFlags.FragmentShaderBit,
            AccessFlags.ColorAttachmentWriteBit | AccessFlags.TransferWriteBit, AccessFlags.ShaderReadBit);

        var black = new ClearValue { Color = new ClearColorValue(0, 0, 0, 1) };
        var beginInfo = new RenderPassBeginInfo
        {
            SType = StructureType.RenderPassBeginInfo,
            RenderPass = _rotatedPass,
            Framebuffer = framebuffer,
            RenderArea = new Rect2D(new Offset2D(0, 0), _swapImageExtent),
            ClearValueCount = 1,
            PClearValues = &black,
        };
        DescriptorSet set = AllocSet(EnsureLoadLayout());
        var info = new DescriptorImageInfo(GetSampler(LinearClampSamplerWord, 0), src.View, ImageLayout.General);
        var write = new WriteDescriptorSet
        {
            SType = StructureType.WriteDescriptorSet,
            DstSet = set,
            DstBinding = 0,
            DescriptorCount = 1,
            DescriptorType = DescriptorType.CombinedImageSampler,
            PImageInfo = &info,
        };
        _vk.UpdateDescriptorSets(_dev, 1, &write, 0, null);
        _vk.CmdBeginRenderPass(cmd, in beginInfo, SubpassContents.Inline);
        _vk.CmdBindPipeline(cmd, PipelineBindPoint.Graphics, _rotatedPipeline);
        _vk.CmdBindDescriptorSets(cmd, PipelineBindPoint.Graphics, _rotatedLayout, 0, 1, &set, 0, null);
        _vk.CmdPushConstants(cmd, _rotatedLayout, ShaderStageFlags.FragmentBit, 0, (uint)sizeof(PresentMapping), &mapping);
        var viewport = new Viewport(0, 0, _swapImageExtent.Width, _swapImageExtent.Height, 0, 1);
        Rect2D scissor = PresentRotationMath.MapRect(picture, _swapExtent, _swapRotation);
        _vk.CmdSetViewport(cmd, 0, 1, in viewport);
        _vk.CmdSetScissor(cmd, 0, 1, in scissor);
        _vk.CmdDraw(cmd, 3, 1, 0, 0);
        _vk.CmdEndRenderPass(cmd);
        _boundPipeline = default;
        // later renderings and copies into the surface come after this read (as after the blit)
        Barrier(src.Image, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.FragmentShaderBit, PipelineStageFlags.ColorAttachmentOutputBit | PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.TransferBit, 0, 0);
    }

    /// <summary>The framebuffer of a swapchain image, made once per swapchain.</summary>
    private Framebuffer RotatedFramebuffer(Image image, uint index)
    {
        if (_rotatedFramebuffers.Length <= index)
        {
            Array.Resize(ref _rotatedFramebuffers, (int)index + 1);
            Array.Resize(ref _rotatedViews, (int)index + 1);
        }

        if (_rotatedFramebuffers[index].Handle != 0)
        {
            return _rotatedFramebuffers[index];
        }

        ImageView view = CreateView(image, _swapFormat, ImageAspectFlags.ColorBit, 1, 1, false, default);
        var createInfo = new FramebufferCreateInfo
        {
            SType = StructureType.FramebufferCreateInfo,
            RenderPass = _rotatedPass,
            AttachmentCount = 1,
            PAttachments = &view,
            Width = _swapImageExtent.Width,
            Height = _swapImageExtent.Height,
            Layers = 1,
        };
        _vk.CreateFramebuffer(_dev, in createInfo, null, out Framebuffer framebuffer).Ok("rotated present framebuffer");
        _rotatedViews[index] = view;
        _rotatedFramebuffers[index] = framebuffer;
        return framebuffer;
    }

    private void EnsureRotatedPipeline(Format format)
    {
        if (_rotatedPipeline.Handle != 0 && _rotatedFormat == format)
        {
            return;
        }

        // another format only comes with another swapchain, made with the GPU idle: the old objects are unused
        DestroyRotatedPipeline();
        long builtinStart = System.Diagnostics.Stopwatch.GetTimestamp();
        var attachment = new AttachmentDescription(0, format, SampleCountFlags.Count1Bit, AttachmentLoadOp.Clear, AttachmentStoreOp.Store,
            AttachmentLoadOp.DontCare, AttachmentStoreOp.DontCare, ImageLayout.ColorAttachmentOptimal, ImageLayout.ColorAttachmentOptimal);
        var colorReference = new AttachmentReference(0, ImageLayout.ColorAttachmentOptimal);
        var subpass = new SubpassDescription
        {
            PipelineBindPoint = PipelineBindPoint.Graphics,
            ColorAttachmentCount = 1,
            PColorAttachments = &colorReference,
        };
        var passInfo = new RenderPassCreateInfo
        {
            SType = StructureType.RenderPassCreateInfo,
            AttachmentCount = 1,
            PAttachments = &attachment,
            SubpassCount = 1,
            PSubpasses = &subpass,
        };
        _vk.CreateRenderPass(_dev, in passInfo, null, out _rotatedPass).Ok("rotated present render pass");

        DescriptorSetLayout setLayout = EnsureLoadLayout();
        var pushRange = new PushConstantRange(ShaderStageFlags.FragmentBit, 0, (uint)sizeof(PresentMapping));
        var layoutInfo = new PipelineLayoutCreateInfo
        {
            SType = StructureType.PipelineLayoutCreateInfo,
            SetLayoutCount = 1,
            PSetLayouts = &setLayout,
            PushConstantRangeCount = 1,
            PPushConstantRanges = &pushRange,
        };
        _vk.CreatePipelineLayout(_dev, in layoutInfo, null, out _rotatedLayout).Ok("rotated present pipeline layout");
        _rotatedFs = CreateBuiltinModule(BuiltinShaders.PresentRotated);

        byte* entry = stackalloc byte[5] { (byte)'m', (byte)'a', (byte)'i', (byte)'n', 0 };
        PipelineShaderStageCreateInfo* stages = stackalloc PipelineShaderStageCreateInfo[2];
        stages[0] = new PipelineShaderStageCreateInfo { SType = StructureType.PipelineShaderStageCreateInfo, Stage = ShaderStageFlags.VertexBit, Module = _msLoadVs, PName = entry };
        stages[1] = new PipelineShaderStageCreateInfo { SType = StructureType.PipelineShaderStageCreateInfo, Stage = ShaderStageFlags.FragmentBit, Module = _rotatedFs, PName = entry };
        var vertexInput = new PipelineVertexInputStateCreateInfo { SType = StructureType.PipelineVertexInputStateCreateInfo };
        var inputAssembly = new PipelineInputAssemblyStateCreateInfo { SType = StructureType.PipelineInputAssemblyStateCreateInfo, Topology = PrimitiveTopology.TriangleList };
        var viewportState = new PipelineViewportStateCreateInfo { SType = StructureType.PipelineViewportStateCreateInfo, ViewportCount = 1, ScissorCount = 1 };
        var rasterization = new PipelineRasterizationStateCreateInfo { SType = StructureType.PipelineRasterizationStateCreateInfo, PolygonMode = PolygonMode.Fill, CullMode = CullModeFlags.None, LineWidth = 1 };
        var multisample = new PipelineMultisampleStateCreateInfo { SType = StructureType.PipelineMultisampleStateCreateInfo, RasterizationSamples = SampleCountFlags.Count1Bit };
        var depthStencil = new PipelineDepthStencilStateCreateInfo { SType = StructureType.PipelineDepthStencilStateCreateInfo };
        var blendAttachment = new PipelineColorBlendAttachmentState
        {
            ColorWriteMask = ColorComponentFlags.RBit | ColorComponentFlags.GBit | ColorComponentFlags.BBit | ColorComponentFlags.ABit,
        };
        var blend = new PipelineColorBlendStateCreateInfo { SType = StructureType.PipelineColorBlendStateCreateInfo, AttachmentCount = 1, PAttachments = &blendAttachment };
        DynamicState* dynamicStates = stackalloc DynamicState[] { DynamicState.Viewport, DynamicState.Scissor };
        var dynamicInfo = new PipelineDynamicStateCreateInfo { SType = StructureType.PipelineDynamicStateCreateInfo, DynamicStateCount = 2, PDynamicStates = dynamicStates };
        var pipelineInfo = new GraphicsPipelineCreateInfo
        {
            SType = StructureType.GraphicsPipelineCreateInfo,
            RenderPass = _rotatedPass,
            Subpass = 0,
            StageCount = 2,
            PStages = stages,
            PVertexInputState = &vertexInput,
            PInputAssemblyState = &inputAssembly,
            PViewportState = &viewportState,
            PRasterizationState = &rasterization,
            PMultisampleState = &multisample,
            PDepthStencilState = &depthStencil,
            PColorBlendState = &blend,
            PDynamicState = &dynamicInfo,
            Layout = _rotatedLayout,
        };
        _vk.CreateGraphicsPipelines(_dev, _vkPipelineCache, 1, in pipelineInfo, null, out _rotatedPipeline).Ok("rotated present pipeline");
        _rotatedFormat = format;
        NoteBuiltinPipeline(builtinStart, "rotated present");
    }

    /// <summary>The views and framebuffers of the swapchain's images; before the swapchain is destroyed, GPU idle.</summary>
    private void DestroyRotatedFramebuffers()
    {
        for (int i = 0; i < _rotatedFramebuffers.Length; i++)
        {
            if (_rotatedFramebuffers[i].Handle != 0)
            {
                _vk.DestroyFramebuffer(_dev, _rotatedFramebuffers[i], null);
                _vk.DestroyImageView(_dev, _rotatedViews[i], null);
            }
        }

        _rotatedFramebuffers = [];
        _rotatedViews = [];
    }

    /// <summary>GPU idle.</summary>
    private void DestroyRotatedPipeline()
    {
        if (_rotatedPipeline.Handle == 0)
        {
            return;
        }

        DestroyRotatedFramebuffers();
        _vk.DestroyPipeline(_dev, _rotatedPipeline, null);
        _vk.DestroyPipelineLayout(_dev, _rotatedLayout, null);
        _vk.DestroyShaderModule(_dev, _rotatedFs, null);
        _vk.DestroyRenderPass(_dev, _rotatedPass, null);
        _rotatedPipeline = default;
        _rotatedLayout = default;
        _rotatedFs = default;
        _rotatedPass = default;
    }

    /// <summary>
    /// Tests: what the display's image holds after <paramref name="gameBgra"/> (<paramref name="gameWidth"/> x
    /// <paramref name="gameHeight"/>) and the overlays set are presented in a window of <paramref name="window"/>, turned
    /// by <paramref name="rotation"/>: B,G,R,A rows in the panel's orientation. The same recording as a swapchain's.
    /// With <paramref name="target"/>, the pixels are the target's image at its internal resolution, and the rows in and
    /// out have the byte order of their formats.
    /// </summary>
    internal byte[] PresentForTest(byte[] gameBgra, uint gameWidth, uint gameHeight, Extent2D window, PresentRotation rotation,
        PresentTestTarget target = default)
    {
        Format gameFormat = target.GameFormat == Format.Undefined ? Format.B8G8R8A8Unorm : target.GameFormat;
        Format windowFormat = target.WindowFormat == Format.Undefined ? Format.B8G8R8A8Unorm : target.WindowFormat;
        float scale = target.Scale == 0 ? 1f : target.Scale;
        uint shownWidth = target.ShownWidth == 0 ? gameWidth : target.ShownWidth;
        uint shownHeight = target.ShownHeight == 0 ? gameHeight : target.ShownHeight;
        uint gameImageWidth = ScaleDim(gameWidth, scale);
        uint gameImageHeight = ScaleDim(gameHeight, scale);
        bool sideways = rotation is PresentRotation.Clockwise90 or PresentRotation.Clockwise270;
        Extent2D imageExtent = sideways ? PresentRotationMath.Transposed(window) : window;
        _swapExtent = window;
        _swapImageExtent = imageExtent;
        _swapRotation = rotation;
        _swapFormat = windowFormat;
        (Image gameImage, ImageView gameView, ImageMemoryPool.Allocation gameMemory) = CreateImage(MemCat.Other, gameImageWidth, gameImageHeight, gameFormat,
            ImageUsageFlags.SampledBit | ImageUsageFlags.TransferDstBit | ImageUsageFlags.TransferSrcBit, ImageAspectFlags.ColorBit);
        (Image image, ImageView view, ImageMemoryPool.Allocation memory) = CreateImage(MemCat.Other, imageExtent.Width, imageExtent.Height, windowFormat,
            ImageUsageFlags.ColorAttachmentBit | ImageUsageFlags.TransferDstBit | ImageUsageFlags.TransferSrcBit, ImageAspectFlags.ColorBit);
        ulong size = (ulong)imageExtent.Width * imageExtent.Height * 4;
        (Buffer readBuffer, DeviceMemory readMemory, nint readPointer) = _core.CreateReadbackBuffer(size, BufferUsageFlags.TransferDstBit, MemCat.Readback, out _);
        try
        {
            ulong gameSize = (ulong)gameImageWidth * gameImageHeight * 4;
            CommandBuffer cmd = Cmd;
            (Buffer buffer, ulong offset, nint pointer) = Upload(gameSize, 16);
            gameBgra.AsSpan(0, (int)gameSize).CopyTo(new Span<byte>((void*)pointer, (int)gameSize));
            Barrier(gameImage, ImageLayout.Undefined, ImageLayout.TransferDstOptimal, ImageAspectFlags.ColorBit,
                PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit, 0, AccessFlags.TransferWriteBit);
            var region = new BufferImageCopy
            {
                BufferOffset = offset,
                ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                ImageExtent = new Extent3D(gameImageWidth, gameImageHeight, 1),
            };
            _vk.CmdCopyBufferToImage(cmd, buffer, gameImage, ImageLayout.TransferDstOptimal, 1, in region);
            Barrier(gameImage, ImageLayout.TransferDstOptimal, ImageLayout.General, ImageAspectFlags.ColorBit,
                PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit | PipelineStageFlags.FragmentShaderBit,
                AccessFlags.TransferWriteBit, AccessFlags.TransferReadBit | AccessFlags.ShaderReadBit);

            var game = new RenderTarget { Width = gameWidth, Height = gameHeight, Stride = gameWidth, Image = gameImage, View = gameView, Mem = gameMemory, Format = gameFormat, Scale = scale };
            (ImageLayout layout, PipelineStageFlags stage, AccessFlags access) = RecordWindowImage(game, shownWidth, shownHeight, image, 0);
            Barrier(image, layout, ImageLayout.TransferSrcOptimal, ImageAspectFlags.ColorBit,
                stage, PipelineStageFlags.TransferBit, access, AccessFlags.TransferReadBit);
            var back = new BufferImageCopy
            {
                ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                ImageExtent = new Extent3D(imageExtent.Width, imageExtent.Height, 1),
            };
            _vk.CmdCopyImageToBuffer(Cmd, image, ImageLayout.TransferSrcOptimal, readBuffer, 1, in back);
            Finish();
            return new Span<byte>((void*)readPointer, (int)size).ToArray();
        }
        finally
        {
            DestroyRotatedFramebuffers();
            _vk.DestroyBuffer(_dev, readBuffer, null);
            _vk.FreeMemory(_dev, readMemory, null);
            _vk.DestroyImageView(_dev, view, null);
            _vk.DestroyImage(_dev, image, null);
            _imagePool.Free(memory);
            _vk.DestroyImageView(_dev, gameView, null);
            _vk.DestroyImage(_dev, gameImage, null);
            _imagePool.Free(gameMemory);
        }
    }
}
