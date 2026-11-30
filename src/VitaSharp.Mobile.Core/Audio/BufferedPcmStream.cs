using System.Diagnostics;
using VitaSharp.Core.Host;
using VitaSharp.Core.Util;

namespace VitaSharp.Mobile.Core.Audio;

/// <summary>Result codes of <see cref="IPcmSink.Write"/> below zero.</summary>
public static class PcmSinkStatus
{
    /// <summary>The output device went away (headphones unplugged, Bluetooth switched, route change): reopen.</summary>
    public const int Disconnected = -1;
    /// <summary>Any other failure.</summary>
    public const int Error = -2;
}

/// <summary>
/// One open device output stream, signed 16-bit interleaved: the Android app's AAudio and AudioTrack outputs
/// (src/VitaSharp.Android/Audio). Platform-neutral so <see cref="BufferedPcmStream"/>, which owns all the buffering
/// policy, is unit-tested on the desktop with a fake sink.
/// </summary>
public interface IPcmSink : IDisposable
{
    /// <summary>The rate the device runs this stream at (the device's native rate, not necessarily the guest's).</summary>
    int SampleRate { get; }
    int Channels { get; }
    /// <summary>Frames the device consumes per period (AAudio framesPerBurst, AudioManager FRAMES_PER_BUFFER).</summary>
    int FramesPerBurst { get; }
    /// <summary>"AAudio low-latency exclusive" etc. (logs, AUDIO summary).</summary>
    string Description { get; }
    /// <summary>Sets how many frames may be queued before <see cref="Write"/> blocks; returns the size the device took.</summary>
    int SetBufferSize(int frames);
    /// <summary>Writes up to all frames, waiting at most <paramref name="timeoutNanos"/> for room (0 = no wait). Returns
    /// the frames written, or a negative <see cref="PcmSinkStatus"/>.</summary>
    int Write(ReadOnlySpan<short> interleaved, long timeoutNanos);
    long FramesWritten { get; }
    long FramesRead { get; }
    /// <summary>Times the device ran out of data (AAudio getXRunCount, AudioTrack getUnderrunCount).</summary>
    int XRunCount { get; }
    /// <summary>Set asynchronously (AAudio error callback) when the device was lost.</summary>
    bool Disconnected { get; }
    void Start();
    void Pause();
}

/// <summary>Opens a device stream for <paramref name="channels"/> channels; null when no output is available.</summary>
public delegate IPcmSink? PcmSinkFactory(int channels);

/// <summary>
/// The clock that paces the guest while no output device is open (<see cref="BufferedPcmStream"/>). The default is
/// <see cref="GuestPacingClock"/>, the guest clock as the desktop's sceAudioOutOutput paces a port without a host
/// stream: it follows the emulation's pause, speed and turbo mode, never the host's wall clock by itself. Tests pass a
/// clock they move themselves.
/// </summary>
public interface IPcmPacingClock
{
    /// <summary>The clock's reading, in seconds.</summary>
    double Seconds { get; }

    /// <summary>No pacing at all (turbo mode): grains return at once.</summary>
    bool SkipPacing { get; }

    /// <summary>Waits on <paramref name="gate"/> (held by the caller; released while waiting, so Resume/Dispose can
    /// pulse it) for at most <paramref name="seconds"/> of this clock's time. May return early; the caller reads
    /// <see cref="Seconds"/> again.</summary>
    void Wait(object gate, double seconds);
}

/// <summary>The guest clock (<see cref="GuestClock"/>) as the pacing clock of a stream without a device.</summary>
public sealed class GuestPacingClock : IPcmPacingClock
{
    public static readonly GuestPacingClock Instance = new();

    private GuestPacingClock() { }

    public double Seconds => GuestClock.Seconds;

    public bool SkipPacing => GuestClock.Turbo;

    public void Wait(object gate, double seconds)
    {
        // guest seconds to host time at the current speed; at most 0.5 s per wait so a stopped clock (emulation
        // paused) is looked at again
        double speed = GuestClock.Speed > 0 ? GuestClock.Speed : 1.0;
        double hostSeconds = Math.Clamp(seconds / speed, 0.001, 0.5);
        Monitor.Wait(gate, TimeSpan.FromSeconds(hostSeconds));
    }
}

/// <summary>
/// The buffering policy of the desktop OpenAL backend (src/VitaSharp.Desktop/Host/OpenAlAudio.cs), applied to a
/// device whose period is <c>FramesPerBurst</c>: up to <see cref="Capacity"/> grains queued before the guest blocks
/// (two device periods plus two grains, never fewer than four), playback (re)starting once <see cref="StartGrains"/>
/// (one period plus a grain) are buffered.
/// </summary>
public readonly record struct PcmBufferPolicy(int Capacity, int StartGrains, int BurstGrains)
{
    public static PcmBufferPolicy For(int grain, int guestRate, int deviceRate, int burstFrames)
    {
        grain = Math.Max(1, grain);
        // one device period in guest samples (the stream is resampled when the rates differ)
        long burst = deviceRate > 0 ? (long)Math.Max(1, burstFrames) * guestRate / deviceRate : burstFrames;
        int burstGrains = (int)Math.Max(1, (burst + grain - 1) / grain);
        int capacity = Math.Max(4, 2 * burstGrains + 2);
        return new PcmBufferPolicy(capacity, Math.Min(capacity, burstGrains + 1), burstGrains);
    }
}

/// <summary>
/// A guest audio port's host stream on Android (<see cref="IAudioStream"/>), over an <see cref="IPcmSink"/>:
/// <list type="bullet">
/// <item>buffering as on the desktop (<see cref="PcmBufferPolicy"/>): the device buffer is sized to the capacity, the
///   first grains are written before the stream starts, Submit blocks while the buffer is full (this paces the guest
///   like the Vita's output does);</item>
/// <item>underruns: a dry spell is counted once (the device's xrun counter moved since the previous grain), like the
///   OpenAL source stopping; the next grain plays at once, with no silence of ours before it (the OpenAL-style
///   re-buffer to the start threshold, <see cref="RebufferAfterUnderrun"/>, cost a burst plus a grain per dry spell);</item>
/// <item>the device's native rate: the sink runs at the rate the device reports and the guest's 48 kHz is resampled
///   (<see cref="LinearResampler"/>) when they differ, which keeps AAudio on its low-latency path;</item>
/// <item>device changes: a disconnected sink (headphones, Bluetooth, USB) is closed and a new one opened on the next
///   grain, on the guest's thread (never in the device callback); without a device the guest is paced by the clock.</item>
/// </list>
/// Thread use: Submit from the port's guest thread; Pause/Resume from the activity; PendingSamples from any thread.
/// </summary>
public sealed class BufferedPcmStream : IAudioStream
{
    private const long WriteTimeoutNanos = 200_000_000;
    private const double ReopenRetrySeconds = 1.0;

    private readonly PcmSinkFactory _factory;
    private readonly Action<BufferedPcmStream>? _closed;
    private readonly Func<bool> _stopRequested;
    private readonly object _lock = new();
    private readonly LinearResampler _resampler;
    private IPcmSink? _sink;
    private PcmBufferPolicy _policy;
    private short[] _scaled = [], _resampled = [], _silence = [];
    private bool _started, _paused, _disposed, _reopen;
    private int _xrunsSeen, _underruns, _reopens;
    private long _primedFrames;
    // the device buffer the stream holds now (frames), the most it may grow to, and how often it grew
    private int _bufferFrames, _maxBufferFrames, _growths;
    private double _nextReopenAt;
    // retrying a missing device: host time (the device's availability is the host's)
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    // pacing while no device is open: guest time, from the first grain of each stretch without a device
    private readonly IPcmPacingClock _pacingClock;
    private double _paceAt;
    private bool _pacing;

    public int Rate { get; }
    public int Channels { get; }
    public int Grain { get; }

    /// <param name="stopRequested">Whether the submitting thread is being stopped (a save state load, the end of the
    /// emulation): a grain waiting for room while the device is paused is dropped then. By default the stop request of
    /// the calling guest thread, as the desktop's OpenAL stream checks it.</param>
    /// <param name="pacingClock">The clock that paces the guest while no device is open; by default the guest clock
    /// (<see cref="GuestPacingClock"/>).</param>
    public BufferedPcmStream(PcmSinkFactory factory, int rate, int channels, int grain, Action<BufferedPcmStream>? closed = null,
        Func<bool>? stopRequested = null, IPcmPacingClock? pacingClock = null)
    {
        _factory = factory;
        _pacingClock = pacingClock ?? GuestPacingClock.Instance;
        _closed = closed;
        _stopRequested = stopRequested ?? (() => VitaSharp.Core.Kernel.GuestThread.Current?.Core.StopRequested == true);
        Rate = rate;
        Channels = Math.Max(1, channels);
        Grain = Math.Max(1, grain);
        _resampler = new LinearResampler(Channels);
        lock (_lock)
        {
            Open();
        }
    }

    public float Volume { get; set; } = 1;
    public int Underruns => Volatile.Read(ref _underruns);
    /// <summary>Times the device stream was reopened (device change or disconnect).</summary>
    public int Reopens => Volatile.Read(ref _reopens);
    public PcmBufferPolicy Policy => _policy;
    public IPcmSink? Sink => _sink;

    private void Open()
    {
        _sink = null;
        IPcmSink? pcmSink;
        try
        {
            pcmSink = _factory(Channels);
        }
        catch (Exception e)
        {
            Log.Warn($"Audio: opening the output failed: {e.Message}");
            pcmSink = null;
        }
        if (pcmSink == null)
        {
            _nextReopenAt = _clock.Elapsed.TotalSeconds + ReopenRetrySeconds;
            Log.WarnOnce("android-audio-none", "Audio: no output device; the guest is paced by the clock until one comes back");
            return;
        }
        _policy = PcmBufferPolicy.For(Grain, Rate, pcmSink.SampleRate, pcmSink.FramesPerBurst);
        long deviceGrain = (long)Grain * pcmSink.SampleRate / Rate;
        int asked = (int)Math.Min(int.MaxValue, _policy.Capacity * Math.Max(1, deviceGrain));
        int got = pcmSink.SetBufferSize(asked);
        if (got > 0 && got < asked)
        {
            Log.Info($"Audio: the device holds {got} frames, not {asked}: the stream queues less than {_policy.Capacity} grains");
        }

        _bufferFrames = got > 0 ? got : asked;
        _maxBufferFrames = Math.Max(_bufferFrames, (int)Math.Min(int.MaxValue, (long)MaxQueueMs * pcmSink.SampleRate / 1000));
        _growths = 0;

        _resampler.Reset(Rate, pcmSink.SampleRate);
        _xrunsSeen = pcmSink.XRunCount;
        _started = false;
        _primedFrames = 0;
        _pacing = false; // a later stretch without a device paces from its own first grain
        _sink = pcmSink;
        Log.Info($"Audio: {Describe()}");
    }

    private void Close()
    {
        IPcmSink? pcmSink = _sink;
        _sink = null;
        if (pcmSink == null)
        {
            return;
        }

        try
        {
            pcmSink.Pause();
        }
        catch (Exception e)
        {
            // the stream closes anyway (Dispose below); the reason goes to the log
            Log.Warn($"Audio: pausing the output before closing it: {e.Message}");
        }
        try
        {
            pcmSink.Dispose();
        }
        catch (Exception e)
        {
            Log.Warn($"Audio: closing the output: {e.Message}");
        }
    }

    /// <summary>The device configuration changed (AudioDeviceCallback): reopen at the next grain.</summary>
    public void RequestReopen() => Volatile.Write(ref _reopen, true);

    public string Describe()
    {
        IPcmSink? pcmSink = _sink;
        if (pcmSink == null)
        {
            return $"stream {Rate} Hz grain {Grain}: no output device, paced by the clock, underruns {Underruns}";
        }

        double grainMs = Grain * 1000.0 / Rate;
        double deviceMs = 1000.0 / pcmSink.SampleRate;
        // the queue the device really holds (it may hold less than the policy asks, or grow after underruns)
        double heldGrains = _bufferFrames * (double)Rate / pcmSink.SampleRate / Grain;
        long queued = Math.Max(0, pcmSink.FramesWritten - pcmSink.FramesRead);
        return $"{pcmSink.Description} {pcmSink.SampleRate} Hz{(pcmSink.SampleRate != Rate ? $" (resampled from {Rate})" : "")}, burst {pcmSink.FramesPerBurst} frames " +
               $"({pcmSink.FramesPerBurst * deviceMs:F1} ms); stream grain {Grain}: asks {_policy.Capacity} grains ({_policy.Capacity * grainMs:F1} ms), " +
               $"holds {_bufferFrames} frames ({_bufferFrames * deviceMs:F1} ms, {heldGrains:F1} grains{(_growths > 0 ? $", grew {_growths}x after underruns" : "")}, at most {_maxBufferFrames}), " +
               $"queued now {queued} frames, starts at {_policy.StartGrains}, latency ~{_policy.StartGrains * grainMs + pcmSink.FramesPerBurst * deviceMs:F0} ms, " +
               $"underruns {Underruns} (device xruns {pcmSink.XRunCount}){(Reopens > 0 ? $", reopened {Reopens}x" : "")}";
    }

    public void Submit(ReadOnlySpan<short> interleaved)
    {
        if (interleaved.IsEmpty)
        {
            return;
        }

        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            if (_sink is { } cur && (cur.Disconnected || Volatile.Read(ref _reopen)))
            {
                Reopen(cur.Disconnected ? "the output device was disconnected" : "the output device changed");
            }

            if (_sink == null && _clock.Elapsed.TotalSeconds >= _nextReopenAt)
            {
                Open();
            }

            if (_sink == null)
            {
                Pace(interleaved.Length / Channels);
                return;
            }

            ReadOnlySpan<short> data = Prepare(interleaved);
            for (int attempt = 0; attempt < 2; attempt++)
            {
                int r = WriteGrain(data);
                if (r >= 0)
                {
                    return;
                }

                if (r != PcmSinkStatus.Disconnected)
                {
                    Log.WarnOnce("android-audio-write", $"Audio: write failed ({r})");
                    Pace(interleaved.Length / Channels);
                    return;
                }
                Reopen("the output device was disconnected");
                if (_sink == null)
                {
                    Pace(interleaved.Length / Channels);
                    return;
                }
                data = Prepare(interleaved);
            }
        }
    }

    private void Reopen(string why)
    {
        Volatile.Write(ref _reopen, false);
        Close();
        Interlocked.Increment(ref _reopens);
        Log.Info($"Audio: {why}: reopening the output");
        Open();
        if (_sink != null && _paused)
        {
            _sink.Pause();
        }
    }

    /// <summary>Volume, then the device rate.</summary>
    private ReadOnlySpan<short> Prepare(ReadOnlySpan<short> data)
    {
        float vol = Volume;
        if (vol != 1)
        {
            if (_scaled.Length < data.Length)
            {
                _scaled = new short[data.Length];
            }

            for (int i = 0; i < data.Length; i++)
            {
                _scaled[i] = (short)Math.Clamp((int)(data[i] * vol), short.MinValue, short.MaxValue);
            }

            data = _scaled.AsSpan(0, data.Length);
        }
        if (!_resampler.Active)
        {
            return data;
        }

        int need = _resampler.MaxOutputFrames(data.Length / Channels) * Channels;
        if (_resampled.Length < need)
        {
            _resampled = new short[need];
        }

        int frames = _resampler.Process(data, _resampled);
        return _resampled.AsSpan(0, frames * Channels);
    }

    private int WriteGrain(ReadOnlySpan<short> data)
    {
        IPcmSink pcmSink = _sink!;
        int frames = data.Length / Channels;
        if (_started)
        {
            int x = pcmSink.XRunCount;
            if (x != _xrunsSeen)
            {
                // the device played silence since the previous grain: one dry spell, counted once
                _xrunsSeen = x;
                Interlocked.Increment(ref _underruns);
                Grow(pcmSink);
            }
            // completely drained: the grain plays at once, with no silence of ours before it (each re-buffer to the
            // start threshold added a burst plus a grain, >= 43 ms on the phone, to every dry spell); the old
            // OpenAL-style re-buffer only with VITASHARP_AUDIO_REBUFFER=1 (A/B)
            if (RebufferAfterUnderrun && pcmSink.FramesWritten - pcmSink.FramesRead <= 0 && _policy.StartGrains > 1)
            {
                int pad = (int)((long)(_policy.StartGrains - 1) * Grain * pcmSink.SampleRate / Rate);
                int r = WriteSilence(pcmSink, pad);
                if (r < 0)
                {
                    return r;
                }
            }
        }
        int done = 0;
        while (done < frames)
        {
            // before the start the buffer has room for every primed grain (capacity >= start threshold): no wait
            int n = pcmSink.Write(data[(done * Channels)..], _started ? WriteTimeoutNanos : 0);
            if (n < 0)
            {
                return n;
            }

            done += n;
            if (n > 0)
            {
                continue;
            }

            if (!_started)
            {
                Start(pcmSink);
                continue;
            }
            // full: wait for room; while the activity is paused the device does not drain, so wait for Resume, or for
            // the stop of the submitting thread: a load state pauses the emulation (and so this stream) and then stops
            // the guest threads, and the audio thread blocked here made the load fail ("thread 'AudioOutput' did not
            // stop", F1 2011 during its opening films)
            while (_paused && !_disposed && !_stopRequested())
            {
                Monitor.Wait(_lock, 100);
            }

            if (_disposed || pcmSink.Disconnected)
            {
                return pcmSink.Disconnected ? PcmSinkStatus.Disconnected : 0;
            }

            if (_stopRequested())
            {
                return 0; // the rest of this grain is dropped: the thread is going away
            }
        }
        if (!_started)
        {
            _primedFrames += frames;
            if (_primedFrames >= (long)_policy.StartGrains * Grain * pcmSink.SampleRate / Rate)
            {
                Start(pcmSink);
            }
        }
        return done;
    }

    /// <summary>After the device ran completely dry, write silence up to the start threshold before the next grain
    /// (VITASHARP_AUDIO_REBUFFER=1; default off: the next grain plays at once).</summary>
    public static bool RebufferAfterUnderrun { get; set; } = Environment.GetEnvironmentVariable(EnvVars.AudioRebuffer) == "1";
    /// <summary>
    /// An underrun: the buffer grows by one device burst, up to <see cref="MaxQueueMs"/>, so the next delay of the
    /// guest's mixer as long as this one is covered (Oboe's LatencyTuner: setBufferSizeInFrames + one burst at each
    /// new xrun, never shrinking). It adds latency only after an underrun, and only on the stream that had it. A device
    /// at its capacity (a shared AAudio stream with blocking writes) keeps its size; a ring sink grows.
    /// </summary>
    private void Grow(IPcmSink pcmSink)
    {
        if (_bufferFrames >= _maxBufferFrames)
        {
            return;
        }

        int want = (int)Math.Min(_maxBufferFrames, (long)_bufferFrames + Math.Max(1, pcmSink.FramesPerBurst));
        int got = pcmSink.SetBufferSize(want);
        if (got <= _bufferFrames)
        {
            // the device holds no more: stop asking
            _maxBufferFrames = _bufferFrames;
            Log.Info($"Audio: underrun: the device keeps {_bufferFrames} frames ({_bufferFrames * 1000.0 / pcmSink.SampleRate:F1} ms), it holds no more");
            return;
        }

        _bufferFrames = got;
        _growths++;
        Log.Info($"Audio: underrun: the stream's buffer grows to {got} frames ({got * 1000.0 / pcmSink.SampleRate:F1} ms, at most {_maxBufferFrames})");
    }

    /// <summary>The most a stream's buffer grows to after underruns, in ms (VITASHARP_AUDIO_MAX_QUEUE_MS, default 250;
    /// at most the device's or the ring's size).</summary>
    public static int MaxQueueMs { get; set; } = int.TryParse(Environment.GetEnvironmentVariable(EnvVars.AudioMaxQueueMs), out int ms) && ms >= 0 ? ms : 250;

    /// <summary>The device buffer the stream holds now, in frames (grows after underruns).</summary>
    public int BufferFrames => _bufferFrames;

    /// <summary>Times the buffer grew after an underrun.</summary>
    public int BufferGrowths => _growths;

    private void Start(IPcmSink pcmSink)
    {
        _started = true;
        _xrunsSeen = pcmSink.XRunCount;
        if (!_paused)
        {
            pcmSink.Start();
        }
    }

    private int WriteSilence(IPcmSink pcmSink, int frames)
    {
        int n = frames * Channels;
        if (_silence.Length < n)
        {
            _silence = new short[n];
        }

        return pcmSink.Write(_silence.AsSpan(0, n), 0);
    }

    /// <summary>No device: the grain returns when the guest clock reaches its end, so the guest keeps the pace the
    /// Vita's output gives it. The schedule starts at the first grain without a device (not when the stream was made:
    /// the time before the first grain is no credit for a burst) and restarts after a gap of more than 0.1 s.</summary>
    private void Pace(int frames)
    {
        if (_pacingClock.SkipPacing)
        {
            return;
        }

        double now = _pacingClock.Seconds;
        if (!_pacing || _paceAt < now - 0.1)
        {
            _paceAt = now;
            _pacing = true;
        }

        _paceAt += (double)frames / Rate;
        // the wait can end early (a pulse, a coarse timer): wait again for the rest
        while (!_disposed && !_stopRequested())
        {
            double rest = _paceAt - _pacingClock.Seconds;
            if (rest <= 0)
            {
                break;
            }

            _pacingClock.Wait(_lock, rest);
        }
    }

    public int PendingSamples
    {
        get
        {
            IPcmSink? pcmSink = _sink;
            if (pcmSink == null)
            {
                return 0;
            }

            long q = Math.Max(0, pcmSink.FramesWritten - pcmSink.FramesRead);
            return (int)Math.Min(int.MaxValue, q * Rate / Math.Max(1, pcmSink.SampleRate));
        }
    }

    /// <summary>Activity onPause: the device stops consuming; a Submit waiting for room waits for Resume.</summary>
    public void Pause()
    {
        _paused = true;
        try
        {
            _sink?.Pause();
        }
        catch (Exception e)
        {
            // a device that refuses to pause keeps draining what is queued; the next Resume starts it again
            Log.Warn($"Audio: pausing the output failed: {e.Message}");
        }
    }

    public void Resume()
    {
        _paused = false;
        try
        {
            if (_started)
            {
                _sink?.Start();
            }
        }
        catch (Exception e)
        {
            // the output stays silent until the device is reopened (a device change, Disconnected): say so in the log
            Log.Warn($"Audio: restarting the output after the pause failed: {e.Message}");
        }
        lock (_lock)
        {
            Monitor.PulseAll(_lock);
        }
    }

    public void Dispose()
    {
        _disposed = true;
        lock (_lock)
        {
            Monitor.PulseAll(_lock);
            Close();
        }
        _closed?.Invoke(this);
    }
}

/// <summary>
/// Linear-interpolation sample-rate converter for interleaved 16-bit audio, continuous across calls (the guest's
/// 48 kHz grains to a 44.1 kHz device, for example). Only used when the device's native rate differs from the guest's.
/// </summary>
public sealed class LinearResampler(int channels)
{
    private readonly int _channels = Math.Max(1, channels);
    private short[] _last = new short[Math.Max(1, channels)];
    private bool _haveLast;
    private double _pos, _step = 1;

    public bool Active { get; private set; }

    public void Reset(int inRate, int outRate)
    {
        Active = inRate > 0 && outRate > 0 && inRate != outRate;
        _step = Active ? (double)inRate / outRate : 1;
        _pos = 0;
        _haveLast = false;
        _last = new short[_channels];
    }

    public int MaxOutputFrames(int inputFrames) => (int)Math.Ceiling((inputFrames + 1) / _step) + 1;

    /// <summary>Resamples <paramref name="input"/> into <paramref name="output"/>; returns the output frames.</summary>
    public int Process(ReadOnlySpan<short> input, Span<short> output)
    {
        int ch = _channels, frames = input.Length / ch;
        if (frames == 0)
        {
            return 0;
        }
        // the frames of this call, preceded by the previous call's last one (index 0) when there is one;
        // _pos is the next output position on that index scale
        int off = _haveLast ? 1 : 0, n = frames + off, o = 0;
        while (true)
        {
            int i0 = (int)_pos;
            if (i0 + 1 >= n)
            {
                break; // needs a frame of the next call
            }

            double t = _pos - i0;
            for (int c = 0; c < ch; c++)
            {
                int a = i0 < off ? _last[c] : input[(i0 - off) * ch + c];
                int b = input[(i0 + 1 - off) * ch + c];
                output[o * ch + c] = (short)Math.Round(a + (b - a) * t);
            }
            o++;
            _pos += _step;
        }
        for (int c = 0; c < ch; c++)
        {
            _last[c] = input[(frames - 1) * ch + c];
        }

        _haveLast = true;
        // the last frame becomes index 0 of the next call
        _pos -= n - 1;
        return o;
    }
}
