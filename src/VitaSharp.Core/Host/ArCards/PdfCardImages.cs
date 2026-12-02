using System.Text;

namespace VitaSharp.Core.Host.ArCards;

/// <summary>What a card PDF gave: its JPEG images in file order, and why there are none when there are none.</summary>
public sealed record PdfCardScan(IReadOnlyList<byte[]> Jpegs, int OtherImages, string? Problem);

/// <summary>
/// The card pictures inside a PDF the player put in the card folder (the cards they printed): only images stored as
/// JPEG (<c>/Subtype /Image</c> with the <c>/DCTDecode</c> filter) are taken, as they are, in the order they appear in
/// the file, which the Core's own JPEG decoder reads (no PDF library). A PDF whose cards are drawn as vectors, or
/// whose images use another compression (Flate, JPEG 2000), gives none and says so: the player then saves each card as
/// an image (1.png ... 6.png).
/// </summary>
public static class PdfCardImages
{
    private static readonly byte[] s_stream = "stream"u8.ToArray();
    private static readonly byte[] s_endStream = "endstream"u8.ToArray();
    private static readonly byte[] s_obj = " obj"u8.ToArray();

    /// <summary>The JPEG images of PDF <paramref name="pdf"/>.</summary>
    public static PdfCardScan Scan(byte[] pdf)
    {
        if (pdf.Length < 5 || !pdf.AsSpan(0, 5).SequenceEqual("%PDF-"u8))
        {
            return new PdfCardScan([], 0, "not a PDF file");
        }

        var jpegs = new List<byte[]>();
        int others = 0;
        int position = 0;
        while (true)
        {
            int streamAt = IndexOf(pdf, s_stream, position);
            if (streamAt < 0)
            {
                break;
            }

            // "endstream" also contains "stream": skip it
            if (streamAt >= 3 && pdf.AsSpan(streamAt - 3, 3).SequenceEqual("end"u8))
            {
                position = streamAt + s_stream.Length;
                continue;
            }

            // the stream's dictionary: from its object's start to the "stream" keyword
            int objAt = LastIndexOf(pdf, s_obj, streamAt);
            string dictionary = Encoding.Latin1.GetString(pdf, Math.Max(0, objAt), streamAt - Math.Max(0, objAt));
            int dataStart = streamAt + s_stream.Length;
            if (dataStart < pdf.Length && pdf[dataStart] == '\r')
            {
                dataStart++;
            }

            if (dataStart < pdf.Length && pdf[dataStart] == '\n')
            {
                dataStart++;
            }

            int end = IndexOf(pdf, s_endStream, dataStart);
            if (end < 0)
            {
                break;
            }

            position = end + s_endStream.Length;
            if (!dictionary.Contains("/Subtype", StringComparison.Ordinal) || !dictionary.Contains("/Image", StringComparison.Ordinal))
            {
                continue;
            }

            if (!dictionary.Contains("/DCTDecode", StringComparison.Ordinal))
            {
                others++;
                continue;
            }

            int length = DirectLength(dictionary) ?? (end - dataStart);
            length = Math.Clamp(length, 0, end - dataStart);
            // a direct /Length is exact; otherwise the data ends at the JPEG's end marker before "endstream"
            byte[] jpeg = pdf.AsSpan(dataStart, length).ToArray();
            jpegs.Add(TrimToJpegEnd(jpeg));
        }

        string? problem = jpegs.Count > 0 ? null
            : others > 0 ? $"its {others} image(s) are not JPEG (Flate or JPEG 2000)"
            : "no images (the cards are drawn as vectors)";
        return new PdfCardScan(jpegs, others, problem);
    }

    /// <summary>The number after <c>/Length</c> when it is a direct number (not "N 0 R").</summary>
    private static int? DirectLength(string dictionary)
    {
        int at = dictionary.IndexOf("/Length", StringComparison.Ordinal);
        if (at < 0)
        {
            return null;
        }

        string[] parts = dictionary[(at + 7)..].Split((char[])[' ', '\r', '\n', '/', '>'], 3, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || !int.TryParse(parts[0], out int length))
        {
            return null;
        }

        if (parts.Length > 1 && parts[1] == "0" && dictionary[(at + 7)..].Contains(" R", StringComparison.Ordinal))
        {
            return null; // an indirect reference
        }

        return length;
    }

    private static byte[] TrimToJpegEnd(byte[] jpeg)
    {
        for (int i = jpeg.Length - 2; i >= 0; i--)
        {
            if (jpeg[i] == 0xFF && jpeg[i + 1] == 0xD9)
            {
                return i + 2 == jpeg.Length ? jpeg : jpeg.AsSpan(0, i + 2).ToArray();
            }
        }

        return jpeg;
    }

    private static int IndexOf(byte[] data, byte[] pattern, int from)
    {
        int found = data.AsSpan(Math.Min(from, data.Length)).IndexOf(pattern);
        return found < 0 ? -1 : found + from;
    }

    private static int LastIndexOf(byte[] data, byte[] pattern, int before) => data.AsSpan(0, before).LastIndexOf(pattern);
}
