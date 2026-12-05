using System.Runtime.InteropServices;
using VitaSharp.Core.Capture;
using VitaSharp.Core.Host;
using VitaSharp.Core.Util;
using VitaSharp.Libretro;

namespace VitaSharp.Tests;

/// <summary>"Gravar tudo" in the core (<see cref="CoreCapture"/>), as F8 on the desktop: the option "Record everything" turned
/// on starts the desktop's capture into &lt;data&gt;/captures, turned off stops and saves it, and a recording that reaches its
/// limit stops by itself and turns the option off; F12 toggles the same way and goes to no one else; the frontend's screen
/// says where it was saved, the pre-roll follows its option, and the core's log is in its file during the game.</summary>
public sealed unsafe partial class LibretroDevicesTests
{
    /// <summary>The option turned on starts a recording and stays on while it records; turned off it stops and saves it,
    /// in the core's data folder with the core's log and its platform, and the frontend says where.</summary>
    [Fact]
    public void TheCaptureOptionOnStartsAndOffSaves()
    {
        Load();
        SessionCapture capture = RetroCore.Capture!.Capture;
        Assert.False(capture.IsRecording);

        SetOption(CoreOptions.Capture, "on");
        RunUntil(() => capture.IsRecording);
        Call("retro_run"); // nothing more happens: it keeps recording and the option stays on
        Call("retro_run");
        Assert.True(capture.IsRecording);
        Assert.Equal("on", OptionValue(CoreOptions.Capture));

        SetOption(CoreOptions.Capture, "off");
        RunUntil(() => !capture.IsRecording && capture.Idle.IsSet);
        Assert.Equal("off", OptionValue(CoreOptions.Capture));
        AssertSavedInTheDataFolder(capture);
    }

    /// <summary>A recording that reaches its limit (<see cref="SessionCaptureOptions.MaxSeconds"/>, on a clock of the test's
    /// own) stops and saves by itself, and the option goes back to off, so turning it on again starts a new one.</summary>
    [Fact]
    public void TheLimitSavesAndTurnsTheOptionOff()
    {
        long clockNs = 0;
        CoreCapture.ConfigureOptions = options =>
        {
            options.MaxSeconds = 1;
            options.LimitClock = () => Volatile.Read(ref clockNs);
        };
        try
        {
            Load();
            SessionCapture capture = RetroCore.Capture!.Capture;
            SetOption(CoreOptions.Capture, "on");
            RunUntil(() => capture.IsRecording);

            Volatile.Write(ref clockNs, 900_000_000); // 0.9 s: under the limit
            Present(capture);
            Call("retro_run");
            Assert.True(capture.IsRecording);
            Assert.Equal("on", OptionValue(CoreOptions.Capture));

            Volatile.Write(ref clockNs, 1_000_000_000); // 1 s: the limit
            Present(capture);
            RunUntil(() => !capture.IsRecording && capture.Idle.IsSet && OptionValue(CoreOptions.Capture) == "off");
            AssertSavedInTheDataFolder(capture);
            Assert.Contains(s_messages, message => message.Contains("(1 s)", StringComparison.Ordinal));
            string first = capture.LastZip!;
            Call("retro_run"); // the frontend's own update of the option it was told: nothing more happens
            Assert.False(capture.IsRecording);

            SetOption(CoreOptions.Capture, "on");
            RunUntil(() => capture.IsRecording);
            SetOption(CoreOptions.Capture, "off");
            RunUntil(() => !capture.IsRecording && capture.Idle.IsSet);
            Assert.NotEqual(first, capture.LastZip);
        }
        finally
        {
            CoreCapture.ConfigureOptions = null;
        }
    }

    /// <summary>F12 (no default key of RetroArch; its F8 is the screenshot) starts and stops the capture as the option does,
    /// the option follows it, and the key goes to no one else: not the game's keyboard nor the log of the first presses.</summary>
    [Fact]
    public void F12TogglesTheCaptureAndTheOptionFollows()
    {
        Option(CoreOptions.KeyboardMouse, "on");
        Option(CoreOptions.Capture, "off"); // the frontend's value of a declared option (its default)
        HostServices host = Load();
        SessionCapture capture = RetroCore.Capture!.Capture;
        long reports = host.HidKeyboard!.NextNumber;

        Type(CoreCapture.Key, 0);
        RunUntil(() => capture.IsRecording && OptionValue(CoreOptions.Capture) == "on");
        Call("retro_run"); // the frontend's update of the option it was told does not stop it
        Assert.True(capture.IsRecording);
        Assert.Equal(reports, host.HidKeyboard.NextNumber); // the paired keyboard got no report of it

        Type(CoreCapture.Key, 0);
        RunUntil(() => !capture.IsRecording && capture.Idle.IsSet && OptionValue(CoreOptions.Capture) == "off");
        Call("retro_run");
        Assert.False(capture.IsRecording);
        AssertSavedInTheDataFolder(capture);
        Assert.Equal(reports, host.HidKeyboard.NextNumber);
        Assert.DoesNotContain(s_log, line => line.Contains("keyboard: a key", StringComparison.Ordinal));
    }

    /// <summary>A frontend without RETRO_ENVIRONMENT_SET_VARIABLE: the option still starts and stops, F12 still toggles (the
    /// option cannot follow it, and another option changing does not stop the recording), and nothing breaks.</summary>
    [Fact]
    public void AFrontendWithoutSetVariableStillRecords()
    {
        s_setsVariables = false;
        Option(CoreOptions.Capture, "off");
        Load();
        SessionCapture capture = RetroCore.Capture!.Capture;

        SetOption(CoreOptions.Capture, "on");
        RunUntil(() => capture.IsRecording);
        SetOption(CoreOptions.Capture, "off");
        RunUntil(() => !capture.IsRecording && capture.Idle.IsSet);
        AssertSavedInTheDataFolder(capture);

        Type(CoreCapture.Key, 0);
        RunUntil(() => capture.IsRecording);
        Assert.Equal("off", OptionValue(CoreOptions.Capture));
        s_optionsChanged = true; // another option changed
        Call("retro_run");
        Assert.True(capture.IsRecording);
        Type(CoreCapture.Key, 0);
        RunUntil(() => !capture.IsRecording && capture.Idle.IsSet);
        AssertSavedInTheDataFolder(capture);
    }

    /// <summary>The option "Pre-recording" arms the desktop's 10 s of pre-roll while the game runs, and disarms it.</summary>
    [Fact]
    public void ThePreRollFollowsItsOption()
    {
        Load();
        SessionCapture capture = RetroCore.Capture!.Capture;
        Assert.False(capture.Armed);
        SetOption(CoreOptions.PreRoll, "on");
        Assert.True(capture.Armed);
        Assert.Equal(CoreCapture.DefaultPreRoll, capture.PreRollSeconds);
        SetOption(CoreOptions.PreRoll, "off");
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

    /// <summary>The player changes an option in the frontend's menu.</summary>
    private static void SetOption(string option, string value)
    {
        Option(option, value);
        s_optionsChanged = true;
        Call("retro_run");
    }

    /// <summary>A frame presented by the renderer (the capture's tap), as the GPU worker gives it.</summary>
    private static void Present(SessionCapture capture)
    {
        ReadOnlySpan<byte> picture = [0, 0, 0, 255];
        capture.OnPresent(new PresentInfo { Flip = -1, Hitch = "" }, picture, 1, 1);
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
