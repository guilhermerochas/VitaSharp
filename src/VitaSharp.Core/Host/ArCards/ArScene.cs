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

/// <summary>A card face as RGB bytes (3 per pixel, top-down rows; row 0 is the card's top edge).</summary>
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
    }

    public byte[] Rgb { get; }
    public int Width { get; }
    public int Height { get; }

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
