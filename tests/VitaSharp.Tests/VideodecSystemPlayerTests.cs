using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// SceAvcdec as the system's own movie player drives it (the calls of the Videos application, our code and stream): the
/// library-wide modes set before any decoder exists, then units fed and pictures taken with a work picture. The
/// contract is SceAvcodec's (os0:bootimage 3.74): the mode calls name a codec type (0x1001), not a decoder, and the
/// calls with a work picture take the output array first and the work array last.
/// </summary>
[Collection("guest")]
public sealed class VideodecSystemPlayerTests(GuestMemoryFixture fx) : IDisposable
{
    private const int InvalidParam = unchecked((int)0x80620002), InvalidPointer = unchecked((int)0x80620009);
    private const uint Avc = 0x1001, Mpeg4 = 0x1002;
    private const int Width = VideoDecoderTests.W, Height = VideoDecoderTests.H;
    private const uint PackedYuv = 0x20, PictureBytes = 0x64, PictureShownFlag = 0x59;

    private readonly HleHarness _harness = new(fx, "videodecsys");
    private Videodec Module => _harness.Module<Videodec>();

    public void Dispose() => _harness.Dispose();

    /// <summary>The player's first calls: both come before the library is initialized and before any decoder.</summary>
    [Fact]
    public void ThePlayerSetsTheModesOfTheCodecTypeBeforeAnyDecoderExists()
    {
        Assert.Equal(0, Call(Module, "SetConfig", (int)Avc, 2));
        Assert.Equal(0, Call(Module, "SetDecodeMode", Avc, 0x80));
        Assert.Equal(0, Call(Module, "SetDecodeMode", Avc, 0));
    }

    [Theory]
    [InlineData("SetDecodeMode", Avc, 0x80, 0)]
    [InlineData("SetDecodeMode", Avc, 1, InvalidParam)]
    [InlineData("SetDecodeMode", Avc, 0x100, InvalidParam)]
    [InlineData("SetDecodeMode", Mpeg4, 0x80, InvalidParam)]
    [InlineData("SetDecodeMode", 0u, 0x80, InvalidParam)]
    [InlineData("sceAvcdecSetDecodeModeInternal", Avc, 0x8E, 0)]
    [InlineData("sceAvcdecSetDecodeModeInternal", Avc, 0x10, InvalidParam)]
    [InlineData("sceAvcdecSetDecodeModeInternal", Mpeg4, 2, 0)]
    [InlineData("sceAvcdecSetDecodeModeInternal", Mpeg4, 3, InvalidParam)]
    [InlineData("sceAvcdecSetDecodeModeInternal", 0x1003u, 0, InvalidParam)]
    [InlineData("SetInterlacedStreamMode", Avc, 1, 0)]
    [InlineData("SetInterlacedStreamMode", Avc, 2, InvalidParam)]
    [InlineData("SetRecoveryPointSeiMode", Avc, 1, 0)]
    [InlineData("SetRecoveryPointSeiMode", Mpeg4, 1, InvalidParam)]
    [InlineData("SetRecoveryPointSeiModeUser", Avc, 1, 0)]
    [InlineData("SetRecoveryPointSeiModeUser", Avc, 2, InvalidParam)]
    [InlineData("SetLowDelayMode", Avc, 6, 0)]
    [InlineData("SetLowDelayMode", Avc, 1, InvalidParam)]
    [InlineData("SetLowDelayModeNongameapp", Avc, 2, 0)]
    public void EachLibraryWideModeChecksTheCodecTypeAndItsBits(string function, uint codecType, int mode, int expected)
    {
        Assert.Equal(expected, Call(Module, function, codecType, mode));
    }

    /// <summary>Neighbour: the trick mode belongs to one decoder, so it still takes the control block.</summary>
    [Fact]
    public void TheTrickModeStillBelongsToOneDecoder()
    {
        uint ctrl = CreateDecoder();
        Assert.Equal(0, Call(Module, "SetTrickMode", ctrl, 2));
        Assert.Equal(InvalidPointer, Call(Module, "SetTrickMode", 0u, 2));
        Assert.Equal(0, Call(Module, "sceAvcdecDeleteDecoder", ctrl));
        Assert.Equal(InvalidParam, Call(Module, "SetTrickMode", ctrl, 2));
    }

    /// <summary>The player's loop: a unit in, then the picture with the output array second and the work array third.
    /// The picture lands in the output, says it is to be shown, and the work array is never written.</summary>
    [FFmpegFact]
    public void ThePicturesGoToTheOutputArrayNotToTheWorkArray()
    {
        uint ctrl = CreateDecoder();
        (uint output, uint picture, uint pixels) = PictureArray();
        (uint work, _, uint workPixels) = PictureArray();
        uint timeout = _harness.Word(4000);
        var stamps = new List<uint>();
        List<(byte[] Au, byte[] Y, byte[] U, byte[] V)> stream = VideoDecoderTests.Stream(3);
        for (int index = 0; index < stream.Count; index++)
        {
            Assert.Equal(0, Call(Module, "DecodeAu", ctrl, AccessUnit(stream[index].Au, (uint)(index * 3000)), timeout));
            GuestMemory.Write(picture + PictureShownFlag, (byte)0);
            Assert.Equal(0, Call(Module, "DecodeGetPictureWithWork", ctrl, output, work, timeout));
            Collect();
        }

        for (int call = 0; call < 4; call++)
        {
            GuestMemory.Write(picture + PictureShownFlag, (byte)1);
            Assert.Equal(0, Call(Module, "DecodeStopWithWork", ctrl, output, work));
            Collect();
        }

        Assert.Equal([0u, 3000u, 6000u], stamps);
        Assert.Equal(0u, GuestMemory.R32(work));
        Assert.True(GuestMemory.ReadSpan(workPixels, Width * Height).IndexOfAnyExcept((byte)0) < 0);

        void Collect()
        {
            if (GuestMemory.R32(output) == 0)
            {
                return;
            }

            uint stamp = GuestMemory.R32(picture + 0x60);
            Assert.Equal(1, GuestMemory.Read<byte>(picture + PictureShownFlag) & 1);
            Assert.Equal(stream[(int)stamp / 3000].Y, GuestMemory.ReadSpan(pixels, Width * Height).ToArray());
            stamps.Add(stamp);
        }
    }

    [FFmpegTheory]
    [InlineData("DecodeWithWork")]
    [InlineData("DecodeWithWorkUser")]
    [InlineData("M4vDecodeWithWork")]
    [InlineData("DecodeNalAuWithWork")]
    [InlineData("DecodeNalAuWithWorkUser")]
    public void EveryDecodeWithAWorkPictureFillsTheThirdArgument(string function)
    {
        uint ctrl = CreateDecoder();
        (uint output, _, uint pixels) = PictureArray();
        (uint work, _, _) = PictureArray();
        (byte[] unit, byte[] luma, _, _) = VideoDecoderTests.Stream(1)[0];
        Assert.Equal(0, Call(Module, function, ctrl, AccessUnit(unit, 0), output, work));
        string stop = function.StartsWith("M4v", StringComparison.Ordinal) ? "M4vDecodeStopWithWork" : "DecodeStopWithWork";
        if (GuestMemory.R32(output) == 0)
        {
            Assert.Equal(0, Call(Module, stop, ctrl, output, work));
        }

        Assert.Equal(1u, GuestMemory.R32(output));
        Assert.Equal(0u, GuestMemory.R32(work));
        Assert.Equal(luma, GuestMemory.ReadSpan(pixels, Width * Height).ToArray());
    }

    /// <summary>Neighbour: the games' decode call keeps the picture structure as it was outside the documented fields.</summary>
    [FFmpegFact]
    public void TheGamesDecodeCallDoesNotTouchTheShownFlag()
    {
        uint ctrl = CreateDecoder();
        (uint output, uint picture, _) = PictureArray();
        GuestMemory.Write(picture + PictureShownFlag, (byte)0xA4);
        Assert.Equal(0, Call(Module, "sceAvcdecDecode", ctrl, AccessUnit(VideoDecoderTests.Stream(1)[0].Au, 0), output));
        if (GuestMemory.R32(output) == 0)
        {
            Assert.Equal(0, Call(Module, "sceAvcdecDecodeStop", ctrl, output));
        }

        Assert.Equal(1u, GuestMemory.R32(output));
        Assert.Equal(0xA4, GuestMemory.Read<byte>(picture + PictureShownFlag));
    }

    /// <summary>The F8 capture says which set-up call a player was refused: no decoder line exists at that point.</summary>
    [Fact]
    public void TheCaptureNamesTheLastRefusedSetupCall()
    {
        Assert.DoesNotContain(Videodec.CaptureLines(_harness.Emu.Vita), line => line.Contains("refused", StringComparison.Ordinal));
        Assert.Equal(InvalidParam, Call(Module, "SetDecodeMode", Avc, 1));
        Assert.Contains(Videodec.CaptureLines(_harness.Emu.Vita), line => line.Contains("sceAvcdecSetDecodeMode(0x1001, 0x1) refused: 0x80620002", StringComparison.Ordinal));
    }

    private uint CreateDecoder()
    {
        uint query = _harness.Alloc(12);
        GuestMemory.W32(query, Width);
        GuestMemory.W32(query + 4, Height);
        GuestMemory.W32(query + 8, 4);
        uint ctrl = _harness.Alloc(12);
        Assert.Equal(0, Call(Module, "sceAvcdecCreateDecoder", Avc, ctrl, query));
        return ctrl;
    }

    private (uint Array, uint Picture, uint Pixels) PictureArray()
    {
        uint pixels = _harness.Alloc(Width * Height * 3 / 2), picture = _harness.Alloc(PictureBytes);
        uint list = _harness.Alloc(4), array = _harness.Alloc(12);
        GuestMemory.W32(picture, PictureBytes);
        GuestMemory.W32(picture + 4, PackedYuv);
        GuestMemory.W32(picture + 8, Width);
        GuestMemory.W32(picture + 12, Width);
        GuestMemory.W32(picture + 16, Height);
        GuestMemory.W32(picture + 4 + 0x38, pixels);
        GuestMemory.W32(list, picture);
        GuestMemory.W32(array + 4, 1);
        GuestMemory.W32(array + 8, list);
        return (array, picture, pixels);
    }

    private uint AccessUnit(byte[] unit, uint stamp)
    {
        uint data = _harness.Alloc((uint)unit.Length), accessUnit = _harness.Alloc(0x30);
        unit.CopyTo(GuestMemory.Span(data, unit.Length));
        GuestMemory.W32(accessUnit + 4, stamp);
        GuestMemory.W32(accessUnit + 16, data);
        GuestMemory.W32(accessUnit + 20, (uint)unit.Length);
        return accessUnit;
    }
}

/// <summary>A theory that needs FFmpeg (as <see cref="FFmpegFactAttribute"/>).</summary>
public sealed class FFmpegTheoryAttribute : TheoryAttribute
{
    public FFmpegTheoryAttribute()
    {
        Skip = new FFmpegFactAttribute().Skip;
    }
}
