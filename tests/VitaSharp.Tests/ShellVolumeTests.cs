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
    public void TheSystemVolumeSetsTheOutputGainAndWithoutOneTheOutputKeepsItsLevel()
    {
        VitaSystem vita = _harness.Emu.Vita;
        Assert.Equal(-1, vita.SystemVolume);
        Assert.Equal(1f, vita.SystemVolumeGain);

        ShellAndApplication();
        Assert.Equal(0, Call(_harness.Module<VshBridge>(), "sceAVConfigSetSystemVol", 15, 0, 0));
        Assert.Equal(15, vita.SystemVolume);
        // SceCodec 3.74's table: volume 15 is 30 steps below volume 30 (-30 dB)
        Assert.Equal(0.0316f, vita.SystemVolumeGain, 4);

        Assert.Equal(1f, VitaSystem.GainOfSystemVolume(30));
        Assert.Equal(0f, VitaSystem.GainOfSystemVolume(0));
        Assert.Equal(0.1f, VitaSystem.GainOfSystemVolume(20), 4);
        for (int volume = 1; volume < 30; volume++)
        {
            Assert.True(VitaSystem.GainOfSystemVolume(volume + 1) > VitaSystem.GainOfSystemVolume(volume));
        }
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
        // the shell set the volume to 15 of 30: -30 dB
        _harness.Emu.Vita.SetSystemVolume(15, "the test");
        _harness.OnGuest(_ => Assert.Equal(Grain, Call(audio, "sceAudioOutOutput", port, buffer)));
        // volume 0: silence
        _harness.Emu.Vita.SetSystemVolume(0, "the test");
        _harness.OnGuest(_ => Assert.Equal(Grain, Call(audio, "sceAudioOutOutput", port, buffer)));

        Assert.Equal([(short)10000, (short)316, (short)0], device.FirstSamples);
    }
}
