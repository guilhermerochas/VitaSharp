using VitaSharp.Core;
using VitaSharp.Core.Host;
using VitaSharp.Libretro;

namespace VitaSharp.Tests;

/// <summary>The keyboard a game opens on its own screen (SceIme): its keys are in the picture, the game gets the text as it is
/// typed, and closes the keyboard itself.</summary>
public sealed unsafe partial class LibretroDevicesTests
{
    private const uint Close = 4, Enter = 5;

    [Fact]
    public void TheGamesKeyboardTypesWithThePad()
    {
        LoadKeyboard();
        Press(PadB); // the first letter
        Press(PadB);
        Press(PadY); // Square deletes
        Press(PadRight);
        Press(PadB);
        Press(PadStart);
        RunUntilShown(SyntheticTitle.Answer(Enter, "qw"));
        Assert.Equal(SyntheticTitle.Width, s_width);
        Assert.Contains(s_log, line => line.Contains("libretro: dialog: the game's keyboard, at most 8 characters", StringComparison.Ordinal));
        Assert.Contains(s_log, line => line.Contains("libretro: dialog: closed by the game", StringComparison.Ordinal));
        Assert.DoesNotContain(s_log, line => line.Contains("qw", StringComparison.Ordinal));
    }

    [Fact]
    public void TheGamesKeyboardTypesWithAFinger()
    {
        LoadKeyboard();
        (int x, int y) = Find(DialogCanvas.Accent, KeyboardTop + 10); // the selected key
        Touch(x, y);
        Touch(x, y);
        Press(PadA); // Circle closes
        RunUntilShown(SyntheticTitle.Answer(Close, "qq"));
    }

    /// <summary>The keyboard is where the game is told it is (960x247 at the bottom): above it the game shows its text, and the
    /// fingers there are the game's.</summary>
    [Fact]
    public void TheRestOfTheScreenIsTheGames()
    {
        LoadKeyboard();
        HostServices host = RetroCore.Services!;
        Assert.All(s_screen[..(KeyboardTop * DialogCanvas.Width)], pixel => Assert.Equal(Xrgb(SyntheticTitle.Idle), pixel));
        Assert.DoesNotContain(Xrgb(SyntheticTitle.Idle), s_screen[(KeyboardTop * DialogCanvas.Width)..]);

        HoldFinger(480, KeyboardTop / 2);
        Assert.Single(host.Input!.GetTouches(false));
        s_input.Clear();
        Call("retro_run");
        HoldFinger(480, KeyboardTop + 2);
        Assert.Empty(host.Input.GetTouches(false));
        HoldFinger(480, KeyboardTop / 2); // it slides off the keys
        Assert.Empty(host.Input.GetTouches(false));
    }

    /// <summary>The game puts the caret before its first letter: the next one goes there.</summary>
    [Fact]
    public void TheGameMovesTheCaretOfItsKeyboard()
    {
        LoadKeyboard();
        Type('c', 'c');
        Type('q', 'q');
        Press(PadStart);
        RunUntilShown(SyntheticTitle.Answer(Enter, "qc"));
    }

    /// <summary>The game refuses the letter x: what is typed and deleted after it is the same in both.</summary>
    [Fact]
    public void ALetterTheGameRefusesIsNotInItsKeyboard()
    {
        LoadKeyboard();
        foreach (char letter in "xqxexw")
        {
            Type(letter, letter);
        }

        Press((uint)RetroPadButton.L); // the caret goes before the w
        Press(PadY); // Square deletes the e
        Press(PadStart);
        RunUntilShown(SyntheticTitle.Answer(Enter, "qw"));
    }

    /// <summary>A message over the keyboard is answered first, and the keyboard is still there after it.</summary>
    [Fact]
    public void AMessageIsOverTheGamesKeyboard()
    {
        LoadKeyboard();
        int answers = 0;
        RetroCore.Services!.MessageDialog!.Open(new MessageDialogRequest("?", [new("OK", 1)]), _ => answers++);
        Call("retro_run");
        Press(PadB);
        Assert.Equal(1, answers);
        Press(PadB);
        Press(PadB);
        Press(PadStart);
        RunUntilShown(SyntheticTitle.Answer(Enter, "qq"));
    }

    /// <summary>A key of the frontend's keyboard is not also the pad's button.</summary>
    [Fact]
    public void ARealKeyboardTypesInTheGamesKeyboard()
    {
        HostServices host = Load();
        var events = new List<string>();
        host.TextInput!.Begin("ab", 4, 0, false, (text, caret) => events.Add($"{text}|{caret}"), () => events.Add("enter"), () => events.Add("close"));
        Call("retro_run");
        s_input[(RetroApi.DeviceJoypad, 0, PadB)] = 1; // RetroArch's z key is also the B button: Cross
        Type('z', 'z');
        Assert.Equal(VitaButtons.None, host.Input!.GetController(0).Buttons);
        s_input.Clear();
        Call("retro_run");
        Type(8, 8); // backspace
        host.TextInput.SetText("x", 1, (text, caret) => events.Add($"after x: {text}|{caret}"));
        Type('y', 'y');
        Type(RetroKeyboard.KeyReturn, '\r');
        Type(RetroKeyboard.KeyEscape, 27);
        Assert.Equal(["abz|3", "ab|2", "after x: xy|2", "enter", "close"], events);
    }

    /// <summary>The frontend comes back (its menu, or a slow machine between two calls) with a key that went down since
    /// the last call: that key is still held, only the ones held from before are let go. A runner slower than the away
    /// delay (macOS on the CI) made the z key of <see cref="ARealKeyboardTypesInTheGamesKeyboard"/> also a Cross.</summary>
    [Fact]
    public void AKeyThatWentDownAsTheFrontendCameBackIsStillHeld()
    {
        HostServices host = Load();
        var events = new List<string>();
        host.TextInput!.Begin("ab", 4, 0, false, (text, caret) => events.Add($"{text}|{caret}"), () => events.Add("enter"), () => events.Add("close"));
        Call("retro_run");
        // no call for a while: the threads stop (the event this waits for, not a time, decides what follows)
        Assert.True(SpinWait.SpinUntil(() => EmulationPause.IsPaused, TimeSpan.FromMinutes(3)), "the frontend's away delay never stopped the threads");
        s_input[(RetroApi.DeviceJoypad, 0, PadB)] = 1; // RetroArch's z key is also the B button: Cross
        Type('z', 'z');
        Assert.Equal(VitaButtons.None, host.Input!.GetController(0).Buttons);
        s_input.Clear();
        Call("retro_run");
        Assert.Equal(["abz|3"], events);
    }

    /// <summary>The button that opened the keyboard types nothing, and the one that ended it reaches the game only when it is
    /// pressed again.</summary>
    [Theory]
    [InlineData(PadStart, "enter")]
    [InlineData(PadA, "close")] // Circle
    public void ThePadIsTheKeyboardsWhileItIsOpen(uint button, string expected)
    {
        HostServices host = Load();
        var events = new List<string>();
        s_input[(RetroApi.DeviceJoypad, 0, button)] = 1;
        host.TextInput!.Begin("", 4, 0, false, (_, _) => events.Add("text"), () => events.Add("enter"), () => events.Add("close"));
        Call("retro_run");
        Call("retro_run");
        Assert.Empty(events);
        s_input.Clear();
        Call("retro_run");
        s_input[(RetroApi.DeviceJoypad, 0, button)] = 1;
        Call("retro_run");
        Call("retro_run");
        Assert.Equal([expected], events);

        host.TextInput.End();
        Call("retro_run");
        Assert.Equal(VitaButtons.None, host.Input!.GetController(0).Buttons);
        s_input.Clear();
        Call("retro_run");
        s_input[(RetroApi.DeviceJoypad, 0, button)] = 1;
        Call("retro_run");
        Assert.NotEqual(VitaButtons.None, host.Input.GetController(0).Buttons);
    }

    private static int KeyboardTop => DialogCanvas.Height - (int)Core.Hle.Modules.Ime.KeyboardHeight;

    private void LoadKeyboard()
    {
        Load(SyntheticTitle.InstallKeyboard(Path.Combine(_root, "VitaSharp", "fs")));
        Set("retro_set_video_refresh", (nint)(delegate* unmanaged[Cdecl]<void*, uint, uint, nuint, void>)&VideoRefresh);
        RunUntilOpen();
    }

    private static void HoldFinger(int x, int y)
    {
        Finger(0, (short)(x * 0xFFFE / DialogCanvas.Width - 0x7FFF), (short)(y * 0xFFFE / DialogCanvas.Height - 0x7FFF));
        Call("retro_run");
    }
}
