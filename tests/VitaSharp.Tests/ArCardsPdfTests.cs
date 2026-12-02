using System.Text;
using VitaSharp.Core.Capture;
using VitaSharp.Core.Host.ArCards;
using VitaSharp.Core.Media;
using VitaSharp.Desktop.Host;

namespace VitaSharp.Tests;

/// <summary>
/// The card PDF in the card folder (<see cref="PdfCardImages"/>, <see cref="ArScene.LoadUserCards"/>): its JPEG images
/// (DCTDecode) in file order are cards 1-6, the loose pictures 1.png ... 6.png win, and a PDF without JPEG images
/// (vectors, Flate, JPEG 2000) gives no card and a clear notice. The PDFs are made here (minimal, synthetic images).
/// </summary>
public sealed class ArCardsPdfTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "vitasharp-arpdf-" + Guid.NewGuid().ToString("N"));

    public ArCardsPdfTests()
    {
        Directory.CreateDirectory(_folder);
    }

    public void Dispose()
    {
        Directory.Delete(_folder, true);
    }

    private static byte[] GreyJpeg(byte value)
    {
        byte[] grey = new byte[16 * 16];
        Array.Fill(grey, value);
        (byte[] luma, byte[] chroma) = JpegEncoder.TablesForRatio(16);
        return JpegEncoder.Encode(grey, 16, [], [], 0, 16, 16, 1, 1, luma, chroma);
    }

    /// <summary>A minimal PDF with these image streams: (filter, data, direct length or an indirect one).</summary>
    private static byte[] Pdf(params (string Filter, byte[] Data, bool IndirectLength)[] images)
    {
        using var stream = new MemoryStream();
        void Text(string text) => stream.Write(Encoding.Latin1.GetBytes(text));
        Text("%PDF-1.4\n%âãÏÓ\n");
        int number = 1;
        foreach ((string filter, byte[] data, bool indirect) in images)
        {
            string length = indirect ? "99 0 R" : data.Length.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Text($"{number++} 0 obj\n<< /Type /XObject /Subtype /Image /Width 16 /Height 16 /ColorSpace /DeviceGray /BitsPerComponent 8 /Filter /{filter} /Length {length} >>\nstream\n");
            stream.Write(data);
            Text("\nendstream\nendobj\n");
        }

        // a page whose content stream draws, and is not an image
        Text($"{number} 0 obj\n<< /Length 9 >>\nstream\n0 0 m 1 l\nendstream\nendobj\ntrailer\n<< /Root 1 0 R >>\n%%EOF\n");
        return stream.ToArray();
    }

    [Fact]
    public void TheJpegImagesAreTheCardsInOrderAndTheLoosePicturesWin()
    {
        byte[] red = new byte[8 * 8 * 4];
        for (int i = 0; i < red.Length; i += 4)
        {
            red[i] = 220;
            red[i + 3] = 255;
        }

        CapturePng.Write(Path.Combine(_folder, "1.png"), red, 8, 8);
        File.WriteAllBytes(Path.Combine(_folder, "cartas.pdf"), Pdf(
            ("DCTDecode", GreyJpeg(40), false),
            ("FlateDecode", [1, 2, 3], false),
            ("DCTDecode", GreyJpeg(200), true),
            ("DCTDecode", GreyJpeg(120), false)));

        var scene = new ArScene();
        Assert.Equal([1, 2, 3], scene.LoadUserCards(_folder));
        Assert.Equal("1.png", scene.Card(1).Face.Source); // the loose picture wins over the PDF's first image
        Assert.Equal("cartas.pdf image 2", scene.Card(2).Face.Source);
        Assert.InRange(scene.Card(2).Face.Rgb[0], 190, 210); // the second JPEG (an indirect /Length)
        Assert.InRange(scene.Card(3).Face.Rgb[0], 110, 130);
        Assert.Equal("generic marker 04", scene.Card(4).Face.Source); // the PDF has three JPEG images only
        Assert.Null(scene.PdfNotice);
    }

    [Theory]
    [InlineData("flate", "not JPEG")]
    [InlineData("vector", "vectors")]
    [InlineData("garbage", "not a PDF")]
    public void APdfWithoutJpegImagesGivesNoCardAndSaysWhy(string kind, string expected)
    {
        byte[] file = kind switch
        {
            "flate" => Pdf(("FlateDecode", [1, 2, 3], false), ("JPXDecode", [4, 5], false)),
            "vector" => Pdf(),
            _ => Encoding.ASCII.GetBytes("this is not a PDF"),
        };
        File.WriteAllBytes(Path.Combine(_folder, "cards.pdf"), file);

        var scene = new ArScene();
        Assert.Empty(scene.LoadUserCards(_folder));
        Assert.All(scene.Cards, c => Assert.StartsWith("generic marker", c.Face.Source));
        Assert.Contains(expected, scene.PdfNotice);
        Assert.StartsWith("cards.pdf: ", scene.PdfNotice);

        // the panel shows the notice
        var environment = new ArEnvironment(scene);
        Assert.Equal(scene.PdfNotice, environment.CardNotice);
        Assert.NotNull(ArPanelOverlay.Render(environment, 1f, "Tab"));
    }

    [Fact]
    public void TheScanReadsOnlyImageStreamsAndKeepsTheirBytes()
    {
        byte[] jpeg = GreyJpeg(90);
        PdfCardScan scan = PdfCardImages.Scan(Pdf(("DCTDecode", jpeg, false), ("FlateDecode", [9], false)));
        Assert.Equal(1, scan.OtherImages);
        Assert.Equal(jpeg, Assert.Single(scan.Jpegs));
        Assert.Null(scan.Problem);
        // a folder without a PDF: nothing changes and no notice
        var scene = new ArScene();
        Assert.Empty(scene.LoadUserCards(_folder));
        Assert.Null(scene.PdfNotice);
    }
}
