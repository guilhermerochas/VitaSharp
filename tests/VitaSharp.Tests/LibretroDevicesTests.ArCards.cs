using System.Numerics;
using VitaSharp.Core.Host;
using VitaSharp.Core.Host.ArCards;
using VitaSharp.Libretro;

namespace VitaSharp.Tests;

/// <summary>The virtual Vita of the AR cards moves with the keyboard and the pad, and the panel is the desktop's.</summary>
public sealed unsafe partial class LibretroDevicesTests
{
    private const uint PadL3 = (uint)RetroPadButton.L3, PadR3 = (uint)RetroPadButton.R3, PadL2 = (uint)RetroPadButton.L2;

    [Theory]
    [InlineData('t', 0)] // tilts
    [InlineData(264u, 0)] // the keypad's 8
    [InlineData('r', 1)] // twists
    [InlineData(280u, 2)] // page up: closer
    public void TheDesktopsKeysMoveTheVitaOfTheArCards(uint key, int moved)
    {
        HostServices host = LoadArCards(out ArEnvironment environment);
        ArPose before = environment.Goal;
        s_key(1, key, 0, 0);
        Assert.NotEqual(Axis(before, moved), Axis(Later(environment), moved));
        s_key(0, key, 0, 0);
        ArPose released = environment.Goal;
        Assert.Equal(released, Later(environment));

        // typed in a dialog, it moves nothing
        host.ImeDialog!.Open(new ImeDialogRequest("", "", 4, 0, false, 0), _ => { });
        s_key(1, key, 0, 0);
        Assert.Equal(released, Later(environment));
    }

    /// <summary>R3 gives the right stick to the Vita and back; every button stays the game's.</summary>
    [Fact]
    public void TheRightStickMovesTheVitaOfTheArCardsAfterR3()
    {
        HostServices host = LoadArCards(out ArEnvironment environment);
        ArPose before = environment.Goal;
        s_input[(RetroApi.DeviceAnalog, RetroApi.AnalogRight, RetroApi.AnalogX)] = 0x7FFF;
        s_input[(RetroApi.DeviceJoypad, 0, PadB)] = 1;
        Call("retro_run");
        Assert.Equal((VitaButtons.Cross, (byte)255), Controls(host));
        Assert.Equal(before, Later(environment));

        Press(PadR3); // clears the input
        s_input[(RetroApi.DeviceAnalog, RetroApi.AnalogRight, RetroApi.AnalogX)] = 0x7FFF;
        s_input[(RetroApi.DeviceJoypad, 0, PadB)] = 1;
        Call("retro_run");
        Assert.Equal((VitaButtons.Cross, (byte)128), Controls(host));
        Assert.NotEqual(before.Yaw, Later(environment).Yaw);

        (float yaw, float target) = (environment.Goal.Yaw, environment.Goal.TargetX);
        s_input[(RetroApi.DeviceJoypad, 0, PadL2)] = 1; // walks
        Call("retro_run");
        Assert.NotEqual(target, Later(environment).TargetX);
        Assert.Equal(yaw, environment.Goal.Yaw);

        Press(PadR3);
        s_input[(RetroApi.DeviceAnalog, RetroApi.AnalogRight, RetroApi.AnalogX)] = 0x7FFF;
        Call("retro_run");
        Assert.Equal((VitaButtons.None, (byte)255), Controls(host));
    }

    /// <summary>L3 opens and closes the panel: while it is open the pad presses its buttons, and the game has none.</summary>
    [Fact]
    public void ThePanelOfTheArCardsOpensWithL3()
    {
        HostServices host = LoadArCards(out ArEnvironment environment);
        int cards = OnTable(environment);
        Press(PadL3);
        RunUntil(() => s_width == DialogCanvas.Width);
        Assert.Equal(Xrgb(SyntheticTitle.Idle), s_screen[0]);
        Assert.NotEqual(Xrgb(SyntheticTitle.Idle), s_screen[DialogCanvas.Width - 5 + 20 * DialogCanvas.Width]);

        Press(PadB); // the first card's box
        Assert.Equal(1, Math.Abs(OnTable(environment) - cards));
        Press(PadDown);
        Press(PadB); // all
        Assert.Equal(ArScene.CardCount, OnTable(environment));
        s_input[(RetroApi.DeviceJoypad, 0, PadRight)] = 1;
        Call("retro_run");
        Assert.Equal(VitaButtons.None, host.Input!.GetController(0).Buttons);
        s_input.Clear();

        Press(PadL3);
        s_input[(RetroApi.DeviceJoypad, 0, PadRight)] = 1;
        Call("retro_run");
        Assert.Equal(VitaButtons.Right, host.Input.GetController(0).Buttons);
        s_input.Clear();
        Press(PadL3);
        Press(PadA); // Circle closes it too
        RunUntil(() => s_width == SyntheticTitle.Width);
        Assert.Equal(2, s_log.Count(line => line.Contains("libretro: dialog: the AR cards' panel", StringComparison.Ordinal)
            && !line.Contains("closed", StringComparison.Ordinal)));
        Assert.Contains(s_log, line => line.Contains("libretro: dialog: the AR cards' panel: closed", StringComparison.Ordinal));
    }

    [Fact]
    public void ACardIsDraggedInThePanelWithAFinger()
    {
        HostServices host = LoadArCards(out ArEnvironment environment);
        environment.ShowCards(ArCardSet.All);
        Type(RetroKeyboard.KeyTab, 0);
        ArCardView card = environment.Snapshot().Cards[0];
        Vector2 from = ArPanel.PanelPoint(card.X, card.Y);
        int left = DialogCanvas.Width - (int)ArPanel.Width, top = (DialogCanvas.Height - (int)ArPanel.Height) / 2;
        Call("retro_run");
        HoldFinger(left + (int)from.X, top + (int)from.Y);
        HoldFinger(left + (int)from.X, top + (int)from.Y + 20);
        Assert.NotEqual(card.Y, environment.Snapshot().Cards[0].Y);
        Assert.Empty(host.Input!.GetTouches(false));
        s_input.Clear();
        Call("retro_run");
        HoldFinger(100, 100); // beside the panel
        Assert.Single(host.Input.GetTouches(false));
    }

    /// <summary>Without the option nothing of this exists; turned off with the panel open, the panel closes.</summary>
    [Fact]
    public void WithoutArCardsThereIsNoPanel()
    {
        HostServices host = LoadArCards(out _);
        Press(PadL3);
        Option(CoreOptions.ArCards, "off");
        s_optionsChanged = true;
        Call("retro_run");
        Call("retro_run");
        Press(PadL3);
        Press(PadR3);
        s_input[(RetroApi.DeviceAnalog, RetroApi.AnalogRight, RetroApi.AnalogX)] = 0x7FFF;
        s_input[(RetroApi.DeviceJoypad, 0, PadB)] = 1;
        Call("retro_run");
        Assert.Equal((VitaButtons.Cross, (byte)255), Controls(host));
        RunUntil(() => s_width == SyntheticTitle.Width);
    }

    private static float Axis(ArPose pose, int axis) => axis switch
    {
        0 => pose.Elevation,
        1 => pose.Yaw,
        _ => pose.Distance,
    };

    private static int OnTable(ArEnvironment environment) => environment.Snapshot().Cards.Count(card => card.OnTable);

    private static (VitaButtons Buttons, byte RightX) Controls(HostServices host)
    {
        ControllerState state = host.Input!.GetController(0);
        return (state.Buttons, state.Rx);
    }

    /// <summary>Where the Vita goes after a tenth of a second of its time.</summary>
    private static ArPose Later(ArEnvironment environment)
    {
        environment.Tick(0); // earlier than its last time: it starts from here
        environment.Tick(100_000);
        return environment.Goal;
    }

    private HostServices LoadArCards(out ArEnvironment environment)
    {
        Option(CoreOptions.ArCards, "on");
        HostServices host = Load();
        Set("retro_set_video_refresh", (nint)(delegate* unmanaged[Cdecl]<void*, uint, uint, nuint, void>)&VideoRefresh);
        environment = Assert.IsType<ArCardsSwitch>(host.Camera).Environment;
        Call("retro_run");
        return host;
    }
}
