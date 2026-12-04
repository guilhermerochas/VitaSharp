using VitaSharp.Core.Host;
using VitaSharp.Libretro;

namespace VitaSharp.Tests;

/// <summary>The mouse in full screen, the D-pad on its way to the game, and the core's own log of both.</summary>
public sealed unsafe partial class LibretroDevicesTests
{
    private readonly Func<bool> _isShown = HostPointer.IsShown;
    private readonly Func<uint, bool> _isHeld = HostPointer.IsHeld;
    private readonly Func<string> _place = HostPointer.Place;

    /// <summary>The pointer is drawn under the mouse, and a click there touches the game there: windows of several sizes, with the
    /// picture filling them, with bars beside it and with bars above it. The frontend's part is RetroArch's
    /// (video_driver_translate_coord_viewport).</summary>
    [Theory]
    [InlineData(1920, 1080, 7, 0, 1906, 1080)]
    [InlineData(1280, 1024, 0, 149, 1280, 725)]
    [InlineData(3440, 1440, 449, 0, 2541, 1440)]
    [InlineData(960, 544, 0, 0, 960, 544)]
    [InlineData(1366, 768, 203, 112, 960, 544)]
    public void ThePointerIsWhereTheGameIsTouched(int windowWidth, int windowHeight, int left, int top, int width, int height)
    {
        HostServices host = LoadInFullScreen();
        foreach ((double x, double y) in new[] { (0.1, 0.2), (0.52, 0.5), (0.9, 0.7), (0.999, 0.999), (0.0, 0.0) })
        {
            (int X, int Y) mouse = (left + (int)(x * width), top + (int)(y * height));
            Assert.True(mouse.X < windowWidth && mouse.Y < windowHeight);
            MoveMouse((mouse.X - left) * 2 * 0x7FFF / width - 0x7FFF, (mouse.Y - top) * 2 * 0x7FFF / height - 0x7FFF);
            Call("retro_run");
            (int column, int row) = Tip();
            Assert.InRange(left + (column + 0.5) * width / s_width - mouse.X, -1.1 * width / s_width, 1.1 * width / s_width);
            Assert.InRange(top + (row + 0.5) * height / SyntheticTitle.Height - mouse.Y, -1.1 * height / SyntheticTitle.Height, 1.1 * height / SyntheticTitle.Height);

            s_input[(RetroDeviceApi.DevicePointer, 0, RetroDeviceApi.PointerPressed)] = 1;
            Call("retro_run");
            TouchPoint touch = Assert.Single(host.Input!.GetTouches(false));
            Assert.Equal((column, row), (Math.Min((int)(touch.X * s_width), s_width - 1), Math.Min((int)(touch.Y * SyntheticTitle.Height), SyntheticTitle.Height - 1)));
            Assert.Equal((column, row), Tip());
            s_input.Clear();
        }
    }

    [Fact]
    public void ThePointerGoesWhenTheMouseRestsAndComesBackWhenItMoves()
    {
        LoadInFullScreen();
        Assert.Equal((-1, -1), Tip()); // it has not moved yet
        MoveMouse(0x1000, 0x1000);
        Call("retro_run");
        Assert.NotEqual((-1, -1), Tip());
        for (int frame = 0; frame < PointerCursor.FramesAtRest; frame++)
        {
            Call("retro_run");
        }

        Assert.Equal((-1, -1), Tip());
        MoveMouse(0x1100, 0x1000);
        Call("retro_run");
        Assert.NotEqual((-1, -1), Tip());

        MoveMouse(0, 0); // RetroArch 1.15's answer for a mouse on the bars
        Call("retro_run");
        Assert.Equal((-1, -1), Tip());
    }

    /// <summary>In a window the system shows its own.</summary>
    [Fact]
    public void ThereIsOnePointer()
    {
        LoadInFullScreen();
        HostPointer.IsShown = static () => true;
        MoveMouse(0x1000, 0x1000);
        Call("retro_run");
        Assert.Equal((-1, -1), Tip());

        HostPointer.IsShown = static () => false;
        Call("retro_run");
        Assert.NotEqual((-1, -1), Tip());

        Option(CoreOptions.Pointer, "off");
        s_optionsChanged = true;
        Call("retro_run");
        Assert.Equal((-1, -1), Tip());
        Assert.Contains("vitasharp_pointer=Mouse pointer over the picture in full screen; on|off", s_declared);
    }

    /// <summary>A mouse that is a stick aims: the pointer is there only for a dialog, whose buttons the mouse presses.</summary>
    [Theory]
    [InlineData("right")]
    [InlineData("left")]
    public void AMouseThatIsAStickHasNoPointer(string stick)
    {
        Option(MouseStickOption, stick);
        HostServices host = LoadInFullScreen();
        MoveMouse(0x1000, 0x1000);
        Call("retro_run");
        MoveMouse(0x2000, 0x1000);
        Call("retro_run");
        Assert.Equal((-1, -1), Tip());

        int? answer = null;
        host.MessageDialog!.Open(new MessageDialogRequest("?", [new("OK", 1)]), chosen => answer = chosen);
        MoveMouse(-0x7FFF, -0x7FFF); // the corner, which the dialog leaves to the game's picture
        Call("retro_run");
        Assert.Equal(0u, s_screen[0] & 0xFFFFFF); // its edge
        Press(PadB);
        Assert.NotNull(answer);
        MoveMouse(0x1000, 0x1000);
        Call("retro_run");
        Assert.Equal((-1, -1), Tip());

        Option(MouseStickOption, "off");
        s_optionsChanged = true;
        Call("retro_run");
        MoveMouse(0x2000, 0x1000);
        Call("retro_run");
        Assert.NotEqual((-1, -1), Tip());
    }

    /// <summary>RetroArch's dinput driver gives no mouse button to a player whose mouse index is not 0.</summary>
    [Fact]
    public void TheRightButtonIsTheRearPanelAlsoWhenTheFrontendKeepsIt()
    {
        HostServices host = LoadInFullScreen();
        MoveMouse(0x7FFF, 0x7FFF);
        HostPointer.IsHeld = static button => button == RetroDeviceApi.MouseRight;
        Call("retro_run");
        Assert.Equal([(1f, 1f)], host.Input!.GetTouches(true).Select(touch => (touch.X, touch.Y)));
        Assert.Empty(host.Input.GetTouches(false));
    }

    /// <summary>A drag that leaves the picture ends there, as on the desktop. RetroArch 1.15 answers (0, 0) for a pointer outside,
    /// which is the middle: the game is not touched there, with either button.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADragOutOfThePictureDoesNotTouchTheMiddle(bool isRearPanel)
    {
        HostServices host = LoadInFullScreen();
        foreach (int x in new[] { 0x4000, 0x6000, 0x7FFF })
        {
            MoveMouse(x, 0x1000);
            Hold();
            Call("retro_run");
            Assert.Equal((x + 0x7FFF) / (float)0xFFFE, Assert.Single(host.Input!.GetTouches(isRearPanel)).X, 4);
        }

        s_input.Clear();
        if (isRearPanel)
        {
            Hold(); // the mouse's buttons do not depend on its place
        }

        Call("retro_run");
        Call("retro_run");
        Assert.Empty(host.Input!.GetTouches(isRearPanel));

        MoveMouse(0x7000, 0x1000); // back
        Hold();
        Call("retro_run");
        Assert.Single(host.Input.GetTouches(isRearPanel));
        MoveMouse(0x100, 0x100);
        Call("retro_run");
        MoveMouse(0, 0); // the middle is a place too
        Call("retro_run");
        Assert.Equal(0.5f, Assert.Single(host.Input.GetTouches(isRearPanel)).X);

        void Hold()
        {
            s_input[isRearPanel ? (RetroDeviceApi.DeviceMouse, 0u, RetroDeviceApi.MouseRight)
                : (RetroDeviceApi.DevicePointer, 0u, RetroDeviceApi.PointerPressed)] = 1;
        }
    }

    /// <summary>Each direction is the game's: from the start, after a dialog, with a key held, and from the arrow keys, which are
    /// the frontend's pad and its keyboard at once.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("pstv")]
    public void TheDirectionsReachTheGame(string? console)
    {
        LoadWithPads(console);
        Directions(0);
        Directions(1);

        RetroCore.Services!.MessageDialog!.Open(new MessageDialogRequest("?", [new("OK", 1)]), static _ => { });
        Press(PadB);
        Assert.Contains(s_log, line => line.Contains("libretro: dialog: button ", StringComparison.Ordinal));
        Directions(0);

        s_key(1, 'a', 'a', 0);
        Directions(0);
        s_key(0, 'a', 0, 0);
        Directions(0);

        static void Directions(uint arrowKeys)
        {
            foreach ((RetroPadButton pad, VitaButtons vita, uint key) in new[]
            {
                (RetroPadButton.Up, VitaButtons.Up, RetroKeyboard.KeyUp), (RetroPadButton.Down, VitaButtons.Down, RetroKeyboard.KeyDown),
                (RetroPadButton.Left, VitaButtons.Left, RetroKeyboard.KeyLeft), (RetroPadButton.Right, VitaButtons.Right, RetroKeyboard.KeyRight),
            })
            {
                s_key((byte)arrowKeys, key, 0, 0);
                Hold(0, pad);
                Call("retro_run");
                Assert.Equal(vita, Buttons(0));
                s_key(0, key, 0, 0);
                s_input.Clear();
                Call("retro_run");
                Assert.Equal(VitaButtons.None, Buttons(0));
            }
        }
    }

    /// <summary>RetroArch writes no log unless it is asked to: the core's own has what the player pressed, and no text.</summary>
    [Fact]
    public void TheCoresLogHasTheFirstPresses()
    {
        LoadWithPads(null);
        HostPointer.Place = static () => "the system's 960, 540";
        for (int press = 0; press < RetroInput.LoggedPresses + 2; press++)
        {
            Press((uint)RetroPadButton.Left);
        }

        Finger(0, 0, 0);
        s_input[(RetroApi.DeviceAnalog, RetroApi.AnalogRight, RetroApi.AnalogX)] = -32768;
        Type('q', 'q');
        VitaSharp.Core.Util.Log.Info($"in {Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), "a game")}");
        Call("retro_deinit");

        string folder = Path.Combine(_root, "VitaSharp");
        string[] log = File.ReadAllLines(Path.Combine(folder, CoreLogFile.FileName));
        Assert.Contains(log, line => line.Contains("libretro: VitaSharp ", StringComparison.Ordinal));
        Assert.Contains(log, line => line.Contains("libretro: devices: ", StringComparison.Ordinal));
        Assert.Equal(RetroInput.LoggedPresses, log.Count(line => line.EndsWith("libretro: input: controller 1: Left", StringComparison.Ordinal)));
        Assert.Single(log, line => line.EndsWith("libretro: input: controller 1: right stick X", StringComparison.Ordinal));
        Assert.Single(log, line => line.EndsWith("libretro: input: touch at 480, 272 of 960x544 (frontend's pointer 0, 0; the system's 960, 540)", StringComparison.Ordinal));
        Assert.Single(log, line => line.EndsWith("libretro: input: keyboard: a key", StringComparison.Ordinal));
        Assert.Contains(log, line => line.Contains("a game", StringComparison.Ordinal));
        Assert.DoesNotContain(log, line => line.Contains(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), StringComparison.OrdinalIgnoreCase));

        // the next session goes on in it; a long one is kept once more
        Call("retro_init");
        Call("retro_deinit");
        Assert.True(File.ReadAllLines(Path.Combine(folder, CoreLogFile.FileName)).Length > log.Length);
        File.WriteAllText(Path.Combine(folder, CoreLogFile.FileName), new string('x', (int)CoreLogFile.LongBytes + 1));
        Call("retro_init");
        Call("retro_deinit");
        Assert.True(new FileInfo(Path.Combine(folder, CoreLogFile.PreviousFileName)).Length > CoreLogFile.LongBytes);
        Assert.Contains("libretro: VitaSharp ", File.ReadAllText(Path.Combine(folder, CoreLogFile.FileName)), StringComparison.Ordinal);
    }

    [Fact]
    public void TheCoresLogDoesNotGrowWithoutEnd()
    {
        string folder = Path.Combine(_root, "log");
        CoreLogFile.Open(folder);
        string line = new('x', 1 << 20);
        for (int written = 0; written < 12; written++)
        {
            CoreLogFile.Write(VitaSharp.Core.Util.LogLevel.Info, "test", line);
        }

        CoreLogFile.Write(VitaSharp.Core.Util.LogLevel.Error, "test", "the crash");
        CoreLogFile.Close();
        string path = Path.Combine(folder, CoreLogFile.FileName);
        Assert.InRange(new FileInfo(path).Length, CoreLogFile.MaxBytes, CoreLogFile.MaxBytes + (2 << 20));
        Assert.Contains("the crash", File.ReadAllText(path), StringComparison.Ordinal);
    }

    private HostServices LoadInFullScreen()
    {
        HostPointer.IsShown = static () => false;
        HostServices host = Load();
        s_width = 0;
        Set("retro_set_video_refresh", (nint)(delegate* unmanaged[Cdecl]<void*, uint, uint, nuint, void>)&VideoRefresh);
        RunUntil(() => s_width == SyntheticTitle.Width && s_screen[^1] == Xrgb(SyntheticTitle.Idle));
        return host;
    }

    private static void MoveMouse(int x, int y)
    {
        s_input[(RetroDeviceApi.DevicePointer, 0, RetroDeviceApi.PointerX)] = (short)x;
        s_input[(RetroDeviceApi.DevicePointer, 0, RetroDeviceApi.PointerY)] = (short)y;
    }

    /// <summary>The pixel the pointer points at: the first that is not the game's. (-1, -1): there is no pointer.</summary>
    private static (int Column, int Row) Tip()
    {
        int at = s_screen.AsSpan().IndexOfAnyExcept(Xrgb(SyntheticTitle.Idle));
        return at < 0 ? (-1, -1) : (at % s_width, at / s_width);
    }
}
