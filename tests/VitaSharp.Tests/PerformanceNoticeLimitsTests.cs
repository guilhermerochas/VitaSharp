using System.Runtime.CompilerServices;
using VitaSharp.Mobile.Core.Performance;
using VitaSharp.Mobile.Core.Settings;

namespace VitaSharp.Tests;

/// <summary>What the performance notices must not do: call a game slow that never ran faster, ask again because Android
/// ended the screens' process, take a touch from the game, or leave out of the log how long each limit lasted.</summary>
public sealed class PerformanceNoticeLimitsTests
{
    private static readonly DateTime s_now = new(2026, 12, 14, 21, 3, 4);

    private static string Source(params string[] parts) => File.ReadAllText(Path.Combine([Root(), "src", "VitaSharp.Android", .. parts]));

    private static string Root([CallerFilePath] string source = "")
    {
        for (var directory = new DirectoryInfo(Path.GetDirectoryName(source)!); directory != null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "VitaSharp.sln")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException("repository root");
    }

    /// <summary>Plays with one state of the phone, a sample every two seconds; how often the message was due.</summary>
    private static int Play(HeatNotice notice, ref double seconds, ref long frames, int duration, int fps, double clock, int status = 0, bool saving = false)
    {
        int shown = 0;
        for (int played = 0; played < duration; played += 2)
        {
            seconds += 2;
            frames += 2 * fps;
            if (notice.Sample(new HeatSample(seconds, frames, 60, clock, clock, status, saving, false), true, s_now))
            {
                shown++;
            }
        }

        return shown;
    }

    [Theory]
    [InlineData(30, 30, 0)] // a 30 fps game that waits for one vblank twice: its rate is taken for 60
    [InlineData(42, 41, 0)] // a heavy game, as slow with the cores free
    [InlineData(60, 42, 1)]
    [InlineData(42, 30, 1)] // slow before, slower now
    [InlineData(0, 42, 1)] // the phone was warm from the start: nothing to compare with
    public void OnlyAGameThatLostSpeedIsSlowedByTheHeat(int freeFps, int heldFps, int expected)
    {
        var notice = new HeatNotice();
        double seconds = 0;
        long frames = 0;
        if (freeFps > 0)
        {
            Assert.Equal(0, Play(notice, ref seconds, ref frames, 60, freeFps, 1));
        }

        Assert.Equal(expected, Play(notice, ref seconds, ref frames, 120, heldFps, 0.6));
    }

    [Fact]
    public void TheLineSaysHowLongEachLimitLasted()
    {
        var notice = new HeatNotice();
        double seconds = 0;
        long frames = 0;
        Play(notice, ref seconds, ref frames, 102, 60, 1); // the first sample has nothing before it: 100 s
        Play(notice, ref seconds, ref frames, 40, 60, 0.6, status: 2);
        Play(notice, ref seconds, ref frames, 20, 60, 0.6, status: 3);
        Play(notice, ref seconds, ref frames, 30, 60, 0.6, saving: true);
        Play(notice, ref seconds, ref frames, 10, 60, 1); // over now: the last sample alone would not tell
        Assert.Contains("in force: power saving 30 s, fast cores held 90 s, thermal status 2 or more 60 s, 3 or more 20 s, of 200 s played", notice.Describe(), StringComparison.Ordinal);
    }

    [Fact]
    public void TheAnswerOutlivesTheScreensProcess()
    {
        string path = Path.Combine(Path.GetTempPath(), "vitasharp-answer-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var preferences = new AppPreferences();
            new PowerSavingNotice().End("play", preferences);
            preferences.Save(path);
            Assert.Contains("\"PowerSavingAnswered\": true", File.ReadAllText(path), StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void TheMessageOverTheGameTakesNoTouch()
    {
        string source = Source("Platforms", "Android", "Game", "GameActivity.HeatNotice.cs");
        Assert.DoesNotContain("Click", source, StringComparison.Ordinal);
        Assert.Contains("HeatNoticeShownAt = DateTime.UtcNow", source, StringComparison.Ordinal);
        Assert.Contains("HeatNotice.Rested(", Source("Platforms", "Android", "Game", "GamePerformance.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public void AListLostWithItsActivityDoesNotBlockPlay()
    {
        Assert.Contains("PowerSavingNotice PowerSaving { get; } = new();", Source("Platforms", "Android", "MainActivity.cs"), StringComparison.Ordinal);
        Assert.DoesNotContain("static PowerSavingNotice", Source("Platforms", "Android", "Services", "PhonePower.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public void TheBatteryGameModeAsksToo()
    {
        Assert.Contains("PhonePower.IsBatteryGameMode(", Source("Ui", "Screen.cs"), StringComparison.Ordinal);
    }
}
