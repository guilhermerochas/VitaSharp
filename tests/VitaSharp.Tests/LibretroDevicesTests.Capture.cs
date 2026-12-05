using System.Runtime.InteropServices;
using VitaSharp.Core.Capture;
using VitaSharp.Core.Host;
using VitaSharp.Core.Util;
using VitaSharp.Libretro;

namespace VitaSharp.Tests;

/// <summary>"Gravar tudo" in the core (<see cref="CoreCapture"/>): the option "Record everything now" and F12 start and stop the
/// desktop's capture into &lt;data&gt;/captures, the option goes back to off by itself, the frontend's screen says where it
/// was saved, the pre-roll follows its option, and the core's log is in its file during the game.</summary>
public sealed unsafe partial class LibretroDevicesTests
{
    /// <summary>The option turned on starts a recording and is off again at once; turned on again it stops it, and the
    /// capture is in the core's data folder with the core's log and its platform, and the frontend says where.</summary>
    [Fact]
    public void TheCaptureOptionRecordsAndTurnsItselfOff()
    {
        Load();
        SessionCapture capture = RetroCore.Capture!.Capture;
        Assert.False(capture.IsRecording);

        TurnOn(CoreOptions.Capture);
        Assert.Equal("off", OptionValue(CoreOptions.Capture));
        RunUntil(() => capture.IsRecording);
        Call("retro_run"); // the frontend's own update of the option it was told: nothing more happens
        Assert.True(capture.IsRecording);

        TurnOn(CoreOptions.Capture);
        Assert.Equal("off", OptionValue(CoreOptions.Capture));
        RunUntil(() => !capture.IsRecording && capture.Idle.IsSet);
        AssertSavedInTheDataFolder(capture);
    }

    /// <summary>A frontend without RETRO_ENVIRONMENT_SET_VARIABLE keeps the option on: only a change to on counts.</summary>
    [Fact]
    public void TheCaptureOptionCountsOnlyItsChangeToOn()
    {
        s_setsVariables = false;
        Load();
        SessionCapture capture = RetroCore.Capture!.Capture;
        TurnOn(CoreOptions.Capture);
        RunUntil(() => capture.IsRecording);
        Assert.Equal("on", OptionValue(CoreOptions.Capture));
        s_optionsChanged = true; // another option changed
        Call("retro_run");
        Assert.True(capture.IsRecording);

        Option(CoreOptions.Capture, "off");
        s_optionsChanged = true;
        Call("retro_run");
        Assert.True(capture.IsRecording);
        TurnOn(CoreOptions.Capture);
        RunUntil(() => !capture.IsRecording && capture.Idle.IsSet);
        AssertSavedInTheDataFolder(capture);
    }

    /// <summary>F12 (no default key of RetroArch; its F8 is the screenshot) starts and stops the capture, and goes to no one
    /// else: not a key the game's keyboard or the log of the first presses sees.</summary>
    [Fact]
    public void F12StartsAndStopsTheCapture()
    {
        Option(CoreOptions.KeyboardMouse, "on");
        HostServices host = Load();
        SessionCapture capture = RetroCore.Capture!.Capture;
        long reports = host.HidKeyboard!.NextNumber;
        Type(CoreCapture.Key, 0);
        RunUntil(() => capture.IsRecording);
        Assert.Equal(reports, host.HidKeyboard.NextNumber); // the paired keyboard got no report of it
        Type(CoreCapture.Key, 0);
        RunUntil(() => !capture.IsRecording && capture.Idle.IsSet);
        AssertSavedInTheDataFolder(capture);
        Assert.DoesNotContain(s_log, line => line.Contains("keyboard: a key", StringComparison.Ordinal));
    }

    /// <summary>The option "Pre-recording" arms the desktop's 10 s of pre-roll while the game runs, and disarms it.</summary>
    [Fact]
    public void ThePreRollFollowsItsOption()
    {
        Load();
        SessionCapture capture = RetroCore.Capture!.Capture;
        Assert.False(capture.Armed);
        TurnOn(CoreOptions.PreRoll);
        Assert.True(capture.Armed);
        Assert.Equal(CoreCapture.DefaultPreRoll, capture.PreRollSeconds);
        Option(CoreOptions.PreRoll, "off");
        s_optionsChanged = true;
        Call("retro_run");
        Assert.False(capture.Armed);
    }

    /// <summary>The core's log is in its file while the game runs, without the game or the frontend closing it.</summary>
    [Fact]
    public void TheCoresLogIsInItsFileDuringTheGame()
    {
        Load();
        string marker = "a line of the running game " + Guid.NewGuid().ToString("N");
        Log.Info(marker);
        string path = Path.Combine(_root, "VitaSharp", CoreLogFile.FileName);
        RunUntil(() => ReadShared(path).Contains(marker, StringComparison.Ordinal));
        Assert.NotNull(RetroCore.Capture); // the game is still open
    }

    private static void TurnOn(string option)
    {
        Option(option, "on");
        s_optionsChanged = true;
        Call("retro_run");
    }

    private static string OptionValue(string option) => Marshal.PtrToStringUTF8(s_options[option])!;

    private static string ReadShared(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(file);
        return reader.ReadToEnd();
    }

    private void AssertSavedInTheDataFolder(SessionCapture capture)
    {
        string captures = Path.Combine(_root, "VitaSharp", CoreCapture.FolderName);
        Assert.Equal(captures, Path.GetDirectoryName(capture.Dir));
        Assert.Contains("platform: libretro", File.ReadAllText(Path.Combine(capture.Dir!, "session.txt")), StringComparison.Ordinal);
        Assert.Contains("libretro: VitaSharp ", File.ReadAllText(Path.Combine(capture.Dir!, "log.txt")), StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(capture.Dir!, "context.txt")));
        Assert.NotNull(capture.LastZip);
        Assert.True(File.Exists(capture.LastZip));
        RunUntil(() => s_messages.Any(message => message.Contains(capture.LastZip!, StringComparison.Ordinal)));
    }
}
