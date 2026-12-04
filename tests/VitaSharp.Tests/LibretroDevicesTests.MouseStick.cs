using VitaSharp.Core.Host;
using VitaSharp.Libretro;

namespace VitaSharp.Tests;

/// <summary>The mouse as a stick: the core's option, off by default.</summary>
public sealed unsafe partial class LibretroDevicesTests
{
    private const string MouseStickOption = "vitasharp_mouse_stick";

    [Theory]
    [InlineData(null, 128, 128)]
    [InlineData("off", 128, 128)]
    [InlineData("right", 128, 255)]
    [InlineData("left", 255, 128)]
    public void TheMouseIsTheStickOfTheOption(string? option, int leftX, int rightX)
    {
        if (option != null)
        {
            Option(MouseStickOption, option);
        }

        HostServices host = Load();
        MoveMouse(300);
        s_input[(RetroApi.DeviceJoypad, 0, (uint)RetroPadButton.B)] = 1;
        Finger(0, 0, 0);
        Call("retro_run");
        ControllerState pad = host.Input!.GetController(0);
        Assert.Equal((leftX, 128, rightX, 128), (pad.Lx, pad.Ly, pad.Rx, pad.Ry));
        Assert.Equal(VitaButtons.Cross, pad.Buttons);
        Assert.Single(host.Input.GetTouches(false)); // the pointer touches in every mode
        Assert.Equal(RetroDeviceApi.DevicePointer, s_lastDevice);

        s_input.Clear();
        RunUntil(() => host.Input.GetController(0) is { Lx: 128, Rx: 128 });
        Assert.Contains("vitasharp_mouse_stick=Mouse as a stick; off|right|left", s_declared);
    }

    /// <summary>The pad's stick works with the mouse still, and the option changes while the game runs.</summary>
    [Fact]
    public void ThePadsStickAndTheMouseAreTogether()
    {
        Option(MouseStickOption, "right");
        HostServices host = Load();
        s_input[(RetroApi.DeviceAnalog, RetroApi.AnalogRight, RetroApi.AnalogX)] = -32768;
        s_input[(RetroDeviceApi.DeviceMouse, 0, RetroDeviceApi.MouseY)] = 300;
        Call("retro_run");
        ControllerState pad = host.Input!.GetController(0);
        Assert.Equal((0, 255), (pad.Rx, pad.Ry));

        s_input.Clear();
        MoveMouse(300);
        Option(MouseStickOption, "off");
        s_optionsChanged = true;
        Call("retro_run");
        Call("retro_run");
        pad = host.Input.GetController(0);
        Assert.Equal((128, 128), (pad.Rx, pad.Ry));
    }

    /// <summary>The mouse presses the buttons of a dialog: on its way there it does not move between them, nor does it move
    /// the game afterwards.</summary>
    [Fact]
    public void TheMouseIsNoStickInADialog()
    {
        Option(MouseStickOption, "left");
        HostServices host = Load();
        int? answer = null;
        host.MessageDialog!.Open(new MessageDialogRequest("Save?", [new MessageDialogButton("Yes", 1), new MessageDialogButton("No", 2)]), chosen => answer = chosen);
        MoveMouse(300);
        Call("retro_run");
        s_input.Clear();
        s_input[(RetroApi.DeviceJoypad, 0, (uint)RetroPadButton.B)] = 1;
        Call("retro_run");
        Assert.Equal(0, answer);
        Assert.Equal(128, host.Input!.GetController(0).Lx);
    }

    /// <summary>The middle button does not tilt the Vita meanwhile, as on the desktop.</summary>
    [Fact]
    public void AMouseThatIsAStickTiltsNothing()
    {
        Option(MouseStickOption, "right");
        s_hasGyroscope = false;
        HostServices host = Load();
        s_input[(RetroDeviceApi.DeviceMouse, 0, RetroDeviceApi.MouseMiddle)] = 1;
        PointDown(0);
        Call("retro_run");
        PointDown(-0x3FFF);
        Call("retro_run");
        Assert.False(host.Motion!.HasSensors);
    }

    private static void MoveMouse(short x) => s_input[(RetroDeviceApi.DeviceMouse, 0, RetroDeviceApi.MouseX)] = x;
}
