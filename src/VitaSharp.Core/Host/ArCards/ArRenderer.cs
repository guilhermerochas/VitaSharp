using System.Numerics;
using System.Runtime.CompilerServices;

namespace VitaSharp.Core.Host.ArCards;

/// <summary>
/// Software renderer of the rear camera's picture in the "Ambiente AR virtual". The table and the cards all lie on the
/// plane z = 0, so each pixel is one exact ray / plane intersection (the camera's homography, no triangles, no depth
/// buffer); cards are sampled bilinearly, the room is a box around the table. About 1-3 ms for 640x480 on a desktop
/// core (ArCardsTests prints the measure), well inside a 30 fps camera's 33 ms, and nothing is allocated per frame.
/// </summary>
public static class ArRenderer
{
    /// <summary>Vertical field of view of the virtual rear camera (prototype: 40 degrees). The Vita's own lens angle is
    /// not documented; this is the value the approved prototype was tuned with.</summary>
    public const float VerticalFovDegrees = 40f;

    private const float FloorZ = -ArScene.TableHeight;
    private const float RoomMinX = -2.4f, RoomMaxX = 2.4f, RoomMinY = -3f, RoomMaxY = 2.2f, RoomTopZ = 2.05f;

    private static readonly Vector3 s_wood = new(155, 107, 67);
    private static readonly Vector3 s_floor = new(138, 122, 102);
    private static readonly Vector3 s_wall = new(217, 212, 203);
    private static readonly Vector3 s_sideWall = new(200, 195, 186);
    private static readonly Vector3 s_ceiling = new(236, 236, 234);
    private static readonly Vector3 s_dark = new(8, 8, 10);

    /// <summary>Focal length in pixels of a <paramref name="height"/>-pixel picture.</summary>
    public static float FocalPixels(int height) => height / 2f / MathF.Tan(VerticalFovDegrees * MathF.PI / 360f);

    /// <summary>The background of "Minha webcam atras" while the webcam has no picture (none, or not started yet).</summary>
    public const byte NoWebcamGrey = 128;

    /// <summary>Renders <paramref name="scene"/> seen from <paramref name="pose"/> into <paramref name="rgba"/>
    /// (<paramref name="width"/> x <paramref name="height"/> RGBA8, top-down). With the webcam background
    /// (<see cref="ArBackground.Webcam"/>) everything that is not the table is <paramref name="backdrop"/> (RGBA8,
    /// <paramref name="backdropWidth"/> x <paramref name="backdropHeight"/>) stretched over the whole picture, as a
    /// backdrop behind the table (the prototype's webcam background); an empty backdrop is grey.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Render(ArScene scene, ArPose pose, Span<byte> rgba, int width, int height,
        ReadOnlySpan<byte> backdrop = default, int backdropWidth = 0, int backdropHeight = 0)
    {
        if (rgba.Length < width * height * 4)
        {
            throw new ArgumentException("buffer smaller than the picture", nameof(rgba));
        }

        Quaternion orientation = pose.Orientation;
        Vector3 eye = pose.Position;
        var right = Vector3.Transform(Vector3.UnitX, orientation);
        var up = Vector3.Transform(Vector3.UnitY, orientation);
        var back = Vector3.Transform(Vector3.UnitZ, orientation);
        float focal = FocalPixels(height);
        Vector3 step = right / focal;
        ArBackground background = scene.Background;
        bool hasBackdrop = backdropWidth > 0 && backdropHeight > 0 && backdrop.Length >= backdropWidth * backdropHeight * 4;

        var slots = new CardSlots();
        Span<CardSlot> cards = slots;
        int cardCount = 0;
        foreach (ArCard card in scene.Cards)
        {
            if (card.OnTable && cardCount < cards.Length)
            {
                cards[cardCount++] = new CardSlot(card.X, card.Y, MathF.Cos(card.Rotation), MathF.Sin(card.Rotation), card.Face);
            }
        }

        for (int py = 0; py < height; py++)
        {
            float v = -(py + 0.5f - height / 2f) / focal;
            Vector3 direction = up * v - back + right * ((0.5f - width / 2f) / focal);
            Span<byte> row = rgba.Slice(py * width * 4, width * 4);
            int backdropRow = hasBackdrop ? Math.Min(backdropHeight - 1, py * backdropHeight / height) * backdropWidth * 4 : 0;
            for (int px = 0; px < width; px++, direction += step)
            {
                int o = px * 4;
                if (!TryShadeTable(scene, eye, direction, cards[..cardCount], background, out Vector3 color) && background == ArBackground.Webcam)
                {
                    if (hasBackdrop)
                    {
                        int source = backdropRow + Math.Min(backdropWidth - 1, px * backdropWidth / width) * 4;
                        row[o] = backdrop[source];
                        row[o + 1] = backdrop[source + 1];
                        row[o + 2] = backdrop[source + 2];
                    }
                    else
                    {
                        row[o] = NoWebcamGrey;
                        row[o + 1] = NoWebcamGrey;
                        row[o + 2] = NoWebcamGrey;
                    }

                    row[o + 3] = 255;
                    continue;
                }

                row[o] = (byte)Math.Clamp(color.X + 0.5f, 0f, 255f);
                row[o + 1] = (byte)Math.Clamp(color.Y + 0.5f, 0f, 255f);
                row[o + 2] = (byte)Math.Clamp(color.Z + 0.5f, 0f, 255f);
                row[o + 3] = 255;
            }
        }
    }

    /// <summary>The table (and cards) where the ray meets it, else the dark or room background; false when the ray
    /// misses the table.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static bool TryShadeTable(ArScene scene, Vector3 eye, Vector3 direction, ReadOnlySpan<CardSlot> cards, ArBackground background, out Vector3 color)
    {
        bool dark = background == ArBackground.Dark;
        if (direction.Z < -1e-6f && eye.Z > 0)
        {
            float t = -eye.Z / direction.Z;
            float hx = eye.X + t * direction.X;
            float hy = eye.Y + t * direction.Y;
            if (MathF.Abs(hx) <= scene.TableHalfWidth && MathF.Abs(hy) <= scene.TableHalfDepth)
            {
                // a lamp above the middle of the table in the dark scene; even room light otherwise
                float light = dark ? Math.Clamp(1.1f - (hx * hx + hy * hy) * 1.6f, 0.12f, 1f) : 0.95f;
                Vector3 surface = s_wood;
                // the later card lies on top
                for (int i = cards.Length - 1; i >= 0; i--)
                {
                    if (cards[i].TrySample(hx, hy, out Vector3 face))
                    {
                        surface = face;
                        break;
                    }
                }

                color = surface * light;
                return true;
            }
        }

        color = dark ? s_dark : background == ArBackground.Room ? Room(eye, direction) : default;
        return false;
    }

    /// <summary>The plain room: the first of floor, walls and ceiling the ray meets from inside the box.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static Vector3 Room(Vector3 eye, Vector3 direction)
    {
        float best = float.MaxValue;
        Vector3 color = s_wall;
        Consider(direction.Z, FloorZ - eye.Z, s_floor);
        Consider(direction.Z, RoomTopZ - eye.Z, s_ceiling);
        Consider(direction.X, RoomMinX - eye.X, s_sideWall);
        Consider(direction.X, RoomMaxX - eye.X, s_sideWall);
        Consider(direction.Y, RoomMinY - eye.Y, s_wall);
        Consider(direction.Y, RoomMaxY - eye.Y, s_wall);
        return color * 0.92f;

        void Consider(float along, float offset, Vector3 surface)
        {
            if (MathF.Abs(along) < 1e-6f)
            {
                return;
            }

            float t = offset / along;
            if (t > 0 && t < best)
            {
                best = t;
                color = surface;
            }
        }
    }

    [InlineArray(ArScene.CardCount)]
    private struct CardSlots
    {
        private CardSlot _first;
    }

    private readonly struct CardSlot(float x, float y, float cos, float sin, ArCardFace face)
    {
        private const float Half = ArScene.CardSize / 2;

        /// <summary>The card's colour at table point (hx, hy), false when the point is off the card.</summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public bool TrySample(float hx, float hy, out Vector3 color)
        {
            float dx = hx - x;
            float dy = hy - y;
            // into the card's own axes (undo its rotation): u along its right edge, v towards its top edge
            float u = dx * cos + dy * sin;
            float v = -dx * sin + dy * cos;
            if (MathF.Abs(u) > Half || MathF.Abs(v) > Half)
            {
                color = default;
                return false;
            }

            float s = (u / ArScene.CardSize + 0.5f) * face.Width - 0.5f;
            float t = (0.5f - v / ArScene.CardSize) * face.Height - 0.5f;
            color = Bilinear(face, s, t);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static Vector3 Bilinear(ArCardFace face, float s, float t)
        {
            int x0 = (int)MathF.Floor(s);
            int y0 = (int)MathF.Floor(t);
            float fx = s - x0;
            float fy = t - y0;
            int x1 = Math.Clamp(x0 + 1, 0, face.Width - 1);
            int y1 = Math.Clamp(y0 + 1, 0, face.Height - 1);
            x0 = Math.Clamp(x0, 0, face.Width - 1);
            y0 = Math.Clamp(y0, 0, face.Height - 1);
            var top = Vector3.Lerp(Texel(face, x0, y0), Texel(face, x1, y0), fx);
            var bottom = Vector3.Lerp(Texel(face, x0, y1), Texel(face, x1, y1), fx);
            return Vector3.Lerp(top, bottom, fy);
        }

        private static Vector3 Texel(ArCardFace face, int x, int y)
        {
            int o = (y * face.Width + x) * 3;
            byte[] rgb = face.Rgb;
            return new Vector3(rgb[o], rgb[o + 1], rgb[o + 2]);
        }
    }
}
