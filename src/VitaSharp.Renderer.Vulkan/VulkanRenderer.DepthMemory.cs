using Silk.NET.Vulkan;
using System.Buffers;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// Depth/stencil surfaces whose guest memory a GPU transfer wrote (sceGxmTransferCopy/Fill into the surface's memory).
/// On the Vita the depth/stencil of a scene lives in the tile buffer: a scene stores it to memory only with
/// SCE_GXM_DEPTH_STENCIL_FORCE_STORE (or a partial render) and a SCE_GXM_DEPTH_STENCIL_FORCE_LOAD scene reads memory
/// (SDK, libgxm 3.74: sceGxmDepthStencilSurfaceSetForceLoadMode/SetForceStoreMode only set the bits the hardware gets;
/// Vita3K renders a scene without load or store into a transient attachment). Memory written by a transfer after the
/// last store is therefore what the next load reads, whatever scenes without a store rendered on that surface in
/// between. The renderer keeps one depth image per surface that every scene renders into, so that load used to see
/// those scenes' depth instead.
/// <para>Assassin's Creed III Liberation copies a 704x576 depth/stencil image (a surface it rendered once at load time)
/// over its depth surface with sceGxmTransferCopy every frame, then renders a depth-only occlusion pre-pass on that
/// surface (no load, no store; occluders written, visibility queries) and then its G-buffer scene, which force-loads
/// the surface and draws LESS_EQUAL. On the console the G-buffer loads the copied depth; here it loaded the pre-pass's,
/// and the wall whose occluder lies in the same plane (another triangulation, 1-2 LSB of D24 apart) failed in a
/// dotted band that changed side with the camera every frame: the flickering wall.</para>
/// <para>Like a render target written by a transfer (<see cref="InvalidateTextures"/> reloads it), a depth surface
/// written by a transfer is reloaded from guest memory by the next scene that force-loads it
/// (<see cref="LoadDepthFromGuestMemory"/>), and depth textures read guest memory until then. A scene that stores the
/// surface first overwrites that memory, so its store drops the pending reload. One-sample S8D24 and D16 surfaces,
/// linear or tiled, at any internal resolution scale (nearest, as the scaled image of a loaded colour surface); a
/// multisampled image or another format keeps the image as it is (logged once).</para>
/// </summary>
public sealed unsafe partial class VulkanRenderer
{
    /// <summary>SCE_GXM_DEPTH_STENCIL_FORMAT_S8D24: depth in the low 24 bits, stencil in the high 8 (D24S8 bit for bit).</summary>
    internal const uint GuestDepthS8D24 = 0x01266000;

    /// <summary>SCE_GXM_DEPTH_STENCIL_FORMAT_D16.</summary>
    internal const uint GuestDepthD16 = 0x02444000;

    /// <summary>SCE_GXM_DEPTH_STENCIL_SURFACE_TILED (the surface type bits of the control word).</summary>
    internal const uint GuestDepthTiled = 0x00011000;

    /// <summary>Bytes of guest memory a depth surface's scenes cover (from its address): row stride times the sample rows
    /// of the scenes that rendered it, by depth address.</summary>
    private readonly Dictionary<uint, uint> _depthSurfaceBytes = new();

    /// <summary>Depth surfaces whose memory a transfer wrote after the GPU last stored or loaded it, with the end of
    /// the written range (bytes from the surface's address).</summary>
    private readonly Dictionary<uint, uint> _depthMemoryWritten = new();

    private long _statDepthMemoryLoads, _statDepthMemoryClears;
    private int _depthMemoryLogs;

    /// <summary>Bytes per sample of a depth format whose memory <see cref="DecodeGuestDepth"/> reads (0: not supported).</summary>
    internal static uint GuestDepthBytesPerSample(uint format) => format switch
    {
        GuestDepthS8D24 => 4,
        GuestDepthD16 => 2,
        _ => 0,
    };

    /// <summary>Bytes of guest memory <paramref name="rows"/> sample rows of a surface span: whole rows when linear, whole
    /// rows of 32x32-sample tiles when tiled.</summary>
    internal static uint GuestDepthSpanBytes(bool tiled, uint strideInSamples, uint rows, uint bytesPerSample)
    {
        if (!tiled)
        {
            return strideInSamples * rows * bytesPerSample;
        }

        uint tileColumns = (strideInSamples + 31) >> 5;
        uint tileRows = (rows + 31) >> 5;
        return tileColumns * tileRows * 1024 * bytesPerSample;
    }

    /// <summary>
    /// Decodes <paramref name="width"/> x <paramref name="height"/> samples of a depth surface's memory into D24 depth
    /// (0..0xFFFFFF) and stencil per sample, row-major. False for a format it does not read. <paramref name="uniform"/>
    /// tells whether every sample holds the same depth and stencil (the memory is a clear).
    /// </summary>
    internal static bool DecodeGuestDepth(ReadOnlySpan<byte> memory, uint format, bool tiled, uint strideInSamples, uint width, uint height,
        Span<uint> depth24, Span<byte> stencil, out bool uniform)
    {
        uniform = true;
        uint bytesPerSample = GuestDepthBytesPerSample(format);
        if (bytesPerSample == 0)
        {
            return false;
        }

        uint firstDepth = 0;
        byte firstStencil = 0;
        for (uint y = 0; y < height; y++)
        {
            for (uint x = 0; x < width; x++)
            {
                uint sample = tiled ? TextureLayout.Tiled(x, y, strideInSamples) : y * strideInSamples + x;
                int offset = (int)(sample * bytesPerSample);
                uint depthValue;
                byte stencilValue;
                if (bytesPerSample == 4)
                {
                    uint word = (uint)(memory[offset] | (memory[offset + 1] << 8) | (memory[offset + 2] << 16) | (memory[offset + 3] << 24));
                    depthValue = word & 0xFFFFFF;
                    stencilValue = (byte)(word >> 24);
                }
                else
                {
                    uint d16 = (uint)(memory[offset] | (memory[offset + 1] << 8));
                    depthValue = (uint)((d16 * 0xFFFFFFul + 0x7FFF) / 0xFFFF);
                    stencilValue = 0;
                }
                int index = (int)(y * width + x);
                depth24[index] = depthValue;
                stencil[index] = stencilValue;
                if (index == 0)
                {
                    firstDepth = depthValue;
                    firstStencil = stencilValue;
                }
                else if (depthValue != firstDepth || stencilValue != firstStencil)
                {
                    uniform = false;
                }
            }
        }
        return true;
    }

    /// <summary>The guest bytes of the surface at <paramref name="address"/> a scene of <paramref name="rowsInSamples"/>
    /// sample rows covers; a transfer into them is loaded by the next force-loading scene.</summary>
    private void NoteDepthSurface(DepthSurfaceInfo depth, uint rowsInSamples)
    {
        uint bytesPerSample = GuestDepthBytesPerSample(depth.Format);
        if (depth.DepthData == 0 || bytesPerSample == 0)
        {
            return;
        }

        uint bytes = GuestDepthSpanBytes((depth.Type & GuestDepthTiled) == GuestDepthTiled, depth.StrideInSamples, rowsInSamples, bytesPerSample);
        if (!_depthSurfaceBytes.TryGetValue(depth.DepthData, out uint known) || known < bytes)
        {
            _depthSurfaceBytes[depth.DepthData] = bytes;
        }
    }

    /// <summary>A transfer wrote [<paramref name="address"/>, +<paramref name="size"/>): the depth surfaces it overlaps
    /// load that memory at their next force-loaded scene.</summary>
    private void MarkDepthMemoryWritten(uint address, uint size)
    {
        if (_depthSurfaceBytes.Count == 0 || size == 0)
        {
            return;
        }

        ulong writeEnd = (ulong)address + size;
        foreach (KeyValuePair<uint, uint> surface in _depthSurfaceBytes)
        {
            ulong surfaceEnd = (ulong)surface.Key + surface.Value;
            if (address >= surfaceEnd || writeEnd <= surface.Key)
            {
                continue;
            }

            uint end = (uint)(Math.Min(writeEnd, surfaceEnd) - surface.Key);
            _depthMemoryWritten.TryGetValue(surface.Key, out uint earlier);
            _depthMemoryWritten[surface.Key] = Math.Max(end, earlier);
            if (_depthMemoryLogs < 4)
            {
                _depthMemoryLogs++;
                Log.Info($"[gpu] transfer writes depth surface 0x{surface.Key:X8} (0x{address:X8} +0x{size:X}): the next scene that force-loads it reads guest memory (present {_presentCount})");
            }
        }
    }

    /// <summary>VITASHARP_DEPTH_MEMORY_LOAD=0 (A/B): force-loads keep the depth image, as before.</summary>
    private static readonly bool s_depthMemoryLoad = Environment.GetEnvironmentVariable(EnvVars.DepthMemoryLoad) != "0";

    /// <summary>Whether a depth surface's guest memory is newer than every depth image of it (a transfer wrote it).</summary>
    private bool DepthMemoryNewer(uint address) => s_depthMemoryLoad && _depthMemoryWritten.Count > 0 && _depthMemoryWritten.ContainsKey(address);

    /// <summary>
    /// A force-loading scene of a surface a transfer wrote: its depth image takes the guest memory (uniform memory is a
    /// clear; anything else is decoded and uploaded at the image's scale, nearest). False when it could not (format,
    /// multisampled image, unmapped memory): the image is left as it is.
    /// </summary>
    private bool LoadDepthFromGuestMemory(DepthTarget dt, DepthSurfaceInfo depth, uint sceneWidthInSamples, uint sceneHeightInSamples)
    {
        uint address = depth.LoadDepthData;
        if (!_depthMemoryWritten.Remove(address, out uint writtenBytes))
        {
            return false;
        }

        uint bytesPerSample = GuestDepthBytesPerSample(depth.Format);
        if (bytesPerSample == 0 || dt.Samples != SampleCountFlags.Count1Bit || depth.LoadsFromOtherSurface && depth.LoadStencilData != depth.StencilData)
        {
            Log.WarnOnce($"depthmem-{depth.Format:X8}-{dt.Samples}", $"[gpu] depth surface 0x{address:X8} (fmt 0x{depth.Format:X8}, {dt.Samples}) written by a transfer is loaded from its image, not guest memory: not supported for this format/sample count");
            return false;
        }

        bool tiled = (depth.Type & GuestDepthTiled) == GuestDepthTiled;
        uint stride = depth.StrideInSamples;
        uint width = Math.Min(sceneWidthInSamples, stride);
        // only the rows the transfer wrote: the rest of the surface's memory was not written since the last store
        uint rowBytes = tiled ? stride * bytesPerSample * 32 : stride * bytesPerSample;
        uint writtenRows = rowBytes == 0 ? 0 : writtenBytes / rowBytes * (tiled ? 32u : 1u);
        uint height = Math.Min(sceneHeightInSamples, writtenRows);
        if (width == 0 || height == 0)
        {
            return false;
        }

        uint spanBytes = GuestDepthSpanBytes(tiled, stride, height, bytesPerSample);
        if (!GuestMemory.IsMapped(address) || !GuestMemory.IsMapped(address + spanBytes - 1))
        {
            return false;
        }

        int samples = (int)(width * height);
        uint[] depthValues = ArrayPool<uint>.Shared.Rent(samples);
        byte[] stencilValues = ArrayPool<byte>.Shared.Rent(samples);
        try
        {
            ReadOnlySpan<byte> memory = GuestMemory.ReadSpan(address, (int)spanBytes);
            DecodeGuestDepth(memory, depth.Format, tiled, stride, width, height, depthValues, stencilValues, out bool uniform);
            BeginFrameIfNeeded();
            EndRendering();
            const ImageAspectFlags DepthStencilAspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit;
            PipelineStageFlags tests = PipelineStageFlags.EarlyFragmentTestsBit | PipelineStageFlags.LateFragmentTestsBit;
            AccessFlags attRw = AccessFlags.DepthStencilAttachmentReadBit | AccessFlags.DepthStencilAttachmentWriteBit;
            Barrier(dt.Image, ImageLayout.DepthStencilAttachmentOptimal, ImageLayout.TransferDstOptimal, DepthStencilAspect, tests | PipelineStageFlags.FragmentShaderBit,
                PipelineStageFlags.TransferBit, attRw | AccessFlags.ShaderReadBit, AccessFlags.TransferWriteBit);
            uint imageWidth = Math.Min(dt.Width, ScaleDim(width, dt.Scale));
            uint imageHeight = Math.Min(dt.Height, ScaleDim(height, dt.Scale));
            bool wholeImage = imageWidth >= dt.Width && imageHeight >= dt.Height;
            if (uniform && wholeImage)
            {
                var clear = new ClearDepthStencilValue(depthValues[0] / 16777215f, stencilValues[0]);
                var range = new ImageSubresourceRange(DepthStencilAspect, 0, 1, 0, 1);
                _vk.CmdClearDepthStencilImage(Cmd, dt.Image, ImageLayout.TransferDstOptimal, in clear, 1, in range);
                _statDepthMemoryClears++;
            }
            else
            {
                UploadDepthTexels(dt, depthValues, stencilValues, width, height, imageWidth, imageHeight);
            }

            Barrier(dt.Image, ImageLayout.TransferDstOptimal, ImageLayout.DepthStencilAttachmentOptimal, DepthStencilAspect, PipelineStageFlags.TransferBit, tests,
                AccessFlags.TransferWriteBit, attRw);
            dt.Version++;
            dt.LastTouchedFrame = FrameCount;
            _statDepthMemoryLoads++;
            if (_depthMemoryLogs < 8)
            {
                _depthMemoryLogs++;
                string content = uniform ? $"uniform depth 0x{depthValues[0]:X6} stencil 0x{stencilValues[0]:X2}" : "not uniform";
                Log.Info($"[gpu] depth surface 0x{address:X8} force-loaded from guest memory a transfer wrote: {width}x{height} samples, {content}, into {imageWidth}x{imageHeight} at scale {dt.Scale} (present {_presentCount})");
            }

            return true;
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(depthValues);
            ArrayPool<byte>.Shared.Return(stencilValues);
        }
    }

    /// <summary>Copies decoded depth/stencil samples into the image (in TRANSFER_DST layout), each image texel taking
    /// the sample under it (nearest, the image is the guest size times its scale).</summary>
    private void UploadDepthTexels(DepthTarget dt, uint[] depthValues, byte[] stencilValues, uint width, uint height, uint imageWidth, uint imageHeight)
    {
        bool unorm = _core.DepthFormat == Format.D24UnormS8Uint;
        ulong texels = (ulong)imageWidth * imageHeight;
        (Silk.NET.Vulkan.Buffer depthBuffer, ulong depthOffset, nint depthPointer) = Upload(texels * 4, 16);
        (Silk.NET.Vulkan.Buffer stencilBuffer, ulong stencilOffset, nint stencilPointer) = Upload(texels, 16);
        uint* depthOut = (uint*)depthPointer;
        byte* stencilOut = (byte*)stencilPointer;
        float scale = dt.Scale;
        for (uint y = 0; y < imageHeight; y++)
        {
            uint sourceRow = Math.Min((uint)(y / scale), height - 1) * width;
            for (uint x = 0; x < imageWidth; x++)
            {
                uint source = sourceRow + Math.Min((uint)(x / scale), width - 1);
                uint depthValue = depthValues[source];
                *depthOut++ = unorm ? depthValue : BitConverter.SingleToUInt32Bits(depthValue / 16777215f);
                *stencilOut++ = stencilValues[source];
            }
        }

        BufferImageCopy depthRegion = new()
        {
            BufferOffset = depthOffset,
            ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.DepthBit, 0, 0, 1),
            ImageExtent = new Extent3D(imageWidth, imageHeight, 1),
        };
        BufferImageCopy stencilRegion = new()
        {
            BufferOffset = stencilOffset,
            ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.StencilBit, 0, 0, 1),
            ImageExtent = new Extent3D(imageWidth, imageHeight, 1),
        };
        CostCopy(depthRegion.ImageExtent, _core.DepthFormat);
        _vk.CmdCopyBufferToImage(Cmd, depthBuffer, dt.Image, ImageLayout.TransferDstOptimal, 1, in depthRegion);
        _vk.CmdCopyBufferToImage(Cmd, stencilBuffer, dt.Image, ImageLayout.TransferDstOptimal, 1, in stencilRegion);
    }

    /// <summary>"depth surfaces loaded from guest memory" for the PERF gpu line.</summary>
    private string DepthMemoryReport() =>
        $"depth surfaces loaded from guest memory a transfer wrote {_statDepthMemoryLoads} ({_statDepthMemoryClears} as clears)";
}
