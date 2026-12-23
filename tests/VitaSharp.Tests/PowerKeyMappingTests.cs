using VitaSharp.Core.Host;
using VitaSharp.Core.Input;
using VitaSharp.Core.Kernel;

namespace VitaSharp.Tests;

/// <summary>
/// The POWER button is a control like the others: a keyboard key (End by default) or a controller button bound to it
/// in the controls screen sets SCE_CTRL_POWER (0x40000000) in the mapped controller state, which ScePower's button
/// thread (<see cref="PowerButtonTracker"/>, polled from the host input) turns into the press / hold events the shell
/// acts on. Before this, the mapper only covered the controls up to R2 and the volume ones: the binding was saved but
/// the bit never left the mapper, so the key did nothing in the shell.
/// </summary>
public sealed class PowerKeyMappingTests
{
    private const long Second = 1_000_000;

    [Fact]
    public void AKeyOrAControllerButtonBoundToPowerSetsThePowerBit()
    {
        ControllerProfile keyboard = new();
        keyboard.Set(VitaControl.Power, InputBinding.OfKey("End"));
        var compiled = new CompiledProfile(keyboard);

        Assert.Equal(VitaButtons.PowerButton, InputMapper.Map(compiled, null, new HashSet<string> { "End" }).State.Buttons);
        Assert.Equal(VitaButtons.None, InputMapper.Map(compiled, null, new HashSet<string> { "Home" }).State.Buttons);

        ControllerProfile pad = new();
        pad.Set(VitaControl.Power, InputBinding.Of(PadButton.Guide));
        PadSnapshot snapshot = new() { IsGamepad = true };
        snapshot.Buttons[(int)PadButton.Guide] = true;
        Assert.Equal(VitaButtons.PowerButton, InputMapper.Map(new CompiledProfile(pad), snapshot, null).State.Buttons);
    }

    [Fact]
    public void TheDefaultKeyboardEndKeyPressesPowerTogetherWithTheOtherButtons()
    {
        var compiled = new CompiledProfile(DefaultMappings.Keyboard());

        Assert.Equal(VitaButtons.PowerButton, InputMapper.Map(compiled, null, new HashSet<string> { "End" }).State.Buttons);
        // PS + POWER is a chord of its own for the button thread; the other buttons keep their bits beside it
        Assert.Equal(VitaButtons.PowerButton | VitaButtons.PsButton, InputMapper.Map(compiled, null, new HashSet<string> { "End", "Home" }).State.Buttons);
        Assert.Equal(VitaButtons.PowerButton | VitaButtons.VolumeUp | VitaButtons.Cross,
            InputMapper.Map(compiled, null, new HashSet<string> { "End", "KeypadAdd", "X" }).State.Buttons);
    }

    [Fact]
    public void TheButtonsWithoutPowerMapAsBefore()
    {
        var compiled = new CompiledProfile(DefaultMappings.Keyboard());

        Assert.Equal(VitaButtons.Cross, InputMapper.Map(compiled, null, new HashSet<string> { "X" }).State.Buttons);
        Assert.Equal(VitaButtons.PsButton, InputMapper.Map(compiled, null, new HashSet<string> { "Home" }).State.Buttons);
        Assert.Equal(VitaButtons.VolumeDown, InputMapper.Map(compiled, null, new HashSet<string> { "KeypadSubtract" }).State.Buttons);
        Assert.Equal(VitaButtons.None, InputMapper.Map(compiled, null, new HashSet<string>()).State.Buttons);
    }

    [Fact]
    public void TheMappedKeyReachesTheButtonThreadAsAPressAndAHold()
    {
        var compiled = new CompiledProfile(DefaultMappings.Keyboard());
        VitaButtons down = InputMapper.Map(compiled, null, new HashSet<string> { "End" }).State.Buttons;
        VitaButtons up = InputMapper.Map(compiled, null, new HashSet<string>()).State.Buttons;

        // a short press: POWER_PRESS on the release (the shell turns the display off)
        var press = new PowerButtonTracker();
        Assert.Equal(0u, press.Update(down, 0, out _));
        Assert.Equal(PowerEvents.ButtonPowerPress, press.Update(up, Second / 4, out _));

        // held for the standby push time: POWER_HOLD (the shell's power menu)
        var hold = new PowerButtonTracker();
        Assert.Equal(0u, hold.Update(down, 0, out _));
        Assert.Equal(PowerEvents.ButtonPowerHold, hold.Update(down, 2 * Second, out _));
    }
}
