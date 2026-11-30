using FFmpeg.AutoGen;
using System.IO.Hashing;
using System.Runtime.InteropServices;
using VitaSharp.Core.Hle.Audio.Atrac9;

namespace VitaSharp.Core.Media;

/// <summary>How far our ATRAC9 decoder's PCM is from FFmpeg's on one superframe, in 16-bit steps (LSB).</summary>
/// <param name="Index">the superframe's number in its stream</param>
/// <param name="Samples">samples compared (all channels)</param>
/// <param name="MaxError">largest |ours - reference|</param>
/// <param name="RmsError">root mean square of ours - reference</param>
/// <param name="Status">"ok"; "noise" or "history" when both decoded it but the samples cannot match (see
/// <see cref="Atrac9Reference.Noise"/>, <see cref="Atrac9Reference.History"/>; the errors are still measured); or why
/// a decoder refused it ("ours: ...", "ffmpeg: ...")</param>
public readonly record struct Atrac9BlockDiff(int Index, int Samples, double MaxError, double RmsError, string Status);

/// <summary>
/// ATRAC9 decoded two independent ways and compared sample by sample: our decoder (<see cref="Atrac9Decoder"/>, a port
/// of LibAtrac9) and FFmpeg's <c>atrac9</c> decoder (libavcodec/atrac9dec.c, written separately from the format's
/// reverse engineering). Comparing ours with LibAtrac9 would prove nothing (it is the same code); FFmpeg's is a second
/// implementation of the same bitstream.
/// <para><b>Tolerance.</b> Sony publishes no ATRAC9 specification nor conformance streams. The bitstream fixes the
/// quantised spectrum exactly, but the PCM comes out of a floating-point inverse MDCT and window (LibAtrac9 in double,
/// FFmpeg in float through av_tx), so two correct decoders are deterministic each but not bit-exact with each other,
/// as for every MDCT codec. The bound used is the one ISO/IEC 11172-4 (MPEG-1 audio conformance) sets for a
/// "full accuracy" decoder against the reference: RMS of the difference at most 2^-15/sqrt(12) of full scale and no
/// sample off by more than 2^-14. In 16-bit steps (full scale ±1 = ±32768, 1 LSB = 2^-15): RMS ≤ 0.289 LSB plus the
/// rounding to 16 bits our decoder does and the float reference does not (uniform, RMS 0.289 LSB, at most 0.5 LSB),
/// so <see cref="MaxRmsError"/> = 0.289 + 0.289 and <see cref="MaxAbsError"/> = 2 + 0.5. A wrong band, scale factor,
/// stereo or band-extension decision is hundreds to thousands of LSB, far above both.</para>
/// <para><b>Noise.</b> Band-extension modes 0 and 1 fill the high bins with pseudo-random noise. Ours uses the
/// codec's own generator (LibAtrac9's xorshift seeded from the scale factors, reverse engineered from Sony's decoder);
/// FFmpeg substitutes its own Gaussian generator (av_bmg_get on an LFG seeded 0xFBADF00D). Both are scaled by the same
/// band-extension scale factors, but the samples cannot match, so such superframes are marked <see cref="Noise"/>,
/// and the next superframe <see cref="History"/> (its first half overlaps the noisy one through the MDCT), as is the
/// superframe after one a decoder refused (the two decoders keep different overlap states).</para>
/// </summary>
public sealed unsafe class Atrac9Reference : IDisposable
{
    /// <summary>Largest |ours - FFmpeg| allowed on any sample, in 16-bit steps (see the class remarks).</summary>
    public const double MaxAbsError = 2.5;

    /// <summary>Largest RMS of ours - FFmpeg allowed on a superframe, in 16-bit steps (see the class remarks).</summary>
    public const double MaxRmsError = 0.578;

    /// <summary>Status of a superframe whose band extension filled bins with noise (different generators).</summary>
    public const string Noise = "noise";

    /// <summary>Status of a superframe right after a noisy or refused one (the MDCT overlap differs).</summary>
    public const string History = "history";

    /// <summary>FFmpeg's sample (±1 full scale) to ours (16-bit steps). Negative: FFmpeg's output is ours negated, on
    /// every superframe (measured: least-squares gain -1.0000 on random superframes, 30/11/2026). The bitstream fixes
    /// the spectrum, not the sign convention of the inverse MDCT: LibAtrac9's (reverse engineered from Sony's decoder,
    /// also what Vita3K plays) and av_tx's differ by a sign, a polarity inversion that is inaudible on its own. Which
    /// one is Sony's is not settled (no Sony reference PCM here); the comparison is up to that sign.</summary>
    public const double ReferenceScale = -32768.0;

    private bool _previousDiverged;

    private readonly Atrac9Decoder _ours = new();
    private readonly short[][] _oursPcm;
    private readonly byte[] _staging;
    private AVCodecContext* _ctx;
    private readonly AVPacket* _packet;
    private readonly AVFrame* _frame;

    private Atrac9Reference(byte[] config, AVCodecContext* ctx)
    {
        _ours.Initialize(config);
        _oursPcm = new short[_ours.Config.ChannelCount][];
        for (int c = 0; c < _oursPcm.Length; c++)
        {
            _oursPcm[c] = new short[_ours.Config.SuperframeSamples];
        }

        _staging = new byte[_ours.Config.SuperframeBytes];
        _ctx = ctx;
        _packet = ffmpeg.av_packet_alloc();
        _frame = ffmpeg.av_frame_alloc();
    }

    /// <summary>The stream's configuration (rate, channels, superframe size) as our decoder reads it.</summary>
    public Atrac9Config Config => _ours.Config;

    /// <summary>Whether FFmpeg is loaded and has its ATRAC9 decoder (the BtbN LGPL builds the build downloads do).</summary>
    public static bool Available => FFmpegLoader.Available && ffmpeg.avcodec_find_decoder(AVCodecID.AV_CODEC_ID_ATRAC9) != null;

    /// <summary>Opens both decoders on the 4-byte ATRAC9 configuration (the <c>.at9</c> fmt chunk's, sceAudiodec's
    /// info); null when FFmpeg or its ATRAC9 decoder is missing or refuses the configuration.</summary>
    public static Atrac9Reference? Create(byte[] config)
    {
        if (config.Length != 4 || !Available)
        {
            return null;
        }

        AVCodec* codec = ffmpeg.avcodec_find_decoder(AVCodecID.AV_CODEC_ID_ATRAC9);
        AVCodecContext* ctx = ffmpeg.avcodec_alloc_context3(codec);
        // atrac9dec.c reads 12 bytes of extradata: a version (at most 2), the configuration, 4 reserved bytes (the
        // last 12 bytes of an .at9 WAVEFORMATEXTENSIBLE, as FFmpeg's WAV demuxer passes them)
        const int ExtradataSize = 12;
        ctx->extradata = (byte*)ffmpeg.av_mallocz(ExtradataSize + ffmpeg.AV_INPUT_BUFFER_PADDING_SIZE);
        ctx->extradata[0] = 2;
        Marshal.Copy(config, 0, (nint)(ctx->extradata + 4), 4);
        ctx->extradata_size = ExtradataSize;
        Atrac9Config parsed;
        try
        {
            parsed = new Atrac9Config(config);
        }
        catch (Exception e) when (e is InvalidDataException or ArgumentException or IndexOutOfRangeException)
        {
            ffmpeg.avcodec_free_context(&ctx);
            return null;
        }

        ctx->sample_rate = parsed.SampleRate;
        ffmpeg.av_channel_layout_default(&ctx->ch_layout, parsed.ChannelCount);
        ctx->block_align = parsed.SuperframeBytes;
        ctx->log_level_offset = 32; // a refused superframe is a result here, not an error for the log
        if (ffmpeg.avcodec_open2(ctx, codec, null) < 0)
        {
            ffmpeg.avcodec_free_context(&ctx);
            return null;
        }

        return new Atrac9Reference(config, ctx);
    }

    /// <summary>Decodes one superframe both ways and compares; <paramref name="oursPcm"/> (optional) gets our
    /// interleaved PCM, <paramref name="referencePcm"/> (optional) FFmpeg's, interleaved, in 16-bit steps and unclamped.</summary>
    public Atrac9BlockDiff Compare(int index, ReadOnlySpan<byte> superframe, Span<short> oursPcm = default, Span<double> referencePcm = default)
    {
        int channels = Config.ChannelCount;
        int samples = Config.SuperframeSamples;
        if (superframe.Length < _staging.Length)
        {
            return new Atrac9BlockDiff(index, 0, 0, 0, "short superframe");
        }

        superframe[.._staging.Length].CopyTo(_staging);
        try
        {
            _ours.Decode(_staging, _oursPcm);
        }
        catch (Exception e) when (e is IndexOutOfRangeException or InvalidDataException or ArgumentException or InvalidOperationException)
        {
            // keep FFmpeg's overlap state in step with ours: it decodes the superframe too (and may refuse it)
            DecodeReference(out _);
            ffmpeg.av_frame_unref(_frame);
            _previousDiverged = true;
            return new Atrac9BlockDiff(index, 0, 0, 0, "ours: " + e.GetType().Name);
        }

        if (!oursPcm.IsEmpty)
        {
            for (int i = 0; i < samples && (i + 1) * channels <= oursPcm.Length; i++)
            {
                for (int c = 0; c < channels; c++)
                {
                    oursPcm[i * channels + c] = _oursPcm[c][i];
                }
            }
        }

        string? error = DecodeReference(out int got);
        if (error != null)
        {
            _previousDiverged = true;
            return new Atrac9BlockDiff(index, 0, 0, 0, "ffmpeg: " + error);
        }

        if (got != samples)
        {
            ffmpeg.av_frame_unref(_frame);
            _previousDiverged = true;
            return new Atrac9BlockDiff(index, 0, 0, 0, $"ffmpeg: {got} samples, ours {samples}");
        }

        double max = 0;
        double sumSquares = 0;
        for (int c = 0; c < channels; c++)
        {
            float* plane = (float*)_frame->extended_data[c];
            short[] ours = _oursPcm[c];
            for (int i = 0; i < samples; i++)
            {
                if (!referencePcm.IsEmpty && (i + 1) * channels <= referencePcm.Length)
                {
                    referencePcm[i * channels + c] = plane[i] * ReferenceScale;
                }

                double reference = Math.Clamp(plane[i] * ReferenceScale, -32768.0, 32767.0);
                double error2 = ours[i] - reference;
                sumSquares += error2 * error2;
                max = Math.Max(max, Math.Abs(error2));
            }
        }

        ffmpeg.av_frame_unref(_frame);
        int compared = samples * channels;
        string status = _ours.NoiseFilled ? Noise : _previousDiverged ? History : "ok";
        _previousDiverged = _ours.NoiseFilled;
        return new Atrac9BlockDiff(index, compared, max, Math.Sqrt(sumSquares / compared), status);
    }

    /// <summary>Whether a compared superframe is within the tolerance (<see cref="MaxAbsError"/>, <see cref="MaxRmsError"/>).</summary>
    public static bool WithinTolerance(Atrac9BlockDiff diff) =>
        diff.Status == "ok" && diff.MaxError <= MaxAbsError && diff.RmsError <= MaxRmsError;

    /// <summary>XxHash3 of interleaved 16-bit little-endian PCM: the <c>out_xxh3</c> of a capture's decoded frame.</summary>
    public static ulong PcmHash(ReadOnlySpan<short> interleaved) => XxHash3.HashToUInt64(MemoryMarshal.AsBytes(interleaved));

    private string? DecodeReference(out int samples)
    {
        samples = 0;
        byte* buffer = (byte*)ffmpeg.av_malloc((ulong)_staging.Length + ffmpeg.AV_INPUT_BUFFER_PADDING_SIZE);
        Marshal.Copy(_staging, 0, (nint)buffer, _staging.Length);
        new Span<byte>(buffer + _staging.Length, ffmpeg.AV_INPUT_BUFFER_PADDING_SIZE).Clear();
        if (ffmpeg.av_packet_from_data(_packet, buffer, _staging.Length) < 0)
        {
            ffmpeg.av_free(buffer);
            return "packet";
        }

        int sent = ffmpeg.avcodec_send_packet(_ctx, _packet);
        ffmpeg.av_packet_unref(_packet);
        if (sent < 0)
        {
            return "refused (" + sent + ")";
        }

        int received = ffmpeg.avcodec_receive_frame(_ctx, _frame);
        if (received < 0)
        {
            return "no frame (" + received + ")";
        }

        if ((AVSampleFormat)_frame->format != AVSampleFormat.AV_SAMPLE_FMT_FLTP)
        {
            ffmpeg.av_frame_unref(_frame);
            return "sample format " + _frame->format;
        }

        samples = _frame->nb_samples;
        return null;
    }

    public void Dispose()
    {
        AVCodecContext* ctx = _ctx;
        if (ctx != null)
        {
            ffmpeg.avcodec_free_context(&ctx);
            _ctx = null;
            AVPacket* packet = _packet;
            ffmpeg.av_packet_free(&packet);
            AVFrame* frame = _frame;
            ffmpeg.av_frame_free(&frame);
        }
    }
}
