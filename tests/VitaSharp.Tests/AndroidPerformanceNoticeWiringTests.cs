using System.Globalization;
using System.Runtime.CompilerServices;
using VitaSharp.Core.Localization;

namespace VitaSharp.Tests;

/// <summary>
/// The performance notices of the Android app are connected: every start from a page goes through the battery saver
/// notice, the heat message is fed by the placement timer and never by a frame, both have a switch, and their texts exist
/// in every language. The Android project does not run on the PC, so its sources are read; what the notices decide is in
/// PerformanceNoticesTests.
/// </summary>
public sealed class AndroidPerformanceNoticeWiringTests
{
    private static readonly string[] s_texts =
    [
        "MPowerSavingOn", "MPowerSavingOpen", "MPowerSavingPlay", "MPowerSavingMute", "MPowerSavingManual", "MHeatMessage", "MHeatMessageOff",
        "MGameModeBattery", "MGameModeWhere", "MGameModeManual", "MPowerSavingNotice", "MPowerSavingNoticeDetail", "MHeatNotice", "MHeatNoticeDetail", "MMakerModeHint",
    ];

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

    [Theory]
    [InlineData("GamePage.cs", 2)] // "Play" and a save state slot
    [InlineData("LibraryView.cs", 2)] // "Continue playing" and the Vita's system
    [InlineData("SettingsView.cs", 1)] // the Vita's system
    public void EveryPageStartsGamesThroughTheBatterySaverNotice(string page, int starts)
    {
        string source = Source("Pages", page);
        Assert.DoesNotContain("GameActivity.Launch(", source, StringComparison.Ordinal);
        Assert.Equal(starts, source.Split("StartGame(").Length - 1);
    }

    [Fact]
    public void AStartByAnotherAppOrAtOpeningAsksNothing()
    {
        string source = Source("Platforms", "Android", "MainActivity.cs");
        Assert.Contains("Game.GameActivity.Launch(this, titleId, wakeScreen: true, loadSlot: loadSlot)", source, StringComparison.Ordinal);
        Assert.DoesNotContain("StartGame(", source, StringComparison.Ordinal);
    }

    [Fact]
    public void TheHeatSampleRunsOnTheTimerAndNotPerFrame()
    {
        string source = Source("Platforms", "Android", "Game", "GamePerformance.cs");
        int step = source.IndexOf("void Step()", StringComparison.Ordinal);
        int afterStep = source.IndexOf("string Describe(", StringComparison.Ordinal);
        int call = source.IndexOf("SampleLimits(step);", StringComparison.Ordinal);
        Assert.InRange(call, step, afterStep);
        int frame = source.IndexOf("void OnFrame()", StringComparison.Ordinal);
        string onFrame = source[frame..source.IndexOf("static long NowNanos()", frame, StringComparison.Ordinal)];
        Assert.DoesNotContain("_heat", onFrame, StringComparison.Ordinal);
        Assert.DoesNotContain("SampleLimits", onFrame, StringComparison.Ordinal);
    }

    /// <summary>The game is another process than the screens: its settings are read again before it writes the file, or
    /// what the player changed there while the game was open is undone.</summary>
    [Fact]
    public void TheHeatMessageDoesNotWriteOldSettingsBack()
    {
        string source = Source("Platforms", "Android", "Game", "GameActivity.HeatNotice.cs");
        int reload = source.IndexOf("AppServices.ReloadPrefs();", StringComparison.Ordinal);
        Assert.InRange(reload, 0, source.IndexOf("AppServices.SavePrefs();", StringComparison.Ordinal));
        Assert.Contains("if (!AppServices.Prefs.HeatNotice)", source, StringComparison.Ordinal);
    }

    /// <summary>The same for the on-screen controls' switch in the game (the chip and the pause menu).</summary>
    [Fact]
    public void TheControlsSwitchInTheGameDoesNotWriteOldSettingsBack()
    {
        string source = Source("Platforms", "Android", "Game", "GameActivity.cs");
        int method = source.IndexOf("void SetControlsShown(bool shown)", StringComparison.Ordinal);
        string body = source[method..source.IndexOf("void OnControlsVisibilityChanged()", method, StringComparison.Ordinal)];
        int choice = body.IndexOf("OnScreenVisibility.Set(", StringComparison.Ordinal);
        Assert.InRange(body.IndexOf("AppServices.ReloadPrefs();", StringComparison.Ordinal), 0, choice);
        Assert.InRange(body.IndexOf("AppServices.SavePrefs();", StringComparison.Ordinal), choice, body.Length);
    }

    [Fact]
    public void BothNoticesHaveASwitchInTheAppsSettings()
    {
        string settings = Source("Pages", "SettingsView.cs");
        Assert.Contains("ToggleRow(Loc.Get(\"MPowerSavingNotice\")", settings, StringComparison.Ordinal);
        Assert.Contains("ToggleRow(Loc.Get(\"MHeatNotice\")", settings, StringComparison.Ordinal);
    }

    [Fact]
    public void TheTextsExistInEveryLanguageAndAreShort()
    {
        foreach (string language in new[] { "", Loc.Portuguese })
        {
            IReadOnlyDictionary<string, string> table = Loc.Table(CultureInfo.GetCultureInfo(language));
            foreach (string key in s_texts)
            {
                Assert.True(table.TryGetValue(key, out string? text), $"{key} missing in '{language}'");
                Assert.InRange(text!.Length, 3, 130);
            }
        }
    }
}
