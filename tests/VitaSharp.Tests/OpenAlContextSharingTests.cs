using VitaSharp.Core.Host;
using VitaSharp.Desktop.Host;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// The current OpenAL context is one per process. Two <see cref="OpenAlAudio"/> backends in one process (the launcher's
/// shell sounds and a game, or two audio tests running in parallel) used to switch it under a lock of their own each,
/// so one's Submit could queue its grains on the other's context: AudioPortParityTests came out silent beside
/// OpenAlSubmitBlockingTests. Contract: two backends fed and rendered at the same time on two threads each output
/// exactly their own samples, every grain of them.
/// </summary>
public sealed class OpenAlContextSharingTests
{
    private const int Rate = 48000;
    private const int GrainFrames = 256;
    private const int Grains = 400;

    /// <summary>Submits <see cref="Grains"/> grains of the constant <paramref name="value"/>, rendering one grain after
    /// each and then the rest of the queue; returns the rendered samples in 16-bit steps.</summary>
    private static List<short> Play(OpenAlAudio audio, short value, Barrier start)
    {
        using IAudioStream stream = audio.OpenStream(Rate, 2, GrainFrames);
        short[] grain = new short[GrainFrames * 2];
        Array.Fill(grain, value);
        float[] block = new float[GrainFrames * 2];
        var output = new List<short>(Grains * GrainFrames * 4);
        start.SignalAndWait();
        for (int i = 0; i < Grains; i++)
        {
            stream.Submit(grain);
            audio.RenderLoopback(block);
            Add(output, block);
        }

        for (int i = 0; i < 64; i++)
        {
            audio.RenderLoopback(block);
            Add(output, block);
        }

        return output;
    }

    private static void Add(List<short> output, float[] block)
    {
        foreach (float sample in block)
        {
            output.Add((short)Math.Clamp(Math.Round(sample * 32768.0), short.MinValue, short.MaxValue));
        }
    }

    /// <summary>Every sample is silence, the backend's own value or the short fade OpenAL Soft makes when the queue runs
    /// dry at the end (between 0 and the value, same sign); the two backends use values of opposite signs, so a grain on
    /// the wrong context shows. Every submitted frame but the faded end reaches the output at full value.</summary>
    private static void AssertOwnSamples(List<short> output, short value, string name)
    {
        int own = 0;
        for (int i = 0; i < output.Count; i++)
        {
            short sample = output[i];
            if (sample == 0)
            {
                continue;
            }

            Assert.True(Math.Sign(sample) == Math.Sign(value) && Math.Abs(sample) <= Math.Abs(value) + 1, $"{name}: sample {i} is {sample}, expected 0 or up to {value}");
            if (Math.Abs(sample - value) <= 1)
            {
                own++;
            }
        }

        int expected = Grains * GrainFrames * 2;
        Assert.True(own >= expected - GrainFrames * 2, $"{name}: {own / 2} frames of its tone reached the output, {expected / 2} submitted");
    }

    /// <summary>Renders <paramref name="grains"/> grains of <paramref name="value"/> already queued on
    /// <paramref name="stream"/> and returns the largest rendered magnitude.</summary>
    private static int LoudestOf(OpenAlAudio audio, IAudioStream stream, short value, int grains)
    {
        short[] grain = new short[GrainFrames * 2];
        Array.Fill(grain, value);
        float[] block = new float[GrainFrames * 2];
        var output = new List<short>(grains * GrainFrames * 2);
        for (int i = 0; i < grains; i++)
        {
            stream.Submit(grain);
            audio.RenderLoopback(block);
            Add(output, block);
        }

        int loudest = 0;
        foreach (short sample in output)
        {
            loudest = Math.Max(loudest, Math.Abs((int)sample));
        }

        return loudest;
    }

    /// <summary>A stream's volume goes to its own source even when another backend made its context current last
    /// (source names are per context, so both backends' first source has the same name).</summary>
    [OpenAlLoopbackFact]
    public void AVolumeSetAfterAnotherBackendOpenedReachesItsOwnSource()
    {
        using OpenAlAudio first = OpenAlAudio.TryCreateLoopback(Rate)!;
        using IAudioStream firstStream = first.OpenStream(Rate, 2, GrainFrames);
        using OpenAlAudio second = OpenAlAudio.TryCreateLoopback(Rate)!;
        using IAudioStream secondStream = second.OpenStream(Rate, 2, GrainFrames);
        firstStream.Volume = 0.5f;
        int secondLoudest = LoudestOf(second, secondStream, 8000, 16);
        int firstLoudest = LoudestOf(first, firstStream, 8000, 16);
        Assert.True(Math.Abs(firstLoudest - 4000) <= 2, $"first backend at volume 0.5 peaked at {firstLoudest}, expected 4000");
        Assert.True(Math.Abs(secondLoudest - 8000) <= 2, $"second backend at volume 1 peaked at {secondLoudest}, expected 8000");
    }

    [OpenAlLoopbackFact]
    public void TwoBackendsPlayingAtOnceEachOutputTheirOwnGrains()
    {
        using OpenAlAudio first = OpenAlAudio.TryCreateLoopback(Rate)!;
        using OpenAlAudio second = OpenAlAudio.TryCreateLoopback(Rate)!;
        using var start = new Barrier(2);
        List<short>? secondOutput = null;
        Exception? secondFailure = null;
        var other = new Thread(() =>
        {
            try
            {
                secondOutput = Play(second, -5000, start);
            }
            catch (Exception e)
            {
                secondFailure = e;
            }
        })
        {
            IsBackground = true,
            Name = "test second audio backend"
        };
        other.Start();
        List<short> firstOutput = Play(first, 3000, start);
        other.Join();
        Assert.Null(secondFailure);
        AssertOwnSamples(firstOutput, 3000, "first backend");
        AssertOwnSamples(secondOutput!, -5000, "second backend");
    }
}
