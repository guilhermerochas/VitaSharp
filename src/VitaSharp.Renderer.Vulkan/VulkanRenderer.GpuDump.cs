using Silk.NET.Vulkan;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Util;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// GPU dump support (docs/notes/gpu-dump.md): render targets live on the GPU, so a dump that starts mid-game also
/// carries the contents of every colour target at that moment (<see cref="ExportDumpState"/>), and the replay
/// recreates them before the first command (<see cref="ImportDumpState"/>). Depth/stencil surfaces are not carried:
/// games clear or re-render them every frame.
/// <para>Version 2 carries each target at its internal resolution (VulkanRenderer.ResScale.cs: a dump taken at a
/// resolution scale holds the scaled pixels, not a native copy): a replay at the same scale gets the same pixels, one
/// at another scale (or native) gets them resampled (nearest). Version 1 dumps (native only) still load.</para>
/// </summary>
public sealed unsafe partial class VulkanRenderer
{
    private const uint DumpStateVersion = 2;

    /// <summary>Reads back every colour render target at its internal resolution (GPU worker, at a frame boundary;
    /// waits for the GPU).</summary>
    public byte[]? ExportDumpState()
    {
        if (F.Recording)
        {
            SubmitFrame(false, 0);
            _drawsSinceSubmit = 0;
        }
        DrainPresent();
        _core.WaitIdle();
        var targets = _renderTargets.Values.OrderBy(t => t.LastScene).ThenBy(t => t.LastUsedFrame).ToList();
        var w = new DumpBuffer(1 << 20);
        var contents = new List<TargetContent>(targets.Count);
        w.U32(DumpStateVersion);
        w.U32((uint)targets.Count);
        var pci = new CommandPoolCreateInfo { SType = StructureType.CommandPoolCreateInfo, QueueFamilyIndex = _core.QueueFamily };
        _vk.CreateCommandPool(_dev, in pci, null, out CommandPool pool);
        try
        {
            foreach (RenderTarget? rt in targets)
            {
                uint bpp = (uint)HostBytesPerPixel(rt.Format);
                uint imageWidth = rt.ImgW, imageHeight = rt.ImgH, bytes = imageWidth * imageHeight * bpp;
                w.U32(rt.Address);
                w.U32(rt.Width);
                w.U32(rt.Height);
                w.U32(rt.ColorFormat);
                w.U32(rt.Stride);
                w.I32((int)rt.Format);
                w.U32(bpp);
                // v2: the image's own size (the internal resolution) and scale
                w.U32(imageWidth);
                w.U32(imageHeight);
                w.U32(BitConverter.SingleToUInt32Bits(rt.Scale));
                (Silk.NET.Vulkan.Buffer buf, DeviceMemory mem, nint ptr) = _core.CreateHostBuffer(bytes, BufferUsageFlags.TransferDstBit, MemCat.GpuDump);
                var ai = new CommandBufferAllocateInfo { SType = StructureType.CommandBufferAllocateInfo, CommandPool = pool, Level = CommandBufferLevel.Primary, CommandBufferCount = 1 };
                CommandBuffer cmd = default;
                try
                {
                    _vk.AllocateCommandBuffers(_dev, in ai, out cmd).Ok("vkAllocateCommandBuffers");
                    var bi = new CommandBufferBeginInfo { SType = StructureType.CommandBufferBeginInfo, Flags = CommandBufferUsageFlags.OneTimeSubmitBit };
                    _vk.BeginCommandBuffer(cmd, in bi);
                    var region = new BufferImageCopy { ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1), ImageExtent = new Extent3D(imageWidth, imageHeight, 1) };
                    _vk.CmdCopyImageToBuffer(cmd, rt.Image, ImageLayout.General, buf, 1, in region);
                    _vk.EndCommandBuffer(cmd);
                    var si = new SubmitInfo { SType = StructureType.SubmitInfo, CommandBufferCount = 1, PCommandBuffers = &cmd };
                    _vk.QueueSubmit(_core.Queue, 1, in si, default).Ok("vkQueueSubmit (dump export)");
                    _vk.QueueWaitIdle(_core.Queue);
                    var pixels = new ReadOnlySpan<byte>((void*)ptr, (int)bytes);
                    w.Bytes(pixels);
                    bool uniform = UniformPixels(pixels, (int)bpp, out ulong value);
                    contents.Add(new TargetContent(rt.Address, rt.Width, rt.Height, rt.ColorFormat, rt.LastScenePresent, rt.Draws, rt.LastFragmentProgram, uniform, value));
                }
                finally
                {
                    // one buffer per target, released before the next (a failure must not leak it)
                    _core.DestroyBuffer(buf, mem);
                    if (cmd.Handle != 0)
                    {
                        _vk.FreeCommandBuffers(_dev, pool, 1, in cmd);
                    }
                }
            }
        }
        finally
        {
            _vk.DestroyCommandPool(_dev, pool, null);
        }
        Log.Info($"[gpudump] exported {targets.Count} render targets ({w.Length / 1048576.0:F1} MB{(_resScale != 1f ? $", at the resolution scale {_resScale:0.##}" : "")})");
        foreach (string line in TargetContentLines(contents, _presentCount))
        {
            Log.Info(line);
        }
        return w.Span.ToArray();
    }

    /// <summary>The colour surfaces and stencil planes the renderer holds: their pixels are newer than their memory
    /// unless the CPU wrote it, which their page marks tell.</summary>
    public IReadOnlyList<(uint Address, uint Length)> GpuNewerRanges()
    {
        var ranges = new List<(uint Address, uint Length)>(_renderTargets.Count + _stencilPlanes.Count);
        foreach (RenderTarget target in _renderTargets.Values)
        {
            int bytesPerPixel = Formats.ColorBytesPerPixel(target.ColorFormat);
            if (target.Address != 0 && bytesPerPixel > 0)
            {
                ranges.Add((target.Address, target.Stride * (uint)bytesPerPixel * target.Height));
            }
        }

        foreach (StencilPlane plane in _stencilPlanes)
        {
            ranges.Add((plane.Address, plane.Bytes));
        }

        return ranges;
    }

    /// <summary>A render target carried at the dump start: who rendered it last and whether its pixels hold one value.</summary>
    internal readonly record struct TargetContent(uint Address, uint Width, uint Height, uint ColorFormat, long LastScenePresent, long Draws,
        ulong LastFragmentProgram, bool Uniform, ulong Value);

    /// <summary>Whether every <paramref name="bpp"/>-byte pixel of <paramref name="pixels"/> equals the first one
    /// (<paramref name="value"/>: its bytes, little-endian, up to 8).</summary>
    internal static bool UniformPixels(ReadOnlySpan<byte> pixels, int bpp, out ulong value)
    {
        value = 0;
        if (bpp <= 0 || pixels.Length < bpp)
        {
            return true;
        }

        ReadOnlySpan<byte> first = pixels[..bpp];
        for (int i = Math.Min(bpp, 8) - 1; i >= 0; i--)
        {
            value = value << 8 | first[i];
        }

        for (int o = bpp; o + bpp <= pixels.Length; o += bpp)
        {
            if (!pixels.Slice(o, bpp).SequenceEqual(first))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The F8 capture's summary of the colour targets a GPU dump starts with: how many hold a single value, grouped by
    /// size, format and value, with the present of the last scene on them, the draws recorded into them and the last
    /// fragment program. A surface the game renders once (while loading) and samples for the whole dump is only seen
    /// here: "draws 0" = scenes began on it but nothing was drawn by the renderer, draws > 0 with one value = the draws
    /// left it blank (ModNation Racers: Road Trip's track maps, 01/12/2026).
    /// </summary>
    internal static List<string> TargetContentLines(IReadOnlyList<TargetContent> targets, long presentNow)
    {
        var lines = new List<string>();
        int uniform = 0;
        var groups = new Dictionary<(uint W, uint H, uint Format, ulong Value), List<TargetContent>>();
        foreach (TargetContent target in targets)
        {
            if (!target.Uniform)
            {
                continue;
            }

            uniform++;
            (uint, uint, uint, ulong) key = (target.Width, target.Height, target.ColorFormat, target.Value);
            if (!groups.TryGetValue(key, out List<TargetContent>? list))
            {
                list = new List<TargetContent>();
                groups[key] = list;
            }
            list.Add(target);
        }

        lines.Add(FormattableString.Invariant($"[gpudump] target content at present {presentNow}: {targets.Count} colour targets, {uniform} hold a single value, {targets.Count - uniform} vary"));
        const int MaxGroups = 16;
        var ordered = new List<KeyValuePair<(uint W, uint H, uint Format, ulong Value), List<TargetContent>>>(groups);
        ordered.Sort((a, b) => a.Value.Count != b.Value.Count ? b.Value.Count.CompareTo(a.Value.Count) : (b.Key.W * b.Key.H).CompareTo(a.Key.W * a.Key.H));
        for (int i = 0; i < ordered.Count && i < MaxGroups; i++)
        {
            ((uint width, uint height, uint format, ulong value), List<TargetContent> list) = (ordered[i].Key, ordered[i].Value);
            long firstPresent = long.MaxValue, lastPresent = long.MinValue, draws = 0, neverDrawn = 0;
            ulong lastProgram = 0;
            long lastProgramPresent = long.MinValue;
            foreach (TargetContent target in list)
            {
                firstPresent = Math.Min(firstPresent, target.LastScenePresent);
                lastPresent = Math.Max(lastPresent, target.LastScenePresent);
                draws += target.Draws;
                if (target.Draws == 0)
                {
                    neverDrawn++;
                }
                else if (target.LastScenePresent >= lastProgramPresent)
                {
                    lastProgram = target.LastFragmentProgram;
                    lastProgramPresent = target.LastScenePresent;
                }
            }

            string present = firstPresent == lastPresent ? $"present {lastPresent}" : $"presents {firstPresent}-{lastPresent}";
            string program = lastProgram != 0 ? $", last fragment program {lastProgram:X16}" : "";
            lines.Add(FormattableString.Invariant($"[gpudump]   {list.Count} x {width}x{height} fmt 0x{format:X8} all 0x{value:X}: first at 0x{list[0].Address:X8}, last scene at {present}, {draws} draws ({neverDrawn} never drawn into){program}"));
        }

        if (ordered.Count > MaxGroups)
        {
            lines.Add(FormattableString.Invariant($"[gpudump]   ... {ordered.Count - MaxGroups} more groups"));
        }

        return lines;
    }

    /// <summary>Recreates the recorded render targets with their contents (replay, before the first command).</summary>
    public void ImportDumpState(ReadOnlySpan<byte> state)
    {
        byte[] buffer = state.ToArray();
        var r = new DumpCursor();
        r.Reset(buffer, buffer.Length);
        uint version = r.U32();
        if (version is not (1 or DumpStateVersion))
        {
            Log.Warn($"[replay] renderer state v{version} not supported: render targets start from guest memory");
            return;
        }
        int count = (int)r.U32(), imported = 0, resampled = 0;
        for (int i = 0; i < count; i++)
        {
            uint addr = r.U32(), w = r.U32(), h = r.U32(), colorFormat = r.U32(), stride = r.U32();
            var format = (Format)r.I32();
            uint bpp = r.U32();
            uint imageWidth = w, imageHeight = h;
            if (version >= 2)
            {
                imageWidth = r.U32();
                imageHeight = r.U32();
                r.U32(); // the scale (the image size says it)
            }

            int length = (int)(imageWidth * imageHeight * bpp);
            int offset = r.Skip(length);
            RenderTarget rt = GetRenderTarget(new ColorSurfaceInfo(addr, w, h, stride, colorFormat, 0, false, 0));
            rt.LastScene = _sceneSerial = ++_sceneSerialNext; // the recorded order: the newest target wins where targets overlap
            rt.LastUsedFrame = FrameCount;
            // a dump from before U5U6U5 and U1U5U5U5 targets kept the order of their format: the same colours, reordered
            if (rt.Format != format && rt.Format == SurfaceFormat(colorFormat) && bpp == 2 && Formats.HoldsFiveBitReordered(colorFormat, format))
            {
                Span<ushort> recorded = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ushort>(buffer.AsSpan(offset, length));
                ReorderFiveBit(recorded, recorded, Formats.HostFiveBitFields(colorFormat), Formats.FiveBitFieldsOf(colorFormat));
                format = rt.Format;
            }

            if (rt.Format != format || (uint)HostBytesPerPixel(rt.Format) != bpp)
            {
                Log.Warn($"[replay] render target 0x{addr:X8} {w}x{h} was {format} when recorded, {rt.Format} here: left as in guest memory");
                continue;
            }

            ReadOnlySpan<byte> pixels = buffer.AsSpan(offset, length);
            // into the image itself at its size: the recorded pixels when the scales match, else resampled to it
            if (imageWidth != rt.ImgW || imageHeight != rt.ImgH)
            {
                pixels = Resample(pixels, imageWidth, imageHeight, rt.ImgW, rt.ImgH, (int)bpp);
                resampled++;
            }

            BeginFrameIfNeeded();
            EndRendering();
            (Silk.NET.Vulkan.Buffer buf, ulong off) = UploadSpan(pixels, 16);
            Barrier(rt.Image, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit,
                PipelineStageFlags.AllCommandsBit, PipelineStageFlags.TransferBit, AccessFlags.MemoryWriteBit, AccessFlags.TransferWriteBit);
            var region = new BufferImageCopy
            {
                BufferOffset = off,
                ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                ImageExtent = new Extent3D(rt.ImgW, rt.ImgH, 1),
            };
            rt.Version++; // a native copy of a scaled target is refreshed from the image when it is needed
            _vk.CmdCopyBufferToImage(Cmd, buf, rt.Image, ImageLayout.General, 1, in region);
            Barrier(rt.Image, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit,
                PipelineStageFlags.TransferBit, PipelineStageFlags.ColorAttachmentOutputBit | PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.TransferBit,
                AccessFlags.TransferWriteBit, AccessFlags.ColorAttachmentReadBit | AccessFlags.ColorAttachmentWriteBit | AccessFlags.ShaderReadBit | AccessFlags.TransferReadBit);
            rt.Dirty = true;
            imported++;
        }
        Log.Info($"[replay] imported {imported} of {count} render targets" + (resampled > 0 ? $" ({resampled} recorded at another resolution scale, resampled)" : ""));
    }

    /// <summary>Nearest-neighbour resample of a <paramref name="sw"/> x <paramref name="sh"/> image of
    /// <paramref name="bpp"/>-byte pixels to <paramref name="dw"/> x <paramref name="dh"/> (whole pixels: raw bits kept).</summary>
    internal static byte[] Resample(ReadOnlySpan<byte> src, uint sw, uint sh, uint dw, uint dh, int bpp)
    {
        byte[] dst = new byte[dw * dh * (uint)bpp];
        for (uint y = 0; y < dh; y++)
        {
            uint sy = Math.Min(sh - 1, (uint)((y + 0.5) * sh / dh));
            for (uint x = 0; x < dw; x++)
            {
                uint sx = Math.Min(sw - 1, (uint)((x + 0.5) * sw / dw));
                src.Slice((int)((sy * sw + sx) * bpp), bpp).CopyTo(dst.AsSpan((int)((y * dw + x) * bpp), bpp));
            }
        }

        return dst;
    }
}
