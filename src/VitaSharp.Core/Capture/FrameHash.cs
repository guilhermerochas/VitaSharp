using System.Globalization;
using System.IO.Hashing;

namespace VitaSharp.Core.Capture;

/// <summary>
/// The hash of a presented picture, the same wherever the picture comes from: the recording's frames.vsfr (the
/// capture's <c>frames.tsv</c>, <see cref="CaptureAnalyzer"/>) or a replay's frame_N.png (<c>framecorpus</c>). XxHash3
/// over the size and the red, green and blue of every pixel; alpha is left out (a PNG of a replay and the present tap
/// of a recording do not keep the same alpha, and the screen does not show it).
/// </summary>
public static class FrameHash
{
    /// <summary>The capture's per-present hash table, next to report.txt.</summary>
    public const string FileName = "frames.tsv";

    public const string Header = "# present\tflip\tpreroll\twidth\theight\txxh3 (RGB of the presented picture, VitaSharp.Core.Capture.FrameHash)";

    /// <summary>The hash of a <paramref name="width"/> x <paramref name="height"/> RGBA picture.</summary>
    public static ulong Of(ReadOnlySpan<byte> rgba, int width, int height)
    {
        var hash = new XxHash3();
        Span<byte> size = stackalloc byte[8];
        BitConverter.TryWriteBytes(size, width);
        BitConverter.TryWriteBytes(size[4..], height);
        hash.Append(size);
        Span<byte> rgb = stackalloc byte[3 * 1024];
        int pixels = Math.Min(rgba.Length / 4, width * height);
        for (int start = 0; start < pixels; start += 1024)
        {
            int count = Math.Min(1024, pixels - start);
            ReadOnlySpan<byte> source = rgba.Slice(start * 4, count * 4);
            for (int i = 0; i < count; i++)
            {
                rgb[i * 3] = source[i * 4];
                rgb[i * 3 + 1] = source[i * 4 + 1];
                rgb[i * 3 + 2] = source[i * 4 + 2];
            }

            hash.Append(rgb[..(count * 3)]);
        }

        return hash.GetCurrentHashAsUInt64();
    }

    /// <summary>The hash as the tables write it (16 hex digits).</summary>
    public static string Format(ulong hash) => hash.ToString("x16", CultureInfo.InvariantCulture);

    /// <summary>One row of the capture's frames.tsv.</summary>
    public readonly record struct Row(long Present, long Flip, bool PreRoll, int Width, int Height, ulong Hash)
    {
        public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Present}\t{Flip}\t{(PreRoll ? 1 : 0)}\t{Width}\t{Height}\t{Format(Hash)}");
    }

    /// <summary>Writes a capture's frames.tsv.</summary>
    public static void Write(string path, IEnumerable<Row> rows)
    {
        using var w = new StreamWriter(path);
        w.WriteLine(Header);
        foreach (Row row in rows)
        {
            w.WriteLine(row.ToString());
        }
    }

    /// <summary>A capture's frames.tsv by present (the last row of a present number wins: the renderer can restart
    /// and count again); empty when the file is absent or unreadable.</summary>
    public static Dictionary<long, (int Width, int Height, ulong Hash)> Read(string path)
    {
        var byPresent = new Dictionary<long, (int Width, int Height, ulong Hash)>();
        if (!File.Exists(path))
        {
            return byPresent;
        }

        foreach (string line in File.ReadLines(path))
        {
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            string[] cells = line.Split('\t');
            if (cells.Length >= 6
                && long.TryParse(cells[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out long present)
                && int.TryParse(cells[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int width)
                && int.TryParse(cells[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out int height)
                && ulong.TryParse(cells[5], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong hash))
            {
                byPresent[present] = (width, height, hash);
            }
        }

        return byPresent;
    }
}
