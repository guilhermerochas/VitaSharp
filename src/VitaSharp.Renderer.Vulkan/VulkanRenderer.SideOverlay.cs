using Silk.NET.Vulkan;
using Buffer = Silk.NET.Vulkan.Buffer;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// The side overlay (the "Ambiente AR virtual" panel of "Ativar cartas VR") drawn translucent over the game: unlike the
/// other overlays, which are copied opaque onto the window image, it is blended with <see cref="SideOverlayOpacity"/> so
/// the game stays visible behind it. The panel's pixels go once per change into a texture the size of the window image
/// (the panel at its place, transparent elsewhere); each frame a full-screen pass, scissored to the panel, blends that
/// texture over the window image with the shell overlay's alpha-blending pipeline (<see cref="OverlayPipeline"/>). A
/// closed panel costs nothing: no texture upload, no pass.
/// </summary>
public sealed unsafe partial class VulkanRenderer
{
    /// <summary>How much of the panel covers the game (0..1): 85%, the game shows through the rest.</summary>
    public const float SideOverlayOpacity = 0.85f;

    /// <summary>The panel's alpha byte for <see cref="SideOverlayOpacity"/>.</summary>
    public static byte SideOverlayAlpha => (byte)MathF.Round(SideOverlayOpacity * 255f);

    private Image _sideTex;
    private ImageView _sideTexView;
    private ImageMemoryPool.Allocation _sideTexMem;
    private Format _sideTexFormat;
    private uint _sideTexW, _sideTexH;
    private OverlayImage? _sideUploaded;
    private int _sideUploadedX = -1, _sideUploadedY = -1;

    /// <summary>What a pixel of the window becomes under the translucent panel (both B,G,R,A bytes): the expected value
    /// of the blend, for tests.</summary>
    public static byte BlendChannel(byte game, byte panel)
    {
        float a = SideOverlayAlpha / 255f;
        return (byte)Math.Clamp(MathF.Round(panel * a + game * (1 - a)), 0, 255);
    }

    /// <summary>Blends the side overlay <paramref name="overlayImage"/> at (<paramref name="x"/>, <paramref name="y"/>) over
    /// <paramref name="dst"/> (<paramref name="dstFormat"/>, <paramref name="dstWidth"/> x <paramref name="dstHeight"/>,
    /// in TRANSFER_DST layout before and after).</summary>
    private void BlendSideOverlay(Image dst, Format dstFormat, uint dstWidth, uint dstHeight, OverlayImage overlayImage, int x, int y)
    {
        int w = Math.Min(overlayImage.Width, (int)dstWidth - x);
        int h = Math.Min(overlayImage.Height, (int)dstHeight - y);
        if (w <= 0 || h <= 0)
        {
            return;
        }

        CommandBuffer cmd = Cmd;
        UploadSideTexture(cmd, dstFormat, dstWidth, dstHeight, overlayImage, x, y);

        // the window image: from the copies to a color attachment, blended, back for the next copies
        Barrier(dst, ImageLayout.TransferDstOptimal, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.TransferBit, PipelineStageFlags.ColorAttachmentOutputBit,
            AccessFlags.TransferWriteBit, AccessFlags.ColorAttachmentReadBit | AccessFlags.ColorAttachmentWriteBit);
        ImageView dstView = CreateView(dst, dstFormat, ImageAspectFlags.ColorBit, 1, 1, false, default);
        DestroyAfterGpu(() => _vk.DestroyImageView(_dev, dstView, null));
        (RenderPass pass, Pipeline pipeline) = OverlayPipeline(dstFormat);
        var area = new Extent2D(dstWidth, dstHeight);
        var beginInfo = new RenderPassBeginInfo
        {
            SType = StructureType.RenderPassBeginInfo,
            RenderPass = pass,
            Framebuffer = TransientFramebuffer(pass, area, dstView),
            RenderArea = new Rect2D(new Offset2D(x, y), new Extent2D((uint)w, (uint)h)),
        };
        DescriptorSet set = AllocSet(EnsureLoadLayout());
        var info = new DescriptorImageInfo(_dummySampler, _sideTexView, ImageLayout.General);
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
        _vk.CmdBindPipeline(cmd, PipelineBindPoint.Graphics, pipeline);
        _vk.CmdBindDescriptorSets(cmd, PipelineBindPoint.Graphics, _msLoadLayout, 0, 1, &set, 0, null);
        var viewport = new Viewport(0, 0, dstWidth, dstHeight, 0, 1);
        var scissor = new Rect2D(new Offset2D(x, y), new Extent2D((uint)w, (uint)h));
        _vk.CmdSetViewport(cmd, 0, 1, in viewport);
        _vk.CmdSetScissor(cmd, 0, 1, in scissor);
        _vk.CmdDraw(cmd, 3, 1, 0, 0);
        _vk.CmdEndRenderPass(cmd);
        _boundPipeline = default;
        Barrier(dst, ImageLayout.General, ImageLayout.TransferDstOptimal, ImageAspectFlags.ColorBit,
            PipelineStageFlags.ColorAttachmentOutputBit, PipelineStageFlags.TransferBit,
            AccessFlags.ColorAttachmentWriteBit, AccessFlags.TransferWriteBit | AccessFlags.TransferReadBit);
    }

    /// <summary>The panel's texture: the window's size, the panel at its place with the translucent alpha, transparent
    /// elsewhere; rewritten only when the panel, its place or the window changed.</summary>
    private void UploadSideTexture(CommandBuffer cmd, Format dstFormat, uint width, uint height, OverlayImage overlayImage, int x, int y)
    {
        // an sRGB window samples an sRGB texture: the bytes come back as they were written
        Format format = dstFormat is Format.B8G8R8A8Srgb or Format.R8G8B8A8Srgb ? Format.B8G8R8A8Srgb : Format.B8G8R8A8Unorm;
        bool fresh = false;
        if (_sideTex.Handle == 0 || _sideTexW != width || _sideTexH != height || _sideTexFormat != format)
        {
            DestroySideTexture();
            (_sideTex, _sideTexView, _sideTexMem) = CreateImage(MemCat.Other, width, height, format,
                ImageUsageFlags.SampledBit | ImageUsageFlags.TransferDstBit, ImageAspectFlags.ColorBit);
            (_sideTexW, _sideTexH, _sideTexFormat) = (width, height, format);
            fresh = true;
        }

        bool moved = x != _sideUploadedX || y != _sideUploadedY;
        if (!fresh && !moved && ReferenceEquals(overlayImage, _sideUploaded))
        {
            return;
        }

        Barrier(_sideTex, fresh ? ImageLayout.Undefined : ImageLayout.General, ImageLayout.TransferDstOptimal, ImageAspectFlags.ColorBit,
            PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit,
            AccessFlags.ShaderReadBit, AccessFlags.TransferWriteBit);
        var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1);
        if (fresh || moved)
        {
            var transparent = new ClearColorValue(0, 0, 0, 0);
            _vk.CmdClearColorImage(cmd, _sideTex, ImageLayout.TransferDstOptimal, in transparent, 1, in range);
            Barrier(_sideTex, ImageLayout.TransferDstOptimal, ImageLayout.TransferDstOptimal, ImageAspectFlags.ColorBit,
                PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit, AccessFlags.TransferWriteBit, AccessFlags.TransferWriteBit);
        }

        int w = Math.Min(overlayImage.Width, (int)width - x);
        int h = Math.Min(overlayImage.Height, (int)height - y);
        ulong size = (ulong)overlayImage.Width * (ulong)overlayImage.Height * 4;
        (Buffer buffer, ulong offset, nint pointer) = Upload(size, 16);
        var staged = new Span<byte>((void*)pointer, (int)size);
        overlayImage.Bgra.AsSpan(0, (int)size).CopyTo(staged);
        byte alpha = SideOverlayAlpha;
        for (int i = 3; i < staged.Length; i += 4)
        {
            staged[i] = alpha;
        }

        var region = new BufferImageCopy
        {
            BufferOffset = offset,
            BufferRowLength = (uint)overlayImage.Width,
            BufferImageHeight = (uint)overlayImage.Height,
            ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            ImageOffset = new Offset3D(x, y, 0),
            ImageExtent = new Extent3D((uint)w, (uint)h, 1),
        };
        _vk.CmdCopyBufferToImage(cmd, buffer, _sideTex, ImageLayout.TransferDstOptimal, 1, in region);
        Barrier(_sideTex, ImageLayout.TransferDstOptimal, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.TransferBit, PipelineStageFlags.FragmentShaderBit, AccessFlags.TransferWriteBit, AccessFlags.ShaderReadBit);
        _sideUploaded = overlayImage;
        _sideUploadedX = x;
        _sideUploadedY = y;
    }

    private void DestroySideTexture()
    {
        if (_sideTex.Handle == 0)
        {
            return;
        }

        Image image = _sideTex;
        ImageView view = _sideTexView;
        ImageMemoryPool.Allocation memory = _sideTexMem;
        DestroyAfterGpu(() =>
        {
            _vk.DestroyImageView(_dev, view, null);
            _vk.DestroyImage(_dev, image, null);
            _imagePool.Free(memory);
        });
        _sideTex = default;
        _sideTexView = default;
        _sideUploaded = null;
        _sideUploadedX = _sideUploadedY = -1;
    }

    /// <summary>
    /// Tests: blends <paramref name="panelBgra"/> (the side overlay, <paramref name="panelWidth"/> x
    /// <paramref name="panelHeight"/>) at (<paramref name="x"/>, <paramref name="y"/>) over a <paramref name="width"/> x
    /// <paramref name="height"/> B8G8R8A8 image filled with <paramref name="gameBgra"/>, the way the window image gets
    /// it, and returns the result (B,G,R,A rows).
    /// </summary>
    internal byte[] BlendSideOverlayForTest(byte[] gameBgra, uint width, uint height, byte[] panelBgra, int panelWidth, int panelHeight, int x, int y)
    {
        const Format TestFormat = Format.B8G8R8A8Unorm;
        (Image image, ImageView view, ImageMemoryPool.Allocation memory) = CreateImage(MemCat.Other, width, height, TestFormat,
            ImageUsageFlags.ColorAttachmentBit | ImageUsageFlags.TransferDstBit | ImageUsageFlags.TransferSrcBit, ImageAspectFlags.ColorBit);
        ulong size = (ulong)width * height * 4;
        (Buffer readBuffer, DeviceMemory readMemory, nint readPointer) = _core.CreateReadbackBuffer(size, BufferUsageFlags.TransferDstBit, MemCat.Readback, out _);
        try
        {
            CommandBuffer cmd = Cmd;
            (Buffer buffer, ulong offset, nint pointer) = Upload(size, 16);
            gameBgra.AsSpan(0, (int)size).CopyTo(new Span<byte>((void*)pointer, (int)size));
            Barrier(image, ImageLayout.Undefined, ImageLayout.TransferDstOptimal, ImageAspectFlags.ColorBit,
                PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit, 0, AccessFlags.TransferWriteBit);
            var region = new BufferImageCopy
            {
                BufferOffset = offset,
                ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                ImageExtent = new Extent3D(width, height, 1),
            };
            _vk.CmdCopyBufferToImage(cmd, buffer, image, ImageLayout.TransferDstOptimal, 1, in region);
            Barrier(image, ImageLayout.TransferDstOptimal, ImageLayout.TransferDstOptimal, ImageAspectFlags.ColorBit,
                PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit, AccessFlags.TransferWriteBit, AccessFlags.TransferWriteBit);

            BlendSideOverlay(image, TestFormat, width, height, new OverlayImage(panelBgra, panelWidth, panelHeight), x, y);

            Barrier(image, ImageLayout.TransferDstOptimal, ImageLayout.TransferSrcOptimal, ImageAspectFlags.ColorBit,
                PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit, AccessFlags.TransferWriteBit, AccessFlags.TransferReadBit);
            var back = new BufferImageCopy
            {
                ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                ImageExtent = new Extent3D(width, height, 1),
            };
            _vk.CmdCopyImageToBuffer(Cmd, image, ImageLayout.TransferSrcOptimal, readBuffer, 1, in back);
            Finish();
            return new Span<byte>((void*)readPointer, (int)size).ToArray();
        }
        finally
        {
            _vk.DestroyBuffer(_dev, readBuffer, null);
            _vk.FreeMemory(_dev, readMemory, null);
            _vk.DestroyImageView(_dev, view, null);
            _vk.DestroyImage(_dev, image, null);
            _imagePool.Free(memory);
        }
    }
}
