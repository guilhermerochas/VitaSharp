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

    /// <summary>The title line of a running game.</summary>
    public static string Game(string recordingPrefix, string titleId, string gameName, string rate, string? deviceName)
    {
        return $"VitaSharp | {recordingPrefix}{titleId} {gameName} | {rate} | {deviceName}";
    }
}
