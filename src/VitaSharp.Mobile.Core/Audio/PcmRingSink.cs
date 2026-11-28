using System.Diagnostics;

namespace VitaSharp.Mobile.Core.Audio;

/// <summary>
/// A device stream that pulls its data (AAudio's data callback, as Oboe, PPSSPP and Dolphin drive their Android output)
/// instead of taking blocking writes: the device's side of <see cref="PcmRingSink"/>. Platform-neutral so the ring is
/// unit-tested with a fake device.
/// </summary>
public interface IPcmPullDevice : IDisposable
{
    int SampleRate { get; }
    int Channels { get; }
    int FramesPerBurst { get; }
    /// <summary>"AAudio normal shared" etc.</summary>
    string Description { get; }
    /// <summary>The device's own xruns (AAudio getXRunCount).</summary>
    int XRunCount { get; }
    bool Disconnected { get; }
    void Start();
    void Pause();
    /// <summary>A write found the ring full: wait a little for the device to pull (the phone: ~1 ms; the callback is
    /// never signalled, so it takes no lock); a fake device plays its next burst.</summary>
    void WaitForPull();
}

/// <summary>
/// An <see cref="IPcmSink"/> whose buffer is ours: the guest's grains are queued in a single-producer single-consumer
/// ring of up to <see cref="MaxFrames"/> frames and the device pulls them (<see cref="Pull"/>, from AAudio's data
/// callback). On the phone a shared AAudio stream with blocking writes never gets a FAST track (AOSP AudioStreamTrack:
/// TRANSFER_SYNC denies FAST) and holds at most its capacity (Redmi Note 14: 4104 frames, two 2052-frame bursts,
/// 85 ms), which a guest mixer a little late (Dead Space's, 130 ms gaps) ran dry; the ring holds what
/// <see cref="BufferedPcmStream"/> asks (<see cref="SetBufferSize"/>), past the device's capacity. The device still
/// paces the guest: a write on a full ring waits until the device pulled, as AAudioStream_write waits for room.
/// A pull that finds less than it asks counts one xrun and plays the last frame fading out instead of a step to zero
/// (PPSSPP's StereoResampler pads with the last value "to reduce clicking").
/// The callback side takes no lock and allocates nothing: the producer's and the consumer's positions are each written
/// by one thread only and published with Volatile.
/// </summary>
public sealed class PcmRingSink : IPcmSink
{
    /// <summary>Frames over which a short pull fades the last frame out.</summary>
    public const int FadeFrames = 64;

    private readonly IPcmPullDevice _device;
    private readonly short[] _ring;
    private readonly short[] _lastFrame;
    private readonly int _capacityFrames;
    private volatile int _bufferFrames;
    private volatile bool _started;
    private long _written; // the producer's
    private long _read; // the consumer's
    private int _xruns;

    /// <param name="maxFrames">The largest buffer <see cref="SetBufferSize"/> may set (the ring's allocation).</param>
    public PcmRingSink(IPcmPullDevice device, int maxFrames)
    {
        _device = device;
        Channels = Math.Max(1, device.Channels);
        _capacityFrames = Math.Max(1, maxFrames);
        _ring = new short[_capacityFrames * Channels];
        _lastFrame = new short[Channels];
        _bufferFrames = _capacityFrames;
    }

    public int SampleRate => _device.SampleRate;
    public int Channels { get; }
    public int FramesPerBurst => _device.FramesPerBurst;
    public string Description => $"{_device.Description}, data callback over a ring of up to {_capacityFrames} frames";
    public int MaxFrames => _capacityFrames;
    public bool Disconnected => _device.Disconnected;
    public long FramesWritten => Volatile.Read(ref _written);
    public long FramesRead => Volatile.Read(ref _read);
    /// <summary>Pulls that came up short, plus the device's own xruns.</summary>
    public int XRunCount => Volatile.Read(ref _xruns) + _device.XRunCount;

    public int SetBufferSize(int frames)
    {
        _bufferFrames = Math.Clamp(frames, 1, _capacityFrames);
        return _bufferFrames;
    }

    public int Write(ReadOnlySpan<short> interleaved, long timeoutNanos)
    {
        int frames = interleaved.Length / Channels;
        int room = Room();
        if (room == 0 && timeoutNanos > 0 && _started)
        {
            long deadline = Stopwatch.GetTimestamp() + timeoutNanos * Stopwatch.Frequency / 1_000_000_000;
            do
            {
                _device.WaitForPull();
                room = Room();
            }
            while (room == 0 && _started && !_device.Disconnected && Stopwatch.GetTimestamp() < deadline);
        }

        int count = Math.Min(room, frames);
        long written = _written;
        int start = (int)(written % _capacityFrames);
        int first = Math.Min(count, _capacityFrames - start);
        interleaved[..(first * Channels)].CopyTo(_ring.AsSpan(start * Channels));
        interleaved.Slice(first * Channels, (count - first) * Channels).CopyTo(_ring);
        Volatile.Write(ref _written, written + count);
        return count;
    }

    private int Room() => (int)Math.Max(0, _bufferFrames - (_written - Volatile.Read(ref _read)));

    /// <summary>The device's pull (AAudio data callback): fills <paramref name="output"/> (interleaved) with the queued
    /// frames; for what is missing, the last frame fading out over <see cref="FadeFrames"/>, then silence. A short pull
    /// of a started stream is one xrun.</summary>
    public void Pull(Span<short> output)
    {
        int channels = Channels;
        int frames = output.Length / channels;
        long read = _read;
        int available = (int)Math.Min(int.MaxValue, Volatile.Read(ref _written) - read);
        int count = Math.Min(available, frames);
        int start = (int)(read % _capacityFrames);
        int first = Math.Min(count, _capacityFrames - start);
        _ring.AsSpan(start * channels, first * channels).CopyTo(output);
        _ring.AsSpan(0, (count - first) * channels).CopyTo(output[(first * channels)..]);
        Volatile.Write(ref _read, read + count);
        if (count > 0)
        {
            output.Slice((count - 1) * channels, channels).CopyTo(_lastFrame);
        }

        if (count == frames)
        {
            return;
        }

        int fade = Math.Min(FadeFrames, frames - count);
        for (int frame = 0; frame < fade; frame++)
        {
            int gain = FadeFrames - 1 - frame;
            for (int c = 0; c < channels; c++)
            {
                output[(count + frame) * channels + c] = (short)(_lastFrame[c] * gain / FadeFrames);
            }
        }

        output[((count + fade) * channels)..].Clear();
        _lastFrame.AsSpan().Clear();
        if (_started)
        {
            Interlocked.Increment(ref _xruns);
        }
    }

    public void Start()
    {
        _started = true;
        _device.Start();
    }

    public void Pause()
    {
        _started = false;
        _device.Pause();
    }

    public void Dispose()
    {
        _started = false;
        _device.Dispose();
    }
}
