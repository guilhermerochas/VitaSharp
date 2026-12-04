using System.Diagnostics;
using VitaSharp.Core.Host;
using VitaSharp.Core.Util;
using VitaSharp.Mobile.Core.Audio;

namespace VitaSharp.Libretro;

/// <summary>
/// The guest's sound as the frontend takes it: every grain has its place on one 48 kHz line of guest time, and each frame
/// the stretch that the frame's guest time covers is mixed and sent. The frontend's speed never reaches the guest's ports:
/// they play at the rate of the guest's clock, which stands still between two frames.
/// </summary>
internal sealed class SoundOutput : IAudioBackend
{
    /// <summary>The rate the core declares, SceAudioOut's main port's: samples a second, per channel.</summary>
    public const int Rate = 48000;

    /// <summary>A grain is heard this many samples (one frame) after the console would play it: what a guest thread the
    /// host runs late still has.</summary>
    private const int Delay = 800;

    private readonly Lock _lock = new();
    private readonly List<Stream> _streams = [];
    private int[] _mix = [];
    private short[] _frame = [];

    /// <summary>Everything before it was sent.</summary>
    private long _sent = SampleAt(GuestClock.Ticks);

    /// <summary>The sample at the guest time <paramref name="ticks"/> (<see cref="GuestClock.Ticks"/>).</summary>
    private static long SampleAt(long ticks) => (long)((Int128)ticks * Rate / Stopwatch.Frequency);

    /// <summary>The guest time of a sample, rounded up.</summary>
    private static long TicksOf(long sample) => (long)(((Int128)sample * Stopwatch.Frequency + Rate - 1) / Rate);

    /// <summary>The next frame starts at the guest time <paramref name="ticks"/>; nothing is heard of the ports closed
    /// before it, which had their sound on another stretch of the line.</summary>
    public void StartAt(long ticks)
    {
        lock (_lock)
        {
            _streams.RemoveAll(stream => stream.Closed);
            _sent = SampleAt(ticks);
        }
    }

    /// <summary>The sound from the last call's end to the guest time <paramref name="ticks"/>: interleaved stereo, valid
    /// until the next call.</summary>
    public ReadOnlySpan<short> TakeUntil(long ticks)
    {
        lock (_lock)
        {
            int samples = (int)Math.Max(0, SampleAt(ticks) - _sent) * 2;
            if (_mix.Length < samples)
            {
                _mix = new int[samples];
                _frame = new short[samples];
            }

            Span<int> mix = _mix.AsSpan(0, samples);
            mix.Clear();
            for (int i = _streams.Count - 1; i >= 0; i--)
            {
                _streams[i].AddTo(mix, _sent);
            }

            _sent += samples / 2;
            for (int i = 0; i < samples; i++)
            {
                _frame[i] = (short)Math.Clamp(mix[i], short.MinValue, short.MaxValue);
            }

            _streams.RemoveAll(stream => stream.Closed && stream.End <= _sent);
            return _frame.AsSpan(0, samples);
        }
    }

    public IAudioStream OpenStream(int sampleRate, int channels, int grainSamples)
    {
        var stream = new Stream(this, sampleRate, channels, grainSamples);
        lock (_lock)
        {
            _streams.Add(stream);
        }

        return stream;
    }

    public void Dispose()
    {
    }

    /// <summary>One port of the guest.</summary>
    private sealed class Stream : IAudioStream
    {
        private readonly SoundOutput _output;
        private readonly int _channels;
        private readonly int _rate;
        private readonly LinearResampler _resampler;
        private short[] _resampled = [];

        /// <summary>Stereo samples; a sample's place is its place on the line, modulo the length.</summary>
        private readonly short[] _queue;

        private bool _started;
        private int _underruns;

        public Stream(SoundOutput output, int rate, int channels, int grain)
        {
            _output = output;
            _rate = rate;
            _channels = channels;
            _resampler = new LinearResampler(channels);
            _resampler.Reset(rate, Rate);
            // a grain playing, one waiting, and what the frontend has not taken yet
            _queue = new short[2 * (3 * _resampler.MaxOutputFrames(grain) + 4 * Delay)];
        }

        /// <summary>The place after the last grain: the next one's.</summary>
        public long End { get; private set; }

        public bool Closed { get; private set; }

        public float Volume { get; set; } = 1;

        public int PendingSamples => (int)Math.Max(0, (Volatile.Read(ref _playedAt) - SampleAt(GuestClock.Ticks)) * _rate / Rate);

        public int Underruns => Volatile.Read(ref _underruns);

        /// <summary>The place at which the console has played every grain.</summary>
        private long _playedAt;

        /// <summary>Queues the grain and returns when the console would: when the grain before it has played.</summary>
        public void Submit(ReadOnlySpan<short> interleaved)
        {
            ReadOnlySpan<short> samples = interleaved;
            if (_resampler.Active)
            {
                int most = _resampler.MaxOutputFrames(interleaved.Length / _channels) * _channels;
                if (_resampled.Length < most)
                {
                    _resampled = new short[most];
                }

                samples = _resampled.AsSpan(0, _resampler.Process(interleaved, _resampled) * _channels);
            }

            int count = samples.Length / _channels;
            long start;
            lock (_output._lock)
            {
                if (End < _output._sent)
                {
                    // the port's first grain, or it had nothing to play for a while
                    _underruns += _started ? 1 : 0;
                    _started = true;
                    End = Math.Max(_output._sent, SampleAt(GuestClock.Ticks) + Delay);
                }

                start = End;
                if (2 * (start + count - _output._sent) > _queue.Length)
                {
                    return; // a wait that a stop ended early: the thread is going away
                }

                for (int i = 0; i < count; i++)
                {
                    int place = (int)((start + i) * 2 % _queue.Length);
                    _queue[place] = Scaled(samples[i * _channels]);
                    _queue[place + 1] = Scaled(samples[(i + 1) * _channels - 1]);
                }

                End = start + count;
                Volatile.Write(ref _playedAt, End - Delay);
            }

            GuestClock.WaitUntil(TicksOf(start - Delay));
        }

        /// <summary>What is queued is still heard.</summary>
        public void Dispose()
        {
            Closed = true;
        }

        /// <summary>Adds the port's samples from the place <paramref name="from"/> on.</summary>
        public void AddTo(Span<int> mix, long from)
        {
            int count = (int)Math.Clamp(End - from, 0, mix.Length / 2);
            for (int i = 0; i < count; i++)
            {
                int place = (int)((from + i) * 2 % _queue.Length);
                mix[i * 2] += _queue[place];
                mix[i * 2 + 1] += _queue[place + 1];
                _queue[place] = 0; // a restart after a silence leaves places it does not write
                _queue[place + 1] = 0;
            }
        }

        private short Scaled(short sample)
        {
            return Volume == 1 ? sample : (short)Math.Clamp(sample * Volume, short.MinValue, short.MaxValue);
        }
    }
}
