using VitaSharp.Core;
using VitaSharp.Core.Host;
using VitaSharp.Core.Host.ArCards;
using VitaSharp.Libretro;

namespace VitaSharp.Tests;

/// <summary>The mouse, the M key and the frontend's gyroscope with the AR cards, as on the desktop.</summary>
public sealed unsafe partial class LibretroDevicesTests
{
    [Fact]
    public void TheMiddleButtonTurnsTheVitaOfTheArCards()
    {
        HostServices host = LoadArCards(out ArEnvironment environment);
        ArPose before = environment.Goal;
        Point(-0x2000);
        Call("retro_run");
        Assert.Equal(before, environment.Goal); // the pointer alone moves nothing

        s_input[(RetroDeviceApi.DeviceMouse, 0, RetroDeviceApi.MouseMiddle)] = 1;
        Call("retro_run");
        Assert.Equal(before, environment.Goal);
        Point(1); // (0, 0) after a jump is a pointer outside the picture (RetroInput)
        Call("retro_run");
        Assert.Equal(before.Yaw - 120 * ArEnvironment.MouseRadiansPerPixel * environment.Sensitivity, environment.Goal.Yaw, 0.01f);
        Assert.Empty(host.Input!.GetTouches(false));
        Assert.Equal(RetroDeviceApi.DevicePointer, s_lastDevice);

        // over the panel it is the panel's
        Press(PadL3);
        s_input[(RetroDeviceApi.DeviceMouse, 0, RetroDeviceApi.MouseMiddle)] = 1;
        ArPose turned = environment.Goal;
        Point(0x7F00);
        Call("retro_run");
        Point(0x7000);
        s_input[(RetroDeviceApi.DeviceMouse, 0, RetroDeviceApi.MouseWheelUp)] = 1;
        Call("retro_run");
        Assert.Equal(turned, environment.Goal);
    }

    /// <summary>The wheel moves the Vita only with the cards on; the paired mouse of the game keeps it in both cases.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheWheelBringsTheVitaOfTheArCardsCloser(bool isOn)
    {
        Option(CoreOptions.KeyboardMouse, "on");
        HostServices host = LoadArCards(out ArEnvironment environment);
        Option(CoreOptions.ArCards, isOn ? "on" : "off");
        s_optionsChanged = true;
        Call("retro_run");
        ArPose before = environment.Goal;
        s_input[(RetroDeviceApi.DeviceMouse, 0, RetroDeviceApi.MouseWheelUp)] = 1;
        s_input[(RetroDeviceApi.DeviceMouse, 0, RetroDeviceApi.MouseMiddle)] = 1;
        Call("retro_run");
        Assert.Equal(isOn, environment.Goal.Distance < before.Distance);
        long position = 0;
        var reports = new HidMouseReport[8];
        int count = host.HidMouse!.Read(ref position, reports, true);
        Assert.Equal(1, reports.Take(count).Sum(report => report.Wheel));
        Assert.Contains(reports.Take(count), report => report.Buttons == 4);
    }

    [Fact]
    public void MHoldsTheCardUnderThePointer()
    {
        LoadArCards(out ArEnvironment environment);
        environment.ShowCards(ArCardSet.All);
        environment.LookAtSelected();
        for (int i = 0; i < 50; i++)
        {
            environment.Tick(i * 100_000L);
        }

        int selected = environment.Selected;
        ArCardView card = environment.Snapshot().Cards.Single(view => view.Number == selected);
        Point(0);
        Call("retro_run");
        s_key(1, 'm', 'm', 0);
        Assert.Equal(selected, environment.GrabbedCard);
        Point(0x1000);
        Call("retro_run");
        ArCardView held = environment.Snapshot().Cards.Single(view => view.Number == selected);
        Assert.NotEqual((card.X, card.Y), (held.X, held.Y));

        s_key(0, 'm', 'm', 0);
        Point(0x2000);
        Call("retro_run");
        Assert.Equal(held, environment.Snapshot().Cards.Single(view => view.Number == selected));
    }

    /// <summary>The sensors are on for the cards also in a game that never asks for motion; without the cards they are not.</summary>
    [Fact]
    public void TheFrontendsGyroscopeTurnsTheVitaOfTheArCards()
    {
        s_sensors[RetroDeviceApi.GyroscopeX + 1] = 1;
        Load();
        Call("retro_run");
        Call("retro_run");
        Assert.Empty(s_calls);
        Call("retro_unload_game");

        LoadArCards(out ArEnvironment environment);
        Call("retro_run");
        Assert.Equal(["sensor 0", "sensor 2"], s_calls);
        ArPose before = environment.Goal;
        Call("retro_run");
        Assert.NotEqual(before, environment.Goal);
        s_sensors.Clear();
        Call("retro_run");
        before = environment.Goal;
        Call("retro_run");
        Assert.Equal(before, environment.Goal);
    }

    /// <summary>The mouse's place across the picture, with no button.</summary>
    private static void Point(short x) => s_input[(RetroDeviceApi.DevicePointer, 0, RetroDeviceApi.PointerX)] = x;
}
