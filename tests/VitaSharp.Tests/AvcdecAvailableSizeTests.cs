using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Media;
using VitaSharp.Core.Memory;
using VitaSharp.Core.SaveState;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// sceAvcdecDecodeAvailableSize against SceAvcodec and SceCodecEngineWrapper 3.74: the free bytes of the decoder's stream
/// buffer less 0x400. The library's largest picture sets that buffer (0x80000, 0x100000 or 0x200000), and the answer is at
/// most 0xA8C00, or width * height * 3 / 4 for a decoder above 1280x720. Then the ways a player uses the number: one unit
/// per call, units for as long as they fit, and a wait until the next one fits.
/// </summary>
[Collection("guest")]
public sealed class AvcdecAvailableSizeTests : IDisposable
{
    private const int InvalidParam = unchecked((int)0x80620002), InvalidPointer = unchecked((int)0x80620009);
    private const uint Avc = 0x1001;
    private const int PictureWidth = 64, PictureHeight = 64;
    private const int SmallBufferFree = 0x7FC00, UsualLimit = 0xA8C00;

    private readonly HleHarness _harness;
    private readonly IVideoDecoderBackend _oldBackend = VideoDecoders.Backend;

    public AvcdecAvailableSizeTests(GuestMemoryFixture fixture)
    {
        _harness = new HleHarness(fixture, "avcavail");
        VideoDecoders.Backend = new PicturePerUnitBackend();
    }

    private Videodec Module => _harness.Module<Videodec>();

    public void Dispose()
    {
        VideoDecoders.Backend = _oldBackend;
        _harness.Dispose();
    }

    /// <summary>A decoder that gives one picture for each unit, in the same call.</summary>
    private sealed class PicturePerUnitBackend : IVideoDecoderBackend
    {
        public string Name => "picture-per-unit";

        public IVideoDecoder? CreateH264(VideoDecoderOptions options) => new PicturePerUnitDecoder();
    }

    private sealed class PicturePerUnitDecoder : IVideoDecoder
    {
        private readonly Queue<DecodedPicture> _ready = new();

        public string Name => "picture-per-unit";

        public bool IsHardware => false;

        public void Send(ReadOnlySpan<byte> accessUnit, long pts) => _ready.Enqueue(new DecodedPicture
        {
            Width = PictureWidth,
            Height = PictureHeight,
            Pts = pts,
            Y = new byte[PictureWidth * PictureHeight],
            U = new byte[PictureWidth * PictureHeight / 4],
            V = new byte[PictureWidth * PictureHeight / 4],
        });

        public void Flush()
        {
        }

        public void Reset() => _ready.Clear();

        public DecodedPicture? Take() => _ready.Count > 0 ? _ready.Dequeue() : null;

        public void Recycle(DecodedPicture picture)
        {
        }

        public void Dispose()
        {
        }
    }

    private uint Words(params uint[] values)
    {
        uint address = _harness.Alloc((uint)values.Length * 4);
        for (int i = 0; i < values.Length; i++)
        {
            GuestMemory.W32(address + (uint)i * 4, values[i]);
        }

        return address;
    }

    private void InitLibrary(uint width, uint height, uint references)
        => Assert.Equal(0, Call(Module, "sceVideodecInitLibrary", Avc, Words(0x14, width, height, references, 1)));

    private uint CreateDecoder(uint width, uint height, uint references)
    {
        uint control = _harness.Alloc(12);
        Assert.Equal(0, Call(Module, "sceAvcdecCreateDecoder", Avc, control, Words(width, height, references)));
        return control;
    }

    private int Available(uint control) => Call(Module, "sceAvcdecDecodeAvailableSize", control);

    /// <summary>A picture array for one picture; its buffer holds the decoder's 64x64 pictures.</summary>
    private uint PictureArray()
    {
        uint picture = _harness.Alloc(0x64);
        GuestMemory.W32(picture, 0x64);
        GuestMemory.W32(picture + 4, 0x10); // YUV420 raster
        GuestMemory.W32(picture + 8, PictureWidth);
        GuestMemory.W32(picture + 12, PictureWidth);
        GuestMemory.W32(picture + 16, PictureHeight);
        GuestMemory.W32(picture + 4 + 0x38, _harness.Alloc(PictureWidth * PictureHeight * 3 / 2));
        return Words(0, 1, Words(picture));
    }

    private uint Unit(uint data, uint size, uint pts) => Words(0, pts, 0, pts, data, size);

    /// <summary>Decodes one unit and returns how many pictures came out.</summary>
    private uint Decode(uint control, uint unit, uint array)
    {
        Assert.Equal(0, Call(Module, "sceAvcdecDecode", control, unit, array));
        return GuestMemory.R32(array);
    }

    [Theory]
    [InlineData(960u, 544u, 4u, 0xA8C00)]
    [InlineData(480u, 272u, 3u, 0x7FC00)]
    [InlineData(1280u, 720u, 3u, 0xA8C00)]
    [InlineData(1280u, 720u, 6u, 0xA8C00)] // the largest buffer, the same limit
    [InlineData(64u, 64u, 1u, 0x7FC00)] // the smallest picture
    [InlineData(1920u, 1088u, 3u, 0x17E800)] // the largest picture
    [InlineData(1360u, 768u, 3u, 0xBF400)] // just above 1280x720: the limit follows the picture
    [InlineData(352u, 576u, 6u, 0x7FC00)] // the last picture and reference count of the smallest buffer
    [InlineData(352u, 576u, 7u, 0xA8C00)]
    [InlineData(368u, 576u, 1u, 0xA8C00)]
    public void TheSizeIsTheConsoles(uint width, uint height, uint references, int expected)
    {
        InitLibrary(width, height, references);
        Assert.Equal(expected, Available(CreateDecoder(width, height, references)));
    }

    /// <summary>The buffer belongs to the library: a small decoder in a library set up for larger pictures has its room.
    /// After the library ends nothing of it is left for the next one.</summary>
    [Theory]
    [InlineData("sceVideodecInitLibrary")]
    [InlineData("sceVideodecInitLibraryWithUnmapMem")]
    [InlineData("sceVideodecInitLibraryInternal")]
    [InlineData("sceVideodecInitLibraryWithUnmapMemInternal")]
    public void TheLibrarysLargestPictureSetsTheBuffer(string function)
    {
        uint library = Words(0x14, 960, 544, 4, 1);
        int result = function.Contains("UnmapMem", StringComparison.Ordinal)
            ? Call(Module, function, Avc, library, _harness.Alloc(16))
            : Call(Module, function, Avc, library);
        Assert.Equal(0, result);
        uint control = CreateDecoder(480, 272, 3);
        Assert.Equal(UsualLimit, Available(control));
        Assert.Equal(0, Call(Module, "sceAvcdecDeleteDecoder", control));
        Assert.Equal(0, Call(Module, "sceVideodecTermLibrary", Avc));

        InitLibrary(480, 272, 3);
        Assert.Equal(SmallBufferFree, Available(CreateDecoder(480, 272, 3)));
    }

    /// <summary>A unit is decoded within its call, so the whole buffer is free again after it, after a stop and a flush,
    /// and in a decoder made anew.</summary>
    [Fact]
    public void TheRoomIsBackAfterDecodingStoppingAndStartingAgain()
    {
        InitLibrary(960, 544, 4);
        uint control = CreateDecoder(960, 544, 4), array = PictureArray(), data = _harness.Alloc(0x1000);
        Assert.Equal(UsualLimit, Available(control));
        for (uint pass = 0; pass < 2; pass++)
        {
            for (uint index = 0; index < 3; index++)
            {
                Assert.Equal(1u, Decode(control, Unit(data, 0x1000, index * 3000), array));
                Assert.Equal(UsualLimit, Available(control));
            }

            Assert.Equal(0, Call(Module, "sceAvcdecDecodeStop", control, array));
            Assert.Equal(UsualLimit, Available(control));
            Assert.Equal(0, Call(Module, "sceAvcdecDecodeFlush", control));
            Assert.Equal(UsualLimit, Available(control));
        }

        Assert.Equal(0, Call(Module, "sceAvcdecDeleteDecoder", control));
        Assert.Equal(UsualLimit, Available(CreateDecoder(960, 544, 4)));
    }

    [Fact]
    public void ASaveStateKeepsTheLibrarysBuffer()
    {
        InitLibrary(960, 544, 4);
        uint control = CreateDecoder(480, 272, 3);
        var writer = new SnapshotWriter();
        ((ISnapshotState)Module).SaveState(writer);
        Assert.Equal(0, Call(Module, "sceVideodecTermLibrary", Avc));
        var reader = new SnapshotReader(writer.Data.ToArray());
        ((ISnapshotState)Module).LoadState(reader);
        Assert.True(reader.AtEnd, $"{reader.Remaining} bytes of the Videodec state were not read back");
        Assert.Equal(UsualLimit, Available(control));
    }

    /// <summary>The F8 capture's decoder line says the number the game is given.</summary>
    [Fact]
    public void TheCaptureTellsTheRoomForUnits()
    {
        InitLibrary(960, 544, 4);
        uint control = CreateDecoder(960, 544, 4);
        AssertCaptureLine("960x544 open");
        Assert.Equal(0, Call(Module, "sceAvcdecDeleteDecoder", control));
        AssertCaptureLine("960x544 closed");
    }

    private void AssertCaptureLine(string decoder)
        => Assert.Contains(Videodec.CaptureLines(_harness.Emu.Vita), line => line.Contains(decoder, StringComparison.Ordinal)
            && line.Contains("room for units 0xA8C00,", StringComparison.Ordinal));

    // ---- what must not change
    [Fact]
    public void NoControlBlockAndNoDecoderAreRefused()
    {
        InitLibrary(960, 544, 4);
        Assert.Equal(InvalidPointer, Available(0));
        Assert.Equal(InvalidParam, Available(_harness.Alloc(12))); // handle 0
        Assert.Equal(InvalidParam, Available(Words(0x77, 0, 0))); // never created
        uint control = CreateDecoder(960, 544, 4);
        Assert.Equal(0, Call(Module, "sceAvcdecDeleteDecoder", control));
        Assert.Equal(InvalidParam, Available(control));
    }

    /// <summary>A player that sends one unit per call, when it fits: every picture comes out.</summary>
    [Theory]
    [InlineData(480u, 272u)]
    [InlineData(960u, 544u)]
    [InlineData(1280u, 720u)]
    public void APlayerThatSendsOneUnitPerCallGetsEveryPicture(uint width, uint height)
    {
        const uint UnitBytes = 0x8000, Units = 30;
        InitLibrary(width, height, 3);
        uint control = CreateDecoder(width, height, 3), array = PictureArray(), data = _harness.Alloc(UnitBytes);
        uint pictures = 0;
        for (uint index = 0; index < Units; index++)
        {
            Assert.True(Available(control) >= UnitBytes, $"no room for unit {index}");
            pictures += Decode(control, Unit(data, UnitBytes, index * 3000), array);
        }

        Assert.Equal(Units, pictures);
    }

    /// <summary>A player that fills the decoder: it reads the room once, sends the units that fit in it, then asks again.
    /// The movie is several times the limit, so it ends only if the room comes back.</summary>
    [Theory]
    [InlineData(480u, 272u)]
    [InlineData(960u, 544u)]
    public void APlayerThatFillsUpToTheLimitReachesTheEnd(uint width, uint height)
    {
        const uint UnitBytes = 0x10000, Units = 40;
        InitLibrary(width, height, 3);
        uint control = CreateDecoder(width, height, 3), array = PictureArray(), data = _harness.Alloc(UnitBytes);
        uint sent = 0, pictures = 0;
        while (sent < Units)
        {
            int room = Available(control);
            Assert.True(room >= UnitBytes, $"stuck after {sent} units, room {room}");
            while (sent < Units && room >= UnitBytes)
            {
                pictures += Decode(control, Unit(data, UnitBytes, sent * 3000), array);
                room -= (int)UnitBytes;
                sent++;
            }
        }

        Assert.Equal(Units, pictures);
    }

    /// <summary>A player that sends units and takes pictures apart (DecodeAu, DecodeGetPicture) and waits until the next
    /// unit fits: the wait ends.</summary>
    [Fact]
    public void APlayerThatWaitsForRoomGoesOn()
    {
        const uint UnitBytes = 0x20000, Units = 20, MostPolls = 8;
        InitLibrary(960, 544, 3);
        uint control = CreateDecoder(960, 544, 3), array = PictureArray(), data = _harness.Alloc(UnitBytes);
        uint pictures = 0;
        for (uint index = 0; index < Units; index++)
        {
            uint polls = 0;
            while (Available(control) < UnitBytes)
            {
                polls++;
                Assert.True(polls < MostPolls, $"the room never came back for unit {index}");
                pictures += TakePicture(control, array);
            }

            Assert.Equal(0, Call(Module, "sceAvcdecDecodeAuInternal", control, Unit(data, UnitBytes, index * 3000), 0u));
            pictures += TakePicture(control, array);
        }

        Assert.Equal(Units, pictures);
    }

    private uint TakePicture(uint control, uint array)
    {
        Assert.Equal(0, Call(Module, "sceAvcdecDecodeGetPictureInternal", control, array, 0u));
        return GuestMemory.R32(array);
    }
}
