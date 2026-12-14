using Silk.NET.Vulkan;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;
using Buffer = Silk.NET.Vulkan.Buffer;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// Render-target writeback: on the Vita, rendered pixels land in memory and games read them back with the CPU
/// (average luminance for auto exposure, picking, screenshots). Small targets are copied out after every scene and
/// written into guest memory when the frame's GPU work has completed (one or two frames later).
/// Surfaces that are rendered in a wider host format than their guest layout (U2F10F10F10, U8U8U8) are converted
/// back to the guest layout on the CPU so the game reads exactly what the hardware would have written.
/// </summary>
public sealed unsafe partial class VulkanRenderer
{
    /// <summary>Targets up to this many pixels are written back (luminance / histogram / small effect buffers).</summary>
    private static readonly uint s_writebackMaxPixels = uint.TryParse(Environment.GetEnvironmentVariable(EnvVars.WritebackMax), out uint wb) ? wb : 512 * 512;

    /// <summary>ReverseBytes / LogicalToBgra: U8U8U8U8 RGBA / BGRA surfaces, whose images hold logical components (see
    /// <see cref="Formats.LogicalOrderSwizzle"/>), stored in guest byte order (RGBA: A,B,G,R; BGRA: A,R,G,B).</summary>
    private enum WritebackConvert : byte
    {
        None, Half4ToU2F10F10F10, Rgba8ToRgb8, ReverseBytes, LogicalToBgra, Rgba8ToU4, Rgba8ToFiveBit, ReorderFiveBit
    }

    private sealed class RtWriteback
    {
        public Buffer Buffer;
        public DeviceMemory Memory;
        public nint Ptr;
        public ulong Size;
        /// <summary>False: non-coherent cached memory, invalidated before the CPU reads it.</summary>
        public bool Coherent = true;
        public uint Address, Width, Rows, HostStride, GuestStride, GuestBpp;
        public WritebackConvert Convert;
        /// <summary><see cref="WritebackConvert.Rgba8ToU4"/>: the surface's component order (0 ABGR, 1 ARGB, 2 RGBA, 3 BGRA).</summary>
        public uint Swizzle;
        /// <summary>Debug mode: small rectangles drawn in the scaled target, looked at once the rows are in memory
        /// (VulkanRenderer.FloatBlocks.cs).</summary>
        public readonly List<(uint X, uint Y, uint W, uint H)> FloatCells = new();
        public (uint Address, uint Width, uint Height, uint Stride) FloatTarget;
        /// <summary><see cref="WritebackConvert.Rgba8ToFiveBit"/> and <see cref="WritebackConvert.ReorderFiveBit"/>: the
        /// surface's fields, and the image's for the second.</summary>
        public Formats.FiveBitFields FiveBit, HostFiveBit;
        /// <summary>Program stores (VulkanRenderer.StoreWriteback.cs): the dirty-page stamp of the store.</summary>
        public uint Stamp;
        /// <summary>The address space of the process whose scene rendered the target (the frame retires later, maybe
        /// while another process's command runs).</summary>
        public AddressSpace? Space;
    }

    private readonly Dictionary<ulong, Stack<RtWriteback>> _writebackPool = new();
    private readonly HashSet<(uint, uint, uint)> _tracedWritebacks = new();

    /// <summary>How a host pixel row is turned into the guest layout; null when no conversion is known.</summary>
    private static WritebackConvert? WritebackConversion(uint colorFormat, Format hostFormat, int hostBpp, int guestBpp)
    {
        // U8U8U8U8_ARGB (A8R8G8B8 packed, gxm.h: bytes B,G,R,A) renders into a B8G8R8A8 image, whose bytes are already
        // the memory order: copied out as they are, as UploadSurfaceFromGuest copies them in. A B/R swap here made the
        // round trip of a scene that writes nothing turn 0xFFFF7C00 into 0xFF007CFF (Vita3K swaps because its ARGB
        // surfaces are R8G8B8A8 images holding logical R,G,B,A; ours are not).
        if (hostFormat == Format.R8G8B8A8Unorm && Formats.LogicalOrderSwizzle(colorFormat) is var s && s != 0)
        {
            return s == 2 ? WritebackConvert.ReverseBytes : WritebackConvert.LogicalToBgra;
        }

        if (Formats.HoldsFiveBitReordered(colorFormat, hostFormat))
        {
            return WritebackConvert.ReorderFiveBit;
        }

        if (hostBpp == guestBpp)
        {
            return WritebackConvert.None;
        }

        return (colorFormat & 0xF1800000) switch
        {
            0x41000000 when hostFormat == Format.R16G16B16A16Sfloat => WritebackConvert.Half4ToU2F10F10F10,
            0x10000000 when hostFormat == Format.R8G8B8A8Unorm => WritebackConvert.Rgba8ToRgb8,
            // U4U4U4U4 on a GPU that cannot render its field order (NVIDIA: none; Intel: ABGR): the image is RGBA8
            0x50000000 when hostFormat == Format.R8G8B8A8Unorm => WritebackConvert.Rgba8ToU4,
            // the U5U6U5 and U1U5U5U5 orders on a GPU that renders neither their format nor R5G6B5 / A1R5G5B5
            0x30000000 or 0x40000000 when hostFormat == Format.R8G8B8A8Unorm && Formats.IsReorderedFiveBitSurface(colorFormat) => WritebackConvert.Rgba8ToFiveBit,
            _ => null,
        };
    }

    /// <summary>
    /// Targets above <see cref="s_writebackMaxPixels"/> are not copied out whole, but the small rectangles their draws
    /// rendered are (draws whose viewport within the region clip covers at most this many pixels). GPU reductions end
    /// in such a draw: Gravity Rush renders its average-luminance block (32x16) into a corner of a 768x384
    /// post-processing atlas and reads it with the CPU for auto exposure; without it the game read zeros and its tone
    /// mapping washed every frame out to near white.
    /// </summary>
    private static readonly uint s_writebackRegionMaxPixels = uint.TryParse(Environment.GetEnvironmentVariable(EnvVars.WritebackRegionMax), out uint wr) ? wr : 64 * 64;
    private const int MaxWritebackRegions = 16;

    /// <summary>Small pixel rectangles drawn in the current scene of a target too large to write back whole.</summary>
    private readonly List<(uint X, uint Y, uint W, uint H)> _sceneRegions = new();

    /// <summary>Records the rectangle a draw can write (viewport within the region clip) when it is small.</summary>
    private void NoteWritebackRegion(in Core.Gpu.DrawState st)
    {
        RenderTarget? rt = _renderTarget;
        // (a scene rendered without MSAA downscale has 2x2 surface pixels per scene pixel: not mapped here)
        if (rt == null || _msaaNoDownscale || rt.Width * rt.Height <= s_writebackMaxPixels || s_writebackRegionMaxPixels == 0 || _sceneRegions.Count >= MaxWritebackRegions)
        {
            return;
        }

        (int x0, int y0, int x1, int y1) = DrawnRectangle(in st, rt);
        uint rw = (uint)(x1 - x0), rh = (uint)(y1 - y0);
        if (rw == 0 || rh == 0 || rw * rh > s_writebackRegionMaxPixels)
        {
            return;
        }

        foreach ((uint X, uint Y, uint W, uint H) r in _sceneRegions)
        {
            if (x0 >= r.X && y0 >= r.Y && x1 <= r.X + r.W && y1 <= r.Y + r.H)
            {
                return;
            }
        }

        _sceneRegions.Add(((uint)x0, (uint)y0, rw, rh));
    }

    /// <summary>The pixels of the target a draw can write: its viewport within the region clip.</summary>
    private (int X0, int Y0, int X1, int Y1) DrawnRectangle(in Core.Gpu.DrawState st, RenderTarget rt)
    {
        int w = (int)Math.Min(_sceneW, rt.Width), h = (int)Math.Min(_sceneH, rt.Height);
        int x0 = 0, y0 = 0, x1 = w, y1 = h;
        if (st.RegionClipMode == 2)
        {
            x0 = st.ClipMinX;
            y0 = st.ClipMinY;
            x1 = st.ClipMaxX + 1;
            y1 = st.ClipMaxY + 1;
        }
        if (st.ViewportEnabled)
        {
            float hx = Math.Abs(st.VpScaleX), hy = Math.Abs(st.VpScaleY);
            x0 = Math.Max(x0, (int)MathF.Floor(st.VpOffX - hx));
            x1 = Math.Min(x1, (int)MathF.Ceiling(st.VpOffX + hx));
            y0 = Math.Max(y0, (int)MathF.Floor(st.VpOffY - hy));
            y1 = Math.Min(y1, (int)MathF.Ceiling(st.VpOffY + hy));
        }
        x0 = Math.Clamp(x0, 0, w);
        x1 = Math.Clamp(x1, x0, w);
        y0 = Math.Clamp(y0, 0, h);
        y1 = Math.Clamp(y1, y0, h);
        return (x0, y0, x1, y1);
    }

    private bool ScheduleWriteback(RenderTarget rt)
    {
        if (rt.Address == 0)
        {
            return false;
        }

        bool whole = rt.Width * rt.Height <= s_writebackMaxPixels;
        if (!whole && _sceneRegions.Count == 0)
        {
            return false;
        }

        int guestBpp = Formats.ColorBytesPerPixel(rt.ColorFormat);
        int hostBpp = HostBytesPerPixel(rt.Format);
        WritebackConvert? conv = WritebackConversion(rt.ColorFormat, rt.Format, hostBpp, guestBpp);
        if (conv == null)
        {
            Log.WarnOnce($"writeback-fmt-{rt.ColorFormat:X8}", $"[gpu] render target 0x{rt.Address:X8} ({rt.Format}) is not written back: no conversion to guest format 0x{rt.ColorFormat:X8}");
            return false;
        }
        uint width = Math.Min(rt.Width, rt.Stride);

        rt.Dirty = true;
        rt.WrittenBack = true;
        SyncRenderTargetForRead(rt); // (also marks the target used by this frame: eviction keeps it)
        // a whole lossless copy that UploadSurfaceFromGuest can load back: the target may be evicted and recreated
        // (region writebacks leave the rest of the surface only on the GPU)
        if (whole && conv == WritebackConvert.None && guestBpp == 4 && hostBpp == 4 && width == rt.Width)
        {
            rt.InMemoryVersion = rt.Version;
        }

        if (whole)
        {
            CopyOutRect(rt, 0, 0, width, rt.Height, hostBpp, guestBpp, conv.Value);
            rt.MemVersion = rt.Version;
        }
        else
        {
            foreach ((uint X, uint Y, uint W, uint H) r in _sceneRegions)
            {
                uint w = Math.Min(r.W, width - Math.Min(r.X, width)), h = Math.Min(r.H, rt.Height - Math.Min(r.Y, rt.Height));
                if (w > 0 && h > 0)
                {
                    CopyOutRect(rt, r.X, r.Y, w, h, hostBpp, guestBpp, conv.Value);
                }
            }
        }

        if (s_traceSync && _tracedWritebacks.Add((rt.Address, rt.Width, rt.Height)))
        {
            Log.Info($"[sync] writeback target 0x{rt.Address:X8} {rt.Width}x{rt.Height} stride {rt.Stride} fmt 0x{rt.ColorFormat:X8} ({rt.Format}, {conv}) present {_presentCount}" +
                (whole ? "" : $", regions {string.Join(" ", _sceneRegions.Select(r => $"({r.X},{r.Y} {r.W}x{r.H})"))}"));
        }

        return true;
    }

    /// <summary>
    /// GPU transfers (sceGxmTransferCopy/Downscale) run on the CPU over guest memory. When their source is a rendered
    /// surface whose pixels are only on the GPU (too large for the per-scene writeback), the surface is copied out and
    /// the GPU work so far is waited for first. WRC 4 renders each car's livery into a 1024x1024 surface at load time
    /// and builds the car texture's mip chain from it with TransferCopy + TransferDownscale; reading the never
    /// written-back memory made every car black.
    /// </summary>
    public void BeforeCallback(CallbackCommand cb)
    {
        if (cb.ReadSize == 0 || DroppedAfterDeviceLost())
        {
            return;
        }

        ulong lo = cb.ReadAddress, hi = lo + cb.ReadSize;
        bool any = WriteBackTransferSource(cb);
        if (any)
        {
            Finish();
            return;
        } // submits and retires every frame: the rows are in guest memory when it returns
        // the source's pixels were already copied out at its scene end (MemVersion == Version) but that frame has not
        // retired yet: its rows are not in memory, and the transfer would read older ones. Jak 1 renders its sky tiles
        // into a 512x512 surface at the memory of a 360x204 one and copies them out right after the scene; the copy found
        // the previous frame's (black) pixels whenever the frame was still in flight and the intro cutscene went dark for
        // a frame. Only the frame that publishes those rows (and the older ones, retired first) is waited for, not every
        // frame in flight (VITASHARP_TRANSFER_DEFER=1: not even that, see VulkanRenderer.TransferDefer.cs)
        if (s_transferWritebackWait && PendingWritebackFrame(lo, hi) is { } f)
        {
            bool recording = f == F && f.Recording;
            if (_xferPendingWaits++ < 20 || s_traceSync)
            {
                Log.Info($"[gpu] transfer reads 0x{lo:X8}-0x{hi:X8} with a writeback in flight ({(recording ? "recording frame" : "submitted frame")}): waiting for that frame (present {_presentCount})");
            }

            if (recording)
            {
                SubmitFrame(false, 0);
                _drawsSinceSubmit = 0;
            }
            RetireFrame(f, RetireCause.Finish);
        }
    }

    /// <summary>Writes back the rendered surfaces in the range a transfer reads whose pixels are only on the GPU
    /// (recorded into the current frame); true when there was one.</summary>
    private bool WriteBackTransferSource(CallbackCommand cb)
    {
        ulong lo = cb.ReadAddress, hi = lo + cb.ReadSize;
        bool any = false, swept = false;
        // a snapshot: the writeback buffer allocation may reclaim memory, and eviction removes targets from the map
        _xferTargets.Clear();
        _xferTargets.AddRange(_renderTargets.Values);
        foreach (RenderTarget rt in _xferTargets)
        {
            if (rt.Address == 0 || rt.Version == rt.MemVersion)
            {
                continue;
            }

            ulong end = rt.Address + (ulong)rt.Stride * (uint)Formats.ColorBytesPerPixel(rt.ColorFormat) * rt.Height;
            if (lo >= end || hi <= rt.Address)
            {
                continue;
            }
            // evicted by a reclaim during an earlier writeback of this loop (its image is gone)
            if (!_renderTargets.TryGetValue((rt.Address, rt.Width, rt.Height, rt.ColorFormat), out RenderTarget? live) || live != rt)
            {
                continue;
            }
            // memory written after the surface was last rendered (an earlier transfer into a stale surface's memory,
            // data loaded there) is newer than the surface: the writeback would overwrite it
            if (!swept)
            {
                _sweptFrame = -1;
                swept = true;
            } // fold the stores made since this frame's sweep
            if (OverwrittenSinceRendered(rt, cb.ReadAddress, cb.ReadSize))
            {
                continue;
            }
            // a transfer issued while a scene is open runs after the work submitted before it (its sync object waits for
            // the scene): what was rendered so far is written back. God Wars (Unity) copies its framebuffer into the 3D
            // target before its last full-screen pass with the framebuffer's scene still open; skipped, the copy read
            // stale memory and the target was reloaded from it, so the battlefield was black.
            if (_inScene)
            {
                if (_xferInScene++ < 20 || s_traceSync)
                {
                    Log.Info($"[gpu] transfer reads render target 0x{rt.Address:X8} while the scene of 0x{_renderTarget?.Address ?? 0:X8} is open: rendering paused for the writeback");
                }

                PauseRendering(rt);
            }
            int guestBpp = Formats.ColorBytesPerPixel(rt.ColorFormat), hostBpp = HostBytesPerPixel(rt.Format);
            if (WritebackConversion(rt.ColorFormat, rt.Format, hostBpp, guestBpp) is not { } conv)
            {
                Log.WarnOnce($"writeback-fmt-{rt.ColorFormat:X8}", $"[gpu] render target 0x{rt.Address:X8} ({rt.Format}) is not written back: no conversion to guest format 0x{rt.ColorFormat:X8}");
                continue;
            }
            BeginFrameIfNeeded();
            rt.Dirty = true;
            rt.WrittenBack = true;
            SyncRenderTargetForRead(rt);
            uint width = Math.Min(rt.Width, rt.Stride);
            if (conv == WritebackConvert.None && guestBpp == 4 && hostBpp == 4 && width == rt.Width)
            {
                rt.InMemoryVersion = rt.Version; // evictable, as in ScheduleWriteback
            }

            CopyOutRect(rt, 0, 0, width, rt.Height, hostBpp, guestBpp, conv);
            rt.MemVersion = rt.Version;
            if (_xferWritebacks++ < 20 || s_traceSync)
            {
                Log.Info($"[gpu] transfer reads render target 0x{rt.Address:X8} {rt.Width}x{rt.Height}: written back first (present {_presentCount})");
            }

            any = true;
        }
        _xferTargets.Clear();
        return any;
    }

    private readonly List<RenderTarget> _xferTargets = new();

    /// <summary>VITASHARP_TRANSFER_WRITEBACK_WAIT=0 (A/B): no wait for a writeback in flight (the behaviour before 240a8de).</summary>
    private static readonly bool s_transferWritebackWait = Environment.GetEnvironmentVariable(EnvVars.TransferWritebackWait) != "0";

    /// <summary>The newest frame not retired yet with a writeback that lands in [lo, hi), or null.</summary>
    private Frame? PendingWritebackFrame(ulong lo, ulong hi)
    {
        Frame? newest = null;
        long newestOrder = long.MinValue;
        foreach (Frame f in _frames)
        {
            if (f == null || !(f.Recording || (f.Submitted && !f.Retired)))
            {
                continue;
            }

            long order = f.Recording ? long.MaxValue : f.SubmitSeq; // the recording frame is submitted after every other
            if (order <= newestOrder)
            {
                continue;
            }

            foreach (RtWriteback rtWriteback in f.Writebacks)
            {
                if (rtWriteback.Address < hi && rtWriteback.Address + (ulong)rtWriteback.GuestStride * rtWriteback.Rows > lo)
                {
                    newest = f;
                    newestOrder = order;
                    break;
                }
            }
        }
        return newest;
    }

    private int _xferWritebacks, _xferInScene, _xferPendingWaits;

    /// <summary>Copies one pixel rectangle of the target into a host buffer (into guest memory once the frame completed).</summary>
    private void CopyOutRect(RenderTarget rt, uint x, uint y, uint w, uint h, int hostBpp, int guestBpp, WritebackConvert conv)
    {
        ulong size = (ulong)w * (uint)hostBpp * h;
        if (!_writebackPool.TryGetValue(size, out Stack<RtWriteback>? pool))
        {
            _writebackPool[size] = pool = new();
        }

        _writebackPoolUsed[size] = FrameCount;
        RtWriteback? rtWriteback = pool.Count > 0 ? pool.Pop() : null;
        if (rtWriteback == null)
        {
            rtWriteback = new RtWriteback { Size = size };
            (rtWriteback.Buffer, rtWriteback.Memory, rtWriteback.Ptr) = _core.CreateReadbackBuffer(size, BufferUsageFlags.TransferDstBit, MemCat.Readback, out rtWriteback.Coherent);
        }
        rtWriteback.GuestStride = rt.Stride * (uint)guestBpp;
        rtWriteback.Address = rt.Address + y * rtWriteback.GuestStride + x * (uint)guestBpp;
        rtWriteback.Width = w;
        rtWriteback.Rows = h;
        rtWriteback.HostStride = w * (uint)hostBpp;
        rtWriteback.GuestBpp = (uint)guestBpp;
        rtWriteback.Convert = conv;
        rtWriteback.Swizzle = (rt.ColorFormat >> 20) & 3;
        if (conv is WritebackConvert.Rgba8ToFiveBit or WritebackConvert.ReorderFiveBit)
        {
            rtWriteback.FiveBit = Formats.FiveBitFieldsOf(rt.ColorFormat);
            rtWriteback.HostFiveBit = Formats.HostFiveBitFields(rt.ColorFormat);
        }

        rtWriteback.Space = AddressSpace.Current;
        var region = new BufferImageCopy
        {
            BufferOffset = 0,
            BufferRowLength = w,
            BufferImageHeight = h,
            ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            ImageOffset = new Offset3D((int)x, (int)y, 0),
            ImageExtent = new Extent3D(w, h, 1),
        };
        DevStampOp();
        CostCopy(region.ImageExtent, rt.Format);
        _vk.CmdCopyImageToBuffer(Cmd, NativeRectOf(rt, x, y, w, h), ImageLayout.General, rtWriteback.Buffer, 1, in region); // guest pixels (VulkanRenderer.ResScale.cs)
        if (_sceneFloatCells.Count > 0)
        {
            AttachFloatCells(rtWriteback, rt, x, y, w, h);
        }

        F.Writebacks.Add(rtWriteback);
    }

    /// <summary>Logical R,G,B,A pixels (a logical-order surface image) to guest bytes: A,B,G,R (RGBA swizzle,
    /// <paramref name="reverse"/>) or A,R,G,B (BGRA).</summary>
    internal static void LogicalToMemoryOrder(ReadOnlySpan<byte> src, Span<byte> dst, bool reverse)
    {
        for (int i = 0; i + 3 < dst.Length; i += 4)
        {
            byte r = src[i], g = src[i + 1], b = src[i + 2], a = src[i + 3];
            dst[i] = a;
            if (reverse)
            {
                dst[i + 1] = b;
                dst[i + 2] = g;
                dst[i + 3] = r;
            }
            else
            {
                dst[i + 1] = r;
                dst[i + 2] = g;
                dst[i + 3] = b;
            }
        }
    }

    /// <summary>R,G,B,A bytes to the 16-bit pixels of a U4U4U4U4 surface (<see cref="Formats.FourBitShifts"/>).</summary>
    internal static void Rgba8ToU4(ReadOnlySpan<byte> src, Span<ushort> dst, uint swizzle)
    {
        (int red, int green, int blue, int alpha) = Formats.FourBitShifts(swizzle);
        for (int i = 0; i < dst.Length; i++)
        {
            int r = (src[i * 4] * 15 + 127) / 255, g = (src[i * 4 + 1] * 15 + 127) / 255;
            int b = (src[i * 4 + 2] * 15 + 127) / 255, a = (src[i * 4 + 3] * 15 + 127) / 255;
            dst[i] = (ushort)(r << red | g << green | b << blue | a << alpha);
        }
    }

    /// <summary>The inverse of <see cref="Rgba8ToU4"/>: the pixels a U4U4U4U4 surface starts with, as R,G,B,A bytes.</summary>
    internal static void U4ToRgba8(ReadOnlySpan<ushort> src, Span<byte> dst, uint swizzle)
    {
        (int red, int green, int blue, int alpha) = Formats.FourBitShifts(swizzle);
        for (int i = 0; i < src.Length; i++)
        {
            int pixel = src[i];
            dst[i * 4] = (byte)(((pixel >> red) & 15) * 17);
            dst[i * 4 + 1] = (byte)(((pixel >> green) & 15) * 17);
            dst[i * 4 + 2] = (byte)(((pixel >> blue) & 15) * 17);
            dst[i * 4 + 3] = (byte)(((pixel >> alpha) & 15) * 17);
        }
    }

    /// <summary>16-bit pixels with the fields of <paramref name="from"/> to the same values in those of
    /// <paramref name="to"/> (of the same widths).</summary>
    internal static void ReorderFiveBit(ReadOnlySpan<ushort> src, Span<ushort> dst, in Formats.FiveBitFields from, in Formats.FiveBitFields to)
    {
        int greenMax = (1 << from.GreenBits) - 1, alphaMax = (1 << from.AlphaBits) - 1;
        for (int i = 0; i < dst.Length; i++)
        {
            int pixel = src[i];
            dst[i] = (ushort)(((pixel >> from.Red) & 31) << to.Red | ((pixel >> from.Green) & greenMax) << to.Green
                | ((pixel >> from.Blue) & 31) << to.Blue | ((pixel >> from.Alpha) & alphaMax) << to.Alpha);
        }
    }

    /// <summary>R,G,B,A bytes to the 16-bit pixels of a U5U6U5 or U1U5U5U5 surface (<see cref="Formats.FiveBitFieldsOf"/>).</summary>
    internal static void Rgba8ToFiveBit(ReadOnlySpan<byte> src, Span<ushort> dst, in Formats.FiveBitFields fields)
    {
        int greenMax = (1 << fields.GreenBits) - 1, alphaMax = (1 << fields.AlphaBits) - 1;
        for (int i = 0; i < dst.Length; i++)
        {
            int red = (src[i * 4] * 31 + 127) / 255, green = (src[i * 4 + 1] * greenMax + 127) / 255;
            int blue = (src[i * 4 + 2] * 31 + 127) / 255, alpha = (src[i * 4 + 3] * alphaMax + 127) / 255;
            dst[i] = (ushort)(red << fields.Red | green << fields.Green | blue << fields.Blue | alpha << fields.Alpha);
        }
    }

    /// <summary>The inverse of <see cref="Rgba8ToFiveBit"/>: the pixels the surface starts with, as R,G,B,A bytes (alpha 255
    /// without an alpha field).</summary>
    internal static void FiveBitToRgba8(ReadOnlySpan<ushort> src, Span<byte> dst, in Formats.FiveBitFields fields)
    {
        int greenMax = (1 << fields.GreenBits) - 1;
        for (int i = 0; i < src.Length; i++)
        {
            int pixel = src[i];
            dst[i * 4] = (byte)((((pixel >> fields.Red) & 31) * 255 + 15) / 31);
            dst[i * 4 + 1] = (byte)((((pixel >> fields.Green) & greenMax) * 255 + greenMax / 2) / greenMax);
            dst[i * 4 + 2] = (byte)((((pixel >> fields.Blue) & 31) * 255 + 15) / 31);
            dst[i * 4 + 3] = fields.AlphaBits == 0 || ((pixel >> fields.Alpha) & 1) != 0 ? (byte)255 : (byte)0;
        }
    }

    /// <summary>The inverse of <see cref="LogicalToMemoryOrder"/>: guest bytes of an RGBA/BGRA surface to logical R,G,B,A.</summary>
    internal static void MemoryToLogicalOrder(ReadOnlySpan<byte> src, Span<byte> dst, bool reverse)
    {
        for (int i = 0; i + 3 < dst.Length; i += 4)
        {
            byte a = src[i];
            if (reverse)
            {
                dst[i] = src[i + 3];
                dst[i + 1] = src[i + 2];
                dst[i + 2] = src[i + 1];
            }
            else
            {
                dst[i] = src[i + 1];
                dst[i + 1] = src[i + 2];
                dst[i + 2] = src[i + 3];
            }
            dst[i + 3] = a;
        }
    }

    /// <summary>Guest memory the renderer's own writebacks wrote, with the dirty-page epoch they landed in (the latest
    /// <see cref="RecentWritebackCapacity"/>): <see cref="WritebackLandedSince"/>.</summary>
    private readonly RecentWritebackRing _recentWritebacks = new(RecentWritebackCapacity);
    private const int RecentWritebackCapacity = 64;

    /// <summary>
    /// The latest writebacks that landed, oldest overwritten first, in an array sized once: adding and checking allocate
    /// nothing. It was a <c>Queue</c> that grew as writebacks landed (to 32 and then 64 entries: 536 and 1048 bytes) on
    /// the frame retirement, which runs inside whatever command the GPU worker executes when the GPU finished, a draw
    /// when the GPU ran late (the draw allocation test failed in ~1 of 30 runs under load, 01/12/2026); checking it
    /// through <c>IEnumerable</c> boxed the queue's enumerator on every texture check that asked.
    /// </summary>
    internal sealed class RecentWritebackRing(int capacity)
    {
        private readonly (uint Start, uint End, uint Epoch)[] _entries = new (uint Start, uint End, uint Epoch)[capacity];
        private int _next;
        private int _count;

        public int Count => _count;

        /// <summary>A writeback landed: replaces the oldest entry once the ring is full.</summary>
        public void Add(uint start, uint end, uint epoch)
        {
            _entries[_next] = (start, end, epoch);
            _next = _next + 1 == _entries.Length ? 0 : _next + 1;
            if (_count < _entries.Length)
            {
                _count++;
            }
        }

        /// <summary>The entries held, in no particular order (<see cref="WritebackLandedSince"/> asks for any match).</summary>
        public ReadOnlySpan<(uint Start, uint End, uint Epoch)> Entries => _entries.AsSpan(0, _count);
    }

    /// <summary>
    /// Whether a writeback of the renderer landed in [<paramref name="start"/>, <paramref name="end"/>) at or after the
    /// dirty-page epoch <paramref name="sinceStamp"/> (a target's <c>MemStamp</c>, taken 2 epochs ahead when it was
    /// rendered). Writebacks mark the pages they write like a CPU store, and they land when their frame retires, at a
    /// time that depends on the GPU: a target's memory "written since it was rendered" then meant the CPU wrote it in
    /// some runs and an older rendering's late writeback in others.
    /// </summary>
    public static bool WritebackLandedSince(ReadOnlySpan<(uint Start, uint End, uint Epoch)> writebacks, ulong start, ulong end, uint sinceStamp)
    {
        foreach ((uint wbStart, uint wbEnd, uint epoch) in writebacks)
        {
            if (wbStart < end && wbEnd > start && epoch + 2 >= sinceStamp)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Runs after the frame's fence signalled: copies each target's rows into guest memory.</summary>
    private void CompleteWritebacks(Frame f)
    {
        if (f.Writebacks.Count == 0)
        {
            return;
        }

        foreach (RtWriteback landed in f.Writebacks)
        {
            _recentWritebacks.Add(landed.Address, landed.Address + landed.GuestStride * landed.Rows, DirtyPages.Epoch);
        }

        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        foreach (RtWriteback rtWriteback in f.Writebacks)
        {
            using AddressSpace.Activation space = AddressSpace.Use(rtWriteback.Space);
            if (!rtWriteback.Coherent)
            {
                _core.InvalidateMapped(rtWriteback.Memory);
            }

            var src = new ReadOnlySpan<byte>((void*)rtWriteback.Ptr, (int)rtWriteback.Size);
            for (uint y = 0; y < rtWriteback.Rows; y++)
            {
                ReadOnlySpan<byte> row = src.Slice((int)(y * rtWriteback.HostStride));
                switch (rtWriteback.Convert)
                {
                    case WritebackConvert.None:
                    {
                        Span<byte> dst = GuestMemory.Span(rtWriteback.Address + y * rtWriteback.GuestStride, (int)(rtWriteback.Width * rtWriteback.GuestBpp));
                        FastCopy.Copy(row[..dst.Length], dst);
                        break;
                    }
                    case WritebackConvert.ReverseBytes:
                    case WritebackConvert.LogicalToBgra:
                    {
                        Span<byte> dst = GuestMemory.Span(rtWriteback.Address + y * rtWriteback.GuestStride, (int)rtWriteback.Width * 4);
                        LogicalToMemoryOrder(row[..dst.Length], dst, rtWriteback.Convert == WritebackConvert.ReverseBytes);
                        break;
                    }
                    case WritebackConvert.Half4ToU2F10F10F10:
                    {
                        Span<byte> dst = GuestMemory.Span(rtWriteback.Address + y * rtWriteback.GuestStride, (int)rtWriteback.Width * 4);
                        ReadOnlySpan<ushort> h = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ushort>(row[..(int)(rtWriteback.Width * 8)]);
                        Span<uint> d = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(dst);
                        ushort[] lut = s_f10Lut;
                        for (int i = 0; i < d.Length; i++)
                        {
                            uint r = lut[h[i * 4]] & 0x3FFu, g = lut[h[i * 4 + 1]] & 0x3FFu, b = lut[h[i * 4 + 2]] & 0x3FFu, a2 = (uint)lut[h[i * 4 + 3]] >> 10;
                            d[i] = r | (g << 10) | (b << 20) | (a2 << 30);
                        }
                        break;
                    }
                    case WritebackConvert.Rgba8ToU4:
                    {
                        Span<byte> dst = GuestMemory.Span(rtWriteback.Address + y * rtWriteback.GuestStride, (int)rtWriteback.Width * 2);
                        Rgba8ToU4(row, System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ushort>(dst), rtWriteback.Swizzle);
                        break;
                    }
                    case WritebackConvert.ReorderFiveBit:
                    {
                        Span<byte> dst = GuestMemory.Span(rtWriteback.Address + y * rtWriteback.GuestStride, (int)rtWriteback.Width * 2);
                        ReorderFiveBit(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ushort>(row[..dst.Length]),
                            System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ushort>(dst), in rtWriteback.HostFiveBit, in rtWriteback.FiveBit);
                        break;
                    }
                    case WritebackConvert.Rgba8ToFiveBit:
                    {
                        Span<byte> dst = GuestMemory.Span(rtWriteback.Address + y * rtWriteback.GuestStride, (int)rtWriteback.Width * 2);
                        Rgba8ToFiveBit(row, System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ushort>(dst), in rtWriteback.FiveBit);
                        break;
                    }
                    case WritebackConvert.Rgba8ToRgb8:
                    {
                        Span<byte> dst = GuestMemory.Span(rtWriteback.Address + y * rtWriteback.GuestStride, (int)rtWriteback.Width * 3);
                        for (int i = 0, o = 0; o + 2 < dst.Length; i += 4, o += 3)
                        {
                            dst[o] = row[i];
                            dst[o + 1] = row[i + 1];
                            dst[o + 2] = row[i + 2];
                        }
                        break;
                    }
                }
            }
            if (rtWriteback.FloatCells.Count > 0)
            {
                CheckFloatCells(rtWriteback);
            }

            NoteWritebackFolded(rtWriteback);
            _writebackPool[rtWriteback.Size].Push(rtWriteback);
            _wbCount++;
            _wbBytes += rtWriteback.Rows * rtWriteback.Width * rtWriteback.GuestBpp;
        }
        // the rows just written mark their pages: sweep again before the next texture check, so a texture over that
        // memory is re-read in this frame already (as when every texture was hashed every frame)
        _sweptFrame = -1;
        f.Writebacks.Clear();
        _wbTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
    }

    /// <summary>
    /// Half bits to the guest U2F10F10F10 channels, one lookup per channel (luminance targets are converted every
    /// frame): bits 0-9 hold the unsigned 10-bit float, bits 10-11 the half read as a 2-bit alpha.
    /// </summary>
    private static readonly ushort[] s_f10Lut = BuildF10Lut();

    private static ushort[] BuildF10Lut()
    {
        ushort[] t = new ushort[65536];
        for (int i = 0; i < t.Length; i++)
        {
            float a = (float)BitConverter.UInt16BitsToHalf((ushort)i);
            uint a2 = (uint)Math.Clamp((int)MathF.Round(a * 3f), 0, 3); // NaN rounds to int.MinValue: 0
            t[i] = (ushort)(HalfToF10((ushort)i) | a2 << 10);
        }
        return t;
    }

    /// <summary>Half (1.5.10) to the surface's unsigned 10-bit float (5.5): negatives clamp to zero, round to nearest.</summary>
    private static uint HalfToF10(ushort half)
    {
        if ((half & 0x8000) != 0)
        {
            return 0;
        }

        uint exp = (uint)(half >> 10) & 0x1F, man = (uint)half & 0x3FF;
        if (exp == 0x1F)
        {
            return 0x3FF; // inf/nan -> max
        }

        uint m5 = man >> 5;
        if ((man & 0x10) != 0 && (m5 != 0x1F || exp != 0x1E))
        {
            m5++;
            if (m5 == 0x20)
            {
                m5 = 0;
                exp++;
            }
        }
        if (exp >= 0x1F)
        {
            return 0x3FF;
        }

        return (exp << 5) | m5;
    }

    /// <summary>GPU frame each writeback buffer size was last used in (region writebacks come in many sizes).</summary>
    private readonly Dictionary<ulong, long> _writebackPoolUsed = new();
    private readonly List<ulong> _writebackIdle = new();

    /// <summary>
    /// Destroys pooled (idle: their frames completed) writeback buffers of sizes unused for <paramref name="minAge"/>
    /// GPU frames. Region writebacks of oversized targets use a buffer per rectangle size, so without this every size
    /// ever seen kept its buffers. Returns the bytes freed.
    /// </summary>
    private ulong TrimWritebackPool(long minAge)
    {
        ulong freed = 0;
        _writebackIdle.Clear();
        foreach ((ulong size, Stack<RtWriteback>? pool) in _writebackPool)
        {
            if (FrameCount - _writebackPoolUsed.GetValueOrDefault(size) >= minAge)
            {
                _writebackIdle.Add(size);
            }
        }

        foreach (ulong size in _writebackIdle)
        {
            Stack<RtWriteback> pool = _writebackPool[size];
            while (pool.Count > 0)
            {
                RtWriteback rtWriteback = pool.Pop();
                _core.DestroyBuffer(rtWriteback.Buffer, rtWriteback.Memory);
                freed += rtWriteback.Size;
            }
        }
        return freed;
    }

    private void DestroyWritebacks()
    {
        foreach (Stack<RtWriteback> pool in _writebackPool.Values)
        {
            foreach (RtWriteback rtWriteback in pool)
            {
                _core.DestroyBuffer(rtWriteback.Buffer, rtWriteback.Memory);
            }
        }

        _writebackPool.Clear();
    }
}
