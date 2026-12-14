using Silk.NET.Vulkan;
using Buffer = Silk.NET.Vulkan.Buffer;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// Small host-drawn overlays copied onto the swapchain image after the game frame: a notification (trophy unlocks) in
/// the top-right corner, a status badge (the paused emulation) in the top-left one and a centred panel (the IME text
/// entry). The front end rasterises each on the CPU (BGRA,
/// premultiplied onto its own opaque background) and hands it over with <see cref="SetOverlay"/> /
/// <see cref="SetCenterOverlay"/>; null removes it. The copy is a plain buffer-to-image transfer, so an overlay never
/// touches the guest's render targets or the captured frames.
/// </summary>
public sealed unsafe partial class VulkanRenderer
{
    private sealed record OverlayImage(byte[] Bgra, int Width, int Height)
    {
        /// <summary>The same pixels turned for a turned swapchain (VulkanRenderer.PresentRotation.cs), and by how much.</summary>
        public OverlayImage? Turned { get; set; }

        public PresentRotation TurnedBy { get; set; }
    }

    private OverlayImage? _overlay, _centerOverlay, _statusOverlay, _sideOverlay;
    private readonly (Buffer Buffer, DeviceMemory Memory, nint Mapped, ulong Size)[] _overlayBufs = new (Buffer, DeviceMemory, nint, ulong)[s_framesInFlight];
    private readonly (Buffer Buffer, DeviceMemory Memory, nint Mapped, ulong Size)[] _centerOverlayBufs = new (Buffer, DeviceMemory, nint, ulong)[s_framesInFlight];
    private readonly (Buffer Buffer, DeviceMemory Memory, nint Mapped, ulong Size)[] _statusOverlayBufs = new (Buffer, DeviceMemory, nint, ulong)[s_framesInFlight];

    private static OverlayImage? NewOverlay(byte[]? bgra, int width, int height) =>
        bgra == null || width <= 0 || height <= 0 || bgra.Length < width * height * 4 ? null : new OverlayImage(bgra, width, height);

    /// <summary>Shows <paramref name="bgra"/> (width x height, B,G,R,A bytes) over the top-right corner of the window; null
    /// hides it. Any thread.</summary>
    public void SetOverlay(byte[]? bgra, int width, int height) => Volatile.Write(ref _overlay, NewOverlay(bgra, width, height));

    /// <summary>Like <see cref="SetOverlay"/>, centred horizontally in the upper part of the window (the IME text
    /// entry); drawn under the corner overlay. Any thread.</summary>
    public void SetCenterOverlay(byte[]? bgra, int width, int height) => Volatile.Write(ref _centerOverlay, NewOverlay(bgra, width, height));

    /// <summary>Like <see cref="SetOverlay"/>, in the top-left corner (a status badge: the paused emulation). While the
    /// emulation is paused the last frame is presented again with it (VulkanRenderer.Pause.cs). Any thread.</summary>
    public void SetStatusOverlay(byte[]? bgra, int width, int height) => Volatile.Write(ref _statusOverlay, NewOverlay(bgra, width, height));

    /// <summary>Like <see cref="SetOverlay"/>, on the right edge, centred vertically (a panel over the game: the
    /// "Ambiente AR virtual" of "Ativar cartas VR"), translucent (<see cref="SideOverlayOpacity"/>: the game shows
    /// through); drawn under the corner overlay. Any thread.</summary>
    public void SetSideOverlay(byte[]? bgra, int width, int height) => Volatile.Write(ref _sideOverlay, NewOverlay(bgra, width, height));

    /// <summary>Where the side overlay of <paramref name="width"/> x <paramref name="height"/> is drawn in a window image
    /// of <paramref name="swapWidth"/> x <paramref name="swapHeight"/>. The front end maps clicks on it with this.</summary>
    public static (int X, int Y) SideOverlayOrigin(int width, int height, int swapWidth, int swapHeight)
    {
        int margin = (int)Math.Max(8, swapHeight / 40);
        return (Math.Max(0, swapWidth - margin - width), Math.Max(0, (swapHeight - height) / 2));
    }

    /// <summary>Where the centre overlay of <paramref name="width"/> pixels is drawn in a window image of
    /// <paramref name="swapWidth"/> x <paramref name="swapHeight"/>: centred horizontally, in the upper third (the Vita's
    /// keyboard dialog sits at the top of the screen). The front end maps clicks on it with this.</summary>
    public static (int X, int Y) CenterOverlayOrigin(int width, int swapWidth, int swapHeight)
    {
        int margin = (int)Math.Max(8, swapHeight / 40);
        int w = Math.Min(width, swapWidth - 2 * margin);
        return (Math.Max(margin, (swapWidth - w) / 2), Math.Max(margin, swapHeight / 6));
    }

    /// <summary>After the game frame was blitted (dst in TRANSFER_DST layout).</summary>
    private void DrawOverlay(Image dst)
    {
        int margin = (int)Math.Max(8, _swapExtent.Height / 40);
        if (Volatile.Read(ref _statusOverlay) is { } st)
        {
            CopyOverlay(dst, st, _statusOverlayBufs, margin, margin);
        }

        if (Volatile.Read(ref _centerOverlay) is { } c)
        {
            (int cx, int cy) = CenterOverlayOrigin(c.Width, (int)_swapExtent.Width, (int)_swapExtent.Height);
            CopyOverlay(dst, c, _centerOverlayBufs, cx, cy);
        }
        if (Volatile.Read(ref _sideOverlay) is { } side)
        {
            // translucent: blended over the game (VulkanRenderer.SideOverlay.cs)
            (int sx, int sy) = SideOverlayOrigin(side.Width, side.Height, (int)_swapExtent.Width, (int)_swapExtent.Height);
            MapOverlay(ref side, ref sx, ref sy);
            BlendSideOverlay(dst, _swapFormat, _swapImageExtent.Width, _swapImageExtent.Height, side, sx, sy);
        }
        else if (_sideTex.Handle != 0)
        {
            // the panel closed: its texture goes too (nothing is drawn or kept while it is closed)
            DestroySideTexture();
        }

        if (Volatile.Read(ref _overlay) is { } o)
        {
            int w = Math.Min(o.Width, (int)_swapExtent.Width - margin);
            CopyOverlay(dst, o, _overlayBufs, (int)_swapExtent.Width - margin - w, margin);
        }
    }

    private void CopyOverlay(Image dst, OverlayImage overlayImage, (Buffer Buffer, DeviceMemory Memory, nint Mapped, ulong Size)[] bufs, int x, int y)
    {
        MapOverlay(ref overlayImage, ref x, ref y);
        int w = Math.Min(overlayImage.Width, (int)_swapImageExtent.Width - x);
        int h = Math.Min(overlayImage.Height, (int)_swapImageExtent.Height - y);
        if (w <= 0 || h <= 0)
        {
            return;
        }

        ulong size = (ulong)overlayImage.Width * (ulong)overlayImage.Height * 4;
        ref (Buffer Buffer, DeviceMemory Memory, nint Mapped, ulong Size) slot = ref bufs[_frameIndex];
        if (slot.Size < size)
        {
            if (slot.Buffer.Handle != 0)
            {
                _vk.DestroyBuffer(_dev, slot.Buffer, null);
                _vk.FreeMemory(_dev, slot.Memory, null);
            }
            (Buffer b, DeviceMemory memory, nint p) = _core.CreateHostBuffer(size, BufferUsageFlags.TransferSrcBit, MemCat.Other);
            slot = (b, memory, p, size);
        }
        var span = new Span<byte>((void*)slot.Mapped, (int)size);
        overlayImage.Bgra.AsSpan(0, (int)size).CopyTo(span);
        if (_swapFormat is Format.R8G8B8A8Unorm or Format.R8G8B8A8Srgb)
        {
            for (int i = 0; i < span.Length; i += 4)
            {
                (span[i], span[i + 2]) = (span[i + 2], span[i]);
            }
        }

        var region = new BufferImageCopy
        {
            BufferOffset = 0,
            BufferRowLength = (uint)overlayImage.Width,
            BufferImageHeight = (uint)overlayImage.Height,
            ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            ImageOffset = new Offset3D(x, y, 0),
            ImageExtent = new Extent3D((uint)w, (uint)h, 1),
        };
        Barrier(dst, ImageLayout.TransferDstOptimal, ImageLayout.TransferDstOptimal, ImageAspectFlags.ColorBit,
            PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit, AccessFlags.TransferWriteBit, AccessFlags.TransferWriteBit);
        _vk.CmdCopyBufferToImage(Cmd, slot.Buffer, dst, ImageLayout.TransferDstOptimal, 1, in region);
    }

    private void DestroyOverlay()
    {
        if (_sideTex.Handle != 0)
        {
            _vk.DestroyImageView(_dev, _sideTexView, null);
            _vk.DestroyImage(_dev, _sideTex, null);
            _imagePool.Free(_sideTexMem);
            _sideTex = default;
        }

        foreach ((RenderPass Pass, Pipeline Pipeline) blend in _overlayPipelines.Values)
        {
            _vk.DestroyPipeline(_dev, blend.Pipeline, null);
            _vk.DestroyRenderPass(_dev, blend.Pass, null);
        }

        _overlayPipelines.Clear();
        foreach ((Buffer Buffer, DeviceMemory Memory, nint Mapped, ulong Size)[]? bufs in new[] { _overlayBufs, _centerOverlayBufs, _statusOverlayBufs })
        {
            for (int i = 0; i < bufs.Length; i++)
            {
                if (bufs[i].Buffer.Handle == 0)
                {
                    continue;
                }

                _vk.DestroyBuffer(_dev, bufs[i].Buffer, null);
                _vk.FreeMemory(_dev, bufs[i].Memory, null);
                bufs[i] = default;
            }
        }
    }
}
