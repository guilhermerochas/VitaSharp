using VitaSharp.Core.Host;
using VitaSharp.Desktop.Host;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// The desktop sceAudioOutOutput blocking (<see cref="OpenAlAudio"/> Stream.Submit) on an OpenAL Soft loopback device,
/// where the device clock is the test: nothing is played until the test renders frames (no sound card, no host clock
/// deciding the order). Contract: a Submit on a full queue returns once the device took a grain (as the Vita's output
/// returns when the hardware takes the previous buffer), it is woken by OpenAL Soft's buffer-completed event and not by
/// polling (the 1 ms sleep loop woke ~5 times a grain, and every 15.6 ms with the timer Windows 11 gives a minimized
/// window), and a device that stops consuming still releases the guest's thread after the stall limit.
/// </summary>
public sealed class OpenAlSubmitBlockingTests
{
    private const int Rate = 48000;
    private const int GrainFrames = 256;

    private static short[] Grain() => new short[GrainFrames * 2];

    /// <summary>Queues grains until the next Submit would block (the queue is full).</summary>
    private static void Fill(OpenAlAudio.Stream stream)
    {
        for (int i = 0; i < stream.Capacity; i++)
        {
            stream.Submit(Grain());
        }

        Assert.Equal(0, stream.BlockedGrains);
    }

    /// <summary>Starts a Submit on its own thread and returns once it found the queue full and waits.</summary>
    private static Thread BlockedSubmit(OpenAlAudio.Stream stream)
    {
        long blockedBefore = stream.BlockedGrains;
        Thread submitter = new(() => stream.Submit(Grain())) { IsBackground = true, Name = "test audio submit" };
        submitter.Start();
        SpinWait spin = default;
        while (stream.BlockedGrains == blockedBefore)
        {
            Assert.True(submitter.IsAlive, "Submit returned on a full queue");
            spin.SpinOnce();
        }

        return submitter;
    }

    [OpenAlLoopbackFact]
    public void AFullQueueSubmitWaitsForTheDeviceAndIsWokenByItsBufferEvent()
    {
        using OpenAlAudio audio = OpenAlAudio.TryCreateLoopback(Rate)!;
        using IAudioStream opened = audio.OpenStream(Rate, 2, GrainFrames);
        OpenAlAudio.Stream stream = (OpenAlAudio.Stream)opened;
        Fill(stream);
        Thread submitter = BlockedSubmit(stream);

        // the device has not played anything: the Submit stays blocked, and without an event it is never woken. The
        // pause gives a polling Submit (the old 1 ms sleep loop) time to spin; any length passes with the events
        Thread.Sleep(30);
        Assert.True(submitter.IsAlive, "Submit returned although the device took no grain");
        Assert.Equal(0, stream.Wakeups);

        // the device takes one grain: its buffer-completed event releases the Submit, which queues into the free buffer
        float[] block = new float[GrainFrames * 2];
        audio.RenderLoopback(block);
        Assert.True(submitter.Join(TimeSpan.FromSeconds(30)), "Submit still blocked after the device took a grain");
        Assert.Equal(1, stream.BlockedGrains);
        Assert.InRange(stream.Wakeups, 1, 2);
        Assert.Equal(0, stream.Underruns);
        Assert.True(audio.WakesOnBufferEvents, "OpenAL Soft has AL_SOFT_events (1.20+): a full queue must wait for its events");
    }

    [OpenAlLoopbackFact]
    public void EveryGrainOfASteadyStreamWaitsForOneBufferEvent()
    {
        using OpenAlAudio audio = OpenAlAudio.TryCreateLoopback(Rate)!;
        using IAudioStream opened = audio.OpenStream(Rate, 2, GrainFrames);
        OpenAlAudio.Stream stream = (OpenAlAudio.Stream)opened;
        Fill(stream);
        float[] block = new float[GrainFrames * 2];
        const int Grains = 20;
        for (int grain = 0; grain < Grains; grain++)
        {
            Thread submitter = BlockedSubmit(stream);
            audio.RenderLoopback(block);
            Assert.True(submitter.Join(TimeSpan.FromSeconds(30)), $"grain {grain}: Submit still blocked after the device took a grain");
            Assert.Equal(grain + 1, stream.BlockedGrains);
        }

        // one wake-up per grain (a second one only when the source-state event of the same render comes first)
        Assert.InRange(stream.Wakeups, Grains, 2 * Grains);
        Assert.Equal(0, stream.Underruns);
    }

    [OpenAlLoopbackFact]
    public void ADeviceThatStopsConsumingStillReleasesTheGuestThread()
    {
        using OpenAlAudio audio = OpenAlAudio.TryCreateLoopback(Rate)!;
        using IAudioStream opened = audio.OpenStream(Rate, 2, GrainFrames);
        OpenAlAudio.Stream stream = (OpenAlAudio.Stream)opened;
        Fill(stream);

        // nothing is ever rendered: after the 1 s stall limit the grain is dropped and counted, the thread goes on
        stream.Submit(Grain());
        Assert.Equal(1, stream.BlockedGrains);
        Assert.Equal(1, stream.Underruns);
    }
}

/// <summary>[Fact] skipped unless OpenAL Soft with ALC_SOFT_loopback loads (the desktop audio output without a sound card).</summary>
public sealed class OpenAlLoopbackFactAttribute : FactAttribute
{
    private static readonly Lazy<bool> s_available = new(() =>
    {
        using var audio = OpenAlAudio.TryCreateLoopback(48000);
        return audio != null;
    });

    public OpenAlLoopbackFactAttribute()
    {
        if (!s_available.Value)
        {
            Skip = "OpenAL Soft with ALC_SOFT_loopback not available (the desktop audio output without a sound card)";
        }
    }
}
