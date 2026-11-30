using VitaSharp.Mobile.Core.Audio;

namespace VitaSharp.Tests;

/// <summary>Mobile.Core/Audio/BufferedPcmStream.cs: a failing audio device goes to the log (LogCapture: in the "guest"
/// collection with the other tests that swap the global log sink).</summary>
[Collection("guest")]
public sealed class AudioDeviceFailureLogTests
{
    /// <summary>A device that refuses to pause or to start again after the pause (onPause/onResume) leaves the stream
    /// working and says why in the log: both failures were swallowed without a line (silence with no trace in F8).</summary>
    [Fact]
    public void AFailedPauseOrResumeOfTheDeviceIsLogged()
    {
        var sink = new AndroidMediaDriverTests.FakeSink(48000, 960);
        using var s = new BufferedPcmStream(_ => sink, 48000, 2, 256);
        for (int i = 0; i < 6; i++)
        {
            s.Submit(AndroidMediaDriverTests.Grain(256));
        }

        Assert.Equal(1, sink.Starts);
        sink.FailStartPause = true;
        List<string> warnings = LogCapture.Warnings(() =>
        {
            s.Pause();
            s.Resume();
        });
        Assert.Contains(warnings, w => w.Contains("pausing the output failed", StringComparison.Ordinal) && w.Contains("refused to pause", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.Contains("restarting the output after the pause failed", StringComparison.Ordinal) && w.Contains("refused to start", StringComparison.Ordinal));
        sink.FailStartPause = false;
        s.Submit(AndroidMediaDriverTests.Grain(256));
    }
}
