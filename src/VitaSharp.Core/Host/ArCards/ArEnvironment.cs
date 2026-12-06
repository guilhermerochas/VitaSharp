using System.Diagnostics;
using System.Numerics;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Host.ArCards;

/// <summary>
/// The "Ambiente AR virtual" of the option "Ativar cartas VR" (<see cref="ArCardsOption"/>): a table with cards seen by a
/// virtual Vita whose pose the player controls. It is the Vita's rear camera (<see cref="ICameraSource"/>: the picture
/// rendered from the pose) and its motion sensors (<see cref="IMotionSource"/>: the gravity and rotation of the same
/// pose), so what the game sees through the camera and what it reads from the accelerometer always agree. The front
/// camera keeps its own source. Platform neutral (desktop and Android share it); thread-safe.
/// </summary>
public sealed partial class ArEnvironment : ICameraSource, IMotionSource
{
    /// <summary>Sample spacing of the sensors in microseconds (250 Hz, like <see cref="Input.VirtualMotion"/>).</summary>
    public const long StepUs = 4000;
    /// <summary>Fastest rotation the sensors report (rad/s): SceMotion's gyro clamp, 5 turns a second.</summary>
    public const float MaxRate = 5 * 2 * MathF.PI;
    private const long MaxCatchUpUs = 1_000_000;

    /// <summary>Keys that re-centre in this mode besides the mapped "Recentralizar" (B, keypad 2): the 2 of the
    /// number row (key name of KeyNames.cs).</summary>
    public static readonly string[] RecenterKeys = ["Number2"];

    /// <summary>Keys that tilt back in this mode besides the mapped "Inclinar para trás" (G, keypad 5): the 5 of the
    /// number row.</summary>
    public static readonly string[] TiltBackKeys = ["Number5"];

    private readonly object _lock = new();
    private readonly ArScene _scene;
    private readonly ICameraSource? _front;
    private ArPose _pose = ArPose.OverTable;
    // where the controls want the Vita: the pose follows it smoothly (ArEnvironment.Controls.cs)
    private ArPose _goal = ArPose.OverTable;
    private readonly ArPose _home = ArPose.OverTable;
    private long _version;
    // sensors: the orientation of the last sample and its host time
    private long _lastUs = -1;
    private Quaternion _sampled;
    // the lens position of the last sample, its velocity and the smoothed linear acceleration (world, m and s)
    private Vector3 _sampledPosition, _velocity, _linear;
    // the trajectory of the moving pose, one point per StepUs of Tick (host time, orientation, lens position): the
    // sensors sample these points, the very poses the camera showed; a jump of Pose is not on it
    private const int TrajectoryLength = 256;
    private readonly long[] _trajectoryUs = new long[TrajectoryLength];
    private readonly Quaternion[] _trajectoryOrientation = new Quaternion[TrajectoryLength];
    private readonly Vector3[] _trajectoryPosition = new Vector3[TrajectoryLength];
    private bool _jumped;

    /// <summary>Standard gravity (m/s²): the accelerometer reads the linear acceleration in these units of G.</summary>
    public const float StandardGravity = 9.80665f;
    /// <summary>The linear acceleration closes this share of the gap each sample (the prototype's smoothing).</summary>
    public const float LinearSmoothing = 0.25f;
    /// <summary>The accelerometer's range in G on each axis (the prototype's clamp).</summary>
    public const float AccelerometerRange = 7f;

    /// <param name="scene">The table and cards (null = the default layout with the generic markers).</param>
    /// <param name="front">The Vita's front camera, which keeps its own setting (null = grey).</param>
    public ArEnvironment(ArScene? scene = null, ICameraSource? front = null)
    {
        _scene = scene ?? new ArScene();
        _front = front;
        Array.Fill(_trajectoryUs, long.MinValue);
    }

    /// <summary>Bumped on every change of the pose or the scene: the camera renders only when it moved.</summary>
    public long Version => Interlocked.Read(ref _version);

    public ArPose Pose
    {
        get
        {
            lock (_lock)
            {
                return _pose;
            }
        }
        set
        {
            lock (_lock)
            {
                _pose = value.Clamped(_scene);
                _goal = _pose;
                // a jump, not a movement: the next sensor read turns and moves over its stretch (Generate)
                _jumped = true;
                Interlocked.Increment(ref _version);
            }
        }
    }

    /// <summary>Where the controls are taking the Vita; <see cref="Pose"/> follows it smoothly (<see cref="Tick"/>).</summary>
    public ArPose Goal
    {
        get
        {
            lock (_lock)
            {
                return _goal;
            }
        }
    }

    /// <summary>Changes the scene (background, cards) under the environment's lock.</summary>
    public void EditScene(Action<ArScene> edit)
    {
        lock (_lock)
        {
            edit(_scene);
            UpdateBackdropLocked();
            Interlocked.Increment(ref _version);
        }
    }

    // "Minha webcam atras": the host's rear camera source, its stream while that background is chosen, its last frame
    private ICameraSource? _backdropCamera;
    private ICameraStream? _backdropStream;
    private byte[] _backdropRgba = [];
    private long _backdropSequence;
    private bool _backdropWarned;

    /// <summary>The host's webcam for the "Minha webcam atras" background (the rear camera's own source; null = none,
    /// the background is grey).</summary>
    public ICameraSource? BackdropCamera
    {
        get
        {
            lock (_lock)
            {
                return _backdropCamera;
            }
        }
        set
        {
            lock (_lock)
            {
                _backdropStream?.Dispose();
                _backdropStream = null;
                _backdropCamera = value;
                UpdateBackdropLocked();
                Interlocked.Increment(ref _version);
            }
        }
    }

    /// <summary>Why the card PDF gave no card (shown in the panel), or null.</summary>
    public string? CardNotice
    {
        get
        {
            lock (_lock)
            {
                return _scene.PdfNotice;
            }
        }
    }

    /// <summary>The webcam background is chosen but no webcam picture arrives (none, or not started yet): it is grey.</summary>
    public bool WebcamMissing
    {
        get
        {
            lock (_lock)
            {
                return _scene.Background == ArBackground.Webcam && (_backdropStream == null || _backdropStream.Frames.Sequence == 0);
            }
        }
    }

    /// <summary>Opens the webcam while its background is chosen and closes it otherwise.</summary>
    private void UpdateBackdropLocked()
    {
        if (_scene.Background != ArBackground.Webcam)
        {
            if (_backdropStream != null)
            {
                _backdropStream.Dispose();
                _backdropStream = null;
                _backdropSequence = 0;
            }

            return;
        }

        if (_backdropStream == null && _backdropCamera != null)
        {
            try
            {
                _backdropStream = _backdropCamera.Open(CameraFacing.Back, 640, 480, 30);
            }
            catch (Exception e) when (e is IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                Log.Warn($"AR cards: the webcam for the background could not open: {e.Message}");
            }
        }

        if (_backdropStream == null && !_backdropWarned)
        {
            _backdropWarned = true;
            Log.Warn("AR cards: background \"Minha webcam atras\" without a webcam: grey background (pick a webcam as the back camera in Settings > Emulation)");
        }
    }

    /// <summary>Back to "Segurando sobre a mesa" (the pose eases there; the yaw unwinds the shortest way).</summary>
    public void Recenter()
    {
        lock (_lock)
        {
            ArPose home = _home.Clamped(_scene);
            _goal = home with { Yaw = _goal.Yaw + MathF.IEEERemainder(home.Yaw - _goal.Yaw, 2 * MathF.PI) };
            _grabbed = null;
            Interlocked.Increment(ref _version);
        }

        Log.Info("AR cards: Vita re-centred (" + _home.Describe() + ")");
    }

    /// <summary>The keyboard and controller state in this mode: <paramref name="held"/> from the mapped controls (its
    /// Recenter is the mapped "Recentralizar": B, keypad 2); the 2 of the number row (<see cref="RecenterKeys"/>)
    /// re-centres too and the 5 of the number row (<see cref="TiltBackKeys"/>) tilts back.</summary>
    public void SetKeys(IReadOnlySet<string> keys, ArHeldControls held)
    {
        bool recenter = held.Recenter;
        foreach (string key in RecenterKeys)
        {
            recenter |= keys.Contains(key);
        }

        float tiltBack = held.TiltBack;
        foreach (string key in TiltBackKeys)
        {
            if (keys.Contains(key))
            {
                tiltBack = 1f;
            }
        }

        SetHeld(held with { Recenter = recenter, TiltBack = tiltBack });
    }

    /// <summary>Only the re-centre controls (the mapped one and the 2 key); the other held controls stay.</summary>
    public void SetKeys(IReadOnlySet<string> keys, bool mappedRecenter)
    {
        ArHeldControls held;
        lock (_lock)
        {
            held = _held;
        }

        SetKeys(keys, held with { Recenter = mappedRecenter });
    }

    /// <summary>Renders the current rear-camera picture into <paramref name="rgba"/>.</summary>
    public void Render(Span<byte> rgba, int width, int height)
    {
        lock (_lock)
        {
            int backdropWidth = 0;
            int backdropHeight = 0;
            if (_backdropStream != null && _backdropStream.Frames.CopyLatest(ref _backdropRgba, out backdropWidth, out backdropHeight, out long sequence))
            {
                _backdropSequence = sequence;
            }

            ArRenderer.Render(_scene, _pose, rgba, width, height, _backdropRgba, backdropWidth, backdropHeight);
        }
    }

    /// <summary>What the rear camera shows, for the log and the F8 capture.</summary>
    public string Describe()
    {
        lock (_lock)
        {
            string webcam = _scene.Background != ArBackground.Webcam ? ""
                : _backdropStream == null ? " (no webcam: grey)" : " (webcam " + string.Join(", ", _backdropCamera?.DeviceNames ?? []) + ")";
            return "Ambiente AR virtual (Ativar cartas VR): " + _scene.Describe() + webcam + "; Vita " + _pose.Describe();
        }
    }

    // ------------------------------------------------------------------ ICameraSource

    public IReadOnlyList<string> DeviceNames => ["Ambiente AR virtual"];

    public ICameraStream? Open(CameraFacing facing, int width, int height, int fps)
    {
        if (facing == CameraFacing.Front)
        {
            if (_front == null)
            {
                Log.Info("Camera: Front camera set to none, grey frames");
                return null;
            }

            return _front.Open(facing, width, height, fps);
        }

        int w = width > 0 ? width : 640;
        int h = height > 0 ? height : 480;
        lock (_lock)
        {
            _pictureAspect = w / (float)h;
        }

        Log.Info($"Camera: Back camera -> {Describe()}, {w}x{h} at {fps} fps");
        return new Stream(this, w, h, fps);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _backdropStream?.Dispose();
            _backdropStream = null;
        }

        _front?.Dispose();
    }

    /// <summary>Renders the picture on its own thread at the camera's rate, only when the pose or the scene changed.</summary>
    private sealed class Stream : ICameraStream
    {
        private readonly ArEnvironment _owner;
        private readonly int _width, _height, _intervalMs;
        private readonly byte[] _rgba;
        private readonly ManualResetEventSlim _stop = new();
        private readonly Thread _thread;
        private long _renderedVersion = -1;

        public Stream(ArEnvironment owner, int width, int height, int fps)
        {
            _owner = owner;
            _width = width;
            _height = height;
            _intervalMs = 1000 / Math.Clamp(fps, 1, 120);
            _rgba = new byte[width * height * 4];
            RenderIfChanged();
            _thread = new Thread(Run) { IsBackground = true, Name = "AR camera" };
            _thread.Start();
        }

        public CameraFrameBuffer Frames { get; } = new();

        private void Run()
        {
            while (!_stop.Wait(_intervalMs))
            {
                _owner.Tick(NowUs());
                RenderIfChanged();
            }
        }

        private void RenderIfChanged()
        {
            long version = _owner.Version;
            if (version == _renderedVersion)
            {
                return;
            }

            _owner.Render(_rgba, _width, _height);
            Frames.Publish(_rgba, _width, _height);
            _renderedVersion = version;
        }

        public void Dispose()
        {
            _stop.Set();
            _thread.Join();
            _stop.Dispose();
        }
    }

    // ------------------------------------------------------------------ IMotionSource

    /// <summary>Always on: in this mode the virtual Vita is the motion source.</summary>
    public bool HasSensors => true;

    public int ReadSamples(Span<MotionSample> dest) => Generate(NowUs(), dest);

    /// <summary>Host monotonic time in microseconds (the time base of <see cref="Tick"/> and <see cref="Generate"/>).</summary>
    public static long NowUs() => (long)(Stopwatch.GetTimestamp() * (1_000_000.0 / Stopwatch.Frequency));

    /// <summary>
    /// The sensor samples from the previous call up to host time <paramref name="nowUs"/>, one every <see cref="StepUs"/>:
    /// the orientation turns from the last sampled one to the current pose over the stretch (so a jump of the pose is a
    /// short, bounded rotation for the gyroscope), the accelerometer reads the gravity of each orientation. The first call
    /// gives one sample of the current pose.
    /// </summary>
    public int Generate(long nowUs, Span<MotionSample> dest)
    {
        if (dest.Length == 0)
        {
            return 0;
        }

        Tick(nowUs);
        lock (_lock)
        {
            Quaternion target = _pose.Orientation;
            Vector3 targetPosition = _pose.Position;
            if (_lastUs < 0)
            {
                // on the clock of the trajectory (Tick's last step), so every later sample is one of its points
                _lastUs = _tickUs >= 0 ? _tickUs : nowUs;
                _sampled = target;
                _sampledPosition = targetPosition;
                _velocity = Vector3.Zero;
                _linear = Vector3.Zero;
                _jumped = false;
                dest[0] = new MotionSample((ulong)_lastUs, Input.VirtualMotion.Gravity(target), Vector3.Zero);
                return 1;
            }

            long steps = (nowUs - _lastUs) / StepUs;
            if (steps <= 0)
            {
                return 0;
            }

            if (steps > MaxCatchUpUs / StepUs)
            {
                _lastUs += (steps - MaxCatchUpUs / StepUs) * StepUs;
                steps = MaxCatchUpUs / StepUs;
            }

            int n = (int)Math.Min(steps, dest.Length);
            Quaternion start = _sampled;
            Vector3 startPosition = _sampledPosition;
            const float StepSeconds = StepUs / 1e6f;
            for (int i = 0; i < n; i++)
            {
                Quaternion next;
                Vector3 position;
                if (!_jumped && TrajectoryAtLocked(_lastUs + StepUs, out Quaternion onPath, out Vector3 placeOnPath))
                {
                    // moved by the controls: the pose the trajectory had at this sample's time
                    next = onPath;
                    position = placeOnPath;
                }
                else
                {
                    // a jump of Pose (or no trajectory there): turn and move to the pose over the stretch
                    float along = (i + 1) / (float)steps;
                    next = Quaternion.Normalize(Quaternion.Slerp(start, target, along));
                    position = Vector3.Lerp(startPosition, targetPosition, along);
                }

                // the lens's velocity and (smoothed) acceleration, as the prototype's sensors
                Vector3 velocity = (position - _sampledPosition) / StepSeconds;
                _linear = Vector3.Lerp(_linear, (velocity - _velocity) / StepSeconds, LinearSmoothing);
                _velocity = velocity;
                _sampledPosition = position;
                var delta = Quaternion.Normalize(Quaternion.Conjugate(_sampled) * next);
                if (delta.W < 0)
                {
                    delta = Quaternion.Negate(delta);
                }

                var axis = new Vector3(delta.X, delta.Y, delta.Z);
                float s = axis.Length();
                Vector3 gyro = s > 1e-9f ? axis / s * (2 * MathF.Atan2(s, delta.W) / (StepUs / 1e6f)) : Vector3.Zero;
                if (gyro.Length() > MaxRate)
                {
                    gyro = Vector3.Normalize(gyro) * MaxRate;
                }

                _lastUs += StepUs;
                _sampled = next;
                dest[i] = new MotionSample((ulong)_lastUs, Accelerometer(next, _linear), gyro);
            }

            if (n == steps)
            {
                _jumped = false;
            }

            return n;
        }
    }

    /// <summary>Keeps the pose of the Tick step that ended at <paramref name="us"/> (under the lock).</summary>
    private void RecordTrajectoryLocked(long us)
    {
        int slot = TrajectorySlot(us);
        _trajectoryUs[slot] = us;
        _trajectoryOrientation[slot] = _pose.Orientation;
        _trajectoryPosition[slot] = _pose.Position;
    }

    /// <summary>The pose of the trajectory at <paramref name="us"/>, if that step is still kept (under the lock).</summary>
    private bool TrajectoryAtLocked(long us, out Quaternion orientation, out Vector3 position)
    {
        int slot = TrajectorySlot(us);
        if (_trajectoryUs[slot] != us)
        {
            orientation = Quaternion.Identity;
            position = Vector3.Zero;
            return false;
        }

        orientation = _trajectoryOrientation[slot];
        position = _trajectoryPosition[slot];
        return true;
    }

    private static int TrajectorySlot(long us) => (int)(((us / StepUs) % TrajectoryLength + TrajectoryLength) % TrajectoryLength);

    /// <summary>
    /// What the accelerometer of a Vita in <paramref name="orientation"/> reads while its lens accelerates by
    /// <paramref name="linear"/> (world, m/s²): gravity minus the acceleration, in G, in the Vita's axes (held still and
    /// flat: (0, 0, -1)), each axis within <see cref="AccelerometerRange"/>.
    /// </summary>
    public static Vector3 Accelerometer(Quaternion orientation, Vector3 linear)
    {
        Vector3 world = new Vector3(0, 0, -1) - linear / StandardGravity;
        var device = Vector3.Transform(world, Quaternion.Conjugate(orientation));
        return Vector3.Clamp(device, new Vector3(-AccelerometerRange), new Vector3(AccelerometerRange));
    }
}
