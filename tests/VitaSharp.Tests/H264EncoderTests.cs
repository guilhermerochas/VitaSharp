using VitaSharp.Core.Media;

namespace VitaSharp.Tests;

public class H264EncoderTests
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

    private const int Width = 64;
    private const int Height = 48;

    /// <summary>SceAvcenc's contract on every encoder the emulator can pick (<see cref="H264Encoder.EncoderCandidates"/>,
    /// each alone): each encode call gives back that picture's access unit at once, the first one a key picture with
    /// its parameter sets. libx264's default lookahead held the pictures back (0 bytes out on macOS CI, where
    /// Homebrew's FFmpeg has libx264 as its default H.264 encoder). Encoders the emulator never picks (asynchronous
    /// hardware ones such as h264_videotoolbox, which has no hardware capability flag) are not part of the contract.</summary>
    [Fact]
    public void EveryCandidateEncoderGivesEachPictureBackAtOnce()
    {
        if (!FFmpegRequirement.CanRun())
        {
            return;
        }

        int opened = 0;
        foreach (string name in H264Encoder.EncoderCandidates)
        {
            using var encoder = H264Encoder.TryCreate(Width, Height, 30, 3_000_000, 30, [name]);
            if (encoder == null)
            {
                continue; // a candidate this FFmpeg build does not have
            }

            opened++;
            AssertEachPictureComesBackAtOnce(encoder);
        }

        Assert.True(opened > 0, "no candidate H.264 encoder opens in this FFmpeg");
    }

    /// <summary>The encoder SceAvcenc gets is the first candidate that opens, so the contract test above covers it.</summary>
    [Fact]
    public void TheEmulatorPicksTheFirstCandidateThatOpens()
    {
        if (!FFmpegRequirement.CanRun())
        {
            return;
        }

        using var chosen = H264Encoder.TryCreate(Width, Height, 30, 3_000_000, 30);
        Assert.NotNull(chosen);
        string? firstThatOpens = null;
        foreach (string name in H264Encoder.EncoderCandidates)
        {
            using var candidate = H264Encoder.TryCreate(Width, Height, 30, 3_000_000, 30, [name]);
            if (candidate != null)
            {
                firstThatOpens = candidate.Name;
                break;
            }
        }

        Assert.Equal(firstThatOpens, chosen.Name);
        AssertEachPictureComesBackAtOnce(chosen);
    }

    private static void AssertEachPictureComesBackAtOnce(H264Encoder encoder)
    {
        byte[] luma = new byte[Width * Height];
        byte[] chroma = new byte[Width * Height / 4];
        for (int picture = 0; picture < 5; picture++)
        {
            Array.Fill(luma, (byte)(0x40 + picture * 16));
            Array.Fill(chroma, (byte)0x80);
            List<(byte[] Data, bool Key)> units = encoder.Encode(luma, Width, chroma, chroma, Width / 2);
            Assert.True(units.Count == 1, $"{encoder.Name}: picture {picture} gave {units.Count} access units");
            Assert.NotEmpty(units[0].Data);
            if (picture == 0)
            {
                Assert.True(units[0].Key, $"{encoder.Name}: the first picture is not a key picture");
                List<(int Offset, int Length)> nals = H264Encoder.SplitNals(units[0].Data);
                Assert.Contains(nals, n => (units[0].Data[n.Offset] & 0x1F) == 7);
            }
        }
    }
}
