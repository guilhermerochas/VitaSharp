using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Host;
using VitaSharp.Core.Util;

namespace VitaSharp.Libretro;

/// <summary>
/// The frontend's microphone. Its functions are for the frontend's thread only, so the guest's port asks and reads a ring,
/// and <see cref="Update"/> opens, reads and closes the device: it is on only while the guest has its port open.
/// </summary>
internal sealed unsafe class RetroMicrophone : IMicrophoneSource
{
    private readonly RetroMicrophoneInterface _api;
    private readonly Lock _lock = new();
    private readonly short[] _frame = new short[(int)(MaxRate * VBlank.PeriodSeconds) + 1];

    /// <summary>SceAudioIn's highest rate.</summary>
    private const int MaxRate = 48000;

    /// <summary>The port that is open (the Vita has one microphone, and so has the frontend).</summary>
    private Stream? _wanted;

    private Stream? _open;
    private void* _device;
    private double _due;

    private RetroMicrophone(RetroMicrophoneInterface api)
    {
        _api = api;
    }

    public IReadOnlyList<string> DeviceNames => ["the frontend's microphone"];

    /// <summary>Null when the frontend has no microphone, or the player turned it off there.</summary>
    public static RetroMicrophone? TryCreate()
    {
        var api = new RetroMicrophoneInterface { Version = RetroDeviceApi.MicrophoneVersion };
        if (RetroCore.Environment == null || RetroCore.Environment(RetroDeviceApi.EnvironmentGetMicrophoneInterface, &api) == 0
            || api.Version != RetroDeviceApi.MicrophoneVersion || api.Open == null || api.Close == null || api.SetState == null || api.Read == null)
        {
            return null;
        }

        return new RetroMicrophone(api);
    }

    public IMicrophoneStream? Open(int sampleRate)
    {
        var stream = new Stream(this, Math.Min(sampleRate, MaxRate));
        lock (_lock)
        {
            _wanted = stream;
        }

        return stream;
    }

    /// <summary>Once per retro_run, on the frontend's thread: what was heard in one frame.</summary>
    public void Update()
    {
        Stream? wanted;
        lock (_lock)
        {
            wanted = _wanted;
        }

        if (!ReferenceEquals(wanted, _open))
        {
            CloseDevice();
            _open = wanted;
            if (wanted != null)
            {
                OpenDevice(wanted.SampleRate);
            }
        }

        if (_device == null || wanted == null)
        {
            return;
        }

        _due += wanted.SampleRate * VBlank.PeriodSeconds;
        int count = Math.Min((int)_due, _frame.Length);
        _due -= count;
        int read;
        fixed (short* samples = _frame)
        {
            read = _api.Read(_device, samples, (nuint)count);
        }

        if (read > 0)
        {
            wanted.Ring.Write(_frame.AsSpan(0, Math.Min(read, count)));
        }
    }

    /// <summary>On the frontend's thread, when the game ends.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            _wanted = null;
        }

        CloseDevice();
        _open = null;
    }

    private void OpenDevice(int rate)
    {
        uint parameters = (uint)rate;
        _due = 0;
        _device = _api.Open(&parameters);
        if (_device != null && _api.SetState(_device, 1) == 0)
        {
            CloseDevice();
        }

        Log.Info(_device != null
            ? $"libretro: microphone: the frontend's is on at {rate} Hz"
            : "libretro: microphone: silence, the frontend did not open its own");
    }

    private void CloseDevice()
    {
        if (_device != null)
        {
            _api.Close(_device);
            _device = null;
        }
    }

    private void Closed(Stream stream)
    {
        lock (_lock)
        {
            if (ReferenceEquals(_wanted, stream))
            {
                _wanted = null;
            }
        }
    }

    private sealed class Stream(RetroMicrophone owner, int rate) : IMicrophoneStream
    {
        /// <summary>A quarter of a second.</summary>
        public MicrophoneRing Ring { get; } = new(rate / 4);

        public int SampleRate => rate;

        public string Description => $"the frontend's microphone at {rate} Hz";

        public int Available => Ring.Available;

        public int Read(Span<short> dest) => Ring.Read(dest);

        public void Dispose()
        {
            owner.Closed(this);
        }
    }
}
