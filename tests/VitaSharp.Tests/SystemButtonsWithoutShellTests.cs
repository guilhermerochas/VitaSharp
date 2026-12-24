using System.Reflection;
using VitaSharp.Core.Firmware;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Host;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The volume and POWER buttons with a game booted on its own (no firmware shell). On the console the shell always
/// runs, so these buttons always do something: shell.self 3.74 FUN_8114547a steps the system volume on each press of
/// VOL+ / VOL- (first repeat 0.6 s after the press, then every 0.1 s; both held over 0.8 s mute), shows the volume bar
/// and writes /CONFIG/SOUND/main_volume when the bar closes 2 s after the last step; a short POWER press puts the system
/// in standby (dark panel, the game paused, no sound) and the next press brings it back where it was; held, the kernel
/// turns the system off (ScePower's button thread). Before, without the shell the system dropped POWER and nobody read
/// the volume buttons: both did nothing. With the shell the firmware keeps deciding (its tests are unchanged).
/// </summary>
[Collection("guest")]
public sealed class SystemButtonsWithoutShellTests(GuestMemoryFixture fixture) : IDisposable
{
    private const long Second = 1_000_000;
    private const long Frame = Second / 60;

    private readonly HleHarness _harness = new(fixture, "sysbuttons");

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

    /// <summary>The registry of the test's system with the firmware's /CONFIG/SOUND/main_volume key (an int; the
    /// test folder has no firmware template).</summary>
    private Registry MainVolumeKey()
    {
        Registry registry = Registry.For(_harness.Root);
        registry.Define("/CONFIG/SOUND/main_volume", Registry.KeyType.Int, 4);
        return registry;
    }

    private static object? Member(object target, string name) =>
        target.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance)?.GetValue(target);

    [Fact]
    public void VolumeUpStepsTheSystemVolumeAndTheLevelHeard()
    {
        VitaSystem vita = _harness.Emu.Vita;
        SystemPower power = Power(shell: false);
        vita.SetSystemVolume(20, "the boot (the reference level)");
        vita.SetSystemVolume(15, "the test");
        float before = vita.SystemVolumeGain;
        Hold(power, VitaButtons.VolumeUp, 0, Second / 10);
        Assert.Equal(16, vita.SystemVolume);
        Assert.True(vita.SystemVolumeGain > before);
    }

    [Fact]
    public void VolumeDownStepsTheSystemVolumeDownToZeroSilent()
    {
        VitaSystem vita = _harness.Emu.Vita;
        SystemPower power = Power(shell: false);
        vita.SetSystemVolume(2, "the test");
        long at = Hold(power, VitaButtons.VolumeDown, 0, Second / 10);
        Assert.Equal(1, vita.SystemVolume);
        at = Hold(power, VitaButtons.VolumeDown, at, at + Second / 10);
        at = Hold(power, VitaButtons.VolumeDown, at, at + Second / 10);
        Assert.Equal(0, vita.SystemVolume); // never below 0
        Assert.Equal(0f, vita.SystemVolumeGain);
    }

    [Fact]
    public void AHeldVolumeButtonRepeatsAsTheShellDoes()
    {
        VitaSystem vita = _harness.Emu.Vita;
        SystemPower power = Power(shell: false);
        vita.SetSystemVolume(5, "the test");
        // the press steps at once; nothing more before 0.6 s
        Hold(power, VitaButtons.VolumeUp, 0, Second / 2);
        Assert.Equal(6, vita.SystemVolume);
        // held 1 s: the press, the repeat at 0.6 s and then one every 0.1 s (0.7, 0.8, 0.9): 5 steps
        Hold(power, VitaButtons.VolumeUp, 2 * Second, 3 * Second);
        Assert.Equal(11, vita.SystemVolume);
        // held long, it stops at 30
        Hold(power, VitaButtons.VolumeUp, 4 * Second, 9 * Second);
        Assert.Equal(30, vita.SystemVolume);
    }

    [Fact]
    public void BothVolumeButtonsHeldMuteAndAPressBringsTheSoundBack()
    {
        VitaSystem vita = _harness.Emu.Vita;
        SystemPower power = Power(shell: false);
        vita.SetSystemVolume(12, "the test");
        long at = Hold(power, VitaButtons.VolumeUp | VitaButtons.VolumeDown, 0, Second);
        Assert.Equal(0f, vita.SystemVolumeGain);
        Assert.Equal(true, Member(vita, "SystemMuted"));
        int volume = vita.SystemVolume;
        // muted, a press brings the sound back at the same volume (no step)
        Hold(power, VitaButtons.VolumeUp, at + Second, at + Second + Frame);
        Assert.Equal(volume, vita.SystemVolume);
        Assert.Equal(false, Member(vita, "SystemMuted"));
        Assert.True(vita.SystemVolumeGain > 0f);
    }

    [Fact]
    public void TheVolumeBarShowsAndClosesTwoSecondsAfterTheLastStepAndTheVolumeIsKept()
    {
        VitaSystem vita = _harness.Emu.Vita;
        SystemPower power = Power(shell: false);
        Registry registry = MainVolumeKey();
        registry.SetInt("/CONFIG/SOUND", "main_volume", 9);
        vita.UseSystemVolumeWithoutShell(_harness.Root); // the boot of a game alone: the registry's 9
        Assert.Equal(9, vita.SystemVolume);
        long at = Hold(power, VitaButtons.VolumeUp, 0, Frame);
        object? indicator = Member(vita, "VolumeIndicator");
        Assert.NotNull(indicator);
        Assert.Equal(true, Member(indicator!, "Visible"));
        Assert.Equal(10, Member(indicator!, "Volume"));
        // still open 1.9 s after the step; the registry not written yet
        power.OnHostButtons(VitaButtons.None, 19 * Second / 10);
        Assert.Equal(true, Member(Member(vita, "VolumeIndicator")!, "Visible"));
        Assert.True(registry.TryGetInt("/CONFIG/SOUND", "main_volume", out int stored));
        Assert.Equal(9, stored);
        // 2 s after it: closed, and the volume is the registry's main_volume (the next boot plays at it)
        power.OnHostButtons(VitaButtons.None, at + 2 * Second);
        Assert.Equal(false, Member(Member(vita, "VolumeIndicator")!, "Visible"));
        Assert.True(registry.TryGetInt("/CONFIG/SOUND", "main_volume", out stored));
        Assert.Equal(10, stored);
    }

    [Fact]
    public void ABootWithoutTheShellPlaysAtTheRegistryVolume()
    {
        VitaSystem vita = _harness.Emu.Vita;
        MainVolumeKey().SetInt("/CONFIG/SOUND", "main_volume", 8);
        MethodInfo? boot = typeof(VitaSystem).GetMethod("UseSystemVolumeWithoutShell");
        Assert.NotNull(boot);
        boot!.Invoke(vita, [_harness.Root]);
        Assert.Equal(8, vita.SystemVolume);
        Assert.True(vita.SystemVolumeGain < 1f); // below the handheld's default 20: quieter, as on the console
        Assert.Equal(1f, VitaSystem.GainOfSystemVolume(20, 20));
    }

    [Fact]
    public void APowerPressPutsTheSystemInStandbyAndTheNextBringsItBack()
    {
        SystemPower power = Power(shell: false);
        Assert.Equal(true, Member(power, "PanelLit"));
        long at = Hold(power, VitaButtons.PowerButton, 0, Second / 4);
        Assert.True(power.Suspended); // the game paused, its sound stopped
        Assert.True(VitaSharp.Core.EmulationPause.IsPaused);
        Assert.Equal(false, Member(power, "PanelLit")); // the panel is dark
        // the next press: back where it was
        Hold(power, VitaButtons.PowerButton, at + Second, at + Second + Second / 4);
        Assert.False(power.Suspended);
        Assert.Equal(true, Member(power, "PanelLit"));
    }

    [Fact]
    public void APowerHoldDoesNotSuspendAndTheKernelTurnsTheSystemOff()
    {
        SystemPower power = Power(shell: false);
        bool poweredOff = false;
        power.PoweredOff += () => poweredOff = true;
        // held past the standby push time (2 s): a hold, no standby
        for (long at = 0; at <= 3 * Second; at += Frame)
        {
            power.OnHostButtons(VitaButtons.PowerButton, at);
        }

        Assert.False(power.Suspended);
        Assert.False(poweredOff);
        // held on to the kernel's 4 s: the system turns off (the session ends)
        for (long at = 3 * Second; at <= 5 * Second; at += Frame)
        {
            power.OnHostButtons(VitaButtons.PowerButton, at);
        }

        Assert.True(poweredOff);
    }

    [Fact]
    public void WithTheShellTheSystemLeavesTheVolumeButtonsToIt()
    {
        VitaSystem vita = _harness.Emu.Vita;
        SystemPower power = Power(shell: true);
        vita.SetSystemVolume(15, "the test");
        Hold(power, VitaButtons.VolumeUp, 0, Second);
        Hold(power, VitaButtons.VolumeUp | VitaButtons.VolumeDown, 2 * Second, 4 * Second);
        Assert.Equal(15, vita.SystemVolume); // the shell steps it (sceAVConfigSetSystemVol), not the system
        Assert.Equal(1f, vita.SystemVolumeGain);
    }

    [Fact]
    public void AnApplicationNeverSeesThePowerOrVolumeBitsWithoutTheShell()
    {
        var input = new ScriptedInput();
        _harness.Emu.Host.Input = input;
        Ctrl ctrl = _harness.Module<Ctrl>();
        uint buffer = _harness.Alloc(64);
        input.Pad = new ControllerState { Buttons = VitaButtons.PowerButton | VitaButtons.VolumeUp | VitaButtons.VolumeDown | VitaButtons.Square, Lx = 128, Ly = 128, Rx = 128, Ry = 128 };
        Assert.Equal(1, Call(ctrl, "sceCtrlPeekBufferPositive", 0, buffer, 1u));
        Assert.Equal((uint)VitaButtons.Square, GuestMemory.R32(buffer + 8));
    }

    [Fact]
    public void TheCaptureSaysTheVolumeTheBarAndStandby()
    {
        VitaSystem vita = _harness.Emu.Vita;
        SystemPower power = Power(shell: false);
        vita.UseSystemVolumeWithoutShell(_harness.Root);
        Hold(power, VitaButtons.VolumeDown, 0, Frame);
        string line = vita.VolumeCaptureLine();
        Assert.Contains($"volume: {vita.SystemVolume}/30", line);
        Assert.Contains("bar open", line);
        Assert.Contains("buttons handled by the system (no shell)", line);
        Assert.Contains("standby no", line);
        Hold(power, VitaButtons.PowerButton, 3 * Second, 3 * Second + Second / 4);
        Assert.Contains("standby yes", vita.VolumeCaptureLine());
    }

    [Fact]
    public void TheBarTextHasTheThirtyStepsAndTheNumber()
    {
        string text = new SystemVolumeIndicator(true, 12, false).BarText();
        Assert.Equal(12, text.Count(c => c == '\u25AE'));
        Assert.Equal(18, text.Count(c => c == '\u25AF'));
        Assert.EndsWith(" 12", text);
        string muted = new SystemVolumeIndicator(true, 12, true).BarText();
        Assert.Equal(0, muted.Count(c => c == '\u25AE'));
        Assert.EndsWith(" 0", muted);
    }

    private sealed class ScriptedInput : IInputBackend
    {
        public ControllerState Pad = ControllerState.Neutral;

        public ControllerState GetController(int port) => Pad;

        public IReadOnlyList<TouchPoint> GetTouches(bool back) => [];
    }
}
