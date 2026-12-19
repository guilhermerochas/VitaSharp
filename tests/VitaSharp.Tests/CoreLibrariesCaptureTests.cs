using System.Text.RegularExpressions;
using VitaSharp.Core.Media;
using VitaSharp.Libretro;

namespace VitaSharp.Tests;

/// <summary>The F8 capture of the libretro core says where each native library came from: a core can have them inside, next to
/// it, or take the system's, and what is missing explains a game without movies.</summary>
[Collection("guest")]
public sealed class CoreLibrariesCaptureTests(GuestMemoryFixture fixture) : IDisposable
{
    private readonly HleHarness _harness = new(fixture, "core-libraries");

    public void Dispose() => _harness.Dispose();

    private string[] Lines()
    {
        string info = CoreCapture.Info(_harness.Emu);
        Assert.DoesNotMatch(new Regex($@"\b{Regex.Escape(Environment.UserName)}\b", RegexOptions.IgnoreCase), info);
        return [.. info.ReplaceLineEndings("\n").Split('\n').Where(line => line.StartsWith("library: ", StringComparison.Ordinal))];
    }

    [Fact]
    public void TheCaptureHasEachNativeLibrary()
    {
        string[] lines = Lines();
        Assert.Equal(4, lines.Length);
        Assert.Matches(@"^library: SQLite 3\.\d+\.\d+, from (inside the core|next to the core|the system)$", lines[0]);
        Assert.StartsWith("library: shaderc", lines[1], StringComparison.Ordinal);
        Assert.StartsWith("library: FFmpeg", lines[2], StringComparison.Ordinal);
        Assert.StartsWith("library: OpenAL", lines[3], StringComparison.Ordinal);
    }

    [Fact]
    public void FFmpegsLineIsTheOneInUse()
    {
        string expected = FFmpegLoader.Available
            ? @"^library: FFmpeg 62\.\d+\.\d+, from (next to the core|next to the program|VITASHARP_FFMPEG|the system)$"
            : "^library: FFmpeg, missing$";
        Assert.Contains(Lines(), line => Regex.IsMatch(line, expected));
    }
}
