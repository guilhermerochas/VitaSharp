using FFmpeg.AutoGen;
using VitaSharp.Core.Media;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;
using At9Decoder = VitaSharp.Core.Hle.Audio.Atrac9.Atrac9Decoder;

namespace VitaSharp.Core.Hle.Modules;

/// <summary>
/// SceAudiodec: frame-by-frame decoding of ATRAC9 (built-in decoder), MP3 and AAC (FFmpeg) into S16 PCM.
/// SceAudiodecCtrl (0x28 bytes): size, handle, pEs, inputEsSize, maxEsSize, pPcm, outputPcmSize, maxPcmSize,
/// wordLength, pInfo. SceAudiodecInfo starts with its size followed by the codec-specific fields.
/// </summary>
public sealed unsafe partial class Audiodec : HleModule
{
    const int ERR_API_FAIL = unchecked((int)0x807F0000), ERR_INVALID_TYPE = unchecked((int)0x807F0001),
        ERR_NOT_INITIALIZED = unchecked((int)0x807F0005), ERR_INVALID_PTR = unchecked((int)0x807F0008),
        ERR_INVALID_HANDLE = unchecked((int)0x807F0009), ERR_NOT_HANDLE_IN_USE = unchecked((int)0x807F000A),
        ERR_INVALID_SIZE = unchecked((int)0x807F000D), ERR_AT9_INVALID_CONFIG = unchecked((int)0x807F2000),
        ERR_MP3_INVALID_VERSION = unchecked((int)0x807F2801), ERR_CELP_INVALID_CONFIG = unchecked((int)0x807F3800);

    /// <summary>SCE_AUDIODEC_CELP_MAX_ES_SIZE (psp2/audiodec.h): the largest CELP frame, 4650 bps at 40 ms.</summary>
    const uint CelpMaxEsSize = 24;
    const uint TYPE_AT9 = 0x1003, TYPE_MP3 = 0x1004, TYPE_AAC = 0x1005, TYPE_CELP = 0x1006;
    const uint CtrlSize = 0x28;

    sealed partial class Decoder
    {
        public uint Type;
        public int Channels;
        // ATRAC9
        public At9Decoder? At9;
        public short[][] At9Pcm = [];
        public int FrameIndex, SuperframeUsed;
        public byte[] Staging = [];
        // MP3 / AAC
        public IAudioFrameDecoder? Codec;
        public bool Adts;
        public short[] Pcm = [];
    }

    readonly HashSet<uint> _libraries = new();
    readonly Dictionary<uint, Decoder> _decoders = new();
    uint _nextHandle = 1;

    [Hle("_sceAudiodecInitLibrary")]
    [Hle]
    int sceAudiodecInitLibrary(uint codecType, uint initParam)
    {
        if (codecType is < TYPE_AT9 or > TYPE_CELP) return ERR_INVALID_TYPE;
        if (initParam == 0) return ERR_INVALID_PTR;
        lock (_libraries) _libraries.Add(codecType);
        return 0;
    }

    [Hle("_sceAudiodecTermLibrary")]
    [Hle]
    int sceAudiodecTermLibrary(uint codecType)
    {
        if (codecType is < TYPE_AT9 or > TYPE_CELP) return ERR_INVALID_TYPE;
        lock (_libraries) return _libraries.Remove(codecType) ? 0 : ERR_NOT_INITIALIZED;
    }

    /// <summary>sceAudiodecInitLibrary/TermLibrary on behalf of libatrac (sceAtracCreate/DeleteDecoderGroup flags).</summary>
    internal int InitLibraryInternal(uint codecType) { lock (_libraries) _libraries.Add(codecType); return 0; }
    internal int TermLibraryInternal(uint codecType) { lock (_libraries) return _libraries.Remove(codecType) ? 0 : ERR_NOT_INITIALIZED; }

    [Hle("_sceAudiodecCreateDecoder")]
    [Hle] int sceAudiodecCreateDecoder(uint ctrl, uint codecType) => Create(ctrl, codecType, true);
    // external decoders live in memory the application provides: no sceAudiodecInitLibrary needed
    [Hle("_sceAudiodecCreateDecoderExternal")]
    [Hle] int sceAudiodecCreateDecoderExternal(uint ctrl, uint codecType, uint context, uint size) => Create(ctrl, codecType, false);
    [Hle("_sceAudiodecGetContextSize")]
    [Hle] int sceAudiodecGetContextSize(uint ctrl, uint codecType) => 0x10000;

    int Create(uint ctrl, uint codecType, bool needsLibrary)
    {
        if (ctrl == 0) return ERR_INVALID_PTR;
        if (GuestMemory.R32(ctrl) != CtrlSize) return ERR_INVALID_SIZE;
        if (codecType is < TYPE_AT9 or > TYPE_CELP) return ERR_INVALID_TYPE;
        if (needsLibrary) lock (_libraries) if (!_libraries.Contains(codecType)) return ERR_NOT_INITIALIZED;
        uint info = GuestMemory.R32(ctrl + 36);
        if (info == 0) return ERR_INVALID_PTR;
        var d = new Decoder { Type = codecType, Info = GuestMemory.ReadSpan(info, 20).ToArray() };
        uint esMax, pcmMax;
        switch (codecType)
        {
            case TYPE_AT9:
            {
                uint config = GuestMemory.R32(info + 4);
                try
                {
                    d.At9 = new At9Decoder();
                    d.At9.Initialize(BitConverter.GetBytes(config));
                }
                catch (Exception)
                {
                    return ERR_AT9_INVALID_CONFIG;
                }
                var c = d.At9.Config;
                d.Channels = c.ChannelCount;
                d.At9Pcm = new short[c.ChannelCount][];
                for (int i = 0; i < c.ChannelCount; i++) d.At9Pcm[i] = new short[c.FrameSamples];
                d.Staging = new byte[c.SuperframeBytes + 16];
                // info: size, configData, ch, bitRate, samplingRate, superFrameSize, framesInSuperFrame
                GuestMemory.W32(info + 8, (uint)c.ChannelCount);
                GuestMemory.W32(info + 12, (uint)(c.SuperframeBytes * 8L * c.SampleRate / c.SuperframeSamples / 1000));
                GuestMemory.W32(info + 16, (uint)c.SampleRate);
                GuestMemory.W32(info + 20, (uint)c.SuperframeBytes);
                GuestMemory.W32(info + 24, (uint)c.FramesPerSuperframe);
                esMax = (uint)Math.Min(c.SuperframeBytes, 1024);
                pcmMax = (uint)(c.FrameSamples * c.ChannelCount * 2);
                break;
            }
            case TYPE_MP3:
            {
                // info: size, ch, version (0 = 2.5, 2 = 2, 3 = 1)
                int ch = (int)GuestMemory.R32(info + 4);
                uint version = GuestMemory.R32(info + 8);
                if (version is not (0 or 2 or 3)) return ERR_MP3_INVALID_VERSION;
                d.Channels = Math.Clamp(ch, 1, 2);
                d.Codec = AudioFrameDecoders.CreateMp3(d.Channels);
                esMax = 1441;
                pcmMax = (uint)(d.Channels * (version == 3 ? 2304 : 1152));
                break;
            }
            case TYPE_AAC:
            {
                // info: size, isAdts, ch, samplingRate, isSbr
                d.Adts = GuestMemory.R32(info + 4) != 0;
                d.Channels = Math.Clamp((int)GuestMemory.R32(info + 8), 1, 2);
                int rate = (int)GuestMemory.R32(info + 12);
                bool sbr = GuestMemory.R32(info + 16) != 0;
                d.Codec = AudioFrameDecoders.CreateAac(rate, d.Channels, d.Adts ? null : FrameDecoder.AacConfig(sbr ? rate / 2 : rate, d.Channels));
                esMax = d.Adts ? 1536u + 0x100 : 1536u;
                pcmMax = (uint)(d.Channels * 2048 * (sbr ? 2 : 1));
                break;
            }
            case TYPE_CELP:
            {
                // info (SceAudiodecInfoCelp): size, excitationMode (0 = MPE), samplingRate (8000), bitRate, lostCount;
                // a frame is the MPEG-4 CELP narrowband frame of the bit rate (the encoder's table)
                if (GuestMemory.R32(info + 4) != 0 || GuestMemory.R32(info + 8) != 8000 || CelpFrame(d) is not { } frame)
                {
                    return ERR_CELP_INVALID_CONFIG;
                }

                d.Channels = 1;
                GuestMemory.W32(info + 16, 0); // lostCount
                esMax = CelpMaxEsSize;
                pcmMax = (uint)(frame.Samples * 2);
                Media.CodecUsage.Record("CELP decoder (SceAudiodec)", false, "no CELP synthesis: frames decode to silence of their length");
                break;
            }
            default:
                return ERR_INVALID_TYPE;
        }
        if (d.Type != TYPE_CELP)
        {
            bool available = d.Codec != null || d.At9 != null;
            Media.CodecUsage.Record($"{CodecName(d.Type)} decoder (SceAudiodec)", available, available ? "" : "FFmpeg is unavailable: frames decode to silence");
        }
        d.Pcm = new short[pcmMax / 2 + 4096];
        lock (_decoders)
        {
            uint h = _nextHandle++;
            _decoders[h] = d;
            GuestMemory.W32(ctrl + 4, h);
            AudioDiagnostics.StreamOpened($"audiodec:{h}", $"Audiodec decoder {h}: {CodecName(codecType)} {d.Channels} ch" + (d.At9 != null ? $" {d.At9.Config.SampleRate} Hz, superframe {d.At9.Config.SuperframeBytes} bytes" : ""));
        }
        GuestMemory.W32(ctrl + 16, esMax);
        GuestMemory.W32(ctrl + 28, pcmMax);
        return 0;
    }

    static string CodecName(uint type) => type switch { TYPE_AT9 => "ATRAC9", TYPE_MP3 => "MP3", TYPE_AAC => "AAC", TYPE_CELP => "CELP", _ => $"codec 0x{type:X}" };

    Decoder? Find(uint ctrl, out int error)
    {
        error = 0;
        if (ctrl == 0) { error = ERR_INVALID_PTR; return null; }
        if (GuestMemory.R32(ctrl) != CtrlSize) { error = ERR_INVALID_SIZE; return null; }
        uint h = GuestMemory.R32(ctrl + 4);
        if (h == 0) { error = ERR_INVALID_HANDLE; return null; }
        lock (_decoders)
        {
            if (_decoders.TryGetValue(h, out var d)) return d;
        }
        error = ERR_NOT_HANDLE_IN_USE;
        return null;
    }

    [Hle("_sceAudiodecDecode")]
    [Hle] int sceAudiodecDecode(uint ctrl) => DecodeFrames(ctrl, 1);
    [Hle("_sceAudiodecDecodeNFrames")]
    [Hle] int sceAudiodecDecodeNFrames(uint ctrl, uint frames) => DecodeFrames(ctrl, Math.Max(frames, 1));

    int DecodeFrames(uint ctrl, uint frames)
    {
        var d = Find(ctrl, out int err);
        if (d == null) return err;
        uint es = GuestMemory.R32(ctrl + 8), pcm = GuestMemory.R32(ctrl + 20);
        uint esMax = GuestMemory.R32(ctrl + 16);
        if (es == 0 || pcm == 0) return ERR_INVALID_PTR;
        uint esUsed = 0, pcmBytes = 0;
        uint handle = GuestMemory.R32(ctrl + 4);
        Capture.IAudioInputHook? inputs = Capture.CaptureHooks.AudioInputs;
        for (uint f = 0; f < frames; f++)
        {
            // Gravar tudo: a re-run puts the recorded stream back here, a recording keeps what the frame consumed
            inputs?.Decoding(Capture.AudioInputSource.Audiodec, handle, d.Type, GuestMemory.Span(es + esUsed, (int)esMax));
            int r = DecodeOne(d, es + esUsed, esMax, out int consumed, out int samples);
            if (r != 0) return r;
            inputs?.Decoded(Capture.AudioInputSource.Audiodec, handle, d.Type, GuestMemory.Span(es + esUsed, Math.Clamp(consumed, 0, (int)esMax)));
            inputs?.Output(Capture.AudioInputSource.Audiodec, handle, d.Pcm.AsSpan(0, Math.Min(samples * d.Channels, d.Pcm.Length)));
            int bytes = samples * d.Channels * 2;
            uint pcmCap = GuestMemory.R32(ctrl + 28); // maxPcmSize reported at creation: never write past the guest buffer
            if (pcmCap != 0 && bytes > pcmCap) bytes = (int)pcmCap / (d.Channels * 2) * (d.Channels * 2);
            System.Runtime.InteropServices.MemoryMarshal.AsBytes(d.Pcm.AsSpan(0, bytes / 2)).CopyTo(GuestMemory.Span(pcm + pcmBytes, bytes));
            esUsed += (uint)consumed;
            pcmBytes += (uint)bytes;
        }
        GuestMemory.W32(ctrl + 12, esUsed);
        GuestMemory.W32(ctrl + 24, pcmBytes);
        return 0;
    }

    /// <summary>Decodes one frame at <paramref name="es"/> into d.Pcm (interleaved S16).</summary>
    /// <summary>The CELP frame (samples at 8 kHz, bytes) of a decoder's bit rate (its info block, +12).</summary>
    static (int Samples, int Bytes)? CelpFrame(Decoder d) =>
        d.Info.Length >= 16 ? Audioenc.Frame(BitConverter.ToUInt32(d.Info, 12)) : null;

    int DecodeOne(Decoder d, uint es, uint esMax, out int consumed, out int samples)
    {
        if (d.Type == TYPE_CELP)
        {
            // one frame of the bit rate: its bytes are taken, its samples come out (silent: no CELP synthesis yet)
            (int frameSamples, int frameBytes) = CelpFrame(d) ?? (0, 0);
            consumed = frameBytes;
            samples = frameSamples;
            Array.Clear(d.Pcm, 0, frameSamples);
            return 0;
        }

        if (d.At9 != null)
        {
            int avail = (int)Math.Min((uint)d.Staging.Length - 16, esMax);
            GuestMemory.Span(es, avail).CopyTo(d.Staging);
            try { consumed = d.At9.DecodeFrame(d.Staging, d.FrameIndex, d.At9Pcm); }
            catch (Exception e) when (e is IndexOutOfRangeException or InvalidDataException or ArgumentException)
            {
                Log.WarnOnce("audiodec-at9", $"sceAudiodec ATRAC9 frame error: {e.GetType().Name}: {e.Message} at 0x{es:X8}, frame {d.FrameIndex}/{d.At9.Config.FramesPerSuperframe}, data {Convert.ToHexString(d.Staging, 0, Math.Min(16, avail))}");
                consumed = samples = 0;
                return ERR_API_FAIL;
            }
            // The frames of a superframe follow each other byte-aligned and the superframe is padded to its fixed size
            // (Config.SuperframeBytes): the last frame also consumes that padding, otherwise the next superframe is
            // read a few bytes early (Gravity Rush: 1 padding byte, decoded from 0x...7FF instead of 0x...800).
            d.SuperframeUsed += consumed;
            if (d.FrameIndex == d.At9.Config.FramesPerSuperframe - 1)
            {
                consumed += Math.Max(0, d.At9.Config.SuperframeBytes - d.SuperframeUsed);
                d.SuperframeUsed = 0;
            }
            d.FrameIndex = (d.FrameIndex + 1) % d.At9.Config.FramesPerSuperframe;
            samples = d.At9.Config.FrameSamples;
            for (int i = 0; i < samples; i++)
                for (int c = 0; c < d.Channels; c++)
                    d.Pcm[i * d.Channels + c] = d.At9Pcm[c][i];
        }
        else
        {
            var head = GuestMemory.Span(es, 8);
            consumed = d.Type == TYPE_MP3 ? FrameDecoder.Mp3FrameLength(head)
                     : d.Adts ? FrameDecoder.AdtsFrameLength(head)
                     // raw AAC carries no length: decode exactly one raw_data_block and report its size, like the
                     // hardware (the bytes after it are the next frame or stale data, not part of this one)
                     : d.Codec?.RawFrameLength(GuestMemory.Ptr(es), (int)esMax) ?? (int)esMax;
            samples = 0;
            if (consumed <= 0) return ERR_API_FAIL;
            consumed = (int)Math.Min((uint)consumed, esMax);
            samples = d.Codec?.Decode(GuestMemory.Ptr(es), consumed, d.Pcm, d.Channels) ?? (d.Type == TYPE_MP3 ? 1152 : 1024);
            if (d.Codec == null) Array.Clear(d.Pcm, 0, samples * d.Channels);
        }
        return 0;
    }

    const int ERR_INVALID_NSTREAMS = unchecked((int)0x807F0010), ERR_DIFFERENT_TYPES = unchecked((int)0x807F0011),
        ERR_SAME_HANDLES = unchecked((int)0x807F0012);

    /// <summary>One frame on each of nStreams decoders (pCtrls is an array of SceAudiodecCtrl pointers). All must
    /// share one codec and have distinct handles; the first stream error is returned.</summary>
    [Hle("_sceAudiodecDecodeNStreams")]
    [Hle]
    int sceAudiodecDecodeNStreams(uint ctrls, uint nStreams)
    {
        if (ctrls == 0) return ERR_INVALID_PTR;
        if (nStreams == 0) return ERR_INVALID_NSTREAMS;
        var handles = new HashSet<uint>();
        uint type = 0;
        for (uint i = 0; i < nStreams; i++)
        {
            uint c = GuestMemory.R32(ctrls + i * 4);
            var d = Find(c, out int err);
            if (d == null) return err;
            if (i == 0) type = d.Type;
            else if (d.Type != type) return ERR_DIFFERENT_TYPES;
            if (!handles.Add(GuestMemory.R32(c + 4))) return ERR_SAME_HANDLES;
        }
        int first = 0;
        for (uint i = 0; i < nStreams; i++)
        {
            int r = DecodeFrames(GuestMemory.R32(ctrls + i * 4), 1);
            if (r != 0 && first == 0) first = r;
        }
        return first;
    }

    /// <summary>
    /// Used by libatrac: decodes frames until samplesOffset + samplesToDecode samples exist and copies only the range
    /// [samplesOffset, samplesOffset + samplesToDecode), at that same offset in pPcm (Vita3K's placement; unconfirmed
    /// on hardware). outputPcmSize reports every decoded sample, inputEsSize the bytes consumed.
    /// </summary>
    [Hle("_sceAudiodecPartlyDecode")]
    [Hle]
    int sceAudiodecPartlyDecode(uint ctrl, uint samplesOffset, uint samplesToDecode)
    {
        var d = Find(ctrl, out int err);
        if (d == null) return err;
        if (d.Type != TYPE_AT9) Log.WarnOnce("audiodec-partly", $"sceAudiodecPartlyDecode with codec 0x{d.Type:X}");
        uint es = GuestMemory.R32(ctrl + 8), pcm = GuestMemory.R32(ctrl + 20), esMax = GuestMemory.R32(ctrl + 16);
        if (es == 0 || pcm == 0) return ERR_INVALID_PTR;
        int bps = d.Channels * 2;
        long needed = (long)(samplesOffset + samplesToDecode) * bps;
        var temp = new List<byte>((int)needed);
        uint esUsed = 0;
        while (temp.Count < needed)
        {
            int r = DecodeOne(d, es + esUsed, esMax, out int consumed, out int samples);
            if (r != 0) return r;
            if (consumed <= 0 || samples <= 0) return ERR_API_FAIL;
            esUsed += (uint)consumed;
            temp.AddRange(System.Runtime.InteropServices.MemoryMarshal.AsBytes(d.Pcm.AsSpan(0, samples * d.Channels)).ToArray());
        }
        int off = (int)samplesOffset * bps, len = (int)samplesToDecode * bps;
        System.Runtime.InteropServices.CollectionsMarshal.AsSpan(temp).Slice(off, len).CopyTo(GuestMemory.Span(pcm + (uint)off, len));
        GuestMemory.W32(ctrl + 12, esUsed);
        GuestMemory.W32(ctrl + 24, (uint)temp.Count);
        return 0;
    }

    // Resident decoders (system memory, no sceAudiodecInitLibrary). Prototypes inferred: (ctrl, codecType) / (ctrl).
    [Hle("_sceAudiodecCreateDecoderResident")]
    [Hle] int sceAudiodecCreateDecoderResident(uint ctrl, uint codecType) => Create(ctrl, codecType, false);
    [Hle("_sceAudiodecDeleteDecoderResident")]
    [Hle] int sceAudiodecDeleteDecoderResident(uint ctrl) => sceAudiodecDeleteDecoderThroughEntry(ctrl);

    [Hle("_sceAudiodecClearContext")]
    [Hle]
    int sceAudiodecClearContext(uint ctrl)
    {
        var d = Find(ctrl, out int err);
        if (d == null) return err;
        d.FrameIndex = d.SuperframeUsed = 0;
        d.Codec?.Flush();
        return 0;
    }

    [Hle("_sceAudiodecDeleteDecoder")]
    [Hle]
    int sceAudiodecDeleteDecoder(uint ctrl)
    {
        if (ctrl == 0) return ERR_INVALID_PTR;
        if (GuestMemory.R32(ctrl) != CtrlSize) return ERR_INVALID_SIZE;
        Decoder? d;
        lock (_decoders)
        {
            if (!_decoders.Remove(GuestMemory.R32(ctrl + 4), out d)) return ERR_NOT_HANDLE_IN_USE;
            AudioDiagnostics.StreamClosed($"audiodec:{GuestMemory.R32(ctrl + 4)}");
        }
        d.Codec?.Dispose();
        return 0;
    }

    [Hle("_sceAudiodecDeleteDecoderExternal")]
    [Hle] int sceAudiodecDeleteDecoderExternal(uint ctrl, uint context) => sceAudiodecDeleteDecoderThroughEntry(ctrl);

    [Hle("_sceAudiodecGetInternalError")]
    [Hle]
    int sceAudiodecGetInternalError(uint ctrl, Ptr<int> error)
    {
        var d = Find(ctrl, out int err);
        if (d == null) return err;
        error.TrySet(0);
        return 0;
    }
}
