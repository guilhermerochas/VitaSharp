using FFmpeg.AutoGen;
using VitaSharp.Core.Media;

namespace VitaSharp.Tests;

public unsafe class H264EncoderTests
{
    private static readonly byte[] s_sps = [0x67, 0x42, 0xC0, 0x1E, 0x8C, 0x68, 0x0A, 0x03, 0xDA, 0x01, 0xE1, 0x10, 0x8D, 0x40];
    private static readonly byte[] s_pps = [0x68, 0xCE, 0x3C, 0x80];

    [Fact]
    public void ParameterSetsFromAnnexB()
    {
        byte[] extra = [0, 0, 0, 1, .. s_sps, 0, 0, 0, 1, .. s_pps];
        (byte[] Sps, byte[] Pps)? ps = H264Encoder.ParseParameterSets(extra);
        Assert.NotNull(ps);
        Assert.Equal(s_sps, ps.Value.Sps);
        Assert.Equal(s_pps, ps.Value.Pps);
    }

    [Fact]
    public void ParameterSetsFromAvcC()
    {
        byte[] extra = [1, 0x42, 0xC0, 0x1E, 0xFF, 0xE1, 0, (byte)s_sps.Length, .. s_sps, 1, 0, (byte)s_pps.Length, .. s_pps];
        (byte[] Sps, byte[] Pps)? ps = H264Encoder.ParseParameterSets(extra);
        Assert.NotNull(ps);
        Assert.Equal(s_sps, ps.Value.Sps);
        Assert.Equal(s_pps, ps.Value.Pps);
    }

    [Fact]
    public void ParameterSetsNeedBoth()
    {
        Assert.Null(H264Encoder.ParseParameterSets([0, 0, 0, 1, .. s_sps]));
        Assert.Null(H264Encoder.ParseParameterSets([]));
    }

    /// <summary>The software H.264 encoders of the loaded FFmpeg (libopenh264, libx264 in GPL builds such as
    /// Homebrew's, ...); hardware and hybrid ones (h264_mf: whatever Media Foundation transform the machine has,
    /// asynchronous) depend on the machine and are left out.</summary>
    private static List<string> SoftwareH264Encoders()
    {
        var names = new List<string>();
        void* opaque = null;
        for (AVCodec* codec = ffmpeg.av_codec_iterate(&opaque); codec != null; codec = ffmpeg.av_codec_iterate(&opaque))
        {
            if (codec->id == AVCodecID.AV_CODEC_ID_H264 && ffmpeg.av_codec_is_encoder(codec) != 0
                && (codec->capabilities & (ffmpeg.AV_CODEC_CAP_HARDWARE | ffmpeg.AV_CODEC_CAP_HYBRID)) == 0)
            {
                names.Add(System.Runtime.InteropServices.Marshal.PtrToStringAnsi((IntPtr)codec->name) ?? "?");
            }
        }

        return names;
    }

    /// <summary>SceAvcenc's contract on every software H.264 encoder FFmpeg has: each encode call gives back that
    /// picture's access unit at once, the first one a key picture with its parameter sets. libx264's default lookahead
    /// held the pictures back (0 bytes out on macOS CI, where Homebrew's FFmpeg picks libx264).</summary>
    [Fact]
    public void EverySoftwareEncoderGivesEachPictureBackAtOnce()
    {
        if (!FFmpegRequirement.CanRun())
        {
            return;
        }

        List<string> encoders = SoftwareH264Encoders();
        Assert.NotEmpty(encoders);
        const int Width = 64;
        const int Height = 48;
        byte[] luma = new byte[Width * Height];
        byte[] chroma = new byte[Width * Height / 4];
        foreach (string name in encoders)
        {
            using var encoder = H264Encoder.TryCreate(Width, Height, 30, 3_000_000, 30, [name]);
            if (encoder == null)
            {
                continue; // an encoder that does not open here (e.g. a missing system library)
            }

            for (int picture = 0; picture < 5; picture++)
            {
                Array.Fill(luma, (byte)(0x40 + picture * 16));
                Array.Fill(chroma, (byte)0x80);
                List<(byte[] Data, bool Key)> units = encoder.Encode(luma, Width, chroma, chroma, Width / 2);
                Assert.True(units.Count == 1, $"{name}: picture {picture} gave {units.Count} access units");
                Assert.NotEmpty(units[0].Data);
                if (picture == 0)
                {
                    Assert.True(units[0].Key, $"{name}: the first picture is not a key picture");
                    List<(int Offset, int Length)> nals = H264Encoder.SplitNals(units[0].Data);
                    Assert.Contains(nals, n => (units[0].Data[n.Offset] & 0x1F) == 7);
                }
            }
        }
    }
}
