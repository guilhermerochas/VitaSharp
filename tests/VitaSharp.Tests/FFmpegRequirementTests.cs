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

    /// <summary>
    /// macOS: Homebrew's ffmpeg@8 keg (the 8.x libraries FFmpeg.AutoGen 8.1 binds, keg-only so never in lib) is tried
    /// before Homebrew's lib folder, which holds whatever the plain ffmpeg formula is now (9.x: libavcodec.63).
    /// </summary>
    [Fact]
    public void MacOSTriesTheFFmpeg8KegBeforeTheHomebrewLibFolder()
    {
        IReadOnlyList<string> folders = FFmpegLoader.SearchFolders("/custom", "/app", true);
        Assert.Equal("/custom", folders[0]);
        foreach (string prefix in new[] { "/opt/homebrew", "/usr/local" })
        {
            int keg = IndexOf(folders, prefix + "/opt/ffmpeg@8/lib");
            int lib = IndexOf(folders, prefix + "/lib");
            Assert.True(keg >= 0 && lib > keg, string.Join(", ", folders));
        }

        Assert.DoesNotContain(FFmpegLoader.SearchFolders(null, "/app", false), folder => folder.Contains("homebrew", StringComparison.Ordinal));
    }

    private static int IndexOf(IReadOnlyList<string> folders, string folder)
    {
        for (int i = 0; i < folders.Count; i++)
        {
            if (folders[i] == folder)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>On CI the FFmpeg libraries must load on every runner (macOS: brew install ffmpeg@8).</summary>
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
