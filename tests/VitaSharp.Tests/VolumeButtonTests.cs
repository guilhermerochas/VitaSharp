using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Host;
using VitaSharp.Core.Input;
using VitaSharp.Core.Localization;
using VitaSharp.Core.Memory;
using VitaSharp.Desktop.Launcher;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The Vita's volume + and - buttons are controls like the others: they appear in the controls screen (a name in both
/// languages), take a keyboard key or controller button, and set SCE_CTRL_VOLUP / SCE_CTRL_VOLDOWN of the controller
/// state. The system (the shell's volume bar) reads them; an application never does, like the PS and POWER buttons.
/// The controls are looked up by name so the first commit of this fix compiles before the controls exist.
/// </summary>
[Collection("guest")]
public sealed class VolumeButtonTests(GuestMemoryFixture fixture) : IDisposable
{
    private sealed class ScriptedInput : IInputBackend
    {
        public ControllerState Pad = ControllerState.Neutral;
        public ControllerState GetController(int port) => Pad;
        public IReadOnlyList<TouchPoint> GetTouches(bool back) => [];
    }

    private readonly HleHarness _harness = new(fixture, "volumebtn");
    private readonly ScriptedInput _input = new();

    public void Dispose() => _harness.Dispose();

    private static VitaControl Control(string name)
    {
        Assert.True(Enum.TryParse(name, out VitaControl control), $"VitaControl.{name} does not exist");
        return control;
    }

    [Fact]
    public void BothVolumeControlsExistWithTheirButtonBits()
    {
        Assert.Equal(VitaButtons.VolumeUp, VitaControls.Button(Control("VolumeUp")));
        Assert.Equal(VitaButtons.VolumeDown, VitaControls.Button(Control("VolumeDown")));
        Assert.Equal(0x100000u, (uint)VitaButtons.VolumeUp);
        Assert.Equal(0x200000u, (uint)VitaButtons.VolumeDown);
    }

    [Fact]
    public void AKeyOrAControllerButtonBoundToVolumeSetsTheBit()
    {
        ControllerProfile keyboard = new();
        keyboard.Set(Control("VolumeUp"), InputBinding.OfKey("KeypadAdd"));
        keyboard.Set(Control("VolumeDown"), InputBinding.OfKey("KeypadSubtract"));
        var compiled = new CompiledProfile(keyboard);

        Assert.Equal(VitaButtons.VolumeUp, InputMapper.Map(compiled, null, new HashSet<string> { "KeypadAdd" }).State.Buttons);
        Assert.Equal(VitaButtons.VolumeDown, InputMapper.Map(compiled, null, new HashSet<string> { "KeypadSubtract" }).State.Buttons);
        Assert.Equal(VitaButtons.VolumeUp | VitaButtons.VolumeDown, InputMapper.Map(compiled, null, new HashSet<string> { "KeypadAdd", "KeypadSubtract" }).State.Buttons);
        Assert.Equal(VitaButtons.None, InputMapper.Map(compiled, null, new HashSet<string> { "Q" }).State.Buttons);

        ControllerProfile pad = new();
        pad.Set(Control("VolumeUp"), InputBinding.Of(PadButton.DpadUp));
        PadSnapshot snapshot = new() { IsGamepad = true };
        snapshot.Buttons[(int)PadButton.DpadUp] = true;
        Assert.Equal(VitaButtons.VolumeUp, InputMapper.Map(new CompiledProfile(pad), snapshot, null).State.Buttons);
    }

    [Fact]
    public void TheDefaultKeyboardHasVolumeKeysThatNothingElseUses()
    {
        ControllerProfile defaults = DefaultMappings.Keyboard();
        InputBinding[] up = defaults.Get(Control("VolumeUp")).ToArray();
        InputBinding[] down = defaults.Get(Control("VolumeDown")).ToArray();
        Assert.NotEmpty(up);
        Assert.NotEmpty(down);
        foreach (VitaControl other in VitaControls.All)
        {
            if (other.ToString() is "VolumeUp" or "VolumeDown")
            {
                continue;
            }

            foreach (InputBinding binding in defaults.Get(other))
            {
                Assert.DoesNotContain(binding, up);
                Assert.DoesNotContain(binding, down);
            }
        }
    }

    [Fact]
    public void TheOtherButtonsStillMapAsBefore()
    {
        var compiled = new CompiledProfile(DefaultMappings.Keyboard());
        Assert.Equal(VitaButtons.Cross, InputMapper.Map(compiled, null, new HashSet<string> { "X" }).State.Buttons);
        Assert.Equal(VitaButtons.PsButton, InputMapper.Map(compiled, null, new HashSet<string> { "Home" }).State.Buttons);
        Assert.Equal(VitaButtons.Start, InputMapper.Map(compiled, null, new HashSet<string> { "Enter" }).State.Buttons);
        Assert.Equal(VitaButtons.LTrigger, InputMapper.Map(compiled, null, new HashSet<string> { "Q" }).State.Buttons);
    }

    [Fact]
    public void AnApplicationNeverReadsTheVolumeButtons()
    {
        _harness.Emu.Host.Input = _input;
        Ctrl ctrl = _harness.Module<Ctrl>();
        uint buffer = _harness.Alloc(32 * 4);
        _input.Pad = new ControllerState { Buttons = VitaButtons.VolumeUp | VitaButtons.VolumeDown | VitaButtons.Circle, Lx = 128, Ly = 128, Rx = 128, Ry = 128 };
        // SceCtrl 3.74 masks a caller without shell privilege with 0x403FFFF in every Peek/Read function, the Ext and "2"
        // ones too; only a shell-privileged caller keeps the volume bits (0x643FFFFF)
        foreach (string function in new[] { "sceCtrlPeekBufferPositive", "sceCtrlPeekBufferPositiveExt", "sceCtrlPeekBufferPositive2", "sceCtrlPeekBufferPositiveExt2" })
        {
            Assert.Equal(1, Call(ctrl, function, 0, buffer, 1u));
            Assert.Equal((uint)VitaButtons.Circle, GuestMemory.R32(buffer + 8) & 0xFFFFFF);
            Assert.Equal(0u, GuestMemory.R32(buffer + 8) & 0x300000);
        }

        // the buttons the application does read are unchanged
        _input.Pad = new ControllerState { Buttons = VitaButtons.PsButton | VitaButtons.PowerButton | VitaButtons.Cross | VitaButtons.Start, Lx = 128, Ly = 128, Rx = 128, Ry = 128 };
        Assert.Equal(1, Call(ctrl, "sceCtrlPeekBufferPositive", 0, buffer, 1u));
        Assert.Equal((uint)(VitaButtons.Cross | VitaButtons.Start), GuestMemory.R32(buffer + 8));
    }
}

/// <summary>The names of the volume controls in the controls screen.</summary>
[Collection("launcher")]
public sealed class VolumeButtonLabelTests
{
    [Theory]
    [InlineData(Loc.English)]
    [InlineData(Loc.Portuguese)]
    public void BothVolumeControlsHaveTheirOwnLabel(string language)
    {
        using var scope = new LanguageScope(language);
        string up = ControlNames.Label(ParseControl("VolumeUp"));
        string down = ControlNames.Label(ParseControl("VolumeDown"));
        Assert.NotEqual(up, down);
        Assert.Contains("+", up);
        Assert.Contains("-", down);
    }

    private static VitaControl ParseControl(string name)
    {
        Assert.True(Enum.TryParse(name, out VitaControl control), $"VitaControl.{name} does not exist");
        return control;
    }
}
