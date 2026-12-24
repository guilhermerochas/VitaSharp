using System.Globalization;
using System.Reflection;
using VitaSharp.Core.Firmware;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Host;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Localization;
using VitaSharp.Core.Memory;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The power menu of a game booted on its own (no firmware shell). On the console the shell always runs: POWER held
/// 2 s gives ScePower's hold event (0x40000000), and the shell's power callback (shell.self 3.74 FUN_8123607e) opens
/// its power menu page from the power manage resource (FUN_81236ca0): "Standby" and "Power Off", driven by the
/// controller (up / down, the enter button chooses, the other one closes it) while the game behind reads no button;
/// held on, the kernel still turns the system off at 4 s. Before, without the shell nothing opened.
/// </summary>
[Collection("guest")]
public sealed class SystemPowerMenuTests(GuestMemoryFixture fixture) : IDisposable
{
    private const long Second = 1_000_000;
    private const long Frame = Second / 60;

    private readonly HleHarness _harness = new(fixture, "powermenu");

    public void Dispose()
    {
        _harness.Emu.Vita.Power.Resume(); // never leave the (static) emulation paused for the next test
        _harness.Dispose();
    }

    private SystemPower Power(bool shell)
    {
        SystemPower power = _harness.Emu.Vita.Power;
        power.ShellRunning = () => shell;
        return power;
    }

    private static object? Member(object? target, string name) =>
        target?.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance)?.GetValue(target);

    private static object? Menu(SystemPower power) => Member(power, "Menu");

    private static bool MenuOpen(SystemPower power) => Member(Menu(power), "IsOpen") is true;

    private static string? Selected(SystemPower power) => Member(Menu(power), "Selected")?.ToString();

    /// <summary>Holds <paramref name="buttons"/> from <paramref name="fromUs"/> to <paramref name="toUs"/>, one sample a
    /// frame, then releases them; the time after the release.</summary>
    private static long Hold(SystemPower power, VitaButtons buttons, long fromUs, long toUs)
    {
        for (long at = fromUs; at < toUs; at += Frame)
        {
            power.OnHostButtons(buttons, at);
        }

        power.OnHostButtons(VitaButtons.None, toUs);
        return toUs + Frame;
    }

    /// <summary>One press of <paramref name="button"/> at <paramref name="atUs"/>; the time after it.</summary>
    private static long Press(SystemPower power, VitaButtons button, long atUs) => Hold(power, button, atUs, atUs + 3 * Frame);

    /// <summary>POWER held 2.2 s and released: the menu's hold.</summary>
    private static long OpenMenu(SystemPower power) => Hold(power, VitaButtons.PowerButton, 0, 2 * Second + Second / 5);

    [Fact]
    public void HoldingPowerTwoSecondsOpensTheMenuOnStandby()
    {
        SystemPower power = Power(shell: false);
        bool poweredOff = false;
        power.PoweredOff += () => poweredOff = true;
        OpenMenu(power);
        Assert.True(MenuOpen(power));
        Assert.Equal("Standby", Selected(power));
        Assert.False(power.Suspended);
        Assert.False(poweredOff);
    }

    [Fact]
    public void TheEnterButtonOnStandbyPutsTheSystemInStandby()
    {
        SystemPower power = Power(shell: false);
        long at = OpenMenu(power);
        Press(power, VitaButtons.Cross, at); // the enter button of a fresh system (button_assign 1)
        Assert.True(power.Suspended);
        Assert.False(MenuOpen(power));
    }

    [Fact]
    public void DownAndTheEnterButtonTurnTheSystemOff()
    {
        SystemPower power = Power(shell: false);
        bool poweredOff = false;
        power.PoweredOff += () => poweredOff = true;
        long at = OpenMenu(power);
        at = Press(power, VitaButtons.Down, at);
        Assert.Equal("PowerOff", Selected(power));
        at = Press(power, VitaButtons.Down, at); // the list does not wrap
        Assert.Equal("PowerOff", Selected(power));
        at = Press(power, VitaButtons.Up, at);
        Assert.Equal("Standby", Selected(power));
        at = Press(power, VitaButtons.Down, at);
        Press(power, VitaButtons.Cross, at);
        Assert.True(poweredOff);
        Assert.False(power.Suspended);
    }

    [Fact]
    public void TheOtherButtonClosesTheMenuAndNothingHappens()
    {
        SystemPower power = Power(shell: false);
        bool poweredOff = false;
        power.PoweredOff += () => poweredOff = true;
        long at = OpenMenu(power);
        Press(power, VitaButtons.Circle, at);
        Assert.False(MenuOpen(power));
        Assert.False(power.Suspended);
        Assert.False(poweredOff);
    }

    [Fact]
    public void WithCircleAsTheEnterButtonCircleChoosesAndCrossCloses()
    {
        var registry = Registry.For(_harness.Root);
        registry.Define("/CONFIG/SYSTEM/button_assign", Registry.KeyType.Int, 4);
        registry.SetInt("/CONFIG/SYSTEM", "button_assign", 0);
        SystemPower power = Power(shell: false);
        long at = OpenMenu(power);
        at = Press(power, VitaButtons.Cross, at);
        Assert.False(MenuOpen(power));
        Assert.False(power.Suspended);
        at = OpenMenu(power) + at;
        at = Hold(power, VitaButtons.PowerButton, at, at + 2 * Second + Second / 5);
        Assert.True(MenuOpen(power));
        Press(power, VitaButtons.Circle, at);
        Assert.True(power.Suspended);
    }

    [Fact]
    public void HeldOnTheKernelStillTurnsTheSystemOffAtFourSeconds()
    {
        SystemPower power = Power(shell: false);
        bool poweredOff = false;
        power.PoweredOff += () => poweredOff = true;
        for (long at = 0; at <= 5 * Second; at += Frame)
        {
            power.OnHostButtons(VitaButtons.PowerButton, at);
        }

        Assert.True(poweredOff);
        Assert.False(MenuOpen(power));
    }

    [Fact]
    public void WithTheShellItsOwnMenuOpensNotTheSystems()
    {
        SystemPower power = Power(shell: true);
        Assert.NotNull(Menu(power));
        OpenMenu(power);
        Assert.False(MenuOpen(power));
    }

    [Fact]
    public void TheGameReadsNoButtonWhileTheMenuIsOpen()
    {
        var input = new ScriptedInput();
        _harness.Emu.Host.Input = input;
        Ctrl ctrl = _harness.Module<Ctrl>();
        uint buffer = _harness.Alloc(64);
        SystemPower power = Power(shell: false);
        OpenMenu(power);
        Assert.True(MenuOpen(power));
        input.Pad = new ControllerState { Buttons = VitaButtons.Square, Lx = 128, Ly = 128, Rx = 128, Ry = 128 };
        Assert.Equal(1, Call(ctrl, "sceCtrlPeekBufferPositive", 0, buffer, 1u));
        Assert.Equal(0u, GuestMemory.R32(buffer + 8));
    }

    [Fact]
    public void TheCaptureSaysTheMenuAndItsChoice()
    {
        SystemPower power = Power(shell: false);
        object? menu = Menu(power);
        Assert.NotNull(menu);
        string Line() => (string)menu!.GetType().GetMethod("CaptureLine")!.Invoke(menu, null)!;
        Assert.Contains("power menu: closed", Line());
        long at = OpenMenu(power);
        Assert.Contains("power menu: open, Standby selected", Line());
        Press(power, VitaButtons.Down, at);
        Assert.Contains("power menu: open, Power Off selected", Line());
    }

    [Fact]
    public void TheMenuTextsAreInEnglishAndPortuguese()
    {
        Assert.Equal("Standby", Loc.Get("PowerMenuStandby", CultureInfo.GetCultureInfo("en")));
        Assert.Equal("Power Off", Loc.Get("PowerMenuPowerOff", CultureInfo.GetCultureInfo("en")));
        Assert.Equal("Colocar em espera", Loc.Get("PowerMenuStandby", CultureInfo.GetCultureInfo("pt-BR")));
        Assert.Equal("Desligar", Loc.Get("PowerMenuPowerOff", CultureInfo.GetCultureInfo("pt-BR")));
    }

    /// <summary>The menu speaks the system's language (/CONFIG/SYSTEM/language, as the shell's resources do), not the
    /// host's: Brazilian Portuguese (17) and Portuguese (7) get the Portuguese texts, the languages we have no texts
    /// for get the English ones.</summary>
    [Theory]
    [InlineData(17, "Colocar em espera", "Desligar")]
    [InlineData(7, "Colocar em espera", "Desligar")]
    [InlineData(1, "Standby", "Power Off")]
    [InlineData(0, "Standby", "Power Off")]
    public void TheMenuSpeaksTheSystemLanguage(int language, string standby, string powerOff)
    {
        var registry = Registry.For(_harness.Root);
        registry.Define("/CONFIG/SYSTEM/language", Registry.KeyType.Int, 4);
        registry.SetInt("/CONFIG/SYSTEM", "language", language);
        SystemPower power = Power(shell: false);
        OpenMenu(power);
        object? menu = Menu(power);
        MethodInfo? text = menu?.GetType().GetMethod("Text");
        Assert.NotNull(text);
        Type item = text!.GetParameters()[0].ParameterType;
        Assert.Equal(standby, text.Invoke(menu, [Enum.Parse(item, "Standby")]));
        Assert.Equal(powerOff, text.Invoke(menu, [Enum.Parse(item, "PowerOff")]));
    }

    private sealed class ScriptedInput : IInputBackend
    {
        public ControllerState Pad = ControllerState.Neutral;

        public ControllerState GetController(int port) => Pad;

        public IReadOnlyList<TouchPoint> GetTouches(bool back) => [];
    }
}
