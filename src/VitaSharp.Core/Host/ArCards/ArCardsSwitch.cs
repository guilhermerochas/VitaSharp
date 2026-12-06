using VitaSharp.Core.Util;

namespace VitaSharp.Core.Host.ArCards;

/// <summary>
/// "Ativar cartas VR" turned on and off while the game runs (the in-game panel's switch): the Vita's rear camera and
/// motion sensors go to the "Ambiente AR virtual" and back to their own sources at once, without restarting the game. A
/// camera stream the game already opened follows the switch (its frames come from the active source), so the game keeps
/// reading the same stream.
/// <para>Off, everything is passed through untouched: the front camera's and the rear camera's streams are the host's
/// own, their frames and frame numbers reach the game exactly as before (the stream's buffer only points at the host
/// stream's), and the motion sensors are the host's. The environment is only made when the option is first turned on
/// (or the panel first needs it), so an unused switch reads no file and creates no folder.</para>
/// </summary>
public sealed class ArCardsSwitch : ICameraSource, IMotionSource
{
    /// <summary>Added to the frame numbers at each switch, so a frame of the new source is never mistaken for one the
    /// game already has from the old source (Hle/Modules/Camera.cs caches the last frame by its number).</summary>
    private const long SequenceEpoch = 1L << 40;

    private readonly object _lock = new();
    private readonly ICameraSource? _camera;
    private readonly IMotionSource? _motion;
    private readonly Func<ArEnvironment> _create;
    private readonly List<SwitchStream> _streams = new();
    private ArEnvironment? _environment;
    private bool _enabled;
    private bool _touchOnly;
    private long _switches;
    // the host's rear camera stream of the last stream the game opened (the webcam background shares it)
    private ICameraStream? _latestOwn;

    /// <param name="camera">The cameras of the settings (the front camera always, the rear one while off).</param>
    /// <param name="motion">The motion sensors of the settings (while off).</param>
    /// <param name="create">Makes the environment (card pictures from the card folder), on first use.</param>
    /// <param name="enabled">The option at start (global setting or the game's own choice).</param>
    /// <param name="touchOnly">"Cliques e toques so para o jogo" at start (the game's own choice).</param>
    public ArCardsSwitch(ICameraSource? camera, IMotionSource? motion, Func<ArEnvironment> create, bool enabled, bool touchOnly = false)
    {
        _camera = camera;
        _motion = motion;
        _create = create;
        _touchOnly = touchOnly;
        if (enabled)
        {
            SetEnabled(true);
        }
    }

    /// <summary>Raised after every change of <see cref="Enabled"/> (the host saves the game's choice).</summary>
    public event Action<bool>? Changed;

    public bool Enabled
    {
        get
        {
            lock (_lock)
            {
                return _enabled;
            }
        }
    }

    /// <summary>The environment, made on first use (the panel shows it even while the option is off).</summary>
    public ArEnvironment Environment
    {
        get
        {
            lock (_lock)
            {
                return EnvironmentLocked();
            }
        }
    }

    /// <summary>Makes the environment on first use; its "Minha webcam atras" background is the host's rear camera,
    /// sharing the stream the game already opened (a webcam is opened once).</summary>
    private ArEnvironment EnvironmentLocked()
    {
        if (_environment == null)
        {
            _environment = _create();
            _environment.BackdropCamera = new SharedRearCamera(this);
        }

        return _environment;
    }

    /// <summary>The environment while the option is on, else null (what the controls drive).</summary>
    public ArEnvironment? Active
    {
        get
        {
            lock (_lock)
            {
                return _enabled ? _environment : null;
            }
        }
    }

    /// <summary>Raised after every change of <see cref="TouchOnly"/> (the host saves the game's choice).</summary>
    public event Action<bool>? TouchOnlyChanged;

    /// <summary>
    /// "Cliques e toques so para o jogo" (the panel's second switch): on, every click and touch on the game's screen is a
    /// plain touch of the front panel, as with the option off, and no mouse gesture moves the virtual Vita or a card
    /// (middle button drag, wheel, M + pointer); the keys and the controller still move the Vita. Off (the default), the
    /// mouse drives the environment as before.
    /// </summary>
    public bool TouchOnly
    {
        get
        {
            lock (_lock)
            {
                return _touchOnly;
            }
        }
    }

    /// <summary>The environment the mouse drives: the active one while <see cref="TouchOnly"/> is off, else null (the
    /// mouse then only touches the game).</summary>
    public ArEnvironment? MouseTarget
    {
        get
        {
            lock (_lock)
            {
                return _enabled && !_touchOnly ? _environment : null;
            }
        }
    }

    /// <summary>Turns "Cliques e toques so para o jogo" on or off now.</summary>
    public void SetTouchOnly(bool touchOnly)
    {
        lock (_lock)
        {
            if (_touchOnly == touchOnly)
            {
                return;
            }

            _touchOnly = touchOnly;
        }

        Log.Info(touchOnly
            ? "AR cards: clicks and touches only for the game: on (every click is a front touch; the mouse moves neither the Vita nor the cards)"
            : "AR cards: clicks and touches only for the game: off (the mouse moves the Vita and the cards again)");
        TouchOnlyChanged?.Invoke(touchOnly);
    }

    /// <summary>The environment's description for the F8 capture, with the state of <see cref="TouchOnly"/>.</summary>
    private string Describe() => Environment.Describe() + (TouchOnly ? "; clicks and touches only for the game: on" : "; clicks and touches only for the game: off");

    /// <summary>Turns the option on or off now: the open rear camera stream changes source at once.</summary>
    public void SetEnabled(bool enabled)
    {
        lock (_lock)
        {
            if (_enabled == enabled)
            {
                return;
            }

            _enabled = enabled;
            _switches++;
            if (enabled)
            {
                EnvironmentLocked();
                Capture.CaptureContext.RearCameraInfo = Describe;
            }
            else
            {
                Capture.CaptureContext.RearCameraInfo = null;
            }

            foreach (SwitchStream stream in _streams)
            {
                stream.Apply(enabled, _switches * SequenceEpoch);
            }
        }

        Log.Info(enabled
            ? "AR cards: on (Ativar cartas VR, in game): the rear camera and the motion sensors follow the Ambiente AR virtual"
            : "AR cards: off (in game): the rear camera and the motion sensors are back on their own sources");
        Changed?.Invoke(enabled);
    }

    // ------------------------------------------------------------------ ICameraSource

    public IReadOnlyList<string> DeviceNames => _camera?.DeviceNames ?? [];

    public ICameraStream? Open(CameraFacing facing, int width, int height, int fps)
    {
        if (facing == CameraFacing.Front)
        {
            return _camera?.Open(facing, width, height, fps);
        }

        // the host's rear camera opens as before; the environment's only when the option is (or gets) on
        ICameraStream? own = _camera?.Open(facing, width, height, fps);
        if (own != null)
        {
            Volatile.Write(ref _latestOwn, own);
        }
        var stream = new SwitchStream(this, own, width, height, fps);
        lock (_lock)
        {
            _streams.Add(stream);
            stream.Apply(_enabled, _enabled ? _switches * SequenceEpoch : 0);
        }

        return stream;
    }

    private void Closed(SwitchStream stream)
    {
        lock (_lock)
        {
            _streams.Remove(stream);
        }
    }

    public void Dispose()
    {
        _camera?.Dispose();
        _environment?.Dispose();
    }

    // ------------------------------------------------------------------ IMotionSource

    public bool HasSensors => Active is { } environment ? environment.HasSensors : _motion?.HasSensors ?? false;

    public int ReadSamples(Span<MotionSample> dest)
    {
        if (Active is { } environment)
        {
            return environment.ReadSamples(dest);
        }

        return _motion?.ReadSamples(dest) ?? 0;
    }

    /// <summary>The host's rear camera for the webcam background: the stream the game already holds from it when there
    /// is one (not owned: closing the background leaves it open), else its own.</summary>
    private sealed class SharedRearCamera(ArCardsSwitch owner) : ICameraSource
    {
        public IReadOnlyList<string> DeviceNames => owner._camera?.DeviceNames ?? [];

        public ICameraStream? Open(CameraFacing facing, int width, int height, int fps)
        {
            // no lock of the switch here: the environment calls this under its own lock
            if (Volatile.Read(ref owner._latestOwn) is { } own)
            {
                return new Borrowed(own.Frames);
            }

            return owner._camera?.Open(CameraFacing.Back, width, height, fps);
        }

        public void Dispose()
        {
        }

        private sealed class Borrowed(CameraFrameBuffer frames) : ICameraStream
        {
            public CameraFrameBuffer Frames => frames;

            public void Dispose()
            {
            }
        }
    }

    /// <summary>The rear camera stream the game holds: its buffer shows the host stream's frames (off) or the
    /// environment's (on).</summary>
    private sealed class SwitchStream : ICameraStream
    {
        private readonly ArCardsSwitch _owner;
        private readonly ICameraStream? _own;
        private readonly int _width, _height, _fps;
        private ICameraStream? _environment;

        public SwitchStream(ArCardsSwitch owner, ICameraStream? own, int width, int height, int fps)
        {
            _owner = owner;
            _own = own;
            _width = width;
            _height = height;
            _fps = fps;
        }

        public CameraFrameBuffer Frames { get; } = new();


        /// <summary>Called under the owner's lock.</summary>
        public void Apply(bool enabled, long sequenceBase)
        {
            if (enabled)
            {
                _environment ??= _owner._environment!.Open(CameraFacing.Back, _width, _height, _fps);
                Frames.Redirect(_environment?.Frames, sequenceBase);
            }
            else
            {
                Frames.Redirect(_own?.Frames, sequenceBase);
            }
        }

        public void Dispose()
        {
            Interlocked.CompareExchange(ref _owner._latestOwn, null, _own);
            _owner.Closed(this);
            _own?.Dispose();
            _environment?.Dispose();
        }
    }
}
