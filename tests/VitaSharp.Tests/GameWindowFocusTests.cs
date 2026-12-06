using VitaSharp.Core.Util;
using static VitaSharp.Core.Util.GameWindowFocus;

namespace VitaSharp.Tests;

/// <summary>"Ir para o jogo": which window of the game process is activated, what happens to it first, and the
/// Linux/macOS activation commands.</summary>
public class GameWindowFocusTests
{
    [Fact]
    public void PicksTheGameWindowOverInputMethodHelpers()
    {
        Candidate[] windows = new[]
        {
            new Candidate(1, "IME", "Default IME", false, false),
            new Candidate(2, "MSCTFIME UI", "MSCTFIME UI", false, false),
            new Candidate(3, "GLFW30", "VitaSharp - Uncharted 60 fps", true, false),
        };
        Assert.Equal(3, Pick(windows));
    }

    [Fact]
    public void PrefersAVisibleWindowAndSkipsOwnedOrUntitledOnes()
    {
        Candidate[] windows = new[]
        {
            new Candidate(4, "GLFW30", "", true, false),          // no title
            new Candidate(5, "#32770", "Dialog", true, true),     // owned (a dialog of the game window)
            new Candidate(6, "GLFW30", "VitaSharp", false, false), // hidden
            new Candidate(7, "GLFW30", "VitaSharp", true, false),
        };
        Assert.Equal(7, Pick(windows));
    }

    [Fact]
    public void FallsBackToTheHiddenWindowAndToNone()
    {
        Assert.Equal(6, Pick([new Candidate(6, "GLFW30", "VitaSharp", false, false)]));
        Assert.Equal(0, Pick([new Candidate(1, "IME", "Default IME", true, false)]));
        Assert.Equal(0, Pick([]));
    }

    [Theory]
    [InlineData(true, true, Step.Restore)]
    [InlineData(true, false, Step.Restore)]
    [InlineData(false, true, Step.Front)]
    [InlineData(false, false, Step.KeepHidden)]
    public void PlansTheWindowStep(bool minimized, bool visible, Step expected) => Assert.Equal(expected, Plan(minimized, visible));

    [Fact]
    public void BuildsTheActivationCommandPerSystem()
    {
        (string File, string[] Args) linux = ActivateCommand(1234, linux: true, macOS: false)!.Value;
        Assert.Equal("xdotool", linux.File);
        Assert.Equal(["search", "--onlyvisible", "--pid", "1234", "windowactivate"], linux.Args);
        (string File, string[] Args) mac = ActivateCommand(1234, linux: false, macOS: true)!.Value;
        Assert.Equal("osascript", mac.File);
        Assert.Contains("unix id is 1234", mac.Args[1]);
        Assert.Null(ActivateCommand(1234, linux: false, macOS: false));
    }

    /// <summary>The ready step: the launcher hands the focus to the game only while one of its windows has it (Windows
    /// refuses the game's own request while the launcher is in front); another program in front keeps it.</summary>
    [Theory]
    [InlineData(true, false, true)]   // the loading window has the focus (the usual case)
    [InlineData(false, true, true)]   // the user clicked the launcher's main window during the load
    [InlineData(true, true, true)]
    [InlineData(false, false, false)] // another program (or the game itself) is in front: nothing is taken from it
    public void HandsTheFocusOverOnlyFromTheLauncher(bool loadingActive, bool launcherActive, bool expected) =>
        Assert.Equal(expected, HandOffAtReady(loadingActive, launcherActive));

    [Theory]
    [InlineData(-1, "unknown")]
    [InlineData(0, "no window")]
    [InlineData(10, "the launcher")]
    [InlineData(20, "the game")]
    [InlineData(30, "another program (pid 30)")]
    public void NamesWhoIsInFront(int frontPid, string expected) => Assert.Equal(expected, FrontName(frontPid, launcherPid: 10, gamePid: 20));

    /// <summary>The launcher's focus line reaches the game's log (and its F8 capture) through its standard input.</summary>
    [Fact]
    public void TheLauncherLogCommandCarriesOneLine()
    {
        string command = VitaSharp.Core.Boot.BootProgress.FormatLauncherLog("focus: ready\r\nsecond");
        Assert.True(VitaSharp.Core.Boot.BootProgress.TryParseLauncherLog(command, out string? line));
        Assert.Equal("focus: ready  second", line);
        Assert.False(VitaSharp.Core.Boot.BootProgress.TryParseLauncherLog("cancel-code-precompile", out _));
        Assert.False(VitaSharp.Core.Boot.BootProgress.TryParseLauncherLog(VitaSharp.Core.Boot.BootProgress.LauncherLogCommand, out _));
    }
}
