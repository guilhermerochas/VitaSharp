using VitaSharp.Core.Media;

namespace VitaSharp.Tests;

/// <summary>
/// The "FFmpeg is there" gate of the tests that decode with it. Off CI a machine without the libraries skips them
/// (macOS uses the system FFmpeg: brew install ffmpeg); on CI (the CI variable GitHub Actions sets) a missing FFmpeg
/// is a failure, so a runner that lost its FFmpeg cannot leave the video and audio decoder tests silently skipped.
/// </summary>
public static class FFmpegRequirement
{
    /// <summary>Whether the test can run. Without FFmpeg: false (skip) off CI, an exception (failure) on CI.</summary>
    public static bool CanRun()
    {
        return Evaluate(FFmpegLoader.Available, Environment.GetEnvironmentVariable("CI"));
    }

    /// <summary>The rule itself, with the inputs given so a test can drive it.</summary>
    public static bool Evaluate(bool ffmpegAvailable, string? ciVariable)
    {
        if (ffmpegAvailable)
        {
            return true;
        }

        if (IsCi(ciVariable))
        {
            throw new InvalidOperationException(
                "FFmpeg libraries not found on CI: install them (macOS: brew install ffmpeg, the libavcodec.62 series; " +
                "Windows and Linux: build/FFmpeg.proj downloads them) instead of skipping the decoder tests");
        }

        return false;
    }

    public static bool IsCi(string? ciVariable)
    {
        return !string.IsNullOrEmpty(ciVariable) && !ciVariable.Equals("false", StringComparison.OrdinalIgnoreCase) && ciVariable != "0";
    }
}
