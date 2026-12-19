using VitaSharp.Core.Capture;
using VitaSharp.Core.Hle;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Host;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// sceCtrlSetLightBar on a PS TV, shown on the host's controllers (<see cref="ControllerLightBars"/>): each port's colour
/// reaches the controller on it, sent only when it changes; sceCtrlResetLightBar, a pause and a program that is not in
/// front any more give the controller its own colour back. The handheld sends nothing. The controllers are made here.
/// </summary>
[Collection("guest")]
public sealed class PsTvLightBarTests(GuestMemoryFixture fixture)
{
    /// <summary>Controllers by port (-1 = none with a light) and what they were asked for.</summary>
    private sealed class TestLights(params int[] controllers) : IControllerLightBar
    {
        public readonly int[] Controllers = controllers;
        public readonly List<string> Asked = [];

        public int ControllerWithLight(int port) => port <= Controllers.Length ? Controllers[port - 1] : -1;

        public void SetLightBar(int controller, byte red, byte green, byte blue) => Asked.Add($"{controller} {red:x2}{green:x2}{blue:x2}");

        public void RestoreLightBar(int controller) => Asked.Add($"{controller} own");

        /// <summary>What was asked since the last call.</summary>
        public string[] Take()
        {
            string[] asked = [.. Asked];
            Asked.Clear();
            return asked;
        }
    }

    private HleHarness Make(ConsoleModel model) => new(fixture, "lightbar", model: model);

    private static void Set(HleHarness harness, int port, byte red, byte green, byte blue)
    {
        Assert.Equal(0, Call(harness.Module<Ctrl>(), "sceCtrlSetLightBar", port, red, green, blue));
    }

    private static void Reset(HleHarness harness, int port)
    {
        Assert.Equal(0, Call(harness.Module<Ctrl>(), "sceCtrlResetLightBar", port));
    }

    [Fact]
    public void EachPortsColourReachesItsControllerOnce()
    {
        using HleHarness harness = Make(ConsoleModel.PsTv);
        var lights = new TestLights(10, 20, -1, 40);
        var bars = new ControllerLightBars(lights);
        bars.Update(harness.Emu, paused: false);
        Assert.Empty(lights.Take());

        Set(harness, 1, 0xFF, 0x80, 0x00);
        Set(harness, 2, 0x00, 0x00, 0x00); // black is a colour too
        Set(harness, 3, 0x11, 0x11, 0x11); // the controller there has no light
        Set(harness, 4, 0x01, 0x02, 0x03);
        bars.Update(harness.Emu, paused: false);
        Assert.Equal(["10 ff8000", "20 000000", "40 010203"], lights.Take());

        bars.Update(harness.Emu, paused: false);
        Set(harness, 1, 0xFF, 0x80, 0x00);
        bars.Update(harness.Emu, paused: false);
        Assert.Empty(lights.Take());

        Set(harness, 1, 0xFF, 0x80, 0x01);
        bars.Update(harness.Emu, paused: false);
        Assert.Equal(["10 ff8001"], lights.Take());
    }

    [Fact]
    public void ResetGivesTheControllerItsOwnColourBack()
    {
        using HleHarness harness = Make(ConsoleModel.PsTv);
        var lights = new TestLights(10, 20);
        var bars = new ControllerLightBars(lights);
        Set(harness, 1, 1, 2, 3);
        Set(harness, 2, 4, 5, 6);
        bars.Update(harness.Emu, paused: false);
        Assert.Equal(["10 010203", "20 040506"], lights.Take());

        Reset(harness, 2);
        bars.Update(harness.Emu, paused: false);
        bars.Update(harness.Emu, paused: false);
        Assert.Equal(["20 own"], lights.Take());
    }

    [Fact]
    public void APauseAndTheEndOfTheProgramGiveTheColoursBack()
    {
        using HleHarness harness = Make(ConsoleModel.PsTv);
        var lights = new TestLights(10);
        var bars = new ControllerLightBars(lights);
        Set(harness, 1, 1, 2, 3);
        bars.Update(harness.Emu, paused: false);
        bars.Update(harness.Emu, paused: true);
        bars.Update(harness.Emu, paused: true);
        bars.Update(harness.Emu, paused: false);
        Assert.Equal(["10 010203", "10 own", "10 010203"], lights.Take());

        bars.Update(null, paused: false);
        bars.Update(null, paused: false);
        Assert.Equal(["10 own"], lights.Take());
    }

    /// <summary>A controller taken out moves the others down a port: the one that changed port gets the new port's colour,
    /// and the one that lost its port gets its own back.</summary>
    [Fact]
    public void AControllerThatChangesPortTakesTheColourOfTheNewOne()
    {
        using HleHarness harness = Make(ConsoleModel.PsTv);
        var lights = new TestLights(10, 20, 30);
        var bars = new ControllerLightBars(lights);
        Set(harness, 1, 1, 1, 1);
        Set(harness, 2, 2, 2, 2);
        bars.Update(harness.Emu, paused: false);
        Assert.Equal(["10 010101", "20 020202"], lights.Take());

        lights.Controllers[0] = 20;
        lights.Controllers[1] = 30;
        lights.Controllers[2] = -1;
        bars.Update(harness.Emu, paused: false);
        Assert.Equal(["10 own", "20 010101", "30 020202"], lights.Take());
        bars.Update(harness.Emu, paused: false);
        Assert.Empty(lights.Take());
    }

    [Fact]
    public void TheCaptureSaysTheColourOfEachPortAndWhetherItHasALight()
    {
        using HleHarness harness = Make(ConsoleModel.PsTv);
        harness.Emu.Host.LightBar = new TestLights(10, -1);
        Set(harness, 1, 0xFF, 0x80, 0x00);
        Set(harness, 2, 1, 2, 3);
        Reset(harness, 2);
        Assert.Contains("controller light bars: port 1 ff8000 (light), port 2 own colour (no light), port 3 own colour (no light), port 4 own colour (no light)",
            CaptureContext.Describe(harness.Emu, "stop"));
        Assert.EndsWith("light bar on the host's controllers", ConsoleIdentity.DescribeModel(ConsoleModel.PsTv));
    }

    [Fact]
    public void TheHandheldSendsNoColour()
    {
        using HleHarness harness = Make(ConsoleModel.Handheld);
        var lights = new TestLights(10, 20);
        var bars = new ControllerLightBars(lights);
        Set(harness, 1, 1, 2, 3);
        bars.Update(harness.Emu, paused: false);
        Reset(harness, 1);
        bars.Update(harness.Emu, paused: false);
        Assert.Empty(lights.Take());
    }
}
