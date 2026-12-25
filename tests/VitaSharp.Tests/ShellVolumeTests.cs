using System.Reflection;
using VitaSharp.Core;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Host;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Loader.Self;
using VitaSharp.Core.Memory;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The volume + and - buttons over an application, as FW 3.74 does them: SceCtrl's sampler (FUN_8100107c) writes the
/// buffer of a shell-privileged process with the buttons unmasked whatever process is in front, the shell's volume
/// code (shell.self FUN_8114547a, paf buttons 0x4000 / 0x8000) steps the system volume and calls
/// sceAVConfigSetSystemVol, and SceAVConfig sets the audio output's volume. Before this, the shell in the background
/// read a neutral pad (no volume bar over a game or the initial setup) and the system volume changed nothing heard.
/// The volume is relative to the one the shell starts with (the codec's step size is not known); the host's POWER key
/// reaches ScePower in every mode (without the shell, the kernel's own power switch mode: SystemButtonsWithoutShellTests).
/// </summary>
[Collection("guest")]
public sealed class ShellVolumeTests(GuestMemoryFixture fixture) : IDisposable
{
    private const int Grain = 256;

    private sealed class ScriptedInput : IInputBackend
    {
        public ControllerState Pad = ControllerState.Neutral;
        public ControllerState GetController(int port) => Pad;
        public IReadOnlyList<TouchPoint> GetTouches(bool back) => [];
    }

    /// <summary>An audio device that keeps the first sample of every grain it is given.</summary>
    private sealed class FirstSampleAudio : IAudioBackend, IAudioStream
    {
        public List<short> FirstSamples { get; } = [];

        public float Volume { get; set; } = 1;

        public int PendingSamples => 0;

        public IAudioStream OpenStream(int sampleRate, int channels, int grainSamples) => this;

        public void Submit(ReadOnlySpan<short> interleaved) => FirstSamples.Add(interleaved[0]);

        public void Dispose()
        {
        }
    }

    private readonly HleHarness _harness = new(fixture, "shellvolume");
    private readonly ScriptedInput _input = new();
    private Emulator? _application;

    public void Dispose()
    {
        _harness.Emu.Vita.Power.Resume(); // never leave the (static) emulation paused for the next test
        _application?.Dispose();
        _harness.Dispose();
    }

    private static ControllerState Pad(VitaButtons buttons) => new() { Buttons = buttons, Lx = 128, Ly = 128, Rx = 128, Ry = 128 };

    /// <summary>The harness process is the shell, a system program; an application of the same system is in front.</summary>
    private Emulator ShellAndApplication()
    {
        Emulator shell = _harness.Emu;
        shell.Host.Input = _input;
        shell.IsShell = true;
        shell.IsSystemProgram = true;
        shell.Running = true;
        byte[] capability = new byte[ProgramAccess.CapabilitySize];
        capability[0] = 0x40;
        shell.Access = new ProgramAccess(0x2800000000000025UL, capability, false);
        ConstructorInfo constructor = typeof(Emulator).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)
            .Single(c => c.GetParameters().Length == 2 && c.GetParameters()[0].ParameterType == typeof(Emulator));
        _application = (Emulator)constructor.Invoke([shell, null]);
        shell.Vita.SetForeground(_application);
        return _application;
    }

    /// <summary>The buttons the shell's controller read returns now (sceCtrlPeekBufferPositive2, as paf reads).</summary>
    private uint ShellReads(VitaButtons held)
    {
        _input.Pad = Pad(held);
        uint buffer = _harness.Alloc(64);
        Assert.Equal(1, Call(_harness.Module<Ctrl>(), "sceCtrlPeekBufferPositive2", 0, buffer, 1u));
        return GuestMemory.R32(buffer + 8);
    }

    [Fact]
    public void TheShellReadsTheVolumeButtonsOverAnApplication()
    {
        ShellAndApplication();
        Assert.Equal((uint)VitaButtons.VolumeUp, ShellReads(VitaButtons.VolumeUp));
        Assert.Equal((uint)VitaButtons.VolumeDown, ShellReads(VitaButtons.VolumeDown));
    }

    [Fact]
    public void OverAnApplicationTheShellStillReadsNoOtherButton()
    {
        ShellAndApplication();
        // the application's own buttons never drive the shell's pages from the background (as before)
        Assert.Equal((uint)VitaButtons.VolumeUp, ShellReads(VitaButtons.VolumeUp | VitaButtons.Cross | VitaButtons.Start));
        Assert.Equal(0u, ShellReads(VitaButtons.Cross | VitaButtons.Up));
        Assert.Equal(0u, ShellReads(VitaButtons.None));
    }

    [Fact]
    public void InFrontTheShellReadsEveryButtonAsBefore()
    {
        ShellAndApplication();
        _harness.Emu.Vita.SetForeground(_harness.Emu);
        Assert.Equal((uint)(VitaButtons.VolumeUp | VitaButtons.Cross), ShellReads(VitaButtons.VolumeUp | VitaButtons.Cross));
    }

    [Fact]
    public void InFrontTheShellDoesNotSeeThePowerBit()
    {
        ShellAndApplication();
        _harness.Emu.Vita.SetForeground(_harness.Emu);
        // POWER reaches the shell as ScePower's events (SystemPower), never as a controller bit
        Assert.Equal((uint)VitaButtons.Cross, ShellReads(VitaButtons.PowerButton | VitaButtons.Cross));
        Assert.Equal(0u, ShellReads(VitaButtons.PowerButton));
    }

    [Fact]
    public void TheStartVolumeKeepsTheLevelAndTheKeysChangeItFromThere()
    {
        VitaSystem vita = _harness.Emu.Vita;
        Assert.Equal(-1, vita.SystemVolume);
        Assert.Equal(1f, vita.SystemVolumeGain);

        ShellAndApplication();
        VshBridge bridge = _harness.Module<VshBridge>();
        // the volume the shell starts with (the registry's): the level heard before, gain 1
        Assert.Equal(0, Call(bridge, "sceAVConfigSetSystemVol", 20, 0, 0));
        Assert.Equal(20, vita.SystemVolume);
        Assert.Equal(1f, vita.SystemVolumeGain);
        // VOL- to 15: SceCodec 3.74's table is 10 steps lower than at 20
        Assert.Equal(0, Call(bridge, "sceAVConfigSetSystemVol", 15, 0, 0));
        Assert.Equal(0.3162f, vita.SystemVolumeGain, 4);
        // above the start: no louder than before
        Assert.Equal(0, Call(bridge, "sceAVConfigSetSystemVol", 25, 0, 0));
        Assert.Equal(1f, vita.SystemVolumeGain);
        Assert.Equal(0, Call(bridge, "sceAVConfigSetSystemVol", 0, 0, 0));
        Assert.Equal(0f, vita.SystemVolumeGain);
    }

    [Fact]
    public void TheGainIsRelativeToTheStartVolume()
    {
        Assert.Equal(1f, VitaSystem.GainOfSystemVolume(20, 20));
        Assert.Equal(1f, VitaSystem.GainOfSystemVolume(30, 20));
        Assert.Equal(0f, VitaSystem.GainOfSystemVolume(0, 20));
        Assert.Equal(0.1f, VitaSystem.GainOfSystemVolume(10, 20), 4);
        Assert.Equal(1f, VitaSystem.GainOfSystemVolume(30, 30));
        for (int volume = 1; volume < 20; volume++)
        {
            Assert.True(VitaSystem.GainOfSystemVolume(volume + 1, 20) > VitaSystem.GainOfSystemVolume(volume, 20));
        }
    }

    [Fact]
    public void ASaveStateKeepsTheSystemVolume()
    {
        VitaSystem vita = _harness.Emu.Vita;
        vita.SetSystemVolume(20, "the test");
        vita.SetSystemVolume(10, "the test");
        float gain = vita.SystemVolumeGain;
        var writer = new VitaSharp.Core.SaveState.SnapshotWriter();
        vita.SaveSystemVolume(writer);
        byte[] section = writer.Data.ToArray();

        // loaded in a new session (a system that never set a volume)
        var loaded = new VitaSystem();
        loaded.LoadSystemVolume(section);
        Assert.Equal(10, loaded.SystemVolume);
        Assert.Equal(gain, loaded.SystemVolumeGain);
        Assert.True(gain < 1f);

        // a state of a build before the section: no system volume, the full level
        loaded.LoadSystemVolume(null);
        Assert.Equal(-1, loaded.SystemVolume);
        Assert.Equal(1f, loaded.SystemVolumeGain);
    }

    /// <summary>Reversed on 24/12 (the console's POWER button always does something; the shell always runs there):
    /// without the shell the host's POWER key reaches the kernel's button thread, whose own power switch mode puts the
    /// system in standby on a press and turns it off held to 4 s (SystemButtonsWithoutShellTests has the rest).</summary>
    [Fact]
    public void WithoutTheShellTheHostPowerKeyReachesTheKernel()
    {
        SystemPower power = _harness.Emu.Vita.Power;
        bool poweredOff = false;
        power.PoweredOff += () => poweredOff = true;
        power.ShellRunning = () => false;
        const long Second = 1_000_000;
        // a press: standby (the game is paused)
        power.OnHostButtons(VitaButtons.PowerButton, 0);
        power.OnHostButtons(VitaButtons.None, Second / 4);
        Assert.True(power.Suspended);
        // the next press wakes it
        power.OnHostButtons(VitaButtons.PowerButton, Second / 2);
        power.OnHostButtons(VitaButtons.None, 3 * Second / 4);
        Assert.False(power.Suspended);
        // a hold past the 4 s the kernel turns the system off at: the session ends
        for (long at = Second; at <= 7 * Second; at += Second / 2)
        {
            power.OnHostButtons(VitaButtons.PowerButton, at);
        }

        power.OnHostButtons(VitaButtons.None, 8 * Second);
        Assert.False(power.Suspended);
        Assert.True(poweredOff);
    }

    [Fact]
    public void WithTheShellTheHostPowerKeyReachesTheSystem()
    {
        SystemPower power = _harness.Emu.Vita.Power;
        power.ShellRunning = () => true;
        power.Modes.PowerSwMode = 4; // the shell's mode: a press turns the display off
        power.OnHostButtons(VitaButtons.PowerButton, 0);
        power.OnHostButtons(VitaButtons.None, 250_000);
        Assert.False(power.DisplayOn);
        power.OnHostButtons(VitaButtons.PowerButton, 2_000_000);
        power.OnHostButtons(VitaButtons.None, 2_100_000);
        Assert.True(power.DisplayOn);
    }

    /// <summary>The shell's mute (both volume buttons held over 0.8 s: shell.self FUN_8114547a calls
    /// sceAVConfigMuteOn) silences the output: SceAVConfig 3.74 (0x8100211c) sends the worker event 4, which sets its
    /// muted flag (DAT_81007100) and mutes the codec; sceAVConfigGetVolCtrlEnable returns that flag as its 2nd value (the
    /// shell's bar shows the mute from it); the shell's next press sets the same volume again
    /// (sceAVConfigSetSystemVol), which brings the sound back. Before, the mute was only counted: the game kept playing.</summary>
    [Fact]
    public void TheShellsMuteSilencesTheOutputUntilTheNextVolumeSet()
    {
        ShellAndApplication();
        VshBridge bridge = _harness.Module<VshBridge>();
        Assert.Equal(0, Call(bridge, "sceAVConfigSetSystemVol", 20, 0, 0));
        Assert.True(_harness.Emu.Vita.SystemVolumeGain > 0f);
        Assert.Equal(0, Call(bridge, "sceAVConfigMuteOn"));
        Assert.Equal(0f, _harness.Emu.Vita.SystemVolumeGain);
        uint values = _harness.Alloc(12);
        Assert.Equal(0, Call(bridge, "sceAVConfigGetVolCtrlEnable", new Ptr<int>(values), new Ptr<int>(values + 4)));
        Assert.Equal(1u, GuestMemory.R32(values + 4));
        // the shell's press while muted: the same volume again, the sound back
        Assert.Equal(0, Call(bridge, "sceAVConfigSetSystemVol", 20, 0, 0));
        Assert.True(_harness.Emu.Vita.SystemVolumeGain > 0f);
        Assert.Equal(0, Call(bridge, "sceAVConfigGetVolCtrlEnable", new Ptr<int>(values), new Ptr<int>(values + 4)));
        Assert.Equal(0u, GuestMemory.R32(values + 4));
    }

    [Fact]
    public void ASaveStateKeepsTheMute()
    {
        VitaSystem vita = _harness.Emu.Vita;
        vita.SetSystemVolume(20, "the test");
        vita.OnVolumeKey(VolumeKeyAction.Mute);
        Assert.Equal(0f, vita.SystemVolumeGain);
        var writer = new VitaSharp.Core.SaveState.SnapshotWriter();
        vita.SaveSystemVolume(writer);
        var loaded = new VitaSystem();
        loaded.LoadSystemVolume(writer.Data.ToArray());
        Assert.True(loaded.SystemMuted);
        Assert.Equal(0f, loaded.SystemVolumeGain);
        Assert.Equal(20, loaded.SystemVolume);
        // a state of a build before the mute was kept (volume and start only): not muted
        var older = new VitaSharp.Core.SaveState.SnapshotWriter();
        older.Write(12);
        older.Write(20);
        loaded.LoadSystemVolume(older.Data.ToArray());
        Assert.False(loaded.SystemMuted);
        Assert.Equal(12, loaded.SystemVolume);
        Assert.True(loaded.SystemVolumeGain > 0f);
    }

    [Fact]
    public void TheVolumeKeyOfTheShellStepsTheSystemVolume()
    {
        ShellAndApplication();
        VshBridge bridge = _harness.Module<VshBridge>();
        Assert.Equal(0, Call(bridge, "sceAVConfigSetSystemVol", 20, 0, 0));
        Assert.Equal(0, Call(bridge, "sceAVConfigSendVolKey", 1));
        Assert.Equal(21, _harness.Emu.Vita.SystemVolume);
        Assert.Equal(0, Call(bridge, "sceAVConfigSendVolKey", 2));
        Assert.Equal(0, Call(bridge, "sceAVConfigSendVolKey", 2));
        Assert.Equal(19, _harness.Emu.Vita.SystemVolume);
    }

    [Fact]
    public void TheAudioOutputFollowsTheSystemVolume()
    {
        var device = new FirstSampleAudio();
        _harness.Emu.Host.Audio = device;
        Audio audio = _harness.Module<Audio>();
        int port = 0;
        _harness.OnGuest(_ => port = Call(audio, "sceAudioOutOpenPort", 0, Grain, 48000, 1));
        Assert.True(port > 0);
        uint buffer = _harness.Alloc(Grain * 4);
        GuestMemory.Span<short>(buffer, Grain * 2).Fill(10000);

        // no system volume set (a game booted without the shell): the samples as the game wrote them
        _harness.OnGuest(_ => Assert.Equal(Grain, Call(audio, "sceAudioOutOutput", port, buffer)));
        // the shell starts at 20: the same level
        _harness.Emu.Vita.SetSystemVolume(20, "the test");
        _harness.OnGuest(_ => Assert.Equal(Grain, Call(audio, "sceAudioOutOutput", port, buffer)));
        // VOL- to 15: 10 codec steps lower
        _harness.Emu.Vita.SetSystemVolume(15, "the test");
        _harness.OnGuest(_ => Assert.Equal(Grain, Call(audio, "sceAudioOutOutput", port, buffer)));
        // volume 0: silence
        _harness.Emu.Vita.SetSystemVolume(0, "the test");
        _harness.OnGuest(_ => Assert.Equal(Grain, Call(audio, "sceAudioOutOutput", port, buffer)));

        Assert.Equal([(short)10000, (short)10000, (short)3162, (short)0], device.FirstSamples);
    }
}
