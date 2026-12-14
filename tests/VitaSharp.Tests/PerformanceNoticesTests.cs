using System.Globalization;
using VitaSharp.Core.Localization;
using VitaSharp.Mobile.Core.Performance;
using VitaSharp.Mobile.Core.Settings;

namespace VitaSharp.Tests;

/// <summary>When the Android app tells the player what slows the phone down (Mobile.Core/Performance PowerSavingNotice and
/// HeatNotice), and above all when it stays quiet. Every clock is the test's.</summary>
[Collection("language")]
public sealed class PerformanceNoticesTests
{
    private static readonly DateTime s_now = new(2026, 12, 14, 21, 3, 4);

    /// <summary>A phone and a game, sampled every two seconds.</summary>
    private sealed class Play
    {
        public HeatNotice Notice { get; } = new();
        public double Seconds { get; set; }
        public double Frames { get; set; }
        public double Target { get; set; } = 30;
        public double Speed { get; set; } = 0.7;
        public double SessionClock { get; set; } = 0.68;
        public double HardwareClock { get; set; } = 0.68;
        public int Status { get; set; }
        public bool? Saving { get; set; } = false;
        public bool Paused { get; set; }
        public bool Enabled { get; set; } = true;

        /// <summary>Plays for a time; how often the message was asked for.</summary>
        public int Run(int seconds)
        {
            const int Step = 2;
            int shown = 0;
            for (int played = 0; played < seconds; played += Step)
            {
                Seconds += Step;
                Frames += Paused ? 0 : Step * Target * Speed;
                var sample = new HeatSample(Seconds, (long)Math.Round(Frames), Target, SessionClock, HardwareClock, Status, Saving, Paused);
                if (Notice.Sample(sample, Enabled, s_now))
                {
                    shown++;
                }
            }

            return shown;
        }
    }

    // ---------------------------------------------------------------- before the game

    [Fact]
    public void TheSaverIsToldOnceUntilItWasOff()
    {
        var notice = new PowerSavingNotice();
        var preferences = new AppPreferences();
        Assert.True(PowerSavingNotice.ShouldAsk(true, false, preferences));
        notice.Begin();
        Assert.True(notice.Asking);
        Assert.Equal(PowerSavingAnswer.Play, notice.End("play", preferences));
        Assert.False(notice.Asking);
        Assert.False(PowerSavingNotice.ShouldAsk(true, false, preferences)); // the next game with the saver still on
        Assert.False(PowerSavingNotice.ShouldAsk(false, false, preferences)); // seen off
        Assert.True(PowerSavingNotice.ShouldAsk(true, false, preferences)); // on again
        Assert.True(preferences.PowerSavingNotice);
    }

    [Fact]
    public void ANormalStartAndAPhoneThatDoesNotTellAskNothing()
    {
        Assert.False(PowerSavingNotice.ShouldAsk(false, false, new AppPreferences()));
        Assert.False(PowerSavingNotice.ShouldAsk(null, false, new AppPreferences()));
        Assert.False(PowerSavingNotice.ShouldAsk(true, true, new AppPreferences { PowerSavingNotice = false }));
    }

    [Fact]
    public void TheBatteryGameModeIsToldWithItsOwnWords()
    {
        var preferences = new AppPreferences();
        Assert.True(PowerSavingNotice.ShouldAsk(false, true, preferences));
        new PowerSavingNotice().End("play", preferences);
        Assert.False(PowerSavingNotice.ShouldAsk(false, true, preferences)); // still in that mode
        Assert.False(PowerSavingNotice.ShouldAsk(false, false, preferences)); // back to the standard mode
        Assert.True(PowerSavingNotice.ShouldAsk(null, true, preferences));
        Assert.Equal(Loc.Get("MGameModeBattery"), PowerSavingNotice.Title(saver: false));
        Assert.Equal(Loc.Get("MPowerSavingOn"), PowerSavingNotice.Title(saver: true));
        Assert.Equal(Loc.Get("MGameModeWhere"), PowerSavingNotice.Choices(saver: false)[0].Label);
        Assert.Equal(Loc.Get("MPowerSavingOpen"), PowerSavingNotice.Choices(saver: true)[0].Label);
    }

    [Fact]
    public void AnUnreadableStateIsNotTheSaverTurnedOff()
    {
        var preferences = new AppPreferences();
        new PowerSavingNotice().End("play", preferences);
        Assert.False(PowerSavingNotice.ShouldAsk(null, false, preferences));
        Assert.False(PowerSavingNotice.ShouldAsk(true, false, preferences));
    }

    [Fact]
    public void ClosingTheNoticeStartsNothingAndAsksAgain()
    {
        var notice = new PowerSavingNotice();
        var preferences = new AppPreferences();
        notice.Begin();
        Assert.Equal(PowerSavingAnswer.Cancel, notice.End(null, preferences));
        Assert.False(notice.Asking);
        Assert.True(PowerSavingNotice.ShouldAsk(true, false, preferences));
    }

    [Theory]
    [InlineData(0, "open", PowerSavingAnswer.OpenSettings, true)]
    [InlineData(1, "play", PowerSavingAnswer.Play, true)]
    [InlineData(2, "mute", PowerSavingAnswer.Play, false)]
    public void EachChoiceDoesWhatItSays(int place, string value, PowerSavingAnswer answer, bool staysOn)
    {
        Assert.Equal(value, PowerSavingNotice.Choices(saver: true)[place].Value);
        var preferences = new AppPreferences();
        Assert.Equal(answer, new PowerSavingNotice().End(value, preferences));
        Assert.Equal(staysOn, preferences.PowerSavingNotice);
        Assert.True(preferences.HeatNotice); // the other notice keeps its own switch
    }

    [Theory]
    [InlineData(0, "android.settings.BATTERY_SAVER_SETTINGS")]
    [InlineData(1, "android.intent.action.POWER_USAGE_SUMMARY")]
    [InlineData(2, "android.settings.SETTINGS")]
    [InlineData(3, null)] // no screen at all: the app says where the option is
    public void AMissingSettingsScreenFallsBackToTheNext(int missing, string? opened)
    {
        int tried = 0;
        Assert.Equal(opened, PowerSavingNotice.OpenFirst(_ => tried++ >= missing));
        Assert.Equal(Math.Min(missing + 1, 3), tried);
    }

    // ---------------------------------------------------------------- during the game

    [Fact]
    public void HeatThatSlowsTheGameIsToldOncePerGameScreen()
    {
        var play = new Play();
        Assert.Equal(0, play.Run(20)); // the first sample has nothing before it: 18 s so far
        Assert.Equal(1, play.Run(2));
        Assert.True(play.Notice.Shown);
        Assert.Equal(0, play.Run(600));
        play.Notice.BeginSession(); // the emulated system rebooted: a second session on the same screen
        Assert.Equal(0, play.Run(600));
        Assert.Equal(1, new Play().Run(60)); // another game
    }

    [Theory]
    [InlineData(1, 30, 0.4, 4)]
    [InlineData(1, 60, 0.68, 0)]
    [InlineData(0.97, 30, 0.68, 0)]
    public void AGameAtFullSpeedIsNotInterruptedHoweverLowTheClock(double speed, double target, double clock, int status)
    {
        Assert.Equal(0, new Play { Speed = speed, Target = target, SessionClock = clock, HardwareClock = clock, Status = status }.Run(600));
    }

    [Theory]
    [InlineData(1, 1, 0)]
    [InlineData(0.95, 0.95, 0)] // a first small step
    [InlineData(1, 0.8, 1)] // a phone that never allows its cores' maximum, and says it is not warm
    public void ASlowGameOnACoolPhoneIsNotTheHeat(double session, double hardware, int status)
    {
        Assert.Equal(0, new Play { SessionClock = session, HardwareClock = hardware, Status = status }.Run(600));
    }

    [Theory]
    [InlineData(0.68, 0.68, 0)] // the clocks fell while the status still says nothing
    [InlineData(1, 0.8, 2)] // the game started on a phone already warm
    [InlineData(1, 1, 3)] // no clock file to read: the phone says the heat slows it a lot
    public void EachSignOfHeatCounts(double session, double hardware, int status)
    {
        Assert.Equal(1, new Play { SessionClock = session, HardwareClock = hardware, Status = status }.Run(60));
    }

    [Fact]
    public void ADipOfTheClockStartsTheWaitAgain()
    {
        var play = new Play();
        for (int dip = 0; dip < 20; dip++)
        {
            play.SessionClock = play.HardwareClock = 0.68;
            Assert.Equal(0, play.Run(16));
            play.SessionClock = play.HardwareClock = 1;
            Assert.Equal(0, play.Run(4));
        }
    }

    [Theory]
    [InlineData(true, 0)] // the phone was told to save: not the heat
    [InlineData(false, 1)]
    [InlineData(null, 1)] // a phone that does not tell
    public void ThePhoneSavingBatteryIsNotTheHeat(bool? saving, int expected)
    {
        Assert.Equal(expected, new Play { Saving = saving }.Run(60));
    }

    [Fact]
    public void PausesAndLoadingDoNotCount()
    {
        var play = new Play();
        play.Run(16);
        play.Paused = true;
        Assert.Equal(0, play.Run(300));
        play.Paused = false;
        Assert.Equal(0, play.Run(20)); // the wait starts again after the pause
        Assert.Equal(1, play.Run(4));
        Assert.Equal(0, new Play { Speed = 0 }.Run(600)); // no frame: the game loads
    }

    [Fact]
    public void AFrozenProcessIsNotSlowPlay()
    {
        var play = new Play();
        play.Run(16);
        play.Seconds += 900; // Android froze the process: the clock went on, no sample came
        Assert.Equal(0, play.Run(18));
        Assert.Equal(1, play.Run(4));
    }

    [Fact]
    public void TurnedOffItStaysQuietAndTurnedOnAgainItTells()
    {
        var play = new Play { Enabled = false };
        Assert.Equal(0, play.Run(600));
        Assert.False(play.Notice.Shown);
        play.Enabled = true;
        Assert.Equal(1, play.Run(60));
    }

    [Fact]
    public void ASampleAllocatesNothing()
    {
        var play = new Play();
        play.Run(200);
        var sample = new HeatSample(play.Seconds + 2, (long)play.Frames + 40, 30, 0.68, 0.68, 0, false, false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        play.Notice.Sample(sample, true, s_now);
        Assert.Equal(before, GC.GetAllocatedBytesForCurrentThread());
    }

    [Fact]
    public void TheNextGamesOfTheDayDoNotRepeatTheMessage()
    {
        Assert.True(HeatNotice.Rested(null, s_now));
        Assert.False(HeatNotice.Rested(s_now, s_now));
        Assert.False(HeatNotice.Rested(s_now.AddHours(-23), s_now));
        Assert.True(HeatNotice.Rested(s_now.AddHours(-24), s_now));
        Assert.True(HeatNotice.Rested(s_now.AddDays(300), s_now)); // the phone's clock was set back
    }

    // ---------------------------------------------------------------- settings, texts, log and F8

    [Fact]
    public void BothNoticesAreOnByDefaultAlsoForAnOldSettingsFile()
    {
        string path = Path.Combine(Path.GetTempPath(), "vitasharp-notices-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, "{\"VSync\":true}");
            AppPreferences old = AppPreferences.Load(path);
            Assert.True(old.PowerSavingNotice);
            Assert.True(old.HeatNotice);
            Assert.False(old.PowerSavingAnswered);
            Assert.Null(old.HeatNoticeShownAt);
            var shownAt = new DateTime(2026, 12, 14, 21, 3, 4, DateTimeKind.Utc);
            new AppPreferences { PowerSavingNotice = false, HeatNotice = false, HeatNoticeShownAt = shownAt }.Save(path);
            AppPreferences saved = AppPreferences.Load(path);
            Assert.False(saved.PowerSavingNotice);
            Assert.False(saved.HeatNotice);
            Assert.Equal(shownAt, saved.HeatNoticeShownAt);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void TheMakersModeIsNotMentionedUntilMeasured()
    {
        Assert.False(PowerSavingNotice.MakerModeHelps);
        Assert.Null(PowerSavingNotice.MakerModeHint(PowerSavingNotice.MakerModeHelps));
        Assert.Equal(Loc.Get("MMakerModeHint"), PowerSavingNotice.MakerModeHint(true));
    }

    [Fact]
    public void TheLineNamesEverySignalAndWhatWasShown()
    {
        CultureInfo before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("pt-BR");
            var play = new Play();
            play.Notice.AtStart = "at start on battery";
            Assert.Equal("PERF limits: at start on battery; no sample yet; heat notice not shown", play.Notice.Describe());
            play.Run(60);
            Assert.Equal("PERF limits: at start on battery; power saving off, thermal status 0, fast cores allowed 68% of this session's highest and 68% of their maximum, speed 70% of 30 fps; in force: power saving 0 s, fast cores held 58 s, thermal status 2 or more 0 s, 3 or more 0 s, of 58 s played; heat notice shown at 21:03:04", play.Notice.Describe());
            play.Saving = null;
            play.Paused = true;
            play.Run(2);
            Assert.Contains("power saving unknown", play.Notice.Describe());
            Assert.Contains("speed n/a of 30 fps (paused)", play.Notice.Describe());
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }
}
