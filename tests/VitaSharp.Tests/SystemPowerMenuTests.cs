using System.Globalization;
using System.Reflection;
using VitaSharp.Core.Firmware;
using VitaSharp.Core.Hle;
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
/// its power menu page from the power manage resource (FUN_81236ca0). On the handheld that page is template_vita
/// (0xA50912E8): two buttons side by side, "Cancel" on the left and "Power Off" on the right, and no other choice; the
/// page of the PS TV (template_dolce, with a standby button) never opens from the POWER button, which turns that
/// model off at once. The game behind reads no button while the menu is open; held on, the kernel still turns the
/// system off at 4 s.
/// </summary>
[Collection("guest")]
public sealed class SystemPowerMenuTests(GuestMemoryFixture fixture) : IDisposable
{
    private const long Second = 1_000_000;
    private const long Frame = Second / 60;

    private ConsoleModel _model = ConsoleModel.Handheld;
    private HleHarness? _made;

    private HleHarness Harness => _made ??= new HleHarness(fixture, "powermenu", model: _model);

    public void Dispose()
    {
        Harness.Emu.Vita.Power.Resume(); // never leave the (static) emulation paused for the next test
        Harness.Dispose();
    }

    private SystemPower Power(bool shell)
    {
        SystemPower power = Harness.Emu.Vita.Power;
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

    private static string CaptureLine(SystemPower power)
    {
        object? menu = Menu(power);
        Assert.NotNull(menu);
        return (string)menu!.GetType().GetMethod("CaptureLine")!.Invoke(menu, null)!;
    }

    /// <summary>The text the menu shows for the choice named <paramref name="item"/>.</summary>
    private static string TextOf(SystemPower power, string item)
    {
        object menu = Menu(power)!;
        MethodInfo text = menu.GetType().GetMethod("Text")!;
        Type choices = text.GetParameters()[0].ParameterType;
        Assert.Contains(item, Enum.GetNames(choices));
        return (string)text.Invoke(menu, [Enum.Parse(choices, item)])!;
    }

    private void SetSystemLanguage(int language)
    {
        var registry = Registry.For(Harness.Root);
        registry.Define("/CONFIG/SYSTEM/language", Registry.KeyType.Int, 4);
        registry.SetInt("/CONFIG/SYSTEM", "language", language);
    }

    [Fact]
    public void TheHandheldMenuIsCancelAndPowerOffSideBySide()
    {
        SystemPower power = Power(shell: false);
        bool poweredOff = false;
        power.PoweredOff += () => poweredOff = true;
        long at = OpenMenu(power);
        Assert.True(MenuOpen(power));
        Type choices = Menu(power)!.GetType().GetMethod("Text")!.GetParameters()[0].ParameterType;
        Assert.Equal(["Cancel", "PowerOff"], Enum.GetNames(choices));
        at = Press(power, VitaButtons.Right, at);
        Assert.Equal("PowerOff", Selected(power));
        at = Press(power, VitaButtons.Right, at); // the row does not wrap
        Assert.Equal("PowerOff", Selected(power));
        at = Press(power, VitaButtons.Left, at);
        Assert.Equal("Cancel", Selected(power));
        at = Press(power, VitaButtons.Left, at);
        Assert.Equal("Cancel", Selected(power));
        at = Press(power, VitaButtons.Down, at); // nothing above or below
        Assert.Equal("Cancel", Selected(power));
        at = Press(power, VitaButtons.Right, at);
        Assert.False(poweredOff);
        Press(power, VitaButtons.Cross, at);
        Assert.True(poweredOff);
        Assert.False(power.Suspended);
    }

    /// <summary>The page gives the focus to its root group only (ScePafWidget_0253DC9C): no button is marked, and the
    /// enter button has nothing to choose.</summary>
    [Fact]
    public void NothingIsSelectedWhenTheMenuOpens()
    {
        SystemPower power = Power(shell: false);
        bool poweredOff = false;
        power.PoweredOff += () => poweredOff = true;
        long at = OpenMenu(power);
        Assert.True(MenuOpen(power));
        Assert.Null(Selected(power));
        Press(power, VitaButtons.Cross, at);
        Assert.True(MenuOpen(power));
        Assert.False(power.Suspended);
        Assert.False(poweredOff);
    }

    [Fact]
    public void CancelClosesAndNothingHappens()
    {
        SystemPower power = Power(shell: false);
        bool poweredOff = false;
        power.PoweredOff += () => poweredOff = true;
        long at = OpenMenu(power);
        at = Press(power, VitaButtons.Left, at);
        Assert.Equal("Cancel", Selected(power));
        Press(power, VitaButtons.Cross, at);
        Assert.False(MenuOpen(power));
        Assert.False(power.Suspended);
        Assert.False(poweredOff);
    }

    /// <summary>On the PS TV the shell's callback asks for the power off itself (FUN_8123607e calls FUN_8124a6e2).</summary>
    [Fact]
    public void OnPsTvHoldingPowerTurnsTheSystemOffWithoutAMenu()
    {
        _model = ConsoleModel.PsTv;
        SystemPower power = Power(shell: false);
        bool poweredOff = false;
        bool opened = false;
        power.PoweredOff += () => poweredOff = true;
        power.Menu.Changed += menu => opened |= menu.IsOpen;
        long at = Hold(power, VitaButtons.PowerButton, 0, Second); // a second is no hold yet
        Assert.False(poweredOff);
        power.Resume(); // the short press put it in standby
        Hold(power, VitaButtons.PowerButton, at + Second, at + 3 * Second + Second / 5);
        Assert.True(poweredOff);
        Assert.False(opened);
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
        var registry = Registry.For(Harness.Root);
        registry.Define("/CONFIG/SYSTEM/button_assign", Registry.KeyType.Int, 4);
        registry.SetInt("/CONFIG/SYSTEM", "button_assign", 0);
        SystemPower power = Power(shell: false);
        long at = OpenMenu(power);
        at = Press(power, VitaButtons.Cross, at);
        Assert.False(MenuOpen(power));
        Assert.False(power.Suspended);
        at = OpenMenu(power) + at;
        bool poweredOff = false;
        power.PoweredOff += () => poweredOff = true;
        at = Hold(power, VitaButtons.PowerButton, at, at + 2 * Second + Second / 5);
        Assert.True(MenuOpen(power));
        at = Press(power, VitaButtons.Right, at);
        Press(power, VitaButtons.Circle, at);
        Assert.True(poweredOff);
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
        Harness.Emu.Host.Input = input;
        Ctrl ctrl = Harness.Module<Ctrl>();
        uint buffer = Harness.Alloc(64);
        SystemPower power = Power(shell: false);
        OpenMenu(power);
        Assert.True(MenuOpen(power));
        input.Pad = new ControllerState { Buttons = VitaButtons.Square, Lx = 128, Ly = 128, Rx = 128, Ry = 128 };
        Assert.Equal(1, Call(ctrl, "sceCtrlPeekBufferPositive", 0, buffer, 1u));
        Assert.Equal(0u, GuestMemory.R32(buffer + 8));
    }

    /// <summary>The capture tells a menu that never opened from one the player closed, and says the model, the language
    /// and where the texts came from.</summary>
    [Fact]
    public void TheCaptureSaysTheMenuAndItsChoice()
    {
        SetSystemLanguage(17);
        SystemPower power = Power(shell: false);
        Assert.Contains("power menu: closed (never opened); model handheld", CaptureLine(power));
        long at = OpenMenu(power);
        Assert.Contains("power menu: open, nothing selected", CaptureLine(power));
        Assert.Contains("texts pt-br: Cancel ours, Power Off ours", CaptureLine(power));
        at = Press(power, VitaButtons.Right, at);
        Assert.Contains("power menu: open, Power Off selected", CaptureLine(power));
        Press(power, VitaButtons.Circle, at);
        Assert.Contains("power menu: closed (last: cancelled); model handheld", CaptureLine(power));
    }

    [Fact]
    public void TheMenuTextsAreInEnglishAndPortuguese()
    {
        Assert.Equal("Cancel", Loc.Get("PowerMenuCancel", CultureInfo.GetCultureInfo("en")));
        Assert.Equal("Power Off", Loc.Get("PowerMenuPowerOff", CultureInfo.GetCultureInfo("en")));
        Assert.Equal("Cancelar", Loc.Get("PowerMenuCancel", CultureInfo.GetCultureInfo("pt-BR")));
        Assert.Equal("Desligar", Loc.Get("PowerMenuPowerOff", CultureInfo.GetCultureInfo("pt-BR")));
    }

    /// <summary>Without firmware the menu still speaks the system's language (/CONFIG/SYSTEM/language), not the host's,
    /// where we have texts: Brazilian Portuguese (17) and Portuguese (7); English for the others.</summary>
    [Theory]
    [InlineData(17, "Cancelar", "Desligar")]
    [InlineData(7, "Cancelar", "Desligar")]
    [InlineData(1, "Cancel", "Power Off")]
    [InlineData(0, "Cancel", "Power Off")]
    public void WithoutFirmwareTheMenuUsesOurTexts(int language, string cancel, string powerOff)
    {
        SetSystemLanguage(language);
        SystemPower power = Power(shell: false);
        OpenMenu(power);
        Assert.Equal(cancel, TextOf(power, "Cancel"));
        Assert.Equal(powerOff, TextOf(power, "PowerOff"));
    }

    private static readonly string[] s_locales =
        ["ja", "en", "fr", "es", "de", "it", "nl", "pt", "ru", "ko", "zh-t", "zh-s", "fi", "sv", "da", "no", "pl", "pt-br", "en-gb", "tr"];

    /// <summary>With the firmware installed the texts are its own, in each of the console's 20 languages: "Power Off" of
    /// the power manage resource (0xFA617A89) and "Cancel" of the common one (0xADCD9ADF).</summary>
    [Fact]
    public void TheMenuTextsComeFromTheInstalledFirmware()
    {
        string shell = Path.Combine(Harness.Root, "vs0", "vsh", "shell");
        string common = Path.Combine(Harness.Root, "vs0", "data", "external", "common");
        Directory.CreateDirectory(shell);
        Directory.CreateDirectory(common);
        File.WriteAllBytes(Path.Combine(shell, "power_manage_plugin.rco"), SyntheticRco.StringTable([.. s_locales.Select(l => (l, new[] { (0x1u, "x"), (0xFA617A89u, "off " + l) }))]));
        File.WriteAllBytes(Path.Combine(common, "common_resource.rco"), SyntheticRco.StringTable([.. s_locales.Select(l => (l, new[] { (0xADCD9ADFu, "cancel " + l) }))]));
        SystemPower power = Power(shell: false);
        long at = 0;
        for (int language = 0; language < s_locales.Length; language++)
        {
            SetSystemLanguage(language);
            at = Hold(power, VitaButtons.PowerButton, at, at + 2 * Second + Second / 5);
            Assert.Equal("cancel " + s_locales[language], TextOf(power, "Cancel"));
            Assert.Equal("off " + s_locales[language], TextOf(power, "PowerOff"));
            Assert.Contains($"texts {s_locales[language]}: Cancel from firmware, Power Off from firmware", CaptureLine(power));
            at = Press(power, VitaButtons.Circle, at);
        }
    }

    /// <summary>The desktop's picture of it: side by side, the power off red on the right, cancel not.</summary>
    [Fact]
    public void TheDesktopDrawsPowerOffInRedOnTheRight()
    {
        SystemPower power = Power(shell: false);
        OpenMenu(power);
        (byte[] bgra, int width, int height) = VitaSharp.Desktop.Host.PowerMenuOverlay.Render(power.Menu, 544);
        Assert.True(width > height * 3, $"not a row: {width}x{height}");
        int[] red = new int[2];
        for (int pixel = 0; pixel < width * height; pixel++)
        {
            if (bgra[pixel * 4 + 2] > 120 && bgra[pixel * 4 + 1] < 80 && bgra[pixel * 4] < 80)
            {
                red[pixel % width < width / 2 ? 0 : 1]++;
            }
        }

        Assert.Equal(0, red[0]);
        Assert.True(red[1] > width * height / 5, $"red pixels on the right: {red[1]} of {width * height}");
    }

    private sealed class ScriptedInput : IInputBackend
    {
        public ControllerState Pad = ControllerState.Neutral;

        public ControllerState GetController(int port) => Pad;

        public IReadOnlyList<TouchPoint> GetTouches(bool back) => [];
    }
}
