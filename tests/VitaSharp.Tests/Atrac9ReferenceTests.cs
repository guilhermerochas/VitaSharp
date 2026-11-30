using System.Buffers.Binary;
using VitaSharp.Core.Media;
using Xunit.Abstractions;

namespace VitaSharp.Tests;

/// <summary>
/// Our ATRAC9 decoder (a LibAtrac9 port) against an independent one, FFmpeg's atrac9dec.c, on synthetic streams: the
/// superframes are random bits under a valid configuration (no game audio), so every coding path the bits reach
/// (band counts, scale-factor modes, Huffman and fixed-length spectra, stereo, band extension) is decoded by both and
/// compared within the MDCT rounding bound documented on <see cref="Atrac9Reference"/>. Needs FFmpeg with its ATRAC9
/// decoder (the build downloads it next to the tests); skipped otherwise.
/// </summary>
public sealed class Atrac9ReferenceTests(ITestOutputHelper output)
{
    /// <summary>The 4-byte configuration: sync 0xFE, sample-rate index (4 bits), channel configuration (3), a zero
    /// bit, frame bytes - 1 (11), superframe index (2: 1 &lt;&lt; it frames), 3 zero bits.</summary>
    private static byte[] Config(int sampleRateIndex, int channelConfig, int frameBytes, int superframeIndex)
    {
        uint bits = (0xFEu << 24) | ((uint)sampleRateIndex << 20) | ((uint)channelConfig << 17) | ((uint)(frameBytes - 1) << 5) | ((uint)superframeIndex << 3);
        var config = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(config, bits);
        return config;
    }

    public static TheoryData<int, int, int, int> Configs => new()
    {
        // one frame per superframe (the random frame then starts where the header bits below are set): 48 kHz stereo
        // and mono, 12 kHz mono, 24 kHz mono
        { 7, 2, 64, 0 },
        { 7, 0, 64, 0 },
        { 1, 0, 32, 0 },
        { 4, 0, 48, 0 },
    };

    [Theory]
    [MemberData(nameof(Configs))]
    public void RandomSuperframesDecodeLikeFfmpeg(int sampleRateIndex, int channelConfig, int frameBytes, int superframeIndex)
    {
        if (!Atrac9Reference.Available)
        {
            output.WriteLine("SKIP: FFmpeg with its atrac9 decoder is not available (VITASHARP_FFMPEG / build/FFmpeg.targets)");
            return;
        }

        byte[] config = Config(sampleRateIndex, channelConfig, frameBytes, superframeIndex);
        using Atrac9Reference reference = Atrac9Reference.Create(config) ?? throw new InvalidOperationException("FFmpeg refused the configuration");
        var random = new Random(9 + sampleRateIndex * 31 + channelConfig);
        var superframe = new byte[reference.Config.SuperframeBytes];
        int compared = 0;
        int refusedOurs = 0;
        int refusedFfmpeg = 0;
        double worstMax = 0;
        double worstRms = 0;
        for (int i = 0; i < 400; i++)
        {
            random.NextBytes(superframe);
            // the block header: "first in superframe" (0) and "reuse band parameters" (0), as every first frame has
            superframe[0] &= 0x3F;
            Atrac9BlockDiff diff = reference.Compare(i, superframe);
            if (diff.Status.StartsWith("ours", StringComparison.Ordinal))
            {
                refusedOurs++;
                continue;
            }

            if (diff.Status != "ok")
            {
                refusedFfmpeg++;
                continue;
            }

            compared++;
            worstMax = Math.Max(worstMax, diff.MaxError);
            worstRms = Math.Max(worstRms, diff.RmsError);
            Assert.True(Atrac9Reference.WithinTolerance(diff), $"superframe {i}: max {diff.MaxError:F2} LSB, rms {diff.RmsError:F3} LSB");
        }

        output.WriteLine($"compared {compared}, refused by ours {refusedOurs}, by FFmpeg {refusedFfmpeg}; worst max {worstMax:F2} LSB, worst rms {worstRms:F3} LSB");
        Assert.True(compared >= 20, $"only {compared} of 400 random superframes decoded both ways");
    }

    [Fact]
    public void ParsesTheAt9Container()
    {
        byte[] config = Config(7, 2, 64, 2);
        byte[] file = At9(config, new byte[256 * 3]);

        At9File? at9 = At9File.Parse(file);

        Assert.NotNull(at9);
        Assert.Equal(config, at9.Config);
        Assert.Equal(256 * 3, at9.DataLength);
        Assert.Equal(file.Length - 256 * 3, at9.DataOffset);
        Assert.Null(At9File.Parse("RIFF\0\0\0\0WAVEdata\0\0\0\0"u8));
    }

    /// <summary>A minimal .at9: RIFF/WAVE, the 52-byte WAVEFORMATEXTENSIBLE with the ATRAC9 GUID, a fact chunk, data.</summary>
    internal static byte[] At9(byte[] config, byte[] data)
    {
        var fmt = new byte[52];
        BinaryPrimitives.WriteUInt16LittleEndian(fmt, 0xFFFE);
        BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(16), 34);
        new Guid("47E142D2-36BA-4D8D-88FC-61654F8C836C").TryWriteBytes(fmt.AsSpan(24));
        BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(40), 2);
        config.CopyTo(fmt, 44);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(0);
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(fmt.Length);
        writer.Write(fmt);
        writer.Write("fact"u8);
        writer.Write(4);
        writer.Write(0);
        writer.Write("data"u8);
        writer.Write(data.Length);
        writer.Write(data);
        return stream.ToArray();
    }
}
