using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Media;
using VitaSharp.Core.Memory;
using VitaSharp.Core.SaveState;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// SceVideodec / SceAvcdec end to end: library and decoder setup checks (SCE_AVCDEC_ERROR_* 0x8062xxxx), then a lossless
/// I_PCM H.264 stream (<see cref="VideoDecoderTests.Stream"/>) decoded through sceAvcdecDecode into the game's buffers
/// in the three output layouts: YUV420 planar (exact), YUV420 packed (V before U) and RGBA with the BT.601 conversion.
/// </summary>
[Collection("guest")]
public sealed class VideodecHleTests(GuestMemoryFixture fx) : IDisposable
{
    private const int ERR_INVALID_PARAM = unchecked((int)0x80620002), ERR_INVALID_POINTER = unchecked((int)0x80620009);
    private const uint Avc = 0x1001;
    private const int W = VideoDecoderTests.W, H = VideoDecoderTests.H;

    private readonly HleHarness _h = new(fx, "videodec");
    private Videodec V => _h.Module<Videodec>();

    public void Dispose() => _h.Dispose();

    private uint Query(uint w, uint h, uint refs)
    {
        uint q = _h.Alloc(12);
        GuestMemory.W32(q, w);
        GuestMemory.W32(q + 4, h);
        GuestMemory.W32(q + 8, refs);
        return q;
    }

    [Fact]
    public void LibraryAndDecoderArguments()
    {
        Assert.Equal(0, Call(V, "sceVideodecInitLibrary", Avc, 0u));
        Assert.Equal(ERR_INVALID_PARAM, Call(V, "sceVideodecInitLibrary", 0x1002u, 0u));
        Assert.Equal(0, Call(V, "sceVideodecInitLibraryWithUnmapMem", Avc, 0u, 0u));
        Assert.Equal(ERR_INVALID_PARAM, Call(V, "sceVideodecInitLibraryWithUnmapMem", 0u, 0u, 0u));
        uint mem = _h.Word(0);
        Assert.Equal(0, Call(V, "sceVideodecQueryMemSize", Avc, 0u, mem));
        Assert.True(GuestMemory.R32(mem) > 0);
        Assert.Equal(ERR_INVALID_POINTER, Call(V, "sceVideodecQueryMemSize", Avc, 0u, 0u));
        Assert.Equal(ERR_INVALID_PARAM, Call(V, "sceVideodecQueryMemSize", 0u, 0u, mem));

        // the decoder memory covers the reference frames, in 256 KiB units; 1920x1088 is the largest picture
        Assert.Equal(0, Call(V, "sceAvcdecQueryDecoderMemSize", Avc, Query(1280, 720, 4), mem));
        uint big = GuestMemory.R32(mem);
        Assert.Equal(0u, big % 0x40000);
        Assert.True(big >= 1280 * 720 * 3 / 2 * 4);
        Assert.Equal(0, Call(V, "sceAvcdecQueryDecoderMemSize", Avc, Query(480, 272, 1), mem));
        Assert.True(GuestMemory.R32(mem) < big);
        Assert.Equal(ERR_INVALID_PARAM, Call(V, "sceAvcdecQueryDecoderMemSize", Avc, Query(1921, 1080, 1), mem));
        Assert.Equal(ERR_INVALID_PARAM, Call(V, "sceAvcdecQueryDecoderMemSize", Avc, Query(1920, 1089, 1), mem));
        Assert.Equal(ERR_INVALID_PARAM, Call(V, "sceAvcdecQueryDecoderMemSize", Avc, Query(640, 480, 17), mem));
        Assert.Equal(ERR_INVALID_POINTER, Call(V, "sceAvcdecQueryDecoderMemSize", Avc, 0u, mem));
        Assert.Equal(ERR_INVALID_PARAM, Call(V, "sceAvcdecQueryDecoderMemSize", 0u, Query(64, 64, 1), mem));

        uint ctrl = _h.Alloc(12);
        Assert.Equal(ERR_INVALID_POINTER, Call(V, "sceAvcdecCreateDecoder", Avc, 0u, Query(64, 64, 1)));
        Assert.Equal(ERR_INVALID_PARAM, Call(V, "sceAvcdecCreateDecoder", Avc, ctrl, Query(4096, 64, 1)));
        Assert.Equal(ERR_INVALID_PARAM, Call(V, "sceAvcdecCreateDecoder", 0u, ctrl, Query(64, 64, 1)));
        Assert.Equal(0, Call(V, "sceAvcdecCreateDecoder", Avc, ctrl, Query(64, 64, 1)));
        Assert.NotEqual(0u, GuestMemory.R32(ctrl));
        Assert.Equal(0x80000 - 0x400, Call(V, "sceAvcdecDecodeAvailableSize", ctrl)); // the smallest stream buffer (AvcdecAvailableSizeTests)
        Assert.Equal(ERR_INVALID_POINTER, Call(V, "sceAvcdecDecode", ctrl, 0u, 0u));
        Assert.Equal(0, Call(V, "sceAvcdecDecodeFlush", ctrl));
        Assert.Equal(0, Call(V, "sceAvcdecDecodeStop", ctrl, 0u));
        Assert.Contains(Videodec.CaptureLines(_h.Emu.Vita), line => line.Contains("H.264 64x64 open", StringComparison.Ordinal));
        Assert.Equal(0, Call(V, "sceAvcdecDeleteDecoder", ctrl));
        Assert.Contains(Videodec.CaptureLines(_h.Emu.Vita), line => line.Contains("H.264 64x64 closed", StringComparison.Ordinal));
        // a deleted (or never created) handle is INVALID_PARAM, a NULL ctrl INVALID_POINTER
        foreach (string? fn in new[] { "sceAvcdecDecodeFlush", "sceAvcdecDecodeAvailableSize", "sceAvcdecDeleteDecoder" })
        {
            Assert.Equal(ERR_INVALID_PARAM, Call(V, fn, ctrl));
            Assert.Equal(ERR_INVALID_POINTER, Call(V, fn, 0u));
        }
        Assert.Equal(ERR_INVALID_PARAM, Call(V, "sceAvcdecDecodeStop", ctrl, 0u));
        Assert.Equal(ERR_INVALID_PARAM, Call(V, "sceAvcdecDecode", ctrl, _h.Alloc(24), _h.Alloc(12)));
        Assert.Equal(0, Call(V, "sceVideodecTermLibrary", Avc));
    }

    /// <summary>Decodes the stream with one picture per call and returns the bytes written per picture by pts.</summary>
    private Dictionary<long, byte[]> Decode(uint pixelType, uint pitch, uint bufH, uint bytes, byte alpha = 0xFF, byte csc = 0)
    {
        uint ctrl = _h.Alloc(12);
        Assert.Equal(0, Call(V, "sceAvcdecCreateDecoder", Avc, ctrl, Query(W, H, 1)));
        uint dst = _h.Alloc(bytes), picture = _h.Alloc(0x64), list = _h.Alloc(4), array = _h.Alloc(12), au = _h.Alloc(24);
        GuestMemory.W32(picture, 0x64);
        GuestMemory.W32(picture + 4, pixelType);
        GuestMemory.W32(picture + 8, pitch);
        GuestMemory.W32(picture + 12, (uint)W);
        GuestMemory.W32(picture + 16, bufH);
        GuestMemory.Write(picture + 4 + 0x28, alpha);
        GuestMemory.Write(picture + 4 + 0x29, csc);
        GuestMemory.W32(picture + 4 + 0x38, dst);
        GuestMemory.W32(list, picture);
        GuestMemory.W32(array + 4, 1);
        GuestMemory.W32(array + 8, list);
        var got = new Dictionary<long, byte[]>();
        void Collect()
        {
            if (GuestMemory.R32(array) == 0)
            {
                return;
            }

            Assert.Equal(1u, GuestMemory.R32(array));
            Assert.Equal((uint)W, GuestMemory.R32(picture + 4 + 16)); // horizontalSize
            Assert.Equal((uint)H, GuestMemory.R32(picture + 4 + 20)); // verticalSize
            long pts = ((long)GuestMemory.R32(picture + 0x5C) << 32) | GuestMemory.R32(picture + 0x60);
            got[pts] = GuestMemory.ReadSpan(dst, (int)bytes).ToArray();
        }
        List<(byte[] Au, byte[] Y, byte[] U, byte[] V)> stream = VideoDecoderTests.Stream(3);
        uint es = _h.Alloc(64 * 1024);
        for (int i = 0; i < stream.Count; i++)
        {
            stream[i].Au.CopyTo(GuestMemory.Span(es, stream[i].Au.Length));
            GuestMemory.W32(au, 0);
            GuestMemory.W32(au + 4, (uint)(i * 3000));
            GuestMemory.W32(au + 16, es);
            GuestMemory.W32(au + 20, (uint)stream[i].Au.Length);
            Assert.Equal(0, Call(V, "sceAvcdecDecode", ctrl, au, array));
            Collect();
        }
        for (int k = 0; k < 4; k++)
        {
            Assert.Equal(0, Call(V, "sceAvcdecDecodeStop", ctrl, array));
            Collect();
        }
        Assert.Equal(0, Call(V, "sceAvcdecDeleteDecoder", ctrl));
        return got;
    }

    /// <summary>A save state keeps the F8 line of the last deleted decoder: after a load it is the one deleted before
    /// the save, not one deleted after it.</summary>
    [Fact]
    public void ASaveStateKeepsTheLastDeletedDecoderLine()
    {
        Assert.Equal(0, Call(V, "sceVideodecInitLibrary", Avc, 0u));
        uint ctrl = _h.Alloc(12);
        Assert.Equal(0, Call(V, "sceAvcdecCreateDecoder", Avc, ctrl, Query(64, 64, 1)));
        Assert.Equal(0, Call(V, "sceAvcdecDeleteDecoder", ctrl));
        var writer = new SnapshotWriter();
        ((ISnapshotState)V).SaveState(writer);
        Assert.Equal(0, Call(V, "sceAvcdecCreateDecoder", Avc, ctrl, Query(128, 128, 1)));
        Assert.Equal(0, Call(V, "sceAvcdecDeleteDecoder", ctrl));
        var reader = new SnapshotReader(writer.Data.ToArray());
        ((ISnapshotState)V).LoadState(reader);
        Assert.True(reader.AtEnd, $"{reader.Remaining} bytes of the Videodec state were not read back");
        var lines = Videodec.CaptureLines(_h.Emu.Vita).ToList();
        Assert.Contains(lines, line => line.Contains("H.264 64x64 closed", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, line => line.Contains("H.264 128x128", StringComparison.Ordinal));
    }

    [FFmpegFact]
    public void DecodesIntoPlanarYuv420()
    {
        const uint Pitch = 80; // wider than the picture: the planes keep the pitch
        Dictionary<long, byte[]> got = Decode(0x10, Pitch, H, Pitch * H * 3 / 2);
        List<(byte[] Au, byte[] Y, byte[] U, byte[] V)> stream = VideoDecoderTests.Stream(3);
        Assert.Equal([0L, 3000L, 6000L], got.Keys.Order().ToArray());
        for (int i = 0; i < 3; i++)
        {
            byte[] b = got[i * 3000];
            for (int y = 0; y < H; y++)
            {
                Assert.Equal(stream[i].Y.AsSpan(y * W, W).ToArray(), b.AsSpan(y * (int)Pitch, W).ToArray());
            }

            int uOff = (int)(Pitch * H), vOff = uOff + (int)(Pitch / 2 * (H / 2));
            for (int y = 0; y < H / 2; y++)
            {
                Assert.Equal(stream[i].U.AsSpan(y * W / 2, W / 2).ToArray(), b.AsSpan(uOff + y * (int)Pitch / 2, W / 2).ToArray());
                Assert.Equal(stream[i].V.AsSpan(y * W / 2, W / 2).ToArray(), b.AsSpan(vOff + y * (int)Pitch / 2, W / 2).ToArray());
            }
        }
    }

    [FFmpegFact]
    public void DecodesIntoPackedYvu420WithMacroblockPadding()
    {
        // a buffer taller than the picture (80 rows for 64): only up to the next macroblock row is padded, so here none
        const uint BufferHeight = 72;
        Dictionary<long, byte[]> got = Decode(0x20, W, BufferHeight, W * BufferHeight * 3 / 2);
        (byte[] Au, byte[] Y, byte[] U, byte[] V) s = VideoDecoderTests.Stream(1)[0];
        byte[] b = got[0];
        Assert.Equal(s.Y.AsSpan(0, W).ToArray(), b.AsSpan(0, W).ToArray());
        int uv = W * (int)BufferHeight;
        // V before U in each pair (YVU420P2)
        for (int x = 0; x < W / 2; x++)
        {
            Assert.Equal(s.V[x], b[uv + 2 * x]);
            Assert.Equal(s.U[x], b[uv + 2 * x + 1]);
        }
    }

    [FFmpegFact]
    public void DecodesIntoRgbaAndBgra()
    {
        (byte[] Au, byte[] Y, byte[] U, byte[] V) s = VideoDecoderTests.Stream(1)[0];
        static (int R, int G, int B) Bt601(byte y, byte u, byte v)
        {
            double Y = (y - 16) * 255.0 / 219, cb = (u - 128) * 255.0 / 224, cr = (v - 128) * 255.0 / 224;
            return ((int)Math.Clamp(Y + 1.402 * cr, 0, 255), (int)Math.Clamp(Y - 0.344136 * cb - 0.714136 * cr, 0, 255), (int)Math.Clamp(Y + 1.772 * cb, 0, 255));
        }
        byte[] rgba = Decode(0x0, W, H, W * H * 4, alpha: 0x80, csc: 1)[0];
        byte[] bgra = Decode(0x8, W, H, W * H * 4, alpha: 0x40, csc: 1)[0];
        foreach ((int x, int y) in new[] { (0, 0), (5, 3), (63, 63), (31, 40) })
        {
            (int r, int g, int b) = Bt601(s.Y[y * W + x], s.U[(y / 2) * (W / 2) + x / 2], s.V[(y / 2) * (W / 2) + x / 2]);
            int o = (y * W + x) * 4;
            Assert.InRange(rgba[o], r - 2, r + 2);
            Assert.InRange(rgba[o + 1], g - 2, g + 2);
            Assert.InRange(rgba[o + 2], b - 2, b + 2);
            Assert.Equal(0x80, rgba[o + 3]);
            Assert.Equal(rgba[o], bgra[o + 2]);
            Assert.Equal(rgba[o + 2], bgra[o]);
            Assert.Equal(0x40, bgra[o + 3]);
        }
    }

    [Fact]
    public void ParameterSetsAndIdrDetection()
    {
        List<(byte[] Au, byte[] Y, byte[] U, byte[] V)> s = VideoDecoderTests.Stream(2);
        Assert.True(Videodec.StartsIdr(s[0].Au));
        Assert.False(Videodec.StartsIdr(s[1].Au));
        byte[]? ps = Videodec.ParameterSets(s[0].Au);
        Assert.NotNull(ps);
        // SPS (type 7) then PPS (type 8), each behind a 4-byte start code
        Assert.Equal(new byte[] { 0, 0, 0, 1 }, ps!.Take(4).ToArray());
        Assert.Equal(7, ps[4] & 0x1F);
        Assert.Null(Videodec.ParameterSets(s[1].Au));
    }

    [Fact]
    public void CodecEngineUnmapMemBlockAllocator()
    {
        CodecEngine ce = _h.Module<CodecEngine>();
        const int ERR = unchecked((int)0x80600009);
        Assert.Equal(unchecked((int)0x80600000), Call(ce, "sceCodecEngineOpenUnmapMemBlock", 0u, 0x1000u)); // NULL base (SceCodecEngineWrapper 3.74)
        uint baseAddr = 0x90000000; // never touched: the allocator only does the bookkeeping
        int uid = Call(ce, "sceCodecEngineOpenUnmapMemBlock", baseAddr, 0x100000u);
        Assert.True(uid > 0);
        // 256-byte granules; a 1 MiB alignment that cannot be met inside the block is relaxed (Gravity Rush)
        uint a = (uint)Invoke(ce, "sceCodecEngineAllocMemoryFromUnmapMemBlock", uid, 0x40000u, 0u)!;
        Assert.Equal(baseAddr, a);
        uint b = (uint)Invoke(ce, "sceCodecEngineAllocMemoryFromUnmapMemBlock", uid, 0x80000u, 0x100000u)!;
        Assert.NotEqual(0u, b);
        Assert.True(b >= a + 0x40000 && b + 0x80000 <= baseAddr + 0x100000);
        Assert.Equal(0u, (uint)Invoke(ce, "sceCodecEngineAllocMemoryFromUnmapMemBlock", uid, 0x200000u, 0u)!); // larger than the block
        Assert.Equal(0u, (uint)Invoke(ce, "sceCodecEngineAllocMemoryFromUnmapMemBlock", uid, 0u, 0u)!);
        Assert.Equal(0u, (uint)Invoke(ce, "sceCodecEngineAllocMemoryFromUnmapMemBlock", 0x7FFF, 0x100u, 0u)!);
        Assert.Equal(0, Call(ce, "sceCodecEngineFreeMemoryFromUnmapMemBlock", uid, a));
        Assert.Equal(ERR, Call(ce, "sceCodecEngineFreeMemoryFromUnmapMemBlock", uid, a)); // twice
        Assert.Equal(0, Call(ce, "sceCodecEngineFreeMemoryFromUnmapMemBlock", uid, b));
        // everything merged back: the whole block fits again
        Assert.Equal(baseAddr, (uint)Invoke(ce, "sceCodecEngineAllocMemoryFromUnmapMemBlock", uid, 0x100000u, 0u)!);
        Assert.Equal(0, Call(ce, "sceCodecEngineUser_9A5E7B2F"));
        Assert.Equal(0, Call(ce, "sceCodecEngineUser_9AD7E66F"));
        Assert.Equal(0, Call(ce, "sceCodecEngineCloseUnmapMemBlock", uid));
        Assert.Equal(ERR, Call(ce, "sceCodecEngineCloseUnmapMemBlock", uid));
    }

    /// <summary>
    /// An asynchronous decoder (like Android's MediaCodec) whose pictures come out when the test says: each Send queues
    /// a picture (luma = the unit's index + 16) and releases <see cref="ReleasePerSend"/> of the queued ones.
    /// </summary>
    private sealed class ScriptedAsyncDecoder : IVideoDecoder, IVideoDecoderBackend
    {
        private readonly Queue<DecodedPicture> _pending = new();
        private readonly Queue<DecodedPicture> _ready = new();
        private int _sent;

        public int ReleasePerSend;

        public string Name => "scripted-async";

        public bool IsHardware => false;

        public bool Asynchronous => true;

        public IVideoDecoder? CreateH264(VideoDecoderOptions options) => this;

        public void Send(ReadOnlySpan<byte> accessUnit, long pts)
        {
            byte luma = (byte)(16 + _sent);
            _sent++;
            _pending.Enqueue(new DecodedPicture { Width = W, Height = H, Pts = pts, Y = Enumerable.Repeat(luma, W * H).ToArray(), U = new byte[W * H / 4], V = new byte[W * H / 4] });
            for (int i = 0; i < ReleasePerSend && _pending.Count > 0; i++)
            {
                _ready.Enqueue(_pending.Dequeue());
            }
        }

        public void Flush()
        {
            while (_pending.Count > 0)
            {
                _ready.Enqueue(_pending.Dequeue());
            }
        }

        public void Reset()
        {
            _pending.Clear();
            _ready.Clear();
        }

        public DecodedPicture? Take() => _ready.Count > 0 ? _ready.Dequeue() : null;

        public void Recycle(DecodedPicture picture)
        {
        }

        public void Dispose()
        {
        }
    }

    /// <summary>One sceAvcdecDecode call of <paramref name="unit"/>; returns the luma of the picture it gave, or -1.</summary>
    private int DecodeOne(uint ctrl, byte[] unit, int index)
    {
        uint dst = _h.Alloc((uint)(W * H * 3 / 2)), picture = _h.Alloc(0x64), list = _h.Alloc(4), array = _h.Alloc(12), au = _h.Alloc(24);
        uint es = _h.Alloc((uint)unit.Length);
        GuestMemory.Span(dst, W * H).Fill(0);
        GuestMemory.W32(picture, 0x64);
        GuestMemory.W32(picture + 4, 0x10); // YUV420 raster
        GuestMemory.W32(picture + 8, (uint)W);
        GuestMemory.W32(picture + 12, (uint)W);
        GuestMemory.W32(picture + 16, (uint)H);
        GuestMemory.W32(picture + 4 + 0x38, dst);
        GuestMemory.W32(list, picture);
        GuestMemory.W32(array + 4, 1);
        GuestMemory.W32(array + 8, list);
        unit.CopyTo(GuestMemory.Span(es, unit.Length));
        GuestMemory.W32(au + 4, (uint)(index * 3000));
        GuestMemory.W32(au + 16, es);
        GuestMemory.W32(au + 20, (uint)unit.Length);
        Assert.Equal(0, Call(V, "sceAvcdecDecode", ctrl, au, array));
        return GuestMemory.R32(array) == 0 ? -1 : GuestMemory.Read<byte>(dst);
    }

    [Fact]
    public void AReorderingStreamGetsNoPictureWhileTheDecoderFills()
    {
        // F1 2011's movies state a reorder depth of 2: the Vita answers their first calls with no picture. Repeating the
        // first picture while Android's decoder filled up, or answering with the previous movie's last picture, showed as
        // flicker at every movie start on the phone
        IVideoDecoderBackend oldBackend = VideoDecoders.Backend;
        var decoder = new ScriptedAsyncDecoder();
        VideoDecoders.Backend = decoder;
        try
        {
            List<SyntheticH264.Unit> stream = SyntheticH264.Stream(8, W, H);
            byte[] reorderingIdr = H264ReorderLimit.Apply(stream[0].AccessUnit, 2);
            Assert.Equal(2, H264ReorderLimit.StatedReorderFrames(reorderingIdr));

            // a first movie that ends with a picture (luma 16 + 2)
            uint first = _h.Alloc(12);
            Assert.Equal(0, Call(V, "sceAvcdecCreateDecoder", Avc, first, Query(W, H, 1)));
            decoder.ReleasePerSend = 1;
            for (int i = 0; i < 3; i++)
            {
                Assert.NotEqual(-1, DecodeOne(first, i == 0 ? reorderingIdr : stream[i].AccessUnit, i));
            }
            Assert.Equal(0, Call(V, "sceAvcdecDeleteDecoder", first));

            // the next movie: the decoder holds its first three pictures, then gives one, then none for a call
            decoder.Reset();
            uint second = _h.Alloc(12);
            Assert.Equal(0, Call(V, "sceAvcdecCreateDecoder", Avc, second, Query(W, H, 1)));
            decoder.ReleasePerSend = 0;
            var answers = new List<int>();
            for (int i = 0; i < 3; i++)
            {
                answers.Add(DecodeOne(second, i == 0 ? reorderingIdr : stream[i].AccessUnit, i));
            }
            Assert.Equal(new[] { -1, -1, -1 }, answers); // not the previous movie's picture
            decoder.ReleasePerSend = 1;
            Assert.Equal(16 + 3, DecodeOne(second, stream[3].AccessUnit, 3));
            decoder.ReleasePerSend = 0;
            Assert.Equal(-1, DecodeOne(second, stream[4].AccessUnit, 4)); // still filling: no repeat of the first picture
            decoder.ReleasePerSend = 2;
            Assert.Equal(16 + 4, DecodeOne(second, stream[5].AccessUnit, 5));
            decoder.ReleasePerSend = 0;
            Assert.Equal(16 + 5, DecodeOne(second, stream[6].AccessUnit, 6)); // the queued one
            // the stream runs: a late picture now repeats the previous one (an empty buffer would show)
            Assert.Equal(16 + 5, DecodeOne(second, stream[7].AccessUnit, 7));
            Assert.Equal(0, Call(V, "sceAvcdecDeleteDecoder", second));
        }
        finally
        {
            VideoDecoders.Backend = oldBackend;
        }
    }

    [Fact]
    public void ANonReorderingStreamRepeatsItsLastPictureWhenLate()
    {
        // a stream without reordering keeps a picture in every call (the Vita gives one per call)
        IVideoDecoderBackend oldBackend = VideoDecoders.Backend;
        var decoder = new ScriptedAsyncDecoder();
        VideoDecoders.Backend = decoder;
        try
        {
            List<SyntheticH264.Unit> stream = SyntheticH264.Stream(3, W, H);
            uint ctrl = _h.Alloc(12);
            Assert.Equal(0, Call(V, "sceAvcdecCreateDecoder", Avc, ctrl, Query(W, H, 1)));
            decoder.ReleasePerSend = 1;
            Assert.Equal(16, DecodeOne(ctrl, stream[0].AccessUnit, 0));
            decoder.ReleasePerSend = 0;
            Assert.Equal(16, DecodeOne(ctrl, stream[1].AccessUnit, 1));
            Assert.Equal(0, Call(V, "sceAvcdecDeleteDecoder", ctrl));
        }
        finally
        {
            VideoDecoders.Backend = oldBackend;
        }
    }

    /// <summary>
    /// The F8 line of an open decoder says how many pictures it repeated, dropped and carried over, and whether the stream
    /// reorders: a movie that flickers on the phone only (Persona 4 Golden, 23/12) is decided by them while it plays, and
    /// the log had them only when the decoder was deleted.
    /// </summary>
    [Fact]
    public void TheCaptureLineOfAnOpenDecoderCountsItsRepeatsDropsAndReordering()
    {
        IVideoDecoderBackend oldBackend = VideoDecoders.Backend;
        var decoder = new ScriptedAsyncDecoder();
        VideoDecoders.Backend = decoder;
        try
        {
            List<SyntheticH264.Unit> stream = SyntheticH264.Stream(3, W, H);
            uint ctrl = _h.Alloc(12);
            Assert.Equal(0, Call(V, "sceAvcdecCreateDecoder", Avc, ctrl, Query(W, H, 1)));
            decoder.ReleasePerSend = 1;
            Assert.Equal(16, DecodeOne(ctrl, stream[0].AccessUnit, 0));
            decoder.ReleasePerSend = 0;
            Assert.Equal(16, DecodeOne(ctrl, stream[1].AccessUnit, 1)); // late: the previous picture again
            string line = Videodec.CaptureLines(_h.Emu.Vita).Last(l => l.Contains("H.264 64x64 open", StringComparison.Ordinal));
            Assert.Contains("1 pictures repeated, 0 dropped, 0 carried over", line, StringComparison.Ordinal);
            Assert.Contains("stream reorders no, units out of order no", line, StringComparison.Ordinal);
            Assert.Equal(0, Call(V, "sceAvcdecDeleteDecoder", ctrl));
        }
        finally
        {
            VideoDecoders.Backend = oldBackend;
        }
    }
}

/// <summary>[Fact] skipped when the FFmpeg libraries are not there (macOS uses the system FFmpeg, which a machine may
/// not have; on CI it is not skipped, so the missing FFmpeg fails): the pictures are decoded by FFmpeg.</summary>
public sealed class FFmpegFactAttribute : FactAttribute
{
    public FFmpegFactAttribute()
    {
        if (!VitaSharp.Core.Media.FFmpegLoader.Available && !FFmpegRequirement.IsCi(Environment.GetEnvironmentVariable("CI")))
        {
            Skip = "FFmpeg not available";
        }
    }
}
