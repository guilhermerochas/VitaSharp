using FFmpeg.AutoGen;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Media;

/// <summary>
/// An H.264 encoder for SceAvcenc (the Camera's video recording): YUV 4:2:0 planar pictures in, Annex B access units
/// out (one per picture, no B-frames, parameter sets in band before each IDR). It is FFmpeg's encoder: Cisco's
/// OpenH264 (BSD, in the LGPL FFmpeg build the emulator ships) first, then whatever other H.264 encoder that FFmpeg
/// has. Null when FFmpeg or every encoder is missing: the caller then produces no pictures.
/// </summary>
public sealed unsafe class H264Encoder : IDisposable
{
    private readonly H264EncoderFunctions _functions;
    private AVCodecContext* _ctx;
    private AVFrame* _frame;
    private AVPacket* _pkt;
    private long _pts;

    public int Width { get; }
    public int Height { get; }
    public int FrameRate { get; }
    public string Name { get; }

    private H264Encoder(H264EncoderFunctions functions, AVCodecContext* ctx, int w, int h, int fps, string name)
    {
        _functions = functions;
        _ctx = ctx;
        Width = w;
        Height = h;
        FrameRate = fps;
        Name = name;
        _frame = _functions.AllocFrame();
        _frame->format = (int)AVPixelFormat.AV_PIX_FMT_YUV420P;
        _frame->width = w;
        _frame->height = h;
        _functions.GetFrameBuffer(_frame, 32);
        _pkt = _functions.AllocPacket();
    }

    /// <summary>The encoders SceAvcenc may use, in the order they are tried: Cisco's OpenH264 (in the LGPL FFmpeg build
    /// the emulator ships), then FFmpeg's default H.264 encoder ("", libx264 in GPL builds such as Homebrew's). The
    /// tests hold each of them to SceAvcenc's contract; other encoders FFmpeg may have (asynchronous hardware ones such
    /// as h264_videotoolbox or h264_mf) are never picked by name.</summary>
    internal static IReadOnlyList<string> EncoderCandidates { get; } = ["libopenh264", ""];

    public static H264Encoder? TryCreate(int width, int height, int fps, int bitRate, int gop)
    {
        return TryCreate(width, height, fps, bitRate, gop, EncoderCandidates);
    }

    /// <summary>The encoder from the first of the given FFmpeg encoder names that opens ("" = FFmpeg's default H.264
    /// encoder). Tests name each of <see cref="EncoderCandidates"/> alone, to hold every one to SceAvcenc's contract.</summary>
    internal static H264Encoder? TryCreate(int width, int height, int fps, int bitRate, int gop, IReadOnlyList<string> encoderNames)
    {
        if (width <= 0 || height <= 0 || (width & 1) != 0 || (height & 1) != 0 || FFmpegLoader.EncoderLibraries is not { } libraries)
        {
            return null;
        }

        var functions = new H264EncoderFunctions(libraries);
        fps = Math.Clamp(fps, 1, 120);
        foreach (string name in encoderNames)
        {
            AVCodec* codec = name.Length > 0 ? functions.FindEncoderByName(name) : functions.FindEncoder(AVCodecID.AV_CODEC_ID_H264);
            if (codec == null)
            {
                continue;
            }

            AVCodecContext* ctx = functions.AllocContext(codec);
            ctx->width = width;
            ctx->height = height;
            ctx->pix_fmt = AVPixelFormat.AV_PIX_FMT_YUV420P;
            ctx->time_base = new AVRational { num = 1, den = fps };
            ctx->framerate = new AVRational { num = fps, den = 1 };
            ctx->gop_size = Math.Max(gop, 1);
            ctx->max_b_frames = 0;
            ctx->bit_rate = bitRate > 0 ? bitRate : 2_000_000;
            ctx->thread_count = 1;
            // global header: the parameter sets also come out in extradata, before the first picture (SceAvcenc gives
            // them to the caller when the encoder is set up, for the MP4's avcC)
            ctx->flags |= ffmpeg.AV_CODEC_FLAG_LOW_DELAY | ffmpeg.AV_CODEC_FLAG_GLOBAL_HEADER;
            RequestZeroLatency(functions, ctx);
            if (functions.Open(ctx, codec, null) < 0)
            {
                functions.FreeContext(&ctx);
                continue;
            }
            string n = System.Runtime.InteropServices.Marshal.PtrToStringAnsi((IntPtr)codec->name) ?? "?";
            Log.Info($"H.264 encoder: {n} {width}x{height} {fps} fps {ctx->bit_rate / 1000} kbit/s, GOP {ctx->gop_size}");
            return new H264Encoder(functions, ctx, width, height, fps, n);
        }
        Log.WarnOnce("h264enc-none", "No H.264 encoder in FFmpeg: video recording produces no pictures");
        return null;
    }

    /// <summary>
    /// SceAvcenc answers each sceAvcencEncode with that picture's access unit, so the encoder may hold no picture
    /// back. AV_CODEC_FLAG_LOW_DELAY and max_b_frames = 0 are not enough for every FFmpeg encoder: libx264 (the
    /// default H.264 encoder of GPL builds such as Homebrew's) keeps its preset's rate-control lookahead and MB-tree
    /// (40 pictures at "medium") and gives nothing back until they fill. Its zero-latency tune turns them off (no
    /// lookahead, no B-frames, no frame threads). The option is set through FFmpeg's option system on the encoder's
    /// private options, so an encoder without it (OpenH264, which has no lookahead) just ignores it.
    /// </summary>
    private static void RequestZeroLatency(H264EncoderFunctions functions, AVCodecContext* ctx)
    {
        if (ctx->priv_data == null)
        {
            return;
        }

        // the return value is ignored on purpose: an encoder without a "tune" option, or whose tunes have other
        // names, keeps its defaults
        _ = functions.SetOption(ctx->priv_data, "tune", "zerolatency", 0);
    }

    /// <summary>Encodes one picture (planes read through the given row pitches) and returns the access units the
    /// encoder had ready (usually exactly this picture's), each with whether it is a key picture.</summary>
    public List<(byte[] Data, bool Key)> Encode(ReadOnlySpan<byte> y, int yPitch, ReadOnlySpan<byte> u, ReadOnlySpan<byte> v, int cPitch)
    {
        _functions.MakeFrameWritable(_frame);
        Copy(y, yPitch, _frame->data[0], _frame->linesize[0], Width, Height);
        Copy(u, cPitch, _frame->data[1], _frame->linesize[1], Width / 2, Height / 2);
        Copy(v, cPitch, _frame->data[2], _frame->linesize[2], Width / 2, Height / 2);
        _frame->pts = _pts++;
        var list = new List<(byte[], bool)>();
        if (_functions.SendFrame(_ctx, _frame) >= 0)
        {
            Drain(list);
        }

        return list;
    }

    /// <summary>The access units still held by the encoder (end of the stream).</summary>
    public List<(byte[] Data, bool Key)> Flush()
    {
        var list = new List<(byte[], bool)>();
        if (_functions.SendFrame(_ctx, null) >= 0)
        {
            Drain(list);
        }

        return list;
    }

    private void Drain(List<(byte[], bool)> list)
    {
        while (_functions.ReceivePacket(_ctx, _pkt) >= 0)
        {
            byte[] au = new ReadOnlySpan<byte>(_pkt->data, _pkt->size).ToArray();
            bool key = (_pkt->flags & ffmpeg.AV_PKT_FLAG_KEY) != 0;
            // with the global header the encoder may leave the parameter sets out of the stream: keep them in band
            // before each key picture, as without it
            if (key && ParameterSets() is var (sps, pps) && !SplitNals(au).Exists(n => (au[n.Offset] & 0x1F) == 7))
            {
                au = [0, 0, 0, 1, .. sps, 0, 0, 0, 1, .. pps, .. au];
            }

            list.Add((au, key));
            _functions.UnrefPacket(_pkt);
        }
    }

    private static void Copy(ReadOnlySpan<byte> src, int srcPitch, byte* dst, int dstPitch, int w, int h)
    {
        for (int row = 0; row < h; row++)
        {
            int o = row * srcPitch;
            if (o + w > src.Length)
            {
                break;
            }

            src.Slice(o, w).CopyTo(new Span<byte>(dst + row * dstPitch, w));
        }
    }

    /// <summary>The sequence and picture parameter sets (NAL units without start codes) from the encoder's extradata,
    /// in Annex B (OpenH264) or avcC form; null when the encoder gave none.</summary>
    public (byte[] Sps, byte[] Pps)? ParameterSets()
    {
        if (_ctx == null || _ctx->extradata == null || _ctx->extradata_size <= 0)
        {
            return null;
        }

        return ParseParameterSets(new ReadOnlySpan<byte>(_ctx->extradata, _ctx->extradata_size));
    }

    internal static (byte[] Sps, byte[] Pps)? ParseParameterSets(ReadOnlySpan<byte> extra)
    {
        byte[]? sps = null, pps = null;
        if (extra.Length >= 7 && extra[0] == 1) // avcC: 5-byte header, SPS count, (size, SPS)..., PPS count, (size, PPS)...
        {
            int p = 5;
            for (int pass = 0; pass < 2 && p < extra.Length; pass++)
            {
                int n = pass == 0 ? extra[p++] & 0x1F : extra[p++];
                for (int i = 0; i < n && p + 2 <= extra.Length; i++)
                {
                    int len = extra[p] << 8 | extra[p + 1];
                    p += 2;
                    if (p + len > extra.Length)
                    {
                        return null;
                    }

                    byte[] nal = extra.Slice(p, len).ToArray();
                    p += len;
                    if (pass == 0)
                    {
                        sps ??= nal;
                    }
                    else
                    {
                        pps ??= nal;
                    }
                }
            }
        }
        else
        {
            foreach ((int off, int len) in SplitNals(extra))
            {
                switch (extra[off] & 0x1F)
                {
                    case 7:
                        sps ??= extra.Slice(off, len).ToArray();
                        break;
                    case 8:
                        pps ??= extra.Slice(off, len).ToArray();
                        break;
                }
            }
        }

        return sps != null && pps != null ? (sps, pps) : null;
    }

    /// <summary>The NAL units of an Annex B access unit: offset and length of each payload (after its start code).</summary>
    public static List<(int Offset, int Length)> SplitNals(ReadOnlySpan<byte> au)
    {
        var starts = new List<int>();
        for (int i = 0; i + 2 < au.Length; i++)
        {
            if (au[i] == 0 && au[i + 1] == 0 && au[i + 2] == 1)
            {
                starts.Add(i + 3);
                i += 2;
            }
        }

        var nals = new List<(int, int)>();
        for (int k = 0; k < starts.Count; k++)
        {
            int end = k + 1 < starts.Count ? starts[k + 1] - 3 : au.Length;
            while (end > starts[k] && au[end - 1] == 0)
            {
                end--; // the next start code's leading zero (4-byte form)
            }

            if (end > starts[k])
            {
                nals.Add((starts[k], end - starts[k]));
            }
        }
        return nals;
    }

    public void Dispose()
    {
        if (_ctx == null)
        {
            return;
        }

        AVCodecContext* c = _ctx;
        _functions.FreeContext(&c);
        _ctx = null;
        AVFrame* f = _frame;
        _functions.FreeFrame(&f);
        _frame = null;
        AVPacket* p = _pkt;
        _functions.FreePacket(&p);
        _pkt = null;
    }
}
