using Silk.NET.Vulkan;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Util;
using Buffer = Silk.NET.Vulkan.Buffer;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>Receives a presented picture: XRGB8888 pixels (blue in the low byte, the top one undefined), the rows back to
/// back. Called on the GPU worker; <paramref name="pixels"/> is only valid during the call.</summary>
public delegate void PresentedPictureHandler(ReadOnlySpan<uint> pixels, int width, int height);

/// <summary>
/// Every presented frame copied back to the CPU at the guest's size times the internal resolution, for a host that shows the pictures itself
/// (<see cref="VulkanRendererOptions.PictureOutput"/>; VitaSharp as a libretro core). The GPU converts the surface to the
/// host's pixel format (a blit) and copies it into cached host memory; the picture goes out when its frame retires, so the
/// worker never waits for it.
/// </summary>
public sealed unsafe partial class VulkanRenderer
{
    /// <summary>The picture a command buffer copies out (the buffer stays with its frame slot).</summary>
    private sealed class PictureCopy
    {
        public Buffer Buffer;
        public DeviceMemory Memory;
        public uint* Pixels;
        public bool Coherent;
        public uint Width, Height;
        public bool Pending;
    }

    private Image _pictureImage;
    private ImageView _pictureView;
    private ImageMemoryPool.Allocation _pictureMemory;
    private uint _pictureWidth, _pictureHeight;

    /// <summary>Present: records the copy of <paramref name="src"/> into the frame's command buffer.</summary>
    private void RecordPictureOutput(RenderTarget src, DisplayFrame frame)
    {
        uint width = Math.Min(frame.Width, src.Width), height = Math.Min(frame.Height, src.Height);
        if (width == 0 || height == 0)
        {
            return;
        }

        uint sourceWidth = Math.Min(ScaleDim(width, src.Scale), src.ImgW), sourceHeight = Math.Min(ScaleDim(height, src.Scale), src.ImgH);
        float scale = Math.Max(_resScale, 1f); // (VulkanRenderer.ResScale.cs) of every picture, also of a surface that stays native
        (width, height) = (ScaleDim(width, scale), ScaleDim(height, scale));
        PictureCopy copy = PictureBuffer(F, width, height);
        if (_pictureWidth != width || _pictureHeight != height)
        {
            ReleasePictureImage();
            (_pictureImage, _pictureView, _pictureMemory) = CreateImage(MemCat.Readback, width, height, Format.B8G8R8A8Unorm,
                ImageUsageFlags.TransferSrcBit | ImageUsageFlags.TransferDstBit | ImageUsageFlags.SampledBit, ImageAspectFlags.ColorBit);
            (_pictureWidth, _pictureHeight) = (width, height);
        }

        Barrier(src.Image, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.ColorAttachmentOutputBit | PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit,
            AccessFlags.ColorAttachmentWriteBit | AccessFlags.TransferWriteBit, AccessFlags.TransferReadBit);
        // the previous frame's copy out of the image is done before this one overwrites it; its pixels are not kept
        Barrier(_pictureImage, ImageLayout.Undefined, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit, AccessFlags.TransferReadBit, AccessFlags.TransferWriteBit);
        Blit(src.Image, sourceWidth, sourceHeight, _pictureImage, width, height, src.Scale == 1f || src.Scale == scale ? Filter.Nearest : Filter.Linear);
        Barrier(_pictureImage, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit, AccessFlags.TransferWriteBit, AccessFlags.TransferReadBit);
        // the next frame's renderings into the surface wait for the blit (write after read), as in RecordReadback
        Barrier(src.Image, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.TransferBit, PipelineStageFlags.ColorAttachmentOutputBit | PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.TransferBit,
            AccessFlags.TransferReadBit, AccessFlags.ColorAttachmentReadBit | AccessFlags.ColorAttachmentWriteBit | AccessFlags.TransferWriteBit);
        var region = new BufferImageCopy
        {
            ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            ImageExtent = new Extent3D(width, height, 1),
        };
        _vk.CmdCopyImageToBuffer(Cmd, _pictureImage, ImageLayout.General, copy.Buffer, 1, in region);
        BufferBarrier(copy.Buffer, PipelineStageFlags.TransferBit, PipelineStageFlags.HostBit, AccessFlags.TransferWriteBit, AccessFlags.HostReadBit);
        copy.Pending = true;
    }

    /// <summary>The frame's buffer for a picture of this size (the slot's previous picture went out when it retired).</summary>
    private PictureCopy PictureBuffer(Frame f, uint width, uint height)
    {
        if (f.Picture is { } kept && kept.Width == width && kept.Height == height)
        {
            return kept;
        }

        ReleasePictureBuffer(f);
        (Buffer buffer, DeviceMemory memory, nint mapped) = _core.CreateReadbackBuffer((ulong)width * height * sizeof(uint),
            BufferUsageFlags.TransferDstBit, MemCat.Readback, out bool coherent);
        var copy = new PictureCopy { Buffer = buffer, Memory = memory, Pixels = (uint*)mapped, Coherent = coherent, Width = width, Height = height };
        f.Picture = copy;
        return copy;
    }

    /// <summary>The frame retired: its picture is complete.</summary>
    private void CompletePictureOutput(PictureCopy copy)
    {
        copy.Pending = false;
        if (_deviceLost || _options.PictureOutput is not { } output)
        {
            return;
        }

        if (!copy.Coherent)
        {
            _core.InvalidateMapped(copy.Memory);
        }

        try
        {
            output(new ReadOnlySpan<uint>(copy.Pixels, (int)(copy.Width * copy.Height)), (int)copy.Width, (int)copy.Height);
        }
        catch (Exception failure)
        {
            Log.WarnOnce("pictureoutput", $"[gpu] the presented picture was not taken: {failure.Message}");
        }
    }

    private void ReleasePictureBuffer(Frame f)
    {
        if (f.Picture is { } copy)
        {
            _core.DestroyBuffer(copy.Buffer, copy.Memory);
            f.Picture = null;
        }
    }

    private void ReleasePictureImage()
    {
        if (_pictureImage.Handle == 0)
        {
            return;
        }

        (Image image, ImageView view, ImageMemoryPool.Allocation memory) = (_pictureImage, _pictureView, _pictureMemory);
        _pictureImage = default;
        (_pictureWidth, _pictureHeight) = (0, 0); // an image that cannot be made is tried again
        DestroyAfterGpu(() => DestroyPictureImage(image, view, memory));
    }

    private void DestroyPictureImage(Image image, ImageView view, ImageMemoryPool.Allocation memory)
    {
        _vk.DestroyImageView(_dev, view, null);
        _vk.DestroyImage(_dev, image, null);
        _imagePool.Free(memory);
    }

    /// <summary>Dispose, the GPU idle and every frame retired.</summary>
    private void DestroyPictureOutput()
    {
        foreach (Frame f in _frames)
        {
            ReleasePictureBuffer(f);
        }

        if (_pictureImage.Handle != 0)
        {
            DestroyPictureImage(_pictureImage, _pictureView, _pictureMemory);
            _pictureImage = default;
        }
    }
}
