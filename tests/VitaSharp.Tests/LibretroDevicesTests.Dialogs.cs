using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using VitaSharp.Core;
using VitaSharp.Core.Host;
using VitaSharp.Libretro;

namespace VitaSharp.Tests;

/// <summary>The system's dialogs: a title opens one, it is in the picture, the player answers, and the title has the answer.</summary>
public sealed unsafe partial class LibretroDevicesTests
{
    private const uint PadB = (uint)RetroPadButton.B, PadA = (uint)RetroPadButton.A, PadRight = (uint)RetroPadButton.Right,
        PadDown = (uint)RetroPadButton.Down, PadStart = (uint)RetroPadButton.Start, PadY = (uint)RetroPadButton.Y;

    private static uint[] s_screen = [];
    private static int s_width;

    /// <summary>The buttons of each type, answered with the pad (B is Cross, A is Circle).</summary>
    [Theory]
    [InlineData(SyntheticTitle.Dialog.Message, 0u, new[] { PadB }, 0u, 1u)] // OK
    [InlineData(SyntheticTitle.Dialog.Message, 0u, new[] { PadA }, 0u, 1u)]
    [InlineData(SyntheticTitle.Dialog.Message, 1u, new[] { PadB }, 0u, 1u)] // YES and NO
    [InlineData(SyntheticTitle.Dialog.Message, 1u, new[] { PadRight, PadB }, 0u, 2u)]
    [InlineData(SyntheticTitle.Dialog.Message, 1u, new[] { PadA }, 0u, 2u)]
    [InlineData(SyntheticTitle.Dialog.Message, 3u, new[] { PadA }, 0u, 2u)] // OK and Cancel
    [InlineData(SyntheticTitle.Dialog.Message, 4u, new[] { PadB }, 1u, 0u)] // Cancel: USER_CANCELED
    [InlineData(SyntheticTitle.Dialog.Message, 5u, new[] { PadA, PadDown, PadDown, PadB }, 0u, 3u)] // the game's three choices: none cancels
    [InlineData(SyntheticTitle.Dialog.SaveData, 1u, new[] { PadB }, 0u, 1u)]
    [InlineData(SyntheticTitle.Dialog.SaveData, 1u, new[] { PadA }, 0u, 2u)]
    public void AMessageIsAnsweredWithThePad(SyntheticTitle.Dialog dialog, uint buttons, uint[] presses, uint result, uint button)
    {
        LoadDialog(dialog, buttons);
        Assert.Equal(Xrgb(SyntheticTitle.Idle), s_screen[0]); // the game is still there around it
        foreach (uint press in presses)
        {
            Press(press);
        }

        RunUntilShown(SyntheticTitle.Answer(result, button));
        Assert.Equal(SyntheticTitle.Width, s_width);
        Assert.Contains(s_log, line => line.Contains("libretro: dialog: message, ", StringComparison.Ordinal));
        Assert.Contains(s_log, line => line.Contains("libretro: dialog: button ", StringComparison.Ordinal));
    }

    /// <summary>A dialog without buttons is on the screen until the game closes it; the player cannot.</summary>
    [Fact]
    public void AProgressBarIsShownUntilTheGameClosesIt()
    {
        LoadDialog(SyntheticTitle.Dialog.Progress);
        Assert.NotEqual((0, 0), Find(DialogCanvas.Field)); // the part of the bar that is left
        Press(PadB);
        Press(PadA);
        RunUntilShown(SyntheticTitle.Answer(0, 0));
        Assert.Contains(s_log, line => line.Contains("libretro: dialog: closed by the game", StringComparison.Ordinal));
    }

    [Fact]
    public void AMessageIsAnsweredWithAFinger()
    {
        LoadDialog(SyntheticTitle.Dialog.Message, 1);
        HostServices host = RetroCore.Services!;
        Touch(5, 5); // beside the dialog
        Assert.Equal(DialogCanvas.Width, s_width);
        (int x, int y) = Find(DialogCanvas.Field); // NO: the button that is not selected
        Touch(x, y);
        Assert.Empty(host.Input!.GetTouches(false));
        RunUntilShown(SyntheticTitle.Answer(0, 2));
    }

    /// <summary>The frontend's keyboard is also its pad: one press of an arrow is one move.</summary>
    [Fact]
    public void AMessageIsAnsweredWithTheKeyboard()
    {
        LoadDialog(SyntheticTitle.Dialog.Message, 5);
        s_input[(RetroApi.DeviceJoypad, 0, PadDown)] = 1;
        Type(RetroKeyboard.KeyDown, 0);
        s_input.Clear();
        Call("retro_run");
        Type(RetroKeyboard.KeyReturn, '\r');
        RunUntilShown(SyntheticTitle.Answer(0, 2));
    }

    [Fact]
    public void ATextIsTypedWithThePad()
    {
        LoadDialog(SyntheticTitle.Dialog.Text);
        Press(PadB); // the first letter
        Press(PadB);
        Press(PadY); // Square deletes
        Press(PadRight);
        Press(PadB);
        Press(PadStart);
        RunUntilShown(SyntheticTitle.Answer(2, "qw"));
        Assert.Contains(s_log, line => line.Contains("libretro: dialog: text, at most 8 characters", StringComparison.Ordinal));
        Assert.Contains(s_log, line => line.Contains("libretro: dialog: 2 characters", StringComparison.Ordinal));
        Assert.DoesNotContain(s_log, line => line.Contains("qw", StringComparison.Ordinal));
    }

    [Fact]
    public void ATextIsTypedWithAFingerAndTheKeyboard()
    {
        LoadDialog(SyntheticTitle.Dialog.Text);
        (int x, int y) = Find(DialogCanvas.Accent); // the selected key
        Touch(x, y);
        s_input[(RetroApi.DeviceJoypad, 0, PadA)] = 1; // RetroArch's x key is also the A button: Circle, which cancels
        Type('x', 'x');
        s_input.Clear();
        Call("retro_run");
        Type(RetroKeyboard.KeyReturn, '\r');
        RunUntilShown(SyntheticTitle.Answer(2, "qx"));
    }

    [Fact]
    public void ATextIsCancelled()
    {
        LoadDialog(SyntheticTitle.Dialog.Text);
        Press(PadB);
        Press(PadA);
        RunUntilShown(SyntheticTitle.Answer(1, "\0\0")); // the close button, and the text as it was
    }

    /// <summary>A Vita whose enter button is Circle.</summary>
    [Fact]
    public void TheEnterButtonIsTheConsoles()
    {
        HostServices host = Load();
        var answers = new List<string>();
        MessageDialogButton[] buttons = [new("YES", 1), new("NO", 2, IsCancel: true)];
        foreach ((uint press, bool circle) in new[] { (PadA, true), (PadB, true), (PadA, false), (PadB, false) })
        {
            host.MessageDialog!.Open(new MessageDialogRequest("?", buttons) { CircleConfirms = circle }, index => answers.Add(buttons[index].Label));
            Press(press);
            host.ImeDialog!.Open(new ImeDialogRequest("", "a", 4, 0, false, 0) { CircleConfirms = circle }, text => answers.Add(text ?? "cancelled"));
            Press(press);
            Press(PadStart);
        }

        Assert.Equal(["YES", "aq", "NO", "cancelled", "NO", "cancelled", "YES", "aq"], answers);
    }

    /// <summary>The button that opened the dialog does not answer it, and the one that answered reaches the game only when it
    /// is pressed again.</summary>
    [Fact]
    public void ThePadIsTheDialogsWhileItIsOpen()
    {
        HostServices host = Load();
        int answers = 0;
        s_input[(RetroApi.DeviceJoypad, 0, PadB)] = 1;
        host.MessageDialog!.Open(new MessageDialogRequest("?", [new("OK", 1)]), _ => answers++);
        Call("retro_run");
        Call("retro_run");
        Assert.Equal(0, answers);
        Assert.Equal(VitaButtons.None, host.Input!.GetController(0).Buttons);

        s_input.Clear();
        Call("retro_run");
        s_input[(RetroApi.DeviceJoypad, 0, PadB)] = 1;
        Call("retro_run");
        Call("retro_run");
        Assert.Equal(1, answers);
        Assert.Equal(VitaButtons.None, host.Input.GetController(0).Buttons);

        s_input.Clear();
        Call("retro_run");
        s_input[(RetroApi.DeviceJoypad, 0, PadB)] = 1;
        Call("retro_run");
        Assert.Equal(VitaButtons.Cross, host.Input.GetController(0).Buttons);
    }

    /// <summary>The frontend's menu, a restart and the end of the game, all with a dialog open.</summary>
    [Fact]
    public void TheFrontendGoesOnWithADialogOpen()
    {
        LoadDialog(SyntheticTitle.Dialog.Message, 1);
        Assert.True(SpinWait.SpinUntil(() => EmulationPause.IsPaused, TimeSpan.FromMinutes(3))); // its menu
        Call("retro_run");
        Assert.False(EmulationPause.IsPaused);
        Assert.Equal(DialogCanvas.Width, s_width);

        Call("retro_reset");
        RunUntilOpen();
        Call("retro_unload_game");
        Assert.Null(RetroCore.Services);

        LoadDialog(SyntheticTitle.Dialog.Text); // the next game's
        Call("retro_unload_game");
    }

    private void LoadDialog(SyntheticTitle.Dialog dialog, uint buttons = 0)
    {
        Load(SyntheticTitle.InstallDialog(Path.Combine(_root, "VitaSharp", "fs"), dialog, buttons));
        Set("retro_set_video_refresh", (nint)(delegate* unmanaged[Cdecl]<void*, uint, uint, nuint, void>)&VideoRefresh);
        RunUntilOpen();
    }

    /// <summary>Runs frames until the dialog is over the game's first picture. How many that takes depends on the host.</summary>
    private static void RunUntilOpen()
    {
        s_width = 0;
        RunUntil(() => s_width == DialogCanvas.Width && s_screen[0] == Xrgb(SyntheticTitle.Idle)
            && Find(DialogCanvas.Background) != (0, 0));
        Call("retro_run"); // nothing was held as it opened
    }

    private static void RunUntilShown((byte R, byte G, byte B) colour)
    {
        RunUntil(() => s_screen[0] == Xrgb(colour));
    }

    private static void RunUntil(Func<bool> done)
    {
        var hang = Stopwatch.StartNew();
        while (!done())
        {
            Call("retro_run");
            Assert.True(hang.Elapsed < TimeSpan.FromMinutes(3), $"{s_width} {s_screen.FirstOrDefault():X6}\n{string.Join('\n', s_log)}");
        }
    }

    private static void Press(uint button)
    {
        Call("retro_run");
        s_input[(RetroApi.DeviceJoypad, 0, button)] = 1;
        Call("retro_run");
        s_input.Clear();
        Call("retro_run");
    }

    private static void Touch(int x, int y)
    {
        Finger(0, (short)(x * 0xFFFE / DialogCanvas.Width - 0x7FFF), (short)(y * 0xFFFE / DialogCanvas.Height - 0x7FFF));
        Call("retro_run");
        s_input.Clear();
        Call("retro_run");
    }

    private static void Type(uint key, uint character)
    {
        s_key(1, key, character, 0);
        Call("retro_run");
        s_key(0, key, 0, 0);
    }

    /// <summary>A place inside the first area of this colour, at least 6 pixels wide and high, from a row of the screen on;
    /// (0, 0): there is none.</summary>
    private static (int X, int Y) Find(uint colour, int fromRow = 0)
    {
        for (int at = fromRow * s_width; at + 5 * s_width + 5 < s_screen.Length; at++)
        {
            if (s_screen[at] == colour && s_screen[at + 5] == colour && s_screen[at + 5 * s_width] == colour && s_screen[at + 5 * s_width + 5] == colour)
            {
                return (at % s_width + 5, at / s_width + 5);
            }
        }

        return (0, 0);
    }

    private static uint Xrgb((byte R, byte G, byte B) colour) => ((uint)colour.R << 16) | ((uint)colour.G << 8) | colour.B;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void VideoRefresh(void* data, uint width, uint height, nuint pitch)
    {
        s_width = (int)width;
        s_screen = new ReadOnlySpan<uint>(data, (int)(width * height)).ToArray();
        for (int i = 0; i < s_screen.Length; i++)
        {
            s_screen[i] &= 0xFFFFFF; // the X byte has no meaning
        }
    }
}
