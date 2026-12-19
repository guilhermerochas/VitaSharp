using VitaSharp.Core.Capture;

namespace VitaSharp.Tests;

/// <summary>The number keys of a keyboard on the screen, for the real runs of the firmware's applications: the reader of
/// the screen's text gives only some of them.</summary>
internal static class ScreenNumberKeys
{
    /// <summary>The number keys of the shell's keyboard on a 960x544 screen: three columns, 0 under the 8.</summary>
    public static (double X, double Y) OfTheShell(int digit) => digit == 0 ? (0.5, 0.934) : (0.173 + (0.327 * ((digit - 1) % 3)), 0.613 + (0.107 * ((digit - 1) / 3)));

    /// <summary>Where each number key is, from those that were read: a row with all of them, or rows of three. Null with
    /// too few to tell, or with one out of its place.</summary>
    public static Func<int, (double X, double Y)>? Find(IReadOnlyList<ScreenTextLine> lines)
    {
        var read = new Dictionary<int, (double X, double Y)>();
        foreach (ScreenTextLine line in lines.Where(line => line.CenterY > 0.4))
        {
            // "1 2 3" read as one line: the keys are as far apart as the line's characters
            string text = line.Text.Trim();
            string[] parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (!parts.All(part => part.Length == 1 && char.IsAsciiDigit(part[0])))
            {
                continue;
            }

            for (int i = 0; i < parts.Length; i++)
            {
                double x = line.X + (parts.Length == 1 ? line.Width / 2.0 : line.Width * (i + 0.5) / parts.Length);
                read.TryAdd(parts[i][0] - '0', (x / line.FrameWidth, line.CenterY));
            }
        }

        read.Remove(0); // its place differs between keyboards, and the code has none
        bool oneRow = read.Count > 3 && read.Values.Max(key => key.Y) - read.Values.Min(key => key.Y) < 0.04;
        if (!oneRow && (read.Keys.DistinctBy(digit => (digit - 1) / 3).Count() < 2 || read.Keys.DistinctBy(digit => (digit - 1) % 3).Count() < 2))
        {
            return null;
        }

        return oneRow ? Fit(read, digit => digit - 1, _ => 0) : Fit(read, digit => (digit - 1) % 3, digit => (digit - 1) / 3);
    }

    private static Func<int, (double X, double Y)>? Fit(Dictionary<int, (double X, double Y)> read, Func<int, int> column, Func<int, int> row)
    {
        (double Start, double Step)? x = PlacesOf([.. read.Select(key => (column(key.Key), key.Value.X))]);
        (double Start, double Step)? y = PlacesOf([.. read.Select(key => (row(key.Key), key.Value.Y))]);
        return x is { } across && y is { } down
            ? digit => (across.Start + (across.Step * column(digit)), down.Start + (down.Step * row(digit)))
            : null;

        static (double Start, double Step)? PlacesOf((int At, double Place)[] points)
        {
            (int At, double Place) first = points.MinBy(point => point.At), last = points.MaxBy(point => point.At);
            double step = last.At == first.At ? 0 : (last.Place - first.Place) / (last.At - first.At);
            double start = first.Place - (step * first.At);
            return points.All(point => Math.Abs(start + (step * point.At) - point.Place) < 0.02) ? (start, step) : null;
        }
    }
}
