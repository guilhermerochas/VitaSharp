using System.Globalization;

namespace VitaSharp.Desktop.Host;

/// <summary>
/// The game window's title line: "VitaSharp | [REC] id title | rate | device". The operating system cuts a title that is
/// too long at the end, which hid the frame rate for a game with a long, non-ASCII name; the game's name is therefore
/// shortened here so the rate always stays visible.
/// </summary>
public static class WindowTitle
{
    /// <summary>The most text elements (what a reader sees as one character, an emoji included) of the game's name.</summary>
    public const int MaxGameNameElements = 40;

    private const string Ellipsis = "...";

    /// <summary>The title line of a running game.</summary>
    public static string Game(string recordingPrefix, string titleId, string gameName, string rate, string? deviceName)
    {
        return $"VitaSharp | {recordingPrefix}{titleId} {Shorten(gameName, MaxGameNameElements)} | {rate} | {deviceName}";
    }

    /// <summary>The text itself when it has at most <paramref name="maxElements"/> text elements, else its first
    /// elements followed by "..." (the whole result has at most <paramref name="maxElements"/> elements). Cuts between
    /// text elements, so a surrogate pair or a letter with its accents is never split.</summary>
    public static string Shorten(string text, int maxElements)
    {
        if (text.Length <= maxElements)
        {
            return text;
        }

        int[] starts = StringInfo.ParseCombiningCharacters(text);
        if (starts.Length <= maxElements)
        {
            return text;
        }

        int keep = Math.Max(0, maxElements - Ellipsis.Length);
        return string.Concat(text.AsSpan(0, starts[keep]), Ellipsis);
    }
}
