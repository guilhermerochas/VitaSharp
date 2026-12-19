using FFmpeg.AutoGen;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Core.SaveState;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The MPEG-4 part 2 decoder as the Videos application drives it, against SceAvcodec's contract (os0:bootimage 3.74): codec
/// type 0x1002, taken by the Internal library calls only; the query's third word is the size of the bitstream buffer; the
/// picture has 0x5C bytes with the pts at +0x54; errors 0x806208xx (library) and 0x806209xx (M4vdec).
/// </summary>
[Collection("guest")]
public sealed class VideodecMpeg4Tests(GuestMemoryFixture fixture) : IDisposable
{
    private const uint Avc = 0x1001, Mpeg4 = 0x1002, OldWrongType = 0x2001;
    private const int LibraryParam = unchecked((int)0x80620802), LibraryPointer = unchecked((int)0x80620809), LibrarySize = unchecked((int)0x8062080E);
    private const int DecoderParam = unchecked((int)0x80620902), DecoderPointer = unchecked((int)0x80620909);
    private const int AvcParam = unchecked((int)0x80620002);
    private const int Width = 64, Height = 64;
    private const uint PackedYuv = 0x20, PictureBytes = 0x5C, Guard = 0xCAFE0001;

    private readonly HleHarness _harness = new(fixture, "videodecm4v");

    private Videodec Module => _harness.Module<Videodec>();

    public void Dispose() => _harness.Dispose();

    /// <summary>The player's calls for an .mp4 with MPEG-4 video, with its numbers.</summary>
    [Fact]
    public void ThePlayersSetUpSequenceIsAccepted()
    {
        uint library = Words(0x14, 0x500, 0x2D0, 3, 1), query = Words(0x500, 0x2D0, 0x38000);
        uint size = _harness.Word(0), control = _harness.Alloc(12);
        Assert.Equal(0, Call(Module, "sceVideodecQueryMemSizeInternal", Mpeg4, library, size));
        Assert.NotEqual(0u, GuestMemory.R32(size));
        Assert.Equal(0, Call(Module, "sceVideodecInitLibraryWithUnmapMemInternal", Mpeg4, library, _harness.Alloc(16)));
        Assert.Equal(0, Call(Module, "sceVideodecInitLibraryInternal", Mpeg4, library));
        Assert.Equal(0, Call(Module, "sceM4vdecQueryDecoderMemSizeInternal", Mpeg4, query, size));
        Assert.True(GuestMemory.R32(size) > 0 && GuestMemory.R32(size) % 0x40000 == 0);
        Assert.Equal(0, Call(Module, "sceM4vdecCreateDecoderInternal", Mpeg4, control, query));
        Assert.NotEqual(0u, GuestMemory.R32(control));
        Assert.Equal(0xA8C00, Call(Module, "sceM4vdecDecodeAvailableSize", control));
        Assert.Equal(0, Call(Module, "sceM4vdecDeleteDecoder", control));
        Assert.Equal(0, Call(Module, "sceVideodecTermLibrary", Mpeg4));
    }

    [Theory]
    [InlineData("sceM4vdecQueryDecoderMemSize")]
    [InlineData("sceM4vdecQueryDecoderMemSizeInternal")]
    [InlineData("sceM4vdecCreateDecoder")]
    [InlineData("sceM4vdecCreateDecoderInternal")]
    public void EveryDecoderCallChecksTheTypeThenThePointers(string function)
    {
        uint query = Words(Width, Height, 0x38000), output = _harness.Alloc(12);
        bool create = function.Contains("Create", StringComparison.Ordinal);
        int Run(uint type, uint queryAddress, uint outputAddress)
            => create ? Call(Module, function, type, outputAddress, queryAddress) : Call(Module, function, type, queryAddress, outputAddress);
        Assert.Equal(0, Run(Mpeg4, query, output));
        Assert.NotEqual(0u, GuestMemory.R32(output));
        foreach (uint type in new[] { OldWrongType, Avc, 0u, 0x1003u })
        {
            Assert.Equal(DecoderParam, Run(type, query, output));
            Assert.Equal(DecoderParam, Run(type, 0, 0));
        }

        Assert.Equal(DecoderPointer, Run(Mpeg4, 0, output));
        Assert.Equal(DecoderPointer, Run(Mpeg4, query, 0));
    }

    [Theory]
    [InlineData(0x500u, 0x2D0u, 0x17C000u, 0)]
    [InlineData(0x501u, 0x2D0u, 0x17C000u, DecoderParam)]
    [InlineData(0x500u, 0x2D1u, 0x17C000u, DecoderParam)]
    [InlineData(0x500u, 0x2D0u, 0x17C001u, DecoderParam)]
    public void ThePublicCallsLimitThePictureAndTheBitstreamBuffer(uint width, uint height, uint bitstream, int expected)
    {
        uint query = Words(width, height, bitstream);
        Assert.Equal(expected, Call(Module, "sceM4vdecQueryDecoderMemSize", Mpeg4, query, _harness.Word(0)));
        Assert.Equal(expected, Call(Module, "sceM4vdecCreateDecoder", Mpeg4, _harness.Alloc(12), query));
    }

    [Theory]
    [InlineData(0x14u, 0x500u, 0x2D0u, 5u, 4u, 0)]
    [InlineData(0x14u, 0x40u, 0x40u, 0u, 0u, 0)]
    [InlineData(0x14u, 0x500u, 0x2D0u, 6u, 1u, LibraryParam)] // more pictures than the frame memory holds
    [InlineData(0x14u, 0x40u, 0x40u, 17u, 1u, LibraryParam)]
    [InlineData(0x14u, 0x500u, 0x2D0u, 1u, 5u, LibraryParam)]
    [InlineData(0x14u, 0x3Fu, 0x40u, 1u, 1u, LibraryParam)]
    [InlineData(0x14u, 0x510u, 0x2D0u, 1u, 1u, LibraryParam)]
    [InlineData(0x14u, 0x500u, 0x2E0u, 1u, 1u, LibraryParam)]
    [InlineData(0x18u, 0x500u, 0x2D0u, 1u, 1u, LibrarySize)]
    public void TheLibraryChecksItsInfo(uint size, uint width, uint height, uint references, uint streams, int expected)
    {
        uint info = Words(size, width, height, references, streams);
        Assert.Equal(expected, Call(Module, "sceVideodecInitLibraryInternal", Mpeg4, info));
        Assert.Equal(expected, Call(Module, "sceVideodecInitLibraryWithUnmapMemInternal", Mpeg4, info, 0u));
        Assert.Equal(expected, Call(Module, "sceVideodecQueryMemSizeInternal", Mpeg4, info, _harness.Word(0)));
        Assert.Equal(LibraryPointer, Call(Module, "sceVideodecInitLibraryInternal", Mpeg4, 0u));
        Assert.Equal(LibraryPointer, Call(Module, "sceVideodecQueryMemSizeInternal", Mpeg4, info, 0u));
    }

    /// <summary>Neighbour: the public and Nongameapp library calls stay H.264 only, and H.264 stays as it was through the
    /// Internal ones (no info read).</summary>
    [Fact]
    public void TheOtherLibraryCallsTakeOnlyH264()
    {
        uint info = Words(0x14, 0x500, 0x2D0, 3, 1), size = _harness.Word(0);
        foreach (string suffix in new[] { "", "Nongameapp" })
        {
            Assert.Equal(AvcParam, Call(Module, "sceVideodecInitLibrary" + suffix, Mpeg4, info));
            Assert.Equal(AvcParam, Call(Module, "sceVideodecInitLibraryWithUnmapMem" + suffix, Mpeg4, info, 0u));
            Assert.Equal(AvcParam, Call(Module, "sceVideodecQueryMemSize" + suffix, Mpeg4, info, size));
        }

        foreach (string suffix in new[] { "", "Nongameapp", "Internal" })
        {
            Assert.Equal(0, Call(Module, "sceVideodecInitLibrary" + suffix, Avc, 0u));
            Assert.Equal(0, Call(Module, "sceVideodecInitLibraryWithUnmapMem" + suffix, Avc, 0u, 0u));
            GuestMemory.W32(size, 0);
            Assert.Equal(0, Call(Module, "sceVideodecQueryMemSize" + suffix, Avc, 0u, size));
            Assert.Equal(0x40000u, GuestMemory.R32(size));
            Assert.Equal(AvcParam, Call(Module, "sceVideodecInitLibrary" + suffix, OldWrongType, 0u));
        }
    }

    [Fact]
    public void ErrorsOfTheDecodeCallsAreTheM4vdecOnes()
    {
        uint control = CreateDecoder();
        (uint array, _, _) = PictureArray();
        Assert.Equal(DecoderPointer, Call(Module, "sceM4vdecDecodeStopWithWorkPicture", control, 0u, 0u));
        Assert.Equal(DecoderPointer, Call(Module, "sceM4vdecDecodeWithWorkPicture", 0u, 0u, 0u, 0u));
        GuestMemory.W32(array + 4, 2);
        Assert.Equal(DecoderParam, Call(Module, "sceM4vdecDecodeWithWorkPicture", control, _harness.Alloc(24), array, 0u));
        Assert.Equal(0, Call(Module, "sceM4vdecDeleteDecoder", control));
        Assert.Equal(DecoderParam, Call(Module, "sceM4vdecDecodeFlush", control));
        Assert.Equal(DecoderParam, Call(Module, "sceM4vdecDecodeAvailableSize", control));
        Assert.Equal(DecoderParam, Call(Module, "sceM4vdecDeleteDecoder", control));
    }

    /// <summary>The player's loop, the configuration in front of the first unit only: each picture with its own luma and
    /// pts, and nothing written past the 0x5C bytes of the picture (the player keeps its picture list there).</summary>
    [FFmpegFact]
    public void ThePicturesComeOutInTheMpeg4Layout()
    {
        uint control = CreateDecoder();
        (uint array, uint picture, uint pixels) = PictureArray();
        var pictures = new List<(uint Stamp, byte Luma)>();
        List<byte[]> units = Encode(6);
        for (int index = 0; index < units.Count; index++)
        {
            Assert.Equal(0, Call(Module, "sceM4vdecDecodeWithWorkPicture", control, AccessUnit(units[index], index), array, 0u));
            Collect(array, picture, pixels, pictures);
        }

        Drain(control, array, picture, pixels, pictures);
        AssertPictures(pictures, 0, units.Count);
    }

    /// <summary>A save state between two I pictures: the load makes an MPEG-4 decoder again, with the configuration the
    /// player sends only once and the reference pictures, so the next units decode right.</summary>
    [FFmpegFact]
    public void ASaveStateKeepsTheCodecAndItsReferences()
    {
        uint control = CreateDecoder();
        (uint array, uint picture, uint pixels) = PictureArray();
        var pictures = new List<(uint Stamp, byte Luma)>();
        List<byte[]> units = Encode(6);
        for (int index = 0; index < units.Count; index++)
        {
            if (index == 3)
            {
                var writer = new SnapshotWriter();
                ((ISnapshotState)Module).SaveState(writer);
                Assert.Equal(0, Call(Module, "sceM4vdecDeleteDecoder", control));
                var reader = new SnapshotReader(writer.Data.ToArray());
                ((ISnapshotState)Module).LoadState(reader);
                Assert.True(reader.AtEnd, $"{reader.Remaining} bytes of the Videodec state were not read back");
            }

            Assert.Equal(0, Call(Module, "sceM4vdecDecodeWithWorkPicture", control, AccessUnit(units[index], index), array, 0u));
            Collect(array, picture, pixels, pictures);
        }

        Assert.Contains(Videodec.CaptureLines(_harness.Emu.Vita), line => line.Contains("MPEG-4 64x64 open", StringComparison.Ordinal));
        Drain(control, array, picture, pixels, pictures);
        AssertPictures(pictures, 0, units.Count);
    }

    /// <summary>The F8 capture tells which codec each decoder is.</summary>
    [Fact]
    public void TheCaptureNamesTheCodec()
    {
        uint control = CreateDecoder(), h264 = _harness.Alloc(12);
        Assert.Equal(0, Call(Module, "sceAvcdecCreateDecoder", Avc, h264, Words(128, 128, 1)));
        string[] lines = Videodec.CaptureLines(_harness.Emu.Vita).ToArray();
        Assert.Contains(lines, line => line.Contains("MPEG-4 64x64 open", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.Contains("H.264 128x128 open", StringComparison.Ordinal));
        Assert.Equal(0, Call(Module, "sceM4vdecDeleteDecoder", control));
        Assert.Contains(Videodec.CaptureLines(_harness.Emu.Vita), line => line.Contains("MPEG-4 64x64 closed", StringComparison.Ordinal));
    }

    private static byte Luma(int picture) => (byte)(40 + picture * 25);

    private static void AssertPictures(List<(uint Stamp, byte Luma)> pictures, int first, int count)
    {
        Assert.Equal(Enumerable.Range(first, count).Select(static index => (uint)(index * 3000)), pictures.Select(static picture => picture.Stamp));
        Assert.All(pictures, static picture => Assert.InRange(picture.Luma, Luma((int)picture.Stamp / 3000) - 4, Luma((int)picture.Stamp / 3000) + 4));
    }

    private static void Collect(uint array, uint picture, uint pixels, List<(uint Stamp, byte Luma)> pictures)
    {
        Assert.Equal(Guard, GuestMemory.R32(picture + PictureBytes));
        Assert.Equal(Guard, GuestMemory.R32(picture + PictureBytes + 4));
        if (GuestMemory.R32(array) == 0)
        {
            return;
        }

        Assert.Equal((uint)Width, GuestMemory.R32(picture + 4 + 16));
        Assert.Equal(0u, GuestMemory.R32(picture + 0x54));
        pictures.Add((GuestMemory.R32(picture + 0x58), GuestMemory.Read<byte>(pixels + Width * Height / 2 + Width / 2)));
    }

    private void Drain(uint control, uint array, uint picture, uint pixels, List<(uint Stamp, byte Luma)> pictures)
    {
        for (int call = 0; call < 4; call++)
        {
            Assert.Equal(0, Call(Module, "sceM4vdecDecodeStopWithWorkPicture", control, array, 0u));
            Collect(array, picture, pixels, pictures);
        }
    }

    private uint Words(params uint[] values)
    {
        uint address = _harness.Alloc((uint)values.Length * 4);
        for (int index = 0; index < values.Length; index++)
        {
            GuestMemory.W32(address + (uint)index * 4, values[index]);
        }

        return address;
    }

    private uint CreateDecoder()
    {
        uint control = _harness.Alloc(12);
        Assert.Equal(0, Call(Module, "sceM4vdecCreateDecoderInternal", Mpeg4, control, Words(Width, Height, 0x38000)));
        return control;
    }

    private uint AccessUnit(byte[] unit, int index)
    {
        uint data = _harness.Alloc((uint)unit.Length);
        unit.CopyTo(GuestMemory.Span(data, unit.Length));
        return Words(0, (uint)index * 3000, 0, 0, data, (uint)unit.Length);
    }

    private (uint Array, uint Picture, uint Pixels) PictureArray()
    {
        uint pixels = _harness.Alloc(Width * Height * 3 / 2), picture = _harness.Alloc(PictureBytes + 8);
        GuestMemory.W32(picture, PictureBytes);
        GuestMemory.W32(picture + 4, PackedYuv);
        GuestMemory.W32(picture + 8, Width);
        GuestMemory.W32(picture + 12, Width);
        GuestMemory.W32(picture + 16, Height);
        GuestMemory.W32(picture + 4 + 0x38, pixels);
        GuestMemory.W32(picture + PictureBytes, Guard);
        GuestMemory.W32(picture + PictureBytes + 4, Guard);
        return (Words(0, 1, Words(picture)), picture, pixels);
    }

    /// <summary>An MPEG-4 Simple Profile stream of flat pictures (one I picture, then P), its configuration in front of the
    /// first unit only, as the player sends it.</summary>
    private static unsafe List<byte[]> Encode(int pictures)
    {
        AVCodec* codec = ffmpeg.avcodec_find_encoder(AVCodecID.AV_CODEC_ID_MPEG4);
        Assert.True(codec != null, "this FFmpeg has no MPEG-4 encoder");
        AVCodecContext* context = ffmpeg.avcodec_alloc_context3(codec);
        context->width = Width;
        context->height = Height;
        context->pix_fmt = AVPixelFormat.AV_PIX_FMT_YUV420P;
        context->time_base = new AVRational { num = 1, den = 30 };
        context->bit_rate = 1_000_000;
        context->gop_size = 100;
        context->max_b_frames = 0;
        context->flags |= ffmpeg.AV_CODEC_FLAG_GLOBAL_HEADER;
        Assert.Equal(0, ffmpeg.avcodec_open2(context, codec, null));
        byte[] configuration = new Span<byte>(context->extradata, context->extradata_size).ToArray();
        AVFrame* frame = ffmpeg.av_frame_alloc();
        AVPacket* packet = ffmpeg.av_packet_alloc();
        var units = new List<byte[]>();
        for (int index = 0; index <= pictures; index++)
        {
            if (index < pictures)
            {
                frame->width = Width;
                frame->height = Height;
                frame->format = (int)AVPixelFormat.AV_PIX_FMT_YUV420P;
                frame->pts = index;
                Assert.Equal(0, ffmpeg.av_frame_get_buffer(frame, 0));
                new Span<byte>(frame->data[0], frame->linesize[0] * Height).Fill(Luma(index));
                new Span<byte>(frame->data[1], frame->linesize[1] * Height / 2).Fill(128);
                new Span<byte>(frame->data[2], frame->linesize[2] * Height / 2).Fill(128);
                Assert.Equal(0, ffmpeg.avcodec_send_frame(context, frame));
                ffmpeg.av_frame_unref(frame);
            }
            else
            {
                ffmpeg.avcodec_send_frame(context, null);
            }

            while (ffmpeg.avcodec_receive_packet(context, packet) == 0)
            {
                units.Add(new Span<byte>(packet->data, packet->size).ToArray());
                ffmpeg.av_packet_unref(packet);
            }
        }

        ffmpeg.av_packet_free(&packet);
        ffmpeg.av_frame_free(&frame);
        ffmpeg.avcodec_free_context(&context);
        Assert.Equal(pictures, units.Count);
        units[0] = [.. configuration, .. units[0]];
        return units;
    }
}
