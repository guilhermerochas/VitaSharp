using System.Globalization;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Host.ArCards;

/// <summary>What is behind the table in the "Ambiente AR virtual".</summary>
public enum ArBackground
{
    /// <summary>"Tudo escuro": only the table, lit from above; everything else nearly black.</summary>
    Dark,

    /// <summary>"Sala simples": a plain room (floor, walls, ceiling) around the table.</summary>
    Room,

    /// <summary>"Minha webcam atras": the host's webcam (the rear camera's own source) behind the table; grey without
    /// one.</summary>
    Webcam,
}

/// <summary>A card face as RGB bytes (3 per pixel, top-down rows; row 0 is the card's top edge). The card on the table
/// has the picture's proportions: its shorter side is <see cref="ArScene.CardSize"/> and the other follows the picture
/// (a real AR Play Card is a portrait card with the square marker above its number, so a picture of the whole card is
/// taller than wide; a square picture is the square card of before).</summary>
public sealed class ArCardFace
{
    public ArCardFace(byte[] rgb, int width, int height, string source)
    {
        if (width < 1 || height < 1 || rgb.Length < width * height * 3)
        {
            throw new ArgumentException("card face smaller than its size", nameof(rgb));
        }

        Rgb = rgb;
        Width = width;
        Height = height;
        Source = source;
        int shorter = Math.Min(width, height);
        // the ratio of the shorter side is exactly 1: that side is exactly CardSize / 2
        HalfWidth = ArScene.CardSize / 2 * ((float)width / shorter);
        HalfHeight = ArScene.CardSize / 2 * ((float)height / shorter);
        Levels = BuildLevels(rgb, width, height);
    }

    public byte[] Rgb { get; }
    public int Width { get; }
    public int Height { get; }

    /// <summary>Half the card's width on the table (metres, along its right edge).</summary>
    public float HalfWidth { get; }

    /// <summary>Half the card's height on the table (metres, towards its top edge).</summary>
    public float HalfHeight { get; }

    /// <summary>True when the picture is square (the card is the 8 cm square).</summary>
    public bool IsSquare => Width == Height;

    /// <summary>The picture and its halvings (each texel the average of 2x2 of the level above), level 0 = the
    /// picture: the renderer samples the level whose texels are about one camera sample wide, so a large picture seen
    /// from afar is averaged instead of skipping texels (a box mip chain). Made once, when the face is loaded.</summary>
    public ArCardLevel[] Levels { get; }

    private static ArCardLevel[] BuildLevels(byte[] rgb, int width, int height)
    {
        var levels = new List<ArCardLevel> { new(rgb, width, height) };
        while (width > 1 || height > 1)
        {
            int nextWidth = Math.Max(1, width / 2);
            int nextHeight = Math.Max(1, height / 2);
            byte[] next = new byte[nextWidth * nextHeight * 3];
            for (int y = 0; y < nextHeight; y++)
            {
                int y0 = Math.Min(height - 1, y * 2);
                int y1 = Math.Min(height - 1, y * 2 + 1);
                for (int x = 0; x < nextWidth; x++)
                {
                    int x0 = Math.Min(width - 1, x * 2);
                    int x1 = Math.Min(width - 1, x * 2 + 1);
                    for (int c = 0; c < 3; c++)
                    {
                        int sum = rgb[(y0 * width + x0) * 3 + c] + rgb[(y0 * width + x1) * 3 + c] + rgb[(y1 * width + x0) * 3 + c] + rgb[(y1 * width + x1) * 3 + c];
                        next[(y * nextWidth + x) * 3 + c] = (byte)((sum + 2) / 4);
                    }
                }
            }

            levels.Add(new ArCardLevel(next, nextWidth, nextHeight));
            rgb = next;
            width = nextWidth;
            height = nextHeight;
        }

        return levels.ToArray();
    }

    /// <summary>Where the face came from ("generic marker 01", "card1.png"), for the log and the F8 capture.</summary>
    public string Source { get; }

    /// <summary>From RGBA pixels (a decoded PNG/JPEG).</summary>
    public static ArCardFace FromRgba(byte[] rgba, int width, int height, string source)
    {
        byte[] rgb = new byte[width * height * 3];
        for (int i = 0, o = 0; o < rgb.Length; i += 4, o += 3)
        {
            rgb[o] = rgba[i];
            rgb[o + 1] = rgba[i + 1];
            rgb[o + 2] = rgba[i + 2];
        }

        return new ArCardFace(rgb, width, height, source);
    }
}

/// <summary>One level of a card face (<see cref="ArCardFace.Levels"/>): RGB bytes, top-down rows.</summary>
public sealed record ArCardLevel(byte[] Rgb, int Width, int Height);

/// <summary>One card lying on the table: its centre (world metres), its turn about the vertical (radians,
/// counter-clockwise seen from above) and its face.</summary>
public sealed class ArCard
{
    public ArCard(int number, float x, float y, float rotation, ArCardFace face)
    {
        Number = number;
        X = x;
        Y = y;
        Rotation = rotation;
        Face = face;
    }

    /// <summary>1-6, the number printed on the card.</summary>
    public int Number { get; }
    public float X { get; set; }
    public float Y { get; set; }
    public float Rotation { get; set; }
    public bool OnTable { get; set; } = true;
    public ArCardFace Face { get; set; }
}

/// <summary>
/// The table, its cards and the background of the "Ambiente AR virtual" (layout of the approved prototype): a 1.4 x 0.9 m
/// table whose top is the plane z = 0 (<see cref="ArPose"/>), 75 cm above the floor, and six 8 cm cards. The cards start
/// with the generic markers 01-06 (<see cref="ArMarker"/>, for tests and demos only: games recognise their own cards);
/// <see cref="LoadUserCards"/> replaces them with the pictures the user gave of their own cards. Not thread-safe:
/// <see cref="ArEnvironment"/> guards it.
/// </summary>
public sealed class ArScene
{
    public const float CardSize = 0.08f;
    public const float TableHeight = 0.75f;
    public const int CardCount = 6;

    /// <summary>File name (without extension) of the user's picture of card <paramref name="number"/> in the card
    /// folder: the card's number, 1 ... 6 (1.png, 3.jpg).</summary>
    public static string CardFileName(int number) => number.ToString(CultureInfo.InvariantCulture);

    /// <summary>The picture extensions read from the card folder (PNG 8-bit RGB/RGBA, baseline/progressive JPEG).</summary>
    public static readonly string[] CardExtensions = [".png", ".jpg", ".jpeg"];

    /// <summary>Where the cards start (prototype layout): number, x, y (metres), rotation (radians).</summary>
    private static readonly (int Number, float X, float Y, float Rotation)[] s_layout =
    [
        (1, -0.20f, 0.10f, 0.10f), (2, -0.06f, 0.12f, -0.15f), (3, 0.08f, 0.09f, 0.30f),
        (4, -0.14f, -0.04f, -0.05f), (5, 0.00f, -0.05f, 0.20f), (6, 0.15f, -0.06f, -0.25f),
    ];

    public ArScene()
    {
        foreach ((int number, float x, float y, float rotation) in s_layout)
        {
            Cards.Add(new ArCard(number, x, y, rotation, ArMarker.Face(number)));
        }
    }

    public float TableHalfWidth { get; } = 0.7f;
    public float TableHalfDepth { get; } = 0.45f;
    public ArBackground Background { get; set; } = ArBackground.Dark;
    public List<ArCard> Cards { get; } = new();

    public ArCard Card(int number) => Cards.First(c => c.Number == number);

    /// <summary>
    /// Uses the user's own card pictures: <c>1.png</c> ... <c>6.png</c> (or .jpg/.jpeg) in
    /// <paramref name="folder"/> (the "ar-cards" folder of the data folder). A missing or unreadable picture keeps that
    /// card's generic marker. Returns the numbers replaced.
    /// </summary>
    public List<int> LoadUserCards(string folder)
    {
        var loaded = new List<int>();
        if (!Directory.Exists(folder))
        {
            return loaded;
        }

        foreach (ArCard card in Cards)
        {
            foreach (string extension in CardExtensions)
            {
                string path = Path.Combine(folder, CardFileName(card.Number) + extension);
                if (!File.Exists(path))
                {
                    continue;
                }

                try
                {
                    (byte[] rgba, int width, int height) = StillImageCamera.Decode(File.ReadAllBytes(path), path);
                    card.Face = ArCardFace.FromRgba(rgba, width, height, Path.GetFileName(path));
                    WarnIfNotSquare(card);
                    loaded.Add(card.Number);
                }
                catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or IndexOutOfRangeException or ArgumentException)
                {
                    Log.Warn($"AR cards: picture '{path}' could not be read: {e.Message} (generic marker {card.Number:00} kept)");
                }

                break;
            }
        }

        LoadPdfCards(folder, loaded);
        return loaded;
    }

    /// <summary>Why the card PDF of the folder gave no card (vectors, not JPEG, unreadable), for the panel and the log;
    /// null when there is no PDF or it gave cards.</summary>
    public string? PdfNotice { get; private set; }

    /// <summary>
    /// The cards still without a picture of their own come from the folder's PDF (the first *.pdf by name): its JPEG
    /// images in file order are cards 1, 2, ... 6 (<see cref="PdfCardImages"/>); the loose pictures 1.png ... 6.png win.
    /// </summary>
    private void LoadPdfCards(string folder, List<int> loaded)
    {
        PdfNotice = null;
        string? pdf;
        try
        {
            pdf = Directory.EnumerateFiles(folder, "*.pdf").Order(StringComparer.OrdinalIgnoreCase).FirstOrDefault();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return;
        }

        if (pdf == null)
        {
            return;
        }

        PdfCardScan scan;
        try
        {
            scan = PdfCardImages.Scan(File.ReadAllBytes(pdf));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            scan = new PdfCardScan([], 0, e.Message);
        }

        var fromPdf = new List<int>();
        foreach (ArCard card in Cards)
        {
            int index = card.Number - 1;
            if (loaded.Contains(card.Number) || index >= scan.Jpegs.Count)
            {
                continue;
            }

            try
            {
                (byte[] rgba, int width, int height) = StillImageCamera.Decode(scan.Jpegs[index], pdf);
                card.Face = ArCardFace.FromRgba(rgba, width, height, $"{Path.GetFileName(pdf)} image {index + 1}");
                WarnIfNotSquare(card);
                fromPdf.Add(card.Number);
            }
            catch (Exception e) when (e is InvalidDataException or IndexOutOfRangeException or ArgumentException or NotSupportedException)
            {
                Log.Warn($"AR cards: image {index + 1} of '{Path.GetFileName(pdf)}' could not be read: {e.Message} (generic marker {card.Number:00} kept)");
            }
        }

        loaded.AddRange(fromPdf);
        loaded.Sort();
        if (fromPdf.Count > 0)
        {
            Log.Info($"AR cards: card(s) {string.Join(", ", fromPdf)} from '{Path.GetFileName(pdf)}' ({scan.Jpegs.Count} JPEG image(s) in it)");
            return;
        }

        if (scan.Problem != null)
        {
            PdfNotice = $"{Path.GetFileName(pdf)}: {scan.Problem}";
            Log.Warn($"AR cards: no card from '{Path.GetFileName(pdf)}': {scan.Problem}; save each card as an image (1.png ... 6.png) in the card folder");
        }
    }

    /// <summary>A picture that is not square is a whole card (marker and number), not the square marker alone: the card
    /// keeps the picture's proportions (<see cref="ArCardFace"/>) and the log says so, with its size on the table.</summary>
    private static void WarnIfNotSquare(ArCard card)
    {
        ArCardFace face = card.Face;
        if (face.IsSquare)
        {
            return;
        }

        Log.Warn(string.Create(CultureInfo.InvariantCulture,
            $"AR cards: the picture of card {card.Number:00} ({face.Source}) is {face.Width}x{face.Height}, not square: the card is drawn {face.HalfWidth * 200:0.0} x {face.HalfHeight * 200:0.0} cm with the picture's proportions, not stretched"));
    }

    /// <summary>One line for the log and the F8 capture: the background and which cards lie on the table, with their
    /// faces.</summary>
    public string Describe()
    {
        IEnumerable<string> on = Cards.Where(c => c.OnTable).Select(c => string.Create(CultureInfo.InvariantCulture,
            $"{c.Number:00} at ({c.X:0.000}, {c.Y:0.000}) {c.Rotation * 180 / MathF.PI:0} deg [{c.Face.Source}]"));
        string list = string.Join("; ", on);
        string background = Background switch
        {
            ArBackground.Dark => "dark",
            ArBackground.Room => "room",
            _ => "webcam",
        };
        return $"background {background}, cards on the table: {(list.Length == 0 ? "none" : list)}";
    }
}
