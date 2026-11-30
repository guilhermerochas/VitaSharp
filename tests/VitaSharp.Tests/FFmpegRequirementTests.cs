using VitaSharp.Core.Media;

namespace VitaSharp.Tests;

public sealed class FFmpegRequirementTests
{
    [Fact]
    public void MissingFFmpegOnCiFailsInsteadOfSkipping()
    {
        Assert.Throws<InvalidOperationException>(() => FFmpegRequirement.Evaluate(false, "true"));
        Assert.Throws<InvalidOperationException>(() => FFmpegRequirement.Evaluate(false, "1"));
    }

    [Fact]
    public void MissingFFmpegOffCiSkips()
    {
        Assert.False(FFmpegRequirement.Evaluate(false, null));
        Assert.False(FFmpegRequirement.Evaluate(false, ""));
        Assert.False(FFmpegRequirement.Evaluate(false, "false"));
        Assert.False(FFmpegRequirement.Evaluate(false, "0"));
    }

    [Fact]
    public void AvailableFFmpegRunsEverywhere()
    {
        Assert.True(FFmpegRequirement.Evaluate(true, null));
        Assert.True(FFmpegRequirement.Evaluate(true, "true"));
    }

    /// <summary>On CI the FFmpeg libraries must load on every runner (macOS: brew install ffmpeg).</summary>
    [Fact]
    public void FFmpegLoadsOnCi()
    {
        if (!FFmpegRequirement.IsCi(Environment.GetEnvironmentVariable("CI")))
        {
            return;
        }

        Assert.True(FFmpegLoader.Available, "FFmpeg libraries not found on CI");
    }
}
