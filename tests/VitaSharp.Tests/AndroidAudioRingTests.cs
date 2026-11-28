using VitaSharp.Mobile.Core.Audio;

namespace VitaSharp.Tests;

/// <summary>
/// The phone's output with a guest mixer that is late now and then (Dead Space's EA mixer on the Redmi Note 14: grains
/// of 512 frames at 44.1 kHz, gaps of up to 134 ms between outputs, 33 underruns a minute in bursts). A shared AAudio
/// stream with blocking writes holds at most its capacity (4104 frames, 85 ms: two 2052-frame bursts), so every gap
/// past ~85 ms runs it dry. The default path pulls from our own ring through AAudio's data callback
/// (<see cref="PcmRingSink"/>, as Oboe, PPSSPP and Dolphin feed their outputs) and grows the stream's buffer by one
/// burst at an underrun (Oboe's LatencyTuner): one underrun, then the same gaps are covered. The device's time is the
/// test's (<see cref="FakeAAudioDevice"/>); nothing reads the host's clock.
/// </summary>
public sealed class AndroidAudioRingTests
{
    private const int GuestRate = 44100;
    private const int Grain = 512;
    // a 130 ms gap of the guest's mixer (the phone's log: max 134 ms), in device frames
    private const int GapFrames = 48000 * 130 / 1000;
    private const int Gaps = 10;
    private const int GrainsBetweenGaps = 40;

    private static short[] Tone(int frames)
    {
        short[] samples = new short[frames * 2];
        for (int frame = 0; frame < frames; frame++)
        {
            double time = frame / (double)GuestRate;
            samples[2 * frame] = NonZero(8000 * Math.Cos(2 * Math.PI * 1000 * time + 0.3));
            samples[2 * frame + 1] = NonZero(6000 * Math.Cos(2 * Math.PI * 750 * time + 0.3));
        }

        return samples;
    }

    /// <summary>No sample of the tone is zero: a zero frame on the device is silence the path added.</summary>
    private static short NonZero(double value)
    {
        short rounded = (short)Math.Round(value);
        return rounded == 0 ? (short)(value < 0 ? -1 : 1) : rounded;
    }

    /// <summary>The guest mixes as fast as the output lets it (the writes wait for the device's bursts), with a 130 ms
    /// gap after every 40 grains; returns the grains submitted.</summary>
    private static int RunLateMixer(FakeAAudioDevice device, BufferedPcmStream stream, short[] tone)
    {
        int grains = tone.Length / (Grain * 2);
        int next = 0;
        for (int gap = 0; gap <= Gaps; gap++)
        {
            for (int i = 0; i < GrainsBetweenGaps && next < grains; i++, next++)
            {
                stream.Submit(tone.AsSpan(next * Grain * 2, Grain * 2));
            }

            if (gap < Gaps)
            {
                device.Run(GapFrames); // the mixer is late: the device plays on
            }
        }

        while (next < grains)
        {
            stream.Submit(tone.AsSpan(next * Grain * 2, Grain * 2));
            next++;
        }

        return next;
    }

    private static BufferedPcmStream Open(FakeAAudioDevice device) =>
        (BufferedPcmStream)device.OpenStream(GuestRate, 2, Grain);

    /// <summary>Blocking writes (VITASHARP_AAUDIO_CALLBACK=0): the stream holds the device's 4104 frames and no more,
    /// and every 130 ms gap is an underrun (what the phone logged).</summary>
    [Fact]
    public void WithBlockingWritesEveryGapOfTheMixerRunsTheStreamDry()
    {
        using FakeAAudioDevice device = new();
        BufferedPcmStream stream = Open(device);
        short[] tone = Tone((Gaps + 2) * GrainsBetweenGaps * Grain);
        RunLateMixer(device, stream, tone);

        Assert.Equal(FakeAAudioDevice.CapacityFrames, stream.BufferFrames);
        Assert.Equal(0, stream.BufferGrowths);
        Assert.Equal(Gaps, device.Opened[^1].DrySpells);
        Assert.Equal(Gaps, stream.Underruns);
    }

    /// <summary>The data callback over the ring: the first gaps run the stream dry (the policy's 10 grains, 116 ms,
    /// are less than 130 ms) and the buffer grows by a burst at each, then the rest of the ten gaps play through with
    /// no underrun; every guest frame reaches the device, in order, at the device's rate.</summary>
    [Fact]
    public void WithTheRingTheBufferGrowsAfterUnderrunsAndCoversTheMixersGaps()
    {
        using FakeAAudioDevice device = new() { Callback = true };
        BufferedPcmStream stream = Open(device);
        short[] tone = Tone((Gaps + 2) * GrainsBetweenGaps * Grain);
        int grains = RunLateMixer(device, stream, tone);
        FakePullDevice pull = device.PullDevices[^1];

        // the first gaps run it dry while it grows (a burst each), then the buffer covers the gaps: at most two
        // underruns in ten gaps, each one a growth, and the buffer stops well under its maximum
        Assert.InRange(stream.Underruns, 1, 2);
        Assert.Equal(stream.Underruns, pull.DrySpells);
        Assert.Equal(stream.Underruns, stream.BufferGrowths);
        Assert.Equal(stream.Policy.Capacity * (Grain * 48000 / GuestRate) + stream.BufferGrowths * FakeAAudioDevice.BurstFrames, stream.BufferFrames);
        Assert.Contains($"grew {stream.BufferGrowths}x after underruns", stream.Describe(), StringComparison.Ordinal);

        device.Run(4 * device.RingFrames);
        int sound = 0;
        for (int i = 0; i < pull.Played.Count; i += 2)
        {
            if (pull.Played[i] != 0 || pull.Played[i + 1] != 0)
            {
                sound++;
            }
        }

        double expected = grains * Grain * 48000.0 / GuestRate;
        Assert.InRange(sound, expected - 3, expected + 1);
    }

    /// <summary>The growth stops at VITASHARP_AUDIO_MAX_QUEUE_MS: with 0 the ring keeps the policy's size and every
    /// gap is an underrun again (the A/B setting of the old behaviour on the callback path).</summary>
    [Fact]
    public void TheBufferNeverGrowsPastTheMaximum()
    {
        int old = BufferedPcmStream.MaxQueueMs;
        BufferedPcmStream.MaxQueueMs = 0;
        try
        {
            using FakeAAudioDevice device = new() { Callback = true };
            BufferedPcmStream stream = Open(device);
            RunLateMixer(device, stream, Tone((Gaps + 2) * GrainsBetweenGaps * Grain));
            Assert.Equal(0, stream.BufferGrowths);
            Assert.Equal(Gaps, stream.Underruns);
        }
        finally
        {
            BufferedPcmStream.MaxQueueMs = old;
        }
    }

    // ------------------------------------------------------------------ the contract around it

    private static short[] Tone48(int frames)
    {
        short[] samples = new short[frames * 2];
        for (int frame = 0; frame < frames; frame++)
        {
            double time = frame / 48000.0;
            samples[2 * frame] = NonZero(8000 * Math.Cos(2 * Math.PI * 1000 * time + 0.3));
            samples[2 * frame + 1] = NonZero(-6000 * Math.Cos(2 * Math.PI * 750 * time + 0.3));
        }

        return samples;
    }

    private static void AssertPlayedInOrder(short[] expected, List<short> played)
    {
        Assert.Equal(expected.Length, played.Count);
        for (int i = 0; i < expected.Length; i++)
        {
            if (expected[i] != played[i])
            {
                Assert.Fail($"sample {i}: {played[i]}, expected {expected[i]}");
            }
        }
    }

    /// <summary>One late grain on the ring (the guest late by four bursts once): one underrun, one growth, and every
    /// guest frame is played once, in order (48 kHz: no resampler).</summary>
    [Fact]
    public void AnIsolatedLateGrainOnTheRingIsOneUnderrun()
    {
        const int Grains = 120;
        using FakeAAudioDevice device = new() { Callback = true };
        var stream = (BufferedPcmStream)device.OpenStream(48000, 2, Grain);
        short[] tone = Tone48(Grains * Grain);
        for (int grain = 0; grain < Grains / 2; grain++)
        {
            stream.Submit(tone.AsSpan(grain * Grain * 2, Grain * 2));
        }

        device.Run(4 * FakeAAudioDevice.BurstFrames);
        for (int grain = Grains / 2; grain < Grains; grain++)
        {
            stream.Submit(tone.AsSpan(grain * Grain * 2, Grain * 2));
        }

        FakePullDevice pull = device.PullDevices[^1];
        Assert.Equal(1, stream.Underruns);
        Assert.Equal(1, pull.DrySpells);
        Assert.Equal(1, stream.BufferGrowths);
        device.Run(4 * device.RingFrames);
        AssertPlayedInOrder(tone, pull.Played);
    }

    /// <summary>The callback comes late (a GC pause of the managed callback: AAudio's own buffer plays on meanwhile):
    /// the full ring makes the writer wait, nothing is lost or counted as an xrun, and the frames come out in order
    /// once the callback runs.</summary>
    [Fact]
    public void ALateCallbackMakesTheWriterWaitAndLosesNothing()
    {
        LateCallbackDevice device = new(5);
        using PcmRingSink ring = new(device, 16);
        device.Ring = ring;
        ring.Start();
        short[] frames = new short[2 * 24];
        for (int i = 0; i < frames.Length; i++)
        {
            frames[i] = (short)(i + 1);
        }

        Assert.Equal(16, ring.Write(frames, 0));
        Assert.Equal(8, ring.Write(frames.AsSpan(32), 1_000_000_000));
        Assert.Equal(5, device.Waits);
        Assert.Equal(0, ring.XRunCount);
        short[] rest = new short[2 * 16];
        ring.Pull(rest);
        Assert.Equal(0, ring.XRunCount);
        short[] played = [.. device.Pulled, .. rest];
        Assert.Equal(frames, played);
    }

    private sealed class LateCallbackDevice(int lateWaits) : IPcmPullDevice
    {
        public int Waits;
        public PcmRingSink? Ring;
        public readonly List<short> Pulled = [];

        public int SampleRate => 48000;
        public int Channels => 2;
        public int FramesPerBurst => 8;
        public string Description => "late callback";
        public int XRunCount => 0;
        public bool Disconnected => false;

        public void Start() { }

        public void Pause() { }

        public void Dispose() { }

        /// <summary>The callback runs only after the writer waited <c>lateWaits</c> times.</summary>
        public void WaitForPull()
        {
            Waits++;
            if (Waits == lateWaits)
            {
                short[] burst = new short[2 * 8];
                Ring!.Pull(burst);
                Pulled.AddRange(burst);
            }
        }
    }

    /// <summary>The ring at its limits: a size below what is queued gives no room (never a negative count) until the
    /// device drained under it; filling the ring exactly and wrapping keeps the order.</summary>
    [Fact]
    public void TheRingAtItsLimitGivesNoRoomAndKeepsTheOrder()
    {
        ManualPullDevice device = new();
        using PcmRingSink ring = new(device, 4);
        device.Ring = ring;
        short[] frames = [1, 2, 3, 4, 5, 6, 7, 8];
        Assert.Equal(4, ring.Write(frames, 0));
        Assert.Equal(0, ring.Write(frames, 0));
        Assert.Equal(2, ring.SetBufferSize(2));
        short[] one = new short[2];
        ring.Pull(one);
        Assert.Equal([1, 2], one);
        Assert.Equal(0, ring.Write(frames, 0)); // 3 queued, size 2
        ring.Pull(one);
        ring.Pull(one);
        Assert.Equal(1, ring.Write(new short[] { 9, 10, 11, 12 }, 0)); // 1 queued, size 2
        Assert.Equal(4, ring.SetBufferSize(4));
        Assert.Equal(2, ring.Write(new short[] { 11, 12, 13, 14 }, 0));
        short[] all = new short[2 * 4];
        ring.Pull(all);
        Assert.Equal([7, 8, 9, 10, 11, 12, 13, 14], all);
        Assert.Equal(0, ring.XRunCount); // not started: no xrun
    }

    /// <summary>Pause and resume (the activity's onPause/onResume) on the callback path: the device stops pulling, a
    /// grain on a full ring waits for the resume (another thread resumes once the guest found the ring full; the order
    /// is forced, no clock decides), nothing is lost and the pause is no underrun.</summary>
    [Fact]
    public void PauseAndResumeOnTheRingLoseNothingAndAreNoUnderrun()
    {
        const int Grains = 60;
        using FakeAAudioDevice device = new() { Callback = true };
        var stream = (BufferedPcmStream)device.OpenStream(48000, 2, Grain);
        short[] tone = Tone48(Grains * Grain);
        int next = 0;
        while (next < Grains / 2)
        {
            stream.Submit(tone.AsSpan(next * Grain * 2, Grain * 2));
            next++;
        }

        FakePullDevice pull = device.PullDevices[^1];
        PcmRingSink ring = device.Rings[^1];
        stream.Pause();
        Assert.False(pull.Started);
        using ManualResetEventSlim full = new();
        Thread guest = new(() =>
        {
            while (next < Grains)
            {
                if (ring.FramesWritten - ring.FramesRead + Grain > stream.BufferFrames)
                {
                    full.Set(); // this grain finds no room: it waits for the resume
                }

                stream.Submit(tone.AsSpan(next * Grain * 2, Grain * 2));
                next++;
            }
        });
        guest.Start();
        Assert.True(full.Wait(TimeSpan.FromMinutes(1)), "the guest never found the ring full");
        Assert.False(pull.Started);
        stream.Resume();
        Assert.True(guest.Join(TimeSpan.FromMinutes(1)), "the guest did not resume");
        Assert.Equal(Grains, next);
        Assert.Equal(0, stream.Underruns);
        device.Run(4 * device.RingFrames);
        AssertPlayedInOrder(tone, pull.Played);
    }

    /// <summary>The device goes away on the callback path (headphones unplugged): the stream opens a new ring on its
    /// next grain, closes the old one, and the grains after it play on the new device.</summary>
    [Fact]
    public void ALostDeviceOnTheRingReopensOnTheNextGrain()
    {
        using FakeAAudioDevice device = new() { Callback = true };
        var stream = (BufferedPcmStream)device.OpenStream(48000, 2, Grain);
        short[] tone = Tone48(40 * Grain);
        for (int grain = 0; grain < 20; grain++)
        {
            stream.Submit(tone.AsSpan(grain * Grain * 2, Grain * 2));
        }

        FakePullDevice first = device.PullDevices[^1];
        first.Disconnected = true;
        for (int grain = 20; grain < 40; grain++)
        {
            stream.Submit(tone.AsSpan(grain * Grain * 2, Grain * 2));
        }

        Assert.Equal(2, device.Rings.Count);
        Assert.Equal(1, stream.Reopens);
        Assert.Same(device.Rings[^1], stream.Sink);
        Assert.DoesNotContain(first, device.PullDevices);
        device.Run(4 * device.RingFrames);
        AssertPlayedInOrder(tone.AsSpan(20 * Grain * 2).ToArray(), device.PullDevices[^1].Played);
    }

    // ------------------------------------------------------------------ the ring itself

    private sealed class ManualPullDevice : IPcmPullDevice
    {
        public int Waits;
        public PcmRingSink? Ring;

        public int SampleRate => 48000;
        public int Channels => 2;
        public int FramesPerBurst => 4;
        public string Description => "manual";
        public int XRunCount => 0;
        public bool Disconnected => false;

        public void Start() { }

        public void Pause() { }

        public void Dispose() { }

        public void WaitForPull()
        {
            Waits++;
            Ring!.Pull(new short[4 * 2]);
        }
    }

    /// <summary>The ring's contract: it holds what SetBufferSize says (clamped to its allocation), wraps around without
    /// losing or reordering a frame, a short pull of a started stream plays the last frame fading out and counts one xrun,
    /// and a write on a full ring waits for the device's pull only when it may wait (timeout) and the stream started.</summary>
    [Fact]
    public void TheRingHoldsItsSizeWrapsAndCountsShortPulls()
    {
        ManualPullDevice device = new();
        using PcmRingSink ring = new(device, 8);
        device.Ring = ring;
        Assert.Equal(8, ring.SetBufferSize(100));
        Assert.Equal(6, ring.SetBufferSize(6));

        short[] frames = new short[2 * 10];
        for (int i = 0; i < frames.Length; i++)
        {
            frames[i] = (short)(i + 1);
        }

        // not started: no wait, the ring takes its size
        Assert.Equal(6, ring.Write(frames, 1_000_000));
        Assert.Equal(0, device.Waits);
        short[] output = new short[2 * 4];
        ring.Pull(output);
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8], output);
        Assert.Equal(0, ring.XRunCount);

        // wraps around the 8-frame allocation
        ring.Start();
        Assert.Equal(4, ring.Write(frames.AsSpan(12), 0));
        short[] all = new short[2 * 6];
        ring.Pull(all);
        Assert.Equal([9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20], all);
        Assert.Equal(0, ring.XRunCount);

        // a short pull: the last frame fades out after the data (no step to zero), one xrun
        Assert.Equal(1, ring.Write(new short[] { 6400, -6400 }, 0));
        output = new short[2 * 4];
        ring.Pull(output);
        Assert.Equal([6400, -6400, 6300, -6300, 6200, -6200, 6100, -6100], output);
        Assert.Equal(1, ring.XRunCount);
        Assert.Equal(ring.FramesWritten, ring.FramesRead);

        // full and started: a write with a timeout waits for one pull, one without does not
        Assert.Equal(6, ring.Write(frames, 0));
        Assert.Equal(0, ring.Write(frames, 0));
        Assert.Equal(0, device.Waits);
        Assert.Equal(4, ring.Write(frames, 1_000_000));
        Assert.Equal(1, device.Waits);
    }

    private sealed class ThreadedPullDevice : IPcmPullDevice
    {
        public int SampleRate => 48000;
        public int Channels => 2;
        public int FramesPerBurst => 96;
        public string Description => "threaded";
        public int XRunCount => 0;
        public bool Disconnected => false;

        public void Start() { }

        public void Pause() { }

        public void Dispose() { }

        public void WaitForPull() => Thread.Yield();
    }

    /// <summary>The ring between two real threads (the guest's writer and AAudio's callback): every frame the producer
    /// wrote comes out once, in order, whatever the interleaving; short pulls only fade or add silence between frames,
    /// never reorder or repeat one. The order of the threads is free; the result does not depend on the clock.</summary>
    [Fact]
    public void TheRingKeepsEveryFrameInOrderBetweenTwoThreads()
    {
        const int Frames = 200_000;
        ThreadedPullDevice device = new();
        using PcmRingSink ring = new(device, 1000);
        ring.SetBufferSize(700);
        ring.Start();
        List<int> received = new(Frames);
        string? error = null;
        Thread consumer = new(() =>
        {
            short[] burst = new short[96 * 2];
            long lastRead = 0;
            while (received.Count < Frames && error == null)
            {
                ring.Pull(burst);
                long read = ring.FramesRead;
                for (int frame = 0; frame < read - lastRead; frame++)
                {
                    if (burst[2 * frame + 1] != (short)-burst[2 * frame])
                    {
                        error = $"frame {received.Count}: the channels do not match";
                    }

                    received.Add((ushort)burst[2 * frame]);
                }

                lastRead = read;
                Thread.Yield();
            }
        });
        consumer.Start();
        short[] chunk = new short[37 * 2];
        int sent = 0;
        while (sent < Frames)
        {
            int count = Math.Min(37, Frames - sent);
            for (int frame = 0; frame < count; frame++)
            {
                chunk[2 * frame] = (short)(ushort)((sent + frame) & 0x7FFF | 1);
                chunk[2 * frame + 1] = (short)-chunk[2 * frame];
            }

            int done = 0;
            while (done < count)
            {
                done += ring.Write(chunk.AsSpan(done * 2, (count - done) * 2), 1_000_000_000);
            }

            sent += count;
        }

        Assert.True(consumer.Join(TimeSpan.FromMinutes(2)), "the consumer did not finish");
        Assert.Null(error);
        for (int i = 0; i < Frames; i++)
        {
            Assert.Equal((i & 0x7FFF) | 1, received[i]);
        }
    }
}
