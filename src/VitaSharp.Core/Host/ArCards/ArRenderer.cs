using System.Numerics;
using System.Runtime.CompilerServices;

namespace VitaSharp.Core.Host.ArCards;

/// <summary>
/// Software renderer of the rear camera's picture in the "Ambiente AR virtual". The table and the cards all lie on the
/// plane z = 0, so each pixel is one exact ray / plane intersection (the camera's homography, no triangles, no depth
/// buffer); cards are sampled bilinearly, the room is a box around the table. Bands of rows are rendered on several
/// cores at once (<see cref="Bands"/>), each row exactly as on one core; ArRendererSpeedTests prints the time per
/// 640x480 frame and checks the picture byte for byte against the single-threaded renderer before the speed-up.
/// Nothing is allocated per frame.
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
    /// <summary>Rows are split into this many bands rendered at the same time (half the host's logical cores, at most 4;
    /// 1 = all on the calling thread). Every row is computed the same way whatever the split, so the picture does not
    /// depend on it.</summary>
    public static int Bands { get; set; } = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);

    /// <summary>Pictures shorter than this are rendered on the calling thread alone.</summary>
    private const int MinRowsToSplit = 96;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static unsafe void Render(ArScene scene, ArPose pose, Span<byte> rgba, int width, int height,
        ReadOnlySpan<byte> backdrop = default, int backdropWidth = 0, int backdropHeight = 0, ArRenderQuality quality = ArRenderQuality.Sharp)
    {
        if (rgba.Length < width * height * 4)
        {
            throw new ArgumentException("buffer smaller than the picture", nameof(rgba));
        }

        Quaternion orientation = pose.Orientation;
        var job = new Job
        {
            Eye = pose.Position,
            Right = Vector3.Transform(Vector3.UnitX, orientation),
            Up = Vector3.Transform(Vector3.UnitY, orientation),
            Back = Vector3.Transform(Vector3.UnitZ, orientation),
            Focal = FocalPixels(height),
            Width = width,
            Height = height,
            Background = scene.Background,
            TableHalfWidth = scene.TableHalfWidth,
            TableHalfDepth = scene.TableHalfDepth,
            HasBackdrop = backdropWidth > 0 && backdropHeight > 0 && backdrop.Length >= backdropWidth * backdropHeight * 4,
            BackdropWidth = backdropWidth,
            BackdropHeight = backdropHeight,
            Sharp = quality == ArRenderQuality.Sharp,
        };
        Span<CardSlot> cards = job.Cards;
        foreach (ArCard card in scene.Cards)
        {
            if (card.OnTable && job.CardCount < cards.Length)
            {
                cards[job.CardCount++] = new CardSlot(card.X, card.Y, MathF.Cos(card.Rotation), MathF.Sin(card.Rotation), card.Face);
            }
        }

        fixed (byte* pixels = rgba)
        fixed (byte* backdropPixels = backdrop)
        {
            job.Pixels = pixels;
            job.Backdrop = backdropPixels;
            int bands = Math.Min(Bands, height / (MinRowsToSplit / 2));
            if (bands > 1 && height >= MinRowsToSplit && BandPool.TryRun(ref job, bands))
            {
                return;
            }

            RenderRows(in job, 0, height);
        }
    }

    /// <summary>Everything a band needs (the pointers stay valid: the caller waits for every band).</summary>
    private unsafe struct Job
    {
        public Vector3 Eye, Right, Up, Back;
        public float Focal, TableHalfWidth, TableHalfDepth;
        public int Width, Height, BackdropWidth, BackdropHeight, CardCount;
        public ArBackground Background;
        public bool HasBackdrop, Sharp;
        public byte* Pixels;
        public byte* Backdrop;
        public CardSlots Cards;
    }

    /// <summary>Rows <paramref name="firstRow"/> to <paramref name="endRow"/> (exclusive) of the picture.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe void RenderRows(in Job job, int firstRow, int endRow)
    {
        int width = job.Width;
        int height = job.Height;
        float focal = job.Focal;
        Vector3 eye = job.Eye;
        Vector3 up = job.Up;
        Vector3 back = job.Back;
        Vector3 right = job.Right;
        Vector3 step = right / focal;
        ArBackground background = job.Background;
        float tableHalfWidth = job.TableHalfWidth;
        float tableHalfDepth = job.TableHalfDepth;
        CardSlots slots = job.Cards;
        ReadOnlySpan<CardSlot> cards = ((ReadOnlySpan<CardSlot>)slots)[..job.CardCount];
        var backdrop = new ReadOnlySpan<byte>(job.Backdrop, job.HasBackdrop ? job.BackdropWidth * job.BackdropHeight * 4 : 0);
        for (int py = firstRow; py < endRow; py++)
        {
            float v = -(py + 0.5f - height / 2f) / focal;
            Vector3 direction = up * v - back + right * ((0.5f - width / 2f) / focal);
            var row = new Span<byte>(job.Pixels + (long)py * width * 4, width * 4);
            int backdropRow = job.HasBackdrop ? Math.Min(job.BackdropHeight - 1, py * job.BackdropHeight / height) * job.BackdropWidth * 4 : 0;
            for (int px = 0; px < width; px++, direction += step)
            {
                int o = px * 4;
                Vector3 color;
                bool onTable;
                if (job.Sharp)
                {
                    int behindCount = ShadeSharp(in job, cards, direction, out color);
                    onTable = behindCount < SamplesPerPixel;
                    if (onTable && behindCount > 0)
                    {
                        // some of the samples missed the table, with the webcam behind it: blend the webcam in
                        color += BackdropColor(in job, backdrop, backdropRow, px) * ((float)behindCount / SamplesPerPixel);
                    }
                }
                else
                {
                    onTable = TryShadeTable(tableHalfWidth, tableHalfDepth, eye, direction, cards, background, 0f, out color);
                }

                if (!onTable && background == ArBackground.Webcam)
                {
                    if (job.HasBackdrop)
                    {
                        int source = backdropRow + Math.Min(job.BackdropWidth - 1, px * job.BackdropWidth / width) * 4;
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

    /// <summary>Samples per pixel where a card's or the table's edge crosses it (<see cref="ArRenderQuality.Sharp"/>).</summary>
    private const int SamplesPerPixel = 4;

    /// <summary>The 4-rooks ("rotated grid") pattern of the 4 samples, in pixels from the pixel's centre: every sample in
    /// its own row and column, so a near-vertical or near-horizontal edge (the marker's sides) gets 4 levels instead of
    /// the 2 of an aligned 2x2 grid (the pattern of the GPUs' 4x MSAA).</summary>
    private static ReadOnlySpan<float> SampleOffsets => [-0.125f, -0.375f, 0.375f, -0.125f, 0.125f, 0.375f, -0.375f, 0.125f];

    /// <summary>
    /// One pixel in <see cref="ArRenderQuality.Sharp"/>: one sample where the pixel sees plain wood, room or background,
    /// four where an edge of a card or of the table may cross it; each card sample reads the level of the card's mip
    /// chain whose texels are about one sample wide (<see cref="ArCardFace.Levels"/>). <paramref name="color"/> is the
    /// sum of the samples that met something, already divided by the sample count; returns how many samples missed the
    /// table with the webcam background (<see cref="SamplesPerPixel"/> = the whole pixel is the webcam).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ShadeSharp(in Job job, ReadOnlySpan<CardSlot> cards, Vector3 direction, out Vector3 color)
    {
        Vector3 eye = job.Eye;
        bool webcam = job.Background == ArBackground.Webcam;
        float footprint = 0f;
        bool edge = false;
        if (direction.Z < -1e-6f && eye.Z > 0)
        {
            // the pixel's size on the table: the distance over the focal length, stretched by the slant (geometric mean
            // of the two directions, the isotropic footprint of the GPUs' mip selection)
            float t = -eye.Z / direction.Z;
            float slant = -direction.Z / direction.Length();
            footprint = t / job.Focal / MathF.Sqrt(slant);
            float hx = eye.X + t * direction.X;
            float hy = eye.Y + t * direction.Y;
            edge = NearAnEdge(job.TableHalfWidth, job.TableHalfDepth, cards, hx, hy, footprint);
        }

        if (!edge)
        {
            bool hit = TryShadeTable(job.TableHalfWidth, job.TableHalfDepth, eye, direction, cards, job.Background, footprint, out color);
            return !hit && webcam ? SamplesPerPixel : 0;
        }

        ReadOnlySpan<float> offsets = SampleOffsets;
        Vector3 sum = default;
        int behind = 0;
        float sampleFootprint = footprint / 2;
        for (int i = 0; i < SamplesPerPixel; i++)
        {
            Vector3 sample = direction + job.Right * (offsets[i * 2] / job.Focal) - job.Up * (offsets[i * 2 + 1] / job.Focal);
            if (TryShadeTable(job.TableHalfWidth, job.TableHalfDepth, eye, sample, cards, job.Background, sampleFootprint, out Vector3 one) || !webcam)
            {
                sum += one;
            }
            else
            {
                behind++;
            }
        }

        color = sum * (1f / SamplesPerPixel);
        return behind;
    }

    /// <summary>True when an edge of a card or of the table may be less than a pixel (<paramref name="footprint"/>,
    /// metres) away from table point (hx, hy).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool NearAnEdge(float tableHalfWidth, float tableHalfDepth, ReadOnlySpan<CardSlot> cards, float hx, float hy, float footprint)
    {
        float tableX = MathF.Abs(hx) - tableHalfWidth;
        float tableY = MathF.Abs(hy) - tableHalfDepth;
        if ((MathF.Abs(tableX) <= footprint && tableY <= footprint) || (MathF.Abs(tableY) <= footprint && tableX <= footprint))
        {
            return true;
        }

        for (int i = 0; i < cards.Length; i++)
        {
            if (cards[i].NearItsEdge(hx, hy, footprint))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The webcam backdrop (or the grey without one) behind pixel <paramref name="px"/> of the row.</summary>
    private static Vector3 BackdropColor(in Job job, ReadOnlySpan<byte> backdrop, int backdropRow, int px)
    {
        if (!job.HasBackdrop)
        {
            return new Vector3(NoWebcamGrey);
        }

        int source = backdropRow + Math.Min(job.BackdropWidth - 1, px * job.BackdropWidth / job.Width) * 4;
        return new Vector3(backdrop[source], backdrop[source + 1], backdrop[source + 2]);
    }

    /// <summary>
    /// The threads that render bands of rows: made once, each waits for a frame, renders its band and signals; the
    /// caller renders the first band itself. One frame at a time (a second caller meanwhile renders alone on its own
    /// thread), nothing allocated per frame.
    /// </summary>
    private static class BandPool
    {
        private static readonly object s_lock = new();
        private static readonly List<AutoResetEvent> s_go = new();
        /// <summary>Held to change or wait for <see cref="s_pending"/>. A CountdownEvent makes its lock object at the first
        /// wait that really blocks, in whichever frame that is; this one exists from the start.</summary>
        private static readonly object s_doneLock = new();
        private static int s_pending;
        private static Job s_job;
        private static int s_bands;

        /// <summary>Renders the picture in <paramref name="bands"/> bands; false when another frame holds the pool.</summary>
        public static bool TryRun(ref Job job, int bands)
        {
            if (!Monitor.TryEnter(s_lock))
            {
                return false;
            }

            try
            {
                while (s_go.Count < bands - 1)
                {
                    int index = s_go.Count + 1;
                    var go = new AutoResetEvent(false);
                    var thread = new Thread(() => Work(index, go)) { IsBackground = true, Name = "AR render " + index };
                    s_go.Add(go);
                    thread.Start();
                }

                s_job = job;
                s_bands = bands;
                Volatile.Write(ref s_pending, bands - 1);
                for (int i = 0; i < bands - 1; i++)
                {
                    s_go[i].Set();
                }

                (int first, int end) = Band(0, bands, job.Height);
                RenderRows(in s_job, first, end);
                WaitForTheOtherBands();
                return true;
            }
            finally
            {
                Monitor.Exit(s_lock);
            }
        }

        /// <summary>The bands are the same height, so the others usually end within a short spin; after it the thread blocks.</summary>
        private static void WaitForTheOtherBands()
        {
            var spinner = new SpinWait();
            while (Volatile.Read(ref s_pending) != 0 && !spinner.NextSpinWillYield)
            {
                spinner.SpinOnce();
            }

            lock (s_doneLock)
            {
                while (s_pending != 0)
                {
                    Monitor.Wait(s_doneLock);
                }
            }
        }

        private static (int First, int End) Band(int index, int bands, int height) => (height * index / bands, height * (index + 1) / bands);

        private static void Work(int index, AutoResetEvent go)
        {
            while (true)
            {
                go.WaitOne();
                (int first, int end) = Band(index, s_bands, s_job.Height);
                RenderRows(in s_job, first, end);
                lock (s_doneLock)
                {
                    if (--s_pending == 0)
                    {
                        Monitor.Pulse(s_doneLock);
                    }
                }
            }
        }
    }

    /// <summary>The table (and cards) where the ray meets it, else the dark or room background; false when the ray
    /// misses the table.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryShadeTable(float tableHalfWidth, float tableHalfDepth, Vector3 eye, Vector3 direction, ReadOnlySpan<CardSlot> cards, ArBackground background, float footprint, out Vector3 color)
    {
        bool dark = background == ArBackground.Dark;
        if (direction.Z < -1e-6f && eye.Z > 0)
        {
            float t = -eye.Z / direction.Z;
            float hx = eye.X + t * direction.X;
            float hy = eye.Y + t * direction.Y;
            if (MathF.Abs(hx) <= tableHalfWidth && MathF.Abs(hy) <= tableHalfDepth)
            {
                // a lamp above the middle of the table in the dark scene; even room light otherwise
                float light = dark ? Math.Clamp(1.1f - (hx * hx + hy * hy) * 1.6f, 0.12f, 1f) : 0.95f;
                Vector3 surface = s_wood;
                // the later card lies on top
                for (int i = cards.Length - 1; i >= 0; i--)
                {
                    if (cards[i].TrySample(hx, hy, footprint, out Vector3 face))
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
        /// <summary>Half the card's width and height (metres): the picture's proportions (<see cref="ArCardFace"/>),
        /// never stretched to a square.</summary>
        private readonly float _halfWidth = face.HalfWidth;
        private readonly float _halfHeight = face.HalfHeight;

        /// <summary>No point of the card is farther than this from its centre along x or y (half the diagonal, with a
        /// margin): a cheap test that skips the rotation for the points that cannot be on it.</summary>
        private readonly float _reach = MathF.Sqrt(face.HalfWidth * face.HalfWidth + face.HalfHeight * face.HalfHeight) * 1.0001f;

        /// <summary>Texels of level 0 per metre of the card (the same along both sides: the card has the picture's
        /// proportions).</summary>
        private readonly float _texelsPerMetre = face.Width / (2 * face.HalfWidth);

        /// <summary>True when table point (hx, hy) is less than <paramref name="margin"/> metres from the card's outline
        /// (inside the card the mip chain already filters the picture; only the outline needs more samples).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool NearItsEdge(float hx, float hy, float margin)
        {
            float dx = hx - x;
            float dy = hy - y;
            float reach = _reach + margin;
            if (MathF.Abs(dx) > reach || MathF.Abs(dy) > reach)
            {
                return false;
            }

            float u = MathF.Abs(dx * cos + dy * sin);
            float v = MathF.Abs(-dx * sin + dy * cos);
            if (u > _halfWidth + margin || v > _halfHeight + margin)
            {
                return false;
            }

            return u >= _halfWidth - margin || v >= _halfHeight - margin;
        }

        /// <summary>The card's colour at table point (hx, hy), false when the point is off the card. A sample
        /// <paramref name="footprint"/> metres wide reads the mip level whose texels are at most that wide (0 = the
        /// picture itself, as before the mip chain).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TrySample(float hx, float hy, float footprint, out Vector3 color)
        {
            float dx = hx - x;
            float dy = hy - y;
            if (MathF.Abs(dx) > _reach || MathF.Abs(dy) > _reach)
            {
                color = default;
                return false;
            }

            // into the card's own axes (undo its rotation): u along its right edge, v towards its top edge
            float u = dx * cos + dy * sin;
            float v = -dx * sin + dy * cos;
            if (MathF.Abs(u) > _halfWidth || MathF.Abs(v) > _halfHeight)
            {
                color = default;
                return false;
            }

            float s = (u / (2 * _halfWidth) + 0.5f) * face.Width - 0.5f;
            float t = (0.5f - v / (2 * _halfHeight)) * face.Height - 0.5f;
            float texelsPerSample = footprint * _texelsPerMetre;
            if (texelsPerSample < 2f)
            {
                color = Bilinear(face.Rgb, face.Width, face.Height, s, t);
                return true;
            }

            ArCardLevel[] levels = face.Levels;
            int level = Math.Min(BitOperations.Log2((uint)texelsPerSample), levels.Length - 1);
            ArCardLevel chosen = levels[level];
            float scaleX = (float)chosen.Width / face.Width;
            float scaleY = (float)chosen.Height / face.Height;
            color = Bilinear(chosen.Rgb, chosen.Width, chosen.Height, (s + 0.5f) * scaleX - 0.5f, (t + 0.5f) * scaleY - 0.5f);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector3 Bilinear(byte[] rgb, int width, int height, float s, float t)
        {
            int x0 = (int)MathF.Floor(s);
            int y0 = (int)MathF.Floor(t);
            float fx = s - x0;
            float fy = t - y0;
            int x1 = Math.Clamp(x0 + 1, 0, width - 1);
            int y1 = Math.Clamp(y0 + 1, 0, height - 1);
            x0 = Math.Clamp(x0, 0, width - 1);
            y0 = Math.Clamp(y0, 0, height - 1);
            var top = Vector3.Lerp(Texel(rgb, width, x0, y0), Texel(rgb, width, x1, y0), fx);
            var bottom = Vector3.Lerp(Texel(rgb, width, x0, y1), Texel(rgb, width, x1, y1), fx);
            return Vector3.Lerp(top, bottom, fy);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector3 Texel(byte[] rgb, int width, int x, int y)
        {
            int o = (y * width + x) * 3;
            return new Vector3(rgb[o], rgb[o + 1], rgb[o + 2]);
        }
    }
}

/// <summary>How the AR camera picture is rendered.</summary>
public enum ArRenderQuality
{
    /// <summary>One sample per pixel, the card pictures read at full size (the renderer before the sharp mode; the
    /// reference of ArRendererSpeedTests).</summary>
    Basic,

    /// <summary>Four samples per pixel where the edges of the cards and of the table cross it, and the card pictures
    /// read from their mip chain when they are smaller on screen than in the file: no jagged edges, no skipped texels.</summary>
    Sharp,
}
