using FFmpeg.AutoGen;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Media;

/// <summary>
/// The FFmpeg video decoder backend. Hardware decoding goes through FFmpeg's hwaccel API (the platform decoder does
/// the bitstream work, FFmpeg keeps parsing, reordering and timestamps): D3D11VA on Windows, VAAPI on Linux,
/// VideoToolbox on macOS. Pictures are downloaded to system memory (NV12), since the guest reads them from its own
/// memory anyway. Whenever the hardware path is unavailable or fails, decoding continues in software.
/// Policy: <see cref="Hardware"/>, set from VITASHARP_VIDEO_HW (off | auto | hw | a device type name such as d3d11va,
/// dxva2, vaapi, videotoolbox, vulkan, cuda) or the front-end's --video-decoder option.
/// <para>
/// auto decodes in software: Vita movies (at most 960x544) take ~3 ms a picture on a desktop CPU, while the D3D11VA path
/// took 6 ms on average with calls up to 470 ms (picture download behind the GPU's other work), and LittleBigPlanet's
/// opening movie flickered with it (logo and particles appearing and vanishing between pictures, black pictures: 12
/// flashes in 7 s against none in software, the same stream FFmpeg decodes bit-exact either way outside the
/// emulator). hw (or a device name) still picks the hardware decoder.
/// </para>
/// </summary>
public sealed class FFmpegVideoBackend : IVideoDecoderBackend
{
    public string Name => "ffmpeg";

    /// <summary>Hardware decoding policy (default: VITASHARP_VIDEO_HW, else <see cref="HardwareDecode.Auto"/>).</summary>
    public HardwareDecode Hardware { get; set; } = ParseEnvironment(out _);

    /// <summary>Hardware device type asked for by VITASHARP_VIDEO_HW (hw: the platform's), or none (software).</summary>
    public AVHWDeviceType ForcedDevice { get; set; } = ParseEnvironmentDevice();

    private static HardwareDecode ParseEnvironment(out string? value)
    {
        value = Environment.GetEnvironmentVariable(EnvVars.VideoHw)?.Trim().ToLowerInvariant();
        return IsOff(value) ? HardwareDecode.Off : HardwareDecode.Auto;
    }

    private static bool IsOff(string? v) => v is "off" or "0" or "sw" or "software" or "false";

    private static AVHWDeviceType ParseEnvironmentDevice()
    {
        ParseEnvironment(out string? v);
        return ParseDevice(v, EnvVars.VideoHw);
    }

    private static AVHWDeviceType ParseDevice(string? v, string source)
    {
        if (string.IsNullOrEmpty(v) || v == "auto" || IsOff(v))
        {
            return AVHWDeviceType.AV_HWDEVICE_TYPE_NONE;
        }

        if (v is "on" or "1" or "hw")
        {
            return PlatformDevice;
        }

        if (!FFmpegLoader.Available)
        {
            return AVHWDeviceType.AV_HWDEVICE_TYPE_NONE;
        }

        AVHWDeviceType avhwDeviceType = ffmpeg.av_hwdevice_find_type_by_name(v);
        if (avhwDeviceType == AVHWDeviceType.AV_HWDEVICE_TYPE_NONE)
        {
            Log.Warn($"{source}={v}: unknown FFmpeg hardware device type, using the platform default");
        }

        return avhwDeviceType;
    }

    /// <summary>Applies a front-end setting: "auto" (software), "hw" (the platform's hardware decoder), "sw"/"off", or an
    /// FFmpeg hwaccel device type name.</summary>
    public void Configure(string setting)
    {
        string v = setting.Trim().ToLowerInvariant();
        Hardware = IsOff(v) ? HardwareDecode.Off : HardwareDecode.Auto;
        ForcedDevice = ParseDevice(v, "--video-decoder");
    }

    /// <summary>The platform's preferred hardware device type.</summary>
    public static AVHWDeviceType PlatformDevice =>
        OperatingSystem.IsWindows() ? AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA
        : OperatingSystem.IsMacOS() || OperatingSystem.IsIOS() ? AVHWDeviceType.AV_HWDEVICE_TYPE_VIDEOTOOLBOX
        : OperatingSystem.IsLinux() ? AVHWDeviceType.AV_HWDEVICE_TYPE_VAAPI
        : AVHWDeviceType.AV_HWDEVICE_TYPE_NONE;

    public IVideoDecoder? CreateH264(VideoDecoderOptions options)
    {
        if (!FFmpegLoader.Available)
        {
            return null;
        }
        // auto: software (see the class remarks); a hardware decoder only when one was asked for
        AVHWDeviceType device = Hardware == HardwareDecode.Off ? AVHWDeviceType.AV_HWDEVICE_TYPE_NONE : ForcedDevice;
        return FFmpegVideoDecoder.Create(AVCodecID.AV_CODEC_ID_H264, device);
    }
}

/// <summary>
/// Decodes H.264 access units (Annex B elementary stream) one at a time with FFmpeg, as SceAvcdec does: software, or
/// hardware through hwaccel with an automatic switch to software when the hardware decoder fails (the access units
/// since the last IDR picture are replayed into the software decoder, so the stream continues without a gap).
/// </summary>
public sealed unsafe class FFmpegVideoDecoder : IVideoDecoder
{
    private AVCodecContext* _ctx;
    private readonly AVCodecID _codecId;
    private readonly AVPacket* _pkt;
    private readonly AVFrame* _frame, _swFrame;
    private readonly Queue<DecodedPicture> _ready = new();
    private AVHWDeviceType _device;
    private AVPixelFormat _hwFormat = AVPixelFormat.AV_PIX_FMT_NONE;
    // access units since the last IDR picture, kept while decoding in hardware so a fallback can replay them
    private static readonly bool s_lowDelay = Environment.GetEnvironmentVariable(Util.EnvVars.VideoLowDelay) == "1";

    private readonly List<(byte[] Data, long Pts)> _sinceIdr = new();
    private long _sinceIdrBytes;
    private const long MaxReplayBytes = 16 << 20;
    private bool _replayable = true;
    // pictures output since the last IDR (a replay after a fallback skips that many, so none is shown twice)
    private int _producedSinceIdr, _skip;

    public string Name => _device == AVHWDeviceType.AV_HWDEVICE_TYPE_NONE ? "ffmpeg-sw" : "ffmpeg-" + ffmpeg.av_hwdevice_get_type_name(_device);
    public bool IsHardware => _device != AVHWDeviceType.AV_HWDEVICE_TYPE_NONE;

    /// <summary>Process-wide counters (tests, PERF): pictures decoded in hardware/software, hardware fallbacks.</summary>
    public static long HardwarePictures, SoftwarePictures, Fallbacks;
    /// <summary>Host time spent decoding (send + receive + surface download), in Stopwatch ticks, all decoders.</summary>
    public static long DecodeTicks;

    private FFmpegVideoDecoder(AVCodecID codecId)
    {
        _codecId = codecId;
        _pkt = ffmpeg.av_packet_alloc();
        _frame = ffmpeg.av_frame_alloc();
        _swFrame = ffmpeg.av_frame_alloc();
    }

    /// <summary>H.264 decoder in software (legacy entry point).</summary>
    public static FFmpegVideoDecoder? Create() => Create(AVCodecID.AV_CODEC_ID_H264, AVHWDeviceType.AV_HWDEVICE_TYPE_NONE);

    /// <summary>A decoder using <paramref name="device"/> when possible, software otherwise; null without FFmpeg/codec.</summary>
    public static FFmpegVideoDecoder? Create(AVCodecID codecId, AVHWDeviceType device)
    {
        if (!FFmpegLoader.Available)
        {
            return null;
        }

        var d = new FFmpegVideoDecoder(codecId);
        if (device != AVHWDeviceType.AV_HWDEVICE_TYPE_NONE && d.Open(device))
        {
            return d;
        }

        if (d.Open(AVHWDeviceType.AV_HWDEVICE_TYPE_NONE))
        {
            return d;
        }

        d.Dispose();
        return null;
    }

    private static readonly HashSet<AVHWDeviceType> s_reportedUnavailable = new(), s_reportedOpened = new();

    private bool Open(AVHWDeviceType device)
    {
        AVCodec* codec = ffmpeg.avcodec_find_decoder(_codecId);
        if (codec == null)
        {
            return false;
        }

        AVPixelFormat hwFormat = AVPixelFormat.AV_PIX_FMT_NONE;
        if (device != AVHWDeviceType.AV_HWDEVICE_TYPE_NONE)
        {
            for (int i = 0; ; i++)
            {
                AVCodecHWConfig* cfg = ffmpeg.avcodec_get_hw_config(codec, i);
                if (cfg == null)
                {
                    break;
                }

                if ((cfg->methods & (int)AvCodecHwConfigMethod.AV_CODEC_HW_CONFIG_METHOD_HW_DEVICE_CTX) != 0 && cfg->device_type == device)
                {
                    hwFormat = cfg->pix_fmt;
                    break;
                }
            }
            if (hwFormat == AVPixelFormat.AV_PIX_FMT_NONE)
            {
                ReportUnavailable(device, "the decoder has no such hwaccel");
                return false;
            }
        }
        AVCodecContext* ctx = ffmpeg.avcodec_alloc_context3(codec);
        // pictures come out in display order, as from the Vita's decoder and Vita3K's (no low-delay flag): with
        // AV_CODEC_FLAG_LOW_DELAY FFmpeg hands each picture out as soon as it is decoded, so a stream with B-frames
        // came out in decode order and a game that shows the pictures as they arrive (Ninja Gaiden Sigma 2 Plus's
        // intro, every third picture two frames back) jumped back and forth. VITASHARP_VIDEO_LOW_DELAY=1: the old way
        if (s_lowDelay)
        {
            ctx->flags |= ffmpeg.AV_CODEC_FLAG_LOW_DELAY;
        }

        ctx->thread_count = 1;
        if (device != AVHWDeviceType.AV_HWDEVICE_TYPE_NONE)
        {
            if (MissingDeviceLibrary(device) is { } missing)
            {
                ffmpeg.avcodec_free_context(&ctx);
                ReportUnavailable(device, $"{missing} not found");
                return false;
            }
            AVBufferRef* hw = null;
            int r = ffmpeg.av_hwdevice_ctx_create(&hw, device, null, null, 0);
            if (r < 0)
            {
                ffmpeg.avcodec_free_context(&ctx);
                ReportUnavailable(device, $"device creation failed ({Error(r)})");
                return false;
            }
            // avcodec's default get_format picks the hardware surface format when a device context is set
            ctx->hw_device_ctx = ffmpeg.av_buffer_ref(hw);
            ffmpeg.av_buffer_unref(&hw);
        }
        if (ffmpeg.avcodec_open2(ctx, codec, null) < 0)
        {
            ffmpeg.avcodec_free_context(&ctx);
            if (device != AVHWDeviceType.AV_HWDEVICE_TYPE_NONE)
            {
                ReportUnavailable(device, "avcodec_open2 failed");
            }

            return false;
        }
        _ctx = ctx;
        _device = device;
        _hwFormat = hwFormat;
        lock (s_reportedOpened)
        {
            if (s_reportedOpened.Add(device))
            {
                Log.Info($"Video decoder: H.264 via {Name}");
            }
        }

        return true;
    }

    /// <summary>
    /// The Linux FFmpeg builds (BtbN's, see build/FFmpeg.targets) bind libva, libdrm and the Vulkan loader through
    /// implib-gen stubs instead of dlopen: the first call into a library that is not installed aborts the whole process
    /// ("implib-gen: libva-drm.so.2: failed to load library", then an assertion) instead of failing device creation.
    /// So those device types are only tried when their libraries load.
    /// </summary>
    private static readonly Dictionary<AVHWDeviceType, string[]> s_linuxDeviceLibraries = new()
    {
        [AVHWDeviceType.AV_HWDEVICE_TYPE_VAAPI] = ["libva.so.2", "libva-drm.so.2", "libva-x11.so.2", "libdrm.so.2"],
        [AVHWDeviceType.AV_HWDEVICE_TYPE_DRM] = ["libdrm.so.2"],
        [AVHWDeviceType.AV_HWDEVICE_TYPE_VULKAN] = ["libvulkan.so.1"],
    };

    private static readonly Dictionary<AVHWDeviceType, string?> s_missingLibrary = new();

    /// <summary>A shared library <paramref name="device"/> needs that cannot be loaded, or null.</summary>
    private static string? MissingDeviceLibrary(AVHWDeviceType device)
    {
        if (!OperatingSystem.IsLinux() || !s_linuxDeviceLibraries.TryGetValue(device, out string[]? libs))
        {
            return null;
        }

        lock (s_missingLibrary)
        {
            if (s_missingLibrary.TryGetValue(device, out string? known))
            {
                return known;
            }

            string? missing = null;
            foreach (string lib in libs)
            {
                if (!NativeProbe.CanLoad(lib))
                {
                    missing = lib;
                    break;
                }
            }
            s_missingLibrary[device] = missing;
            return missing;
        }
    }

    private static void ReportUnavailable(AVHWDeviceType device, string why)
    {
        lock (s_reportedUnavailable)
        {
            if (s_reportedUnavailable.Add(device))
            {
                Log.Info($"Video decoder: hardware decoding ({ffmpeg.av_hwdevice_get_type_name(device)}) unavailable: {why}; using software");
            }
        }
    }

    private static string Error(int code)
    {
        byte* buf = stackalloc byte[256];
        ffmpeg.av_strerror(code, buf, 256);
        return new string((sbyte*)buf);
    }

    private void Close()
    {
        AVCodecContext* c = _ctx;
        if (c != null)
        {
            ffmpeg.avcodec_free_context(&c);
        }

        _ctx = null;
    }

    /// <summary>The hardware decoder failed: continue in software from the last IDR picture.</summary>
    private void FallBackToSoftware(string why)
    {
        Interlocked.Increment(ref Fallbacks);
        Log.Warn($"Video decoder: {Name} failed ({why}); switching to software decoding");
        Close();
        if (!Open(AVHWDeviceType.AV_HWDEVICE_TYPE_NONE))
        {
            Log.Error("Video decoder: software H.264 decoder unavailable");
            return;
        }
        // pictures already output (taken or still queued) come out of the replay again: skip them
        (byte[] Data, long Pts)[] replay = _replayable ? _sinceIdr.ToArray() : [];
        _skip = replay.Length > 0 ? _producedSinceIdr : 0;
        _producedSinceIdr = 0;
        _sinceIdr.Clear();
        _sinceIdrBytes = 0;
        foreach ((byte[]? data, long pts) in replay)
        {
            SendPacket(data, pts);
        }
    }

    /// <summary>Tests: behaves as if the hardware decoder had just failed.</summary>
    internal void SimulateHardwareFailure()
    {
        if (IsHardware)
        {
            FallBackToSoftware("simulated failure");
        }
    }

    /// <summary>True when the Annex B access unit contains an IDR slice (NAL type 5).</summary>
    internal static bool ContainsIdr(ReadOnlySpan<byte> au)
    {
        for (int i = 0; i + 3 < au.Length; i++)
        {
            if (au[i] != 0 || au[i + 1] != 0)
            {
                continue;
            }

            int hdr = au[i + 2] == 1 ? i + 3 : au[i + 2] == 0 && au[i + 3] == 1 ? i + 4 : -1;
            if (hdr < 0 || hdr >= au.Length)
            {
                continue;
            }

            if ((au[hdr] & 0x1F) == 5)
            {
                return true;
            }

            i = hdr;
        }
        return false;
    }

    public void Send(ReadOnlySpan<byte> au, long pts)
    {
        if (_ctx == null)
        {
            return;
        }

        if (IsHardware)
        {
            if (ContainsIdr(au))
            {
                _sinceIdr.Clear();
                _sinceIdrBytes = 0;
                _replayable = true;
                _producedSinceIdr = 0;
            }
            if (_sinceIdrBytes + au.Length <= MaxReplayBytes)
            {
                _sinceIdr.Add((au.ToArray(), pts));
                _sinceIdrBytes += au.Length;
            }
            else
            {
                _replayable = false; // too long since the last IDR: a fallback restarts at the next one
            }
        }
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        SendPacket(au, pts);
        Interlocked.Add(ref DecodeTicks, System.Diagnostics.Stopwatch.GetTimestamp() - t0);
    }

    private void SendPacket(ReadOnlySpan<byte> au, long pts)
    {
        byte* buf = (byte*)ffmpeg.av_malloc((ulong)au.Length + ffmpeg.AV_INPUT_BUFFER_PADDING_SIZE);
        au.CopyTo(new Span<byte>(buf, au.Length));
        new Span<byte>(buf + au.Length, ffmpeg.AV_INPUT_BUFFER_PADDING_SIZE).Clear();
        if (ffmpeg.av_packet_from_data(_pkt, buf, au.Length) < 0)
        {
            ffmpeg.av_free(buf);
            return;
        }
        _pkt->pts = pts;
        int r = ffmpeg.avcodec_send_packet(_ctx, _pkt);
        ffmpeg.av_packet_unref(_pkt);
        if (r < 0 && r != ffmpeg.AVERROR(ffmpeg.EAGAIN) && IsHardware)
        {
            FallBackToSoftware($"send_packet: {Error(r)}");
            return;
        }
        if (r >= 0)
        {
            Receive();
        }
    }

    /// <summary>Drains pictures still held for reordering (end of stream).</summary>
    public void Flush()
    {
        if (_ctx == null)
        {
            return;
        }

        ffmpeg.avcodec_send_packet(_ctx, null);
        Receive();
        if (_ctx != null)
        {
            ffmpeg.avcodec_flush_buffers(_ctx);
        }

        _sinceIdr.Clear();
        _sinceIdrBytes = 0;
    }

    public void Reset()
    {
        if (_ctx != null)
        {
            ffmpeg.avcodec_flush_buffers(_ctx);
        }

        // the pictures not taken yet go back to the free list (a looping or jumping movie resets on every pass)
        while (_ready.Count > 0)
        {
            Recycle(_ready.Dequeue());
        }

        _sinceIdr.Clear();
        _sinceIdrBytes = 0;
        _skip = _producedSinceIdr = 0;
    }

    public DecodedPicture? Take() => _ready.Count > 0 ? _ready.Dequeue() : null;

    /// <summary>Pictures the caller is done with; their planes are reused by later frames of the same size. As many as
    /// one receive can make ready at once (a flush or a hardware decoder's burst): capped at 4, the rest of a burst was
    /// dropped and allocated again by the next one.</summary>
    private readonly Stack<DecodedPicture> _free = new();

    private const int FreePictures = 16;

    /// <summary>Bytes of picture planes allocated because no free picture of the size was left (tests, statistics).</summary>
    public long PictureBytesCreated { get; private set; }

    public void Recycle(DecodedPicture decodedPicture)
    {
        if (_free.Count < FreePictures)
        {
            _free.Push(decodedPicture);
        }
    }

    private DecodedPicture RentPicture(int w, int h, int cw, int ch)
    {
        while (_free.Count > 0)
        {
            DecodedPicture decodedPicture = _free.Pop();
            if (decodedPicture.Y.Length == w * h && decodedPicture.U.Length == cw * ch)
            {
                return decodedPicture; // other sizes are dropped
            }
        }
        PictureBytesCreated += w * h + 2L * cw * ch;
        return new DecodedPicture { Y = new byte[w * h], U = new byte[cw * ch], V = new byte[cw * ch] };
    }

    private void Receive()
    {
        while (true)
        {
            int r = ffmpeg.avcodec_receive_frame(_ctx, _frame);
            if (r == ffmpeg.AVERROR(ffmpeg.EAGAIN) || r == ffmpeg.AVERROR_EOF)
            {
                return;
            }

            if (r < 0)
            {
                if (IsHardware)
                {
                    FallBackToSoftware($"receive_frame: {Error(r)}");
                }

                return;
            }
            AVFrame* src = _frame;
            if (_hwFormat != AVPixelFormat.AV_PIX_FMT_NONE && (AVPixelFormat)_frame->format == _hwFormat)
            {
                int t = ffmpeg.av_hwframe_transfer_data(_swFrame, _frame, 0);
                if (t < 0)
                {
                    ffmpeg.av_frame_unref(_frame);
                    FallBackToSoftware($"surface download: {Error(t)}");
                    return;
                }
                src = _swFrame;
                Interlocked.Increment(ref HardwarePictures);
            }
            else
            {
                Interlocked.Increment(ref SoftwarePictures);
                if (IsHardware)
                {
                    // FFmpeg's hwaccel setup refused the stream (profile, size, driver) and avcodec decodes in software
                    Log.Info($"Video decoder: {Name} declined the stream ({_frame->width}x{_frame->height}, profile {_ctx->profile}); FFmpeg decodes it in software");
                    _device = AVHWDeviceType.AV_HWDEVICE_TYPE_NONE;
                    _hwFormat = AVPixelFormat.AV_PIX_FMT_NONE;
                    _sinceIdr.Clear();
                    _sinceIdrBytes = 0;
                }
            }
            if (_skip > 0)
            {
                _skip--;
                if (src == _swFrame)
                {
                    ffmpeg.av_frame_unref(_swFrame);
                }

                ffmpeg.av_frame_unref(_frame);
                continue;
            }
            _producedSinceIdr++;
            int w = _frame->width, h = _frame->height, cw = (w + 1) / 2, ch = (h + 1) / 2;
            DecodedPicture decodedPicture = RentPicture(w, h, cw, ch);
            decodedPicture.Width = w;
            decodedPicture.Height = h;
            decodedPicture.Pts = _frame->pts;
            decodedPicture.FullRange = _frame->color_range == AVColorRange.AVCOL_RANGE_JPEG
                            || (AVPixelFormat)_frame->format == AVPixelFormat.AV_PIX_FMT_YUVJ420P;
            decodedPicture.Bt709 = _frame->colorspace == AVColorSpace.AVCOL_SPC_BT709;
            CopyPlanes(src, decodedPicture, w, h, cw, ch);
            _ready.Enqueue(decodedPicture);
            if (src == _swFrame)
            {
                ffmpeg.av_frame_unref(_swFrame);
            }

            ffmpeg.av_frame_unref(_frame);
        }
    }

    private static void CopyPlanes(AVFrame* f, DecodedPicture decodedPicture, int w, int h, int cw, int ch)
    {
        Copy(f->data[0], f->linesize[0], decodedPicture.Y, w, h);
        var fmt = (AVPixelFormat)f->format;
        if (fmt == AVPixelFormat.AV_PIX_FMT_NV12)
        {
            for (int y = 0; y < ch; y++)
            {
                byte* row = f->data[1] + y * f->linesize[1];
                for (int x = 0; x < cw; x++)
                {
                    decodedPicture.U[y * cw + x] = row[2 * x];
                    decodedPicture.V[y * cw + x] = row[2 * x + 1];
                }
            }
        }
        else if (fmt is AVPixelFormat.AV_PIX_FMT_YUV420P or AVPixelFormat.AV_PIX_FMT_YUVJ420P)
        {
            Copy(f->data[1], f->linesize[1], decodedPicture.U, cw, ch);
            Copy(f->data[2], f->linesize[2], decodedPicture.V, cw, ch);
        }
        else
        {
            Log.WarnOnce($"viddec-pix{fmt}", $"Video decoder: unsupported pixel format {fmt}, showing luma only");
            decodedPicture.U.AsSpan().Fill(128);
            decodedPicture.V.AsSpan().Fill(128);
        }
    }

    private static void Copy(byte* src, int stride, byte[] dst, int w, int h)
    {
        fixed (byte* d = dst)
        {
            for (int y = 0; y < h; y++)
            {
                Buffer.MemoryCopy(src + y * stride, d + y * w, w, w);
            }
        }
    }

    public void Dispose()
    {
        Close();
        AVPacket* p = _pkt;
        ffmpeg.av_packet_free(&p);
        AVFrame* f = _frame;
        ffmpeg.av_frame_free(&f);
        AVFrame* s = _swFrame;
        ffmpeg.av_frame_free(&s);
    }
}
