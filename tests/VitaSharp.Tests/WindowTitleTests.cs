using System.Globalization;
using VitaSharp.Desktop.Host;

namespace VitaSharp.Tests;

/// <summary>
/// The game window's title line keeps the frame rate visible: a long game name (Japanese, emoji) is shortened to a
/// fixed number of text elements ending in "...", while short and ASCII names stay exactly as they were.
/// </summary>
public sealed class WindowTitleTests
{
    private const string Rate = "60 FPS";

    private static int Elements(string text)
    {
        return new StringInfo(text).LengthInTextElements;
    }

    [Fact]
    public void ShortAsciiNameStaysUnchanged()
    {
        string line = WindowTitle.Game("", "PCSE00001", "Short Game", Rate, "GPU");
        Assert.Equal("VitaSharp | PCSE00001 Short Game | 60 FPS | GPU", line);
    }

    [Fact]
    public void ShortJapaneseNameStaysUnchanged()
    {
        string line = WindowTitle.Game("", "PCSG00197", "コンセプション II", Rate, "GPU");
        Assert.Contains("コンセプション II | 60 FPS", line);
        Assert.DoesNotContain("...", line);
    }

    [Fact]
    public void NameOfExactlyTheLimitStaysUnchanged()
    {
        string name = new('A', WindowTitle.MaxGameNameElements);
        string line = WindowTitle.Game("", "PCSE00001", name, Rate, "GPU");
        Assert.Contains(name + " | 60 FPS", line);
        Assert.DoesNotContain("...", line);
    }

    [Fact]
    public void LongNameIsCutWithEllipsisAndTheRateStaysVisible()
    {
        string name = new('A', 200);
        string line = WindowTitle.Game("", "PCSE00001", name, Rate, "GPU");
        Assert.Contains("... | 60 FPS | GPU", line);
        Assert.True(line.Length < 100, line);
    }

    [Fact]
    public void LongJapaneseAndEmojiNameIsCutByTextElements()
    {
        // a surrogate pair (the emoji) at the cut position must stay whole
        string name = string.Concat(Enumerable.Repeat("ゼロ・エスケイプ\U0001F600", 8));
        string line = WindowTitle.Game("", "PCSG00001", name, Rate, "GPU");
        Assert.Contains("... | 60 FPS", line);
        for (int index = 0; index < line.Length; index++)
        {
            if (char.IsHighSurrogate(line[index]))
            {
                Assert.True(index + 1 < line.Length && char.IsLowSurrogate(line[index + 1]), "split surrogate pair");
                index++;
            }
            else
            {
                Assert.False(char.IsLowSurrogate(line[index]), "lone low surrogate");
            }
        }

        string shownName = line.Split(" | ")[1].Substring("PCSG00001 ".Length);
        Assert.True(Elements(shownName) <= WindowTitle.MaxGameNameElements, shownName);
    }

    [Fact]
    public void RecordingPrefixAndDeviceAreKept()
    {
        string line = WindowTitle.Game("REC | ", "PCSE00001", new string('B', 100), Rate, "My GPU");
        Assert.StartsWith("VitaSharp | REC | PCSE00001 ", line);
        Assert.EndsWith(" | 60 FPS | My GPU", line);
    }
}
