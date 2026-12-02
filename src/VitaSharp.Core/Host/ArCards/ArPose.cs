using System.Globalization;
using System.Numerics;

namespace VitaSharp.Core.Host.ArCards;

/// <summary>
/// Where the virtual Vita of the "Ambiente AR virtual" is, as an orbit around a point on the table: the rear camera
/// looks at (<see cref="TargetX"/>, <see cref="TargetY"/>) on the table top from <see cref="Distance"/> metres away, at
/// <see cref="Elevation"/> above the table (pi/2 = straight down), turned by <see cref="Yaw"/> about the vertical and
/// rolled by <see cref="Roll"/> about its own view axis.
/// <para>World frame: the table top is the plane z = 0 (metres), x east, y north, z up. Device frame (the Vita's sensor
/// axes, <see cref="MotionSample"/>): x towards the right edge, y towards the top edge, z out of the screen; the rear
/// camera looks along -z, its picture's right is +x and its top is +y. Yaw 0 / elevation pi/2 is the Vita lying flat,
/// screen up, top edge north: the neutral pose of <see cref="Input.VirtualMotion"/>, so the same quaternion gives both the
/// camera picture and the accelerometer.</para>
/// </summary>
public readonly record struct ArPose(float TargetX, float TargetY, float Yaw, float Elevation, float Distance, float Roll)
{
    /// <summary>"Segurando sobre a mesa": what re-centre (B, keypad 5, the 5 key) goes back to.</summary>
    public static readonly ArPose OverTable = new(0f, 0.02f, 0f, 1.2f, 0.34f, 0f);

    /// <summary>"Em pe, olhando a mesa".</summary>
    public static readonly ArPose Upright = new(0f, 0.02f, 0f, 0.5f, 0.42f, 0f);

    public const float MinElevation = 0.08f;
    public const float MaxElevation = MathF.PI / 2;
    public const float MinDistance = 0.12f;
    public const float MaxDistance = 1.2f;
    public const float MaxRoll = 1.2f;

    /// <summary>The pose kept inside what a person holding a Vita over the table can do.</summary>
    public ArPose Clamped(ArScene scene) => new(
        Math.Clamp(TargetX, -scene.TableHalfWidth, scene.TableHalfWidth),
        Math.Clamp(TargetY, -scene.TableHalfDepth, scene.TableHalfDepth),
        MathF.IEEERemainder(Yaw, 2 * MathF.PI),
        Math.Clamp(Elevation, MinElevation, MaxElevation),
        Math.Clamp(Distance, MinDistance, MaxDistance),
        Math.Clamp(Roll, -MaxRoll, MaxRoll));

    /// <summary>Device-to-world rotation: yaw about the vertical, then the top edge raised by pi/2 - elevation, then the
    /// roll about the view axis (the same composition order as <see cref="Input.VirtualMotion.PoseOf"/>).</summary>
    public Quaternion Orientation => Quaternion.Normalize(
        Quaternion.CreateFromAxisAngle(Vector3.UnitZ, Yaw)
        * Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 2 - Elevation)
        * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, Roll));

    /// <summary>Where the rear camera's lens is (world, metres).</summary>
    public Vector3 Position
    {
        get
        {
            var view = Vector3.Transform(-Vector3.UnitZ, Orientation);
            return new Vector3(TargetX, TargetY, 0f) - view * Distance;
        }
    }

    /// <summary>What the Vita's accelerometer reads held still in this pose (G, flat screen up = (0, 0, -1)).</summary>
    public Vector3 Gravity => Input.VirtualMotion.Gravity(Orientation);

    /// <summary>One line for the log and the F8 capture.</summary>
    public string Describe() => string.Create(CultureInfo.InvariantCulture,
        $"looking at ({TargetX:0.000}, {TargetY:0.000}) m, yaw {Yaw * 180 / MathF.PI:0}, elevation {Elevation * 180 / MathF.PI:0}, distance {Distance * 100:0} cm, roll {Roll * 180 / MathF.PI:0}");
}
