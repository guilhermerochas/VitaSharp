using System.Numerics;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Host.ArCards;

/// <summary>The held keyboard / controller controls of the virtual Vita (0..1 each; the approved prototype's keys).</summary>
public readonly record struct ArHeldControls(
    float TiltForward = 0, float TiltBack = 0, float TiltLeft = 0, float TiltRight = 0,
    float TwistLeft = 0, float TwistRight = 0, bool ZoomIn = false, bool ZoomOut = false,
    bool Shift = false, bool Grab = false, bool Recenter = false, bool Panel = false);

/// <summary>
/// The controls of the "Ambiente AR virtual" (approved prototype v3), all acting on <see cref="Goal"/>, which the
/// <see cref="Pose"/> follows smoothly in <see cref="Tick"/>:
/// <list type="bullet">
/// <item>middle button + drag turns (x) and tilts (y); with Shift it walks over the table (<see cref="MouseDrag"/>);</item>
/// <item>the wheel and PageUp / PageDown bring the Vita closer / farther (<see cref="Wheel"/>, zoom keys);</item>
/// <item>T/G/F/H tilt, Shift + T/G/F/H walk, R/Y twist, B / keypad 2 / 2 re-centre, keypad 5 / 5 tilt back (<see cref="SetHeld"/>);</item>
/// <item>M held with the pointer over a card drags that card on the table (<see cref="PointerMoved"/>, Grab);</item>
/// <item>controller: R3 switches the right stick between the game and the Vita; with it on the Vita, the stick turns and
/// tilts, L2 + stick walks, R2 + stick zooms (<see cref="SetPad"/>); its gyroscope turns the Vita (<see cref="AddGyro"/>).</item>
/// </list>
/// </summary>
public sealed partial class ArEnvironment
{
    /// <summary>Stick dead zone of the prototype.</summary>
    public const float StickDeadZone = 0.15f;
    /// <summary>A trigger counts as held from this far.</summary>
    public const float TriggerThreshold = 0.3f;
    /// <summary>The pose closes 1 - e^(-9 dt) of the gap to the goal each tick (prototype applyPose).</summary>
    public const float FollowRate = 9f;
    /// <summary>Mouse: radians per pixel for turning and tilting, metres per pixel for walking.</summary>
    public const float MouseRadiansPerPixel = 0.005f;
    public const float MouseMetresPerPixel = 0.0012f;
    /// <summary>Distance factor per wheel notch: e^0.12.</summary>
    public const float WheelStep = 0.12f;
    /// <summary>Card centres stay this far inside the table edges.</summary>
    public const float CardLimitX = 0.66f, CardLimitY = 0.41f;
    /// <summary>The longest stretch <see cref="Tick"/> integrates at once (a stall does not throw the Vita away).</summary>
    private const long MaxTickUs = 100_000;

    private ArHeldControls _held;
    private float _padRx, _padRy, _padL2, _padR2;
    private bool _padMoves, _padToggleHeld;
    private float _pointerX = 0.5f, _pointerY = 0.5f;
    private ArCard? _grabbed;
    private Vector2 _grabOffset;
    private float _pictureAspect = 4f / 3f;
    private long _tickUs = -1;

    /// <summary>Mouse / stick sensitivity (prototype "sens", 1 = default) and inverted tilt.</summary>
    public float Sensitivity { get; set; } = 1f;
    public bool InvertY { get; set; }

    /// <summary>True while R3 has given the right stick to the Vita (the game's right stick then reads centred).</summary>
    public bool PadMovesVita
    {
        get
        {
            lock (_lock)
            {
                return _padMoves;
            }
        }
    }

    /// <summary>The number of the card M is dragging, 0 = none.</summary>
    public int GrabbedCard
    {
        get
        {
            lock (_lock)
            {
                return _grabbed?.Number ?? 0;
            }
        }
    }

    /// <summary>The panel key (<see cref="Input.VitaControl.ArPanel"/>, Tab) was pressed: the host opens or closes the
    /// "Ambiente AR virtual" panel.</summary>
    public event Action? PanelToggled;

    /// <summary>The held keys and buttons. Re-centre (here or the 2 key), Grab and Panel act on their rising edges.</summary>
    public void SetHeld(ArHeldControls held)
    {
        bool recenter;
        bool panel;
        lock (_lock)
        {
            recenter = held.Recenter && !_held.Recenter;
            panel = held.Panel && !_held.Panel;
            if (held.Grab && !_held.Grab)
            {
                StartGrabLocked();
            }
            else if (!held.Grab && _held.Grab)
            {
                _grabbed = null;
            }

            _held = held;
        }

        if (recenter)
        {
            Recenter();
        }

        if (panel)
        {
            PanelToggled?.Invoke();
        }
    }

    /// <summary>The first controller's right stick (-1..1, y down = +1), triggers (0..1) and the "move the Vita" button
    /// (R3 by default; its press toggles). Returns whether the stick now moves the Vita.</summary>
    public bool SetPad(float rightX, float rightY, float l2, float r2, bool toggle)
    {
        lock (_lock)
        {
            if (toggle && !_padToggleHeld)
            {
                _padMoves = !_padMoves;
                Log.Info(_padMoves ? "AR cards: the right stick moves the Vita (R3 gives it back to the game)" : "AR cards: the right stick goes to the game");
            }

            _padToggleHeld = toggle;
            _padRx = Dead(rightX);
            _padRy = Dead(rightY);
            _padL2 = l2;
            _padR2 = r2;
            return _padMoves;
        }
    }

    /// <summary>Middle button drag by (dx, dy) pixels: turns and tilts, or walks with <paramref name="walk"/> (Shift).</summary>
    public void MouseDrag(float dx, float dy, bool walk)
    {
        lock (_lock)
        {
            if (walk || _held.Shift)
            {
                WalkLocked(-dy * MouseMetresPerPixel * Sensitivity, dx * MouseMetresPerPixel * Sensitivity, 1f);
            }
            else
            {
                float k = MouseRadiansPerPixel * Sensitivity;
                _goal = _goal with { Yaw = _goal.Yaw - dx * k, Elevation = _goal.Elevation + dy * k * (InvertY ? -1 : 1) };
            }

            ClampGoalLocked();
        }
    }

    /// <summary>Mouse wheel: <paramref name="notches"/> &gt; 0 (up) brings the Vita closer.</summary>
    public void Wheel(float notches)
    {
        lock (_lock)
        {
            _goal = _goal with { Distance = _goal.Distance * MathF.Exp(-notches * WheelStep) };
            ClampGoalLocked();
        }
    }

    /// <summary>Where the pointer is over the game's screen (0..1, origin top-left; <see cref="ScreenToPicture"/> finds
    /// the camera picture under it). A card held with M follows it on the table.</summary>
    public void PointerMoved(float x, float y)
    {
        lock (_lock)
        {
            _pointerX = x;
            _pointerY = y;
            MoveGrabLocked();
        }
    }

    /// <summary>
    /// The controller's gyroscope in the Vita's axes (rad/s, <see cref="MotionSample.AngularVelocity"/>) over
    /// <paramref name="seconds"/>: the Vita turns by that body rotation and keeps looking at the same point of the table.
    /// </summary>
    public void AddGyro(Vector3 angularVelocity, float seconds)
    {
        if (seconds <= 0 || angularVelocity == Vector3.Zero)
        {
            return;
        }

        float angle = angularVelocity.Length() * seconds;
        var step = Quaternion.CreateFromAxisAngle(Vector3.Normalize(angularVelocity), angle);
        lock (_lock)
        {
            var turned = Quaternion.Normalize(_goal.Orientation * step);
            _goal = FromOrientation(_goal, turned);
            ClampGoalLocked();
        }
    }

    /// <summary>
    /// Advances the held controls and the pose to host time <paramref name="nowUs"/> (<see cref="NowUs"/>; called by the
    /// camera's thread and by every sensor read). The first call only starts the clock.
    /// </summary>
    public void Tick(long nowUs)
    {
        lock (_lock)
        {
            if (_tickUs < 0 || nowUs < _tickUs)
            {
                _tickUs = nowUs;
                return;
            }

            // the Vita moves on one clock of StepUs steps (the sensors' sample spacing): the camera and the sensors read
            // the same trajectory, so whichever thread ticks, the motion is the same smooth path (a stretch of time
            // integrated at once would be a step the sensors read as a jolt)
            long steps = (nowUs - _tickUs) / StepUs;
            if (steps <= 0)
            {
                return;
            }

            long maxSteps = MaxTickUs / StepUs;
            if (steps > maxSteps)
            {
                // a stall does not throw the Vita away: only the last MaxTickUs of it moves the Vita
                _tickUs += (steps - maxSteps) * StepUs;
                steps = maxSteps;
            }

            ArPose before = _pose;
            const float StepSeconds = StepUs / 1e6f;
            float k = 1f - MathF.Exp(-StepSeconds * FollowRate);
            for (long step = 0; step < steps; step++)
            {
                ApplyHeldLocked(StepSeconds);
                ClampGoalLocked();
                _pose = new ArPose(
                    Follow(_pose.TargetX, _goal.TargetX, k),
                    Follow(_pose.TargetY, _goal.TargetY, k),
                    _pose.Yaw + (_goal.Yaw - _pose.Yaw) * k,
                    Follow(_pose.Elevation, _goal.Elevation, k),
                    Follow(_pose.Distance, _goal.Distance, k),
                    Follow(_pose.Roll, _goal.Roll, k));
                _tickUs += StepUs;
                RecordTrajectoryLocked(_tickUs);
            }

            MoveGrabLocked();
            // a new webcam picture behind the table: the camera renders again
            if (_backdropStream != null && _backdropStream.Frames.Sequence != _backdropSequence)
            {
                Interlocked.Increment(ref _version);
            }

            if (_pose != before)
            {
                Interlocked.Increment(ref _version);
            }
        }

        static float Follow(float from, float to, float k)
        {
            float next = from + (to - from) * k;
            return MathF.Abs(to - next) < 1e-5f ? to : next;
        }
    }

    private void ApplyHeldLocked(float dt)
    {
        ArHeldControls held = _held;
        float rate = dt * Sensitivity;
        if (held.Shift)
        {
            float metres = 0.25f * rate;
            WalkLocked(held.TiltForward - held.TiltBack, held.TiltRight - held.TiltLeft, metres);
        }
        else
        {
            _goal = _goal with
            {
                Elevation = _goal.Elevation + (held.TiltForward - held.TiltBack) * rate,
                Roll = _goal.Roll + (held.TiltLeft - held.TiltRight) * rate,
            };
        }

        float distance = _goal.Distance;
        if (held.ZoomIn)
        {
            distance *= MathF.Exp(-1.2f * dt);
        }

        if (held.ZoomOut)
        {
            distance *= MathF.Exp(1.2f * dt);
        }

        _goal = _goal with { Yaw = _goal.Yaw + (held.TwistLeft - held.TwistRight) * 1.2f * rate, Distance = distance };
        if (!_padMoves)
        {
            return;
        }

        if (_padL2 > TriggerThreshold)
        {
            WalkLocked(-_padRy, _padRx, 0.3f * rate);
        }
        else if (_padR2 > TriggerThreshold)
        {
            _goal = _goal with { Distance = _goal.Distance * MathF.Exp(_padRy * 1.2f * rate) };
        }
        else
        {
            _goal = _goal with
            {
                Yaw = _goal.Yaw - _padRx * 1.6f * rate,
                Elevation = _goal.Elevation + _padRy * 1.3f * rate * (InvertY ? -1 : 1),
            };
        }
    }

    /// <summary>Walks the looked-at point over the table: forward = where the rear camera looks, in the table's plane.</summary>
    private void WalkLocked(float forward, float right, float metres)
    {
        float sin = MathF.Sin(_goal.Yaw);
        float cos = MathF.Cos(_goal.Yaw);
        _goal = _goal with
        {
            TargetX = _goal.TargetX + (-sin * forward + cos * right) * metres,
            TargetY = _goal.TargetY + (cos * forward + sin * right) * metres,
        };
    }

    private void ClampGoalLocked()
    {
        ArPose clamped = _goal.Clamped(_scene);
        // keep the yaw unwrapped so the pose eases the short way round
        _goal = clamped with { Yaw = _goal.Yaw };
    }

    private void StartGrabLocked()
    {
        if (!TableHit(_pointerX, _pointerY, out Vector2 hit))
        {
            return;
        }

        for (int i = _scene.Cards.Count - 1; i >= 0; i--)
        {
            ArCard card = _scene.Cards[i];
            if (card.OnTable && Covers(card, hit))
            {
                _grabbed = card;
                _grabOffset = new Vector2(card.X, card.Y) - hit;
                Log.Info($"AR cards: holding card {card.Number:00} (release M to drop it)");
                return;
            }
        }
    }

    private void MoveGrabLocked()
    {
        if (_grabbed == null || !TableHit(_pointerX, _pointerY, out Vector2 hit))
        {
            return;
        }

        Vector2 centre = hit + _grabOffset;
        _grabbed.X = Math.Clamp(centre.X, -CardLimitX, CardLimitX);
        _grabbed.Y = Math.Clamp(centre.Y, -CardLimitY, CardLimitY);
        Interlocked.Increment(ref _version);
    }

    /// <summary>Where the rear camera's ray through picture point (x, y) (0..1) meets the table, seen from the current
    /// pose (what is on the screen).</summary>
    private bool TableHit(float x, float y, out Vector2 hit)
    {
        (x, y) = ScreenToPicture(x, y, _pictureAspect);
        float tan = MathF.Tan(ArRenderer.VerticalFovDegrees * MathF.PI / 360f);
        Quaternion orientation = _pose.Orientation;
        var device = new Vector3((x - 0.5f) * 2 * tan * _pictureAspect, (0.5f - y) * 2 * tan, -1f);
        var direction = Vector3.Transform(device, orientation);
        Vector3 eye = _pose.Position;
        if (direction.Z > -1e-6f || eye.Z <= 0)
        {
            hit = default;
            return false;
        }

        float t = -eye.Z / direction.Z;
        hit = new Vector2(eye.X + t * direction.X, eye.Y + t * direction.Y);
        return true;
    }

    /// <summary>The Vita's screen, 960 x 544.</summary>
    private const float ScreenAspect = 960f / 544f;

    /// <summary>
    /// The camera picture's point under screen point (x, y) (both 0..1, top-left origin). A game shows the camera picture
    /// undistorted over the whole screen: a 4:3 picture fills the width and its top and bottom are cut (the Table Top
    /// Tanks' F8 capture: the far card at 34% of the picture's height was at 28% of the screen), a picture wider than
    /// the screen fills the height. With the picture taken as stretched over the screen, the pointer on a card away
    /// from the middle hit the table beside it.
    /// </summary>
    public static (float X, float Y) ScreenToPicture(float x, float y, float pictureAspect)
    {
        if (pictureAspect < ScreenAspect)
        {
            return (x, 0.5f + (y - 0.5f) * (pictureAspect / ScreenAspect));
        }

        return (0.5f + (x - 0.5f) * (ScreenAspect / pictureAspect), y);
    }

    private static bool Covers(ArCard card, Vector2 point)
    {
        float dx = point.X - card.X;
        float dy = point.Y - card.Y;
        float cos = MathF.Cos(card.Rotation);
        float sin = MathF.Sin(card.Rotation);
        ArCardFace face = card.Face;
        return MathF.Abs(dx * cos + dy * sin) <= face.HalfWidth && MathF.Abs(-dx * sin + dy * cos) <= face.HalfHeight;
    }

    private static float Dead(float value) =>
        MathF.Abs(value) < StickDeadZone ? 0f : (value - MathF.Sign(value) * StickDeadZone) / (1f - StickDeadZone);

    /// <summary>The orbit pose around the same table point whose orientation is <paramref name="orientation"/>
    /// (ArPose.Orientation = Rz(yaw) * Rx(pi/2 - elevation) * Rz(roll)).</summary>
    public static ArPose FromOrientation(ArPose around, Quaternion orientation)
    {
        var view = Vector3.Transform(-Vector3.UnitZ, orientation);
        var right = Vector3.Transform(Vector3.UnitX, orientation);
        float tilt = MathF.Acos(Math.Clamp(-view.Z, -1f, 1f)); // pi/2 - elevation
        float yaw;
        float roll;
        if (MathF.Sin(tilt) < 1e-4f)
        {
            // straight down: yaw and roll turn about the same axis; keep the yaw, the rest is roll
            yaw = around.Yaw;
            roll = MathF.Atan2(right.Y, right.X) - yaw;
        }
        else
        {
            yaw = MathF.Atan2(-view.X, view.Y);
            // the right edge in the yaw's frame: (cos roll, sin roll cos tilt, sin roll sin tilt)
            float cosYaw = MathF.Cos(yaw);
            float sinYaw = MathF.Sin(yaw);
            float localX = right.X * cosYaw + right.Y * sinYaw;
            float localY = -right.X * sinYaw + right.Y * cosYaw;
            roll = MathF.Atan2(localY * MathF.Cos(tilt) + right.Z * MathF.Sin(tilt), localX);
        }

        // keep the yaw continuous with the previous one
        yaw = around.Yaw + MathF.IEEERemainder(yaw - around.Yaw, 2 * MathF.PI);
        return around with { Yaw = yaw, Elevation = MathF.PI / 2 - tilt, Roll = MathF.IEEERemainder(roll, 2 * MathF.PI) };
    }
}
