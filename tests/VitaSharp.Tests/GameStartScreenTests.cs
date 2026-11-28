using VitaSharp.Core.Boot;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Input;
using VitaSharp.Core.Localization;
using VitaSharp.Mobile.Core.Boot;

namespace VitaSharp.Tests;

/// <summary>
/// The Android game screen's loading screen after the boot steps (<see cref="GameStartScreen"/>): it stays until the
/// game's first frame is on screen, with the seconds and what the emulator sees the game do (files, ARM code, shaders,
/// or none: busy), from the counters of the "waiting for input" detector and with its thresholds. Before, it went at
/// the ready step and left a black screen while the game loaded (Dead Space on the phone: 14 s), which looked like a
/// hang. Driven with given frames, counters and seconds: no device, renderer or host clock.
/// </summary>
[Collection("language")]
public sealed class GameStartScreenTests
{
    private static ActivityCounters Counters(long fileBytes = 0, long fileOpens = 0, long modules = 0, long shaders = 0, long blocks = 0, long ctrlReads = 0) =>
        new(ctrlReads, 0, 0, fileBytes, fileOpens, modules, shaders, blocks);

    private static GameStartScreen BootedScreen(ActivityCounters atReady = default)
    {
        var screen = new GameStartScreen(new LoadingScreen("A Game"));
        screen.OnStep(BootStep.Firmware, default);
        screen.OnStep(BootStep.CodePrecompile, default);
        screen.Screen.OnCodePrecompile(new CodePrecompileProgress(10, 10, true));
        screen.OnStep(BootStep.Ready, atReady);
        return screen;
    }

    [Fact]
    public void ReadyKeepsTheScreenUntilTheFirstFrame()
    {
        using var language = new LanguageScope(Loc.English);
        GameStartScreen screen = BootedScreen();

        // before: the ready step ended the screen, with no frame of the game on screen yet
        Assert.False(screen.IsDone);
        Assert.True(screen.Starting);
        Assert.False(screen.CanCancel);
        Assert.Null(screen.Fraction); // no known total: the bar runs
        for (int i = 1; i <= 40; i++)
        {
            screen.Sample(0, Counters(fileBytes: i * 1024L * 1024), i * 0.25);
            Assert.False(screen.IsDone);
        }

        Assert.Equal("Starting the game (10 s)", screen.StepText);
        screen.Sample(1, Counters(fileBytes: 41L * 1024 * 1024), 10.25);
        Assert.True(screen.IsDone);
        Assert.Equal(1, screen.Fraction);
    }

    [Fact]
    public void ShowsWhatTheGameDoesFromTheDetectorsCounters()
    {
        using var language = new LanguageScope(Loc.English);
        ActivityCounters atReady = Counters(fileBytes: 100L * 1024 * 1024, blocks: 5000, shaders: 300);
        GameStartScreen screen = BootedScreen(atReady);
        Assert.Null(screen.ActivityText); // no window yet

        // one second: 3 MB read, 900 blocks translated, 2 shaders compiled since the ready step
        screen.Sample(0, Counters(fileBytes: 103L * 1024 * 1024, blocks: 5900, shaders: 302), 1.0);
        Assert.Equal(ScreenActivity.Loading, screen.Activity);
        Assert.True(screen.ReadsFiles);
        Assert.True(screen.TranslatesCode);
        Assert.True(screen.CompilesShaders);
        Assert.Equal("Reading files · Translating ARM code · Compiling shaders\n3.0 MB read · 900 code blocks · 2 shaders", screen.ActivityText);

        // the next second: only a little streamed audio (under the detector's 256 KB/s) and no compilation: busy
        screen.Sample(0, Counters(fileBytes: 103L * 1024 * 1024 + 40 * 1024, blocks: 5900 + 50, shaders: 302), 2.0);
        Assert.Equal(ScreenActivity.Busy, screen.Activity);
        Assert.False(screen.ReadsFiles);
        Assert.False(screen.TranslatesCode);
        Assert.StartsWith(Loc.Get("LoadingActivityBusy") + "\n", screen.ActivityText, StringComparison.Ordinal);
    }

    [Fact]
    public void ActivityIsTakenOverAWindowNotOneQuickSample()
    {
        using var language = new LanguageScope(Loc.English);
        GameStartScreen screen = BootedScreen();
        screen.Sample(0, Counters(fileOpens: 1), 0.25);
        Assert.Equal(ScreenActivity.Unknown, screen.Activity);
        screen.Sample(0, Counters(fileOpens: 3), 1.0);
        Assert.Equal(ScreenActivity.Loading, screen.Activity); // 3 opens in 1 s: over the detector's 2/s
        Assert.True(screen.ReadsFiles);
    }

    [Fact]
    public void AModuleLoadCountsAsReadingFiles()
    {
        using var language = new LanguageScope(Loc.English);
        GameStartScreen screen = BootedScreen();
        screen.Sample(0, Counters(modules: 1), 1.0);
        Assert.True(screen.ReadsFiles);
        Assert.Equal(ScreenActivity.Loading, screen.Activity);
    }

    [Fact]
    public void TheBootStepsStillShowTheirProgressAndCancel()
    {
        using var language = new LanguageScope(Loc.English);
        var screen = new GameStartScreen(new LoadingScreen("A Game"));
        screen.OnStep(BootStep.CodePrecompile, default);
        screen.Screen.OnCodePrecompile(new CodePrecompileProgress(250, 1000, false));
        Assert.False(screen.Starting);
        Assert.True(screen.CanCancel);
        Assert.Equal(0.25, screen.Fraction);
        Assert.Equal(Loc.Format("PrecompileCodeStatus", 250, 1000), screen.StepText);
        Assert.Null(screen.ActivityText);
        // frames before the ready step change nothing (a sample only counts once the game starts)
        screen.Sample(5, default, 1);
        Assert.False(screen.IsDone);
    }

    [Fact]
    public void FailureBeforeTheFirstFrameStaysOnScreen()
    {
        using var language = new LanguageScope(Loc.English);
        GameStartScreen screen = BootedScreen();
        screen.Screen.Fail("The game stopped", "<data>/logs/last.log");
        screen.Sample(1, default, 3);
        Assert.True(screen.IsFailed);
        Assert.False(screen.IsDone);
        Assert.Equal("The game stopped", screen.StepText);
        Assert.Null(screen.ActivityText);
    }

    [Fact]
    public void TheProcessEndingBeforeItsFirstFrameEndsTheScreen()
    {
        GameStartScreen screen = BootedScreen();
        screen.End();
        Assert.True(screen.IsDone);
    }

    [Fact]
    public void ChangesAreRaisedForEverySampleAndTheEnd()
    {
        GameStartScreen screen = BootedScreen();
        int changes = 0;
        screen.Changed += () => changes++;
        screen.Sample(0, default, 0.5);
        screen.Sample(0, default, 1.0);
        Assert.Equal(2, changes);
        screen.Sample(1, default, 1.25);
        Assert.True(changes >= 3);
        Assert.True(screen.IsDone);
    }

    [Theory]
    [InlineData(Loc.Portuguese, "Iniciando o jogo (3 s)")]
    [InlineData(Loc.English, "Starting the game (3 s)")]
    public void StartingTextInBothLanguages(string language, string expected)
    {
        using var scope = new LanguageScope(language);
        GameStartScreen screen = BootedScreen();
        screen.Sample(0, default, 3.4);
        Assert.Equal(expected, screen.StepText);
    }
}
