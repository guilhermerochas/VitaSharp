using System.Reflection;
using VitaSharp.Core;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Hle;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Host;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Loader.Self;
using VitaSharp.Core.Memory;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The display off as FW 3.74 does it: the shell sets the power switch mode 4, ScePower turns the panel off on a short
/// POWER press (0x81001C4C, 0x8100644C) and the shell answers with sceAppMgrSetPowerSaveMode(1, 1) (appmgr 0x81009A78).
/// Before this, the mode was ignored and POWER with the shell running did nothing.
/// </summary>
[Collection("guest")]
public sealed class DisplayOffTests(GuestMemoryFixture fixture) : IDisposable
{
    private const long Second = 1_000_000;
    private const int MusicPriority = 0x80;

    private sealed class HeldInput : IInputBackend
    {
        public VitaButtons Buttons;
        public byte LeftX = 128;
        public TouchPoint[] Touches = [];

        public ControllerState GetController(int port) => new() { Buttons = Buttons, Lx = LeftX, Ly = 128, Rx = 128, Ry = 128 };

        public IReadOnlyList<TouchPoint> GetTouches(bool back) => back ? [] : Touches;
    }

    private sealed class Screen : IGpuBackend
    {
        public readonly List<PresentCommand> Presents = [];

        public long PresentCount => 0;

        public byte[]? ExportDumpState() => null;

        public void Execute(GpuCommand command)
        {
            if (command is PresentCommand present)
            {
                lock (Presents)
                {
                    Presents.Add(present);
                }
            }
        }

        public void Dispose()
        {
        }
    }

    private readonly HleHarness _harness = new(fixture, "display-off");
    private readonly HeldInput _input = new();
    private Emulator? _application;
    private long _nowUs;

    private Emulator Shell => _harness.Emu;

    private SystemPower Power => Shell.Vita.Power;

    public void Dispose()
    {
        Power.Resume(); // never leave the (static) emulation paused for the next test
        _application?.Dispose();
        _harness.Dispose();
    }

    /// <summary>The harness process is the shell, playing music, with an application in front; the power switch mode is
    /// the shell's. Returns the shell's power callback with nothing pending.</summary>
    private Callback StartShell(uint mode = 4)
    {
        Shell.Host.Input = _input;
        Shell.IsShell = true;
        Shell.IsSystemProgram = true;
        Shell.Running = true;
        byte[] capability = new byte[ProgramAccess.CapabilitySize];
        capability[0] = 0x40;
        Shell.Access = new ProgramAccess(0x2800000000000025UL, capability, false);
        Shell.BgmPriority = MusicPriority;
        ConstructorInfo constructor = typeof(Emulator).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)
            .Single(c => c.GetParameters().Length == 2 && c.GetParameters()[0].ParameterType == typeof(Emulator));
        _application = (Emulator)constructor.Invoke([Shell, null]);
        Shell.Vita.SetForeground(_application);

        int uid = 0;
        ThreadMgr threadmgr = _harness.Module<ThreadMgr>();
        _harness.OnGuest(_ => uid = Call(threadmgr, "sceKernelCreateCallback", "SceShellPower", 0u, 0x81000001u, 0u));
        Assert.Equal(0, Call(_harness.Module<SystemMisc>(), "scePowerRegisterCallback", uid));
        Assert.Equal(0, Call(_harness.Module<VshBridge>(), "vshPowerSetPowerSwMode", mode));
        Callback callback = Shell.Kernel.Objects.Get<Callback>(uid)!;
        callback.NotifyCount = 0;
        return callback;
    }

    /// <summary>Holds <paramref name="buttons"/> and releases them; returns every event the callback was told.</summary>
    private uint Press(Callback callback, VitaButtons buttons, long heldUs = Second / 10)
    {
        uint events = 0;
        foreach ((VitaButtons down, long atUs) in new[] { (buttons, 0L), (buttons, heldUs), (VitaButtons.None, heldUs + 1) })
        {
            Power.OnButtons(down, _nowUs + atUs);
            if (callback.NotifyCount > 0)
            {
                events |= (uint)callback.NotifyArg & ~PowerEvents.BatteryOnline;
                callback.NotifyCount = 0;
            }
        }

        _nowUs += 10 * Second;
        return events;
    }

    private int SetPowerSave(int enable, int suspendApplication) =>
        Call(_harness.Module<AppMgrShell>(), "sceAppMgrSetPowerSaveMode", enable, suspendApplication);

    [Theory]
    [InlineData(VitaButtons.PowerButton)]
    [InlineData(VitaButtons.PsButton)]
    public void APressTurnsTheDisplayOffAndTheNextOneOnlyTurnsItOn(VitaButtons waking)
    {
        Callback callback = StartShell();

        // one notification with both: the shell tells a press from an idle timeout by it
        Assert.Equal(PowerEvents.AppSuspend | PowerEvents.ButtonPowerPress, Press(callback, VitaButtons.PowerButton));
        Assert.False(Power.DisplayOn);
        Assert.False(Power.Suspended);

        Assert.Equal(PowerEvents.AppResuming, Press(callback, waking));
        Assert.True(Power.DisplayOn);

        // the press after that is an ordinary one again
        Assert.Equal(PowerEvents.ButtonPsPress, Press(callback, VitaButtons.PsButton));
    }

    [Theory]
    [InlineData(VitaButtons.PowerButton, 2 * Second, PowerEvents.ButtonPowerHold)]
    [InlineData(VitaButtons.PsButton, Second, PowerEvents.ButtonPsHold)]
    public void AWakingPressHeldOnIsAHold(VitaButtons waking, long heldUs, uint hold)
    {
        Callback callback = StartShell();
        Press(callback, VitaButtons.PowerButton);
        Assert.Equal(PowerEvents.AppResuming | hold, Press(callback, waking, heldUs));
    }

    [Theory]
    [InlineData(2u, true)]
    [InlineData(0u, false)]
    public void TheOtherModesSuspendOrOnlyNotify(uint mode, bool suspends)
    {
        Callback callback = StartShell(mode);
        Press(callback, VitaButtons.PowerButton);
        Assert.True(Power.DisplayOn);
        Assert.Equal(suspends, Power.Suspended);
    }

    [Fact]
    public void TheMusicGoesOnAndTheApplicationInFrontWaits()
    {
        Callback callback = StartShell();
        Press(callback, VitaButtons.PowerButton);
        Assert.False(Power.DisplayOn);
        Assert.Equal(0, SetPowerSave(1, 1)); // the shell's answer
        Assert.True(_application!.Suspended);
        Assert.True(_application.IsForeground);

        Assert.False(Shell.Suspended);
        Assert.False(EmulationPause.IsPaused);
        Assert.Same(Shell, Shell.Vita.BgmHolder(out int priority));
        Assert.Equal(MusicPriority, priority);
        Assert.False(Shell.Vita.BgmMuted(Shell));
        Assert.Contains("display off (by the POWER button); power save mode on, the application in front suspended", Power.CaptureLine());

        Press(callback, VitaButtons.PowerButton);
        Assert.True(_application.Suspended); // until the shell's screen lock is left
        Assert.Equal(0, SetPowerSave(0, 0));
        Assert.False(_application.Suspended);
    }

    [Fact]
    public void AnIdleTimeoutLeavesTheApplicationRunningAndOnlyTheShellMayAsk()
    {
        StartShell();
        Assert.Equal(0, SetPowerSave(1, 0));
        Assert.False(_application!.Suspended);
        Shell.IsShell = false;
        Assert.Equal(unchecked((int)0x8080201C), SetPowerSave(1, 1));
        Assert.False(_application.Suspended);
    }

    private const int AutoSuspend = 60;

    /// <summary>Guest time passes and the system's button thread looks at the player's input and the idle timers.</summary>
    private void Wait(ControlledGuestClock clock, long seconds)
    {
        clock.Advance(seconds * Second);
        Power.OnInput(_input);
        Power.CheckIdle();
    }

    private void SetIdle(int seconds) =>
        Assert.Equal(0, Call(_harness.Module<VshBridge>(), "sceAVConfigSetAutoSuspend", seconds));

    [Fact]
    public void InactivityTurnsTheDisplayOffAndThenGoesToStandby()
    {
        using var clock = ControlledGuestClock.Stop();
        Callback callback = StartShell();
        SetIdle(AutoSuspend);
        Assert.Contains("idle: display off in 60 s of 60 s", Power.CaptureLine());
        Wait(clock, AutoSuspend - 1);
        Assert.True(Power.DisplayOn);

        // the display alone, without a press: what the shell tells an idle timeout by
        Wait(clock, 1);
        Assert.False(Power.DisplayOn);
        Assert.Equal(PowerEvents.AppSuspend, (uint)callback.NotifyArg & ~PowerEvents.BatteryOnline);
        Assert.False(Power.Suspended);
        Assert.Contains("display off (by inactivity)", Power.CaptureLine());

        // the buttons are dead now: only POWER and PS bring the display back
        Wait(clock, 14);
        Assert.False(Power.Suspended);
        Wait(clock, 1);
        Assert.True(Power.Suspended);

        Press(callback, VitaButtons.PowerButton);
        Assert.False(Power.Suspended);
        Assert.True(Power.DisplayOn);
        using var resumed = ControlledGuestClock.Stop(); // the emulation runs again, its clock too
        Wait(resumed, AutoSuspend - 1);
        Assert.True(Power.DisplayOn);
    }

    [Theory]
    [InlineData(0u, true, true)]
    [InlineData(5u, true, true)] // the Videos application, while one plays
    [InlineData(4u, true, false)]
    [InlineData(1u, false, true)] // music: the display goes off and the system runs on
    [InlineData(2u, false, false)]
    public void AProgramsTicksKeepWhatTheyName(uint type, bool display, bool running)
    {
        using var clock = ControlledGuestClock.Stop();
        StartShell();
        SetIdle(AutoSuspend);
        for (int i = 0; i < 10; i++)
        {
            Wait(clock, AutoSuspend / 2);
            Assert.Equal(0, Call(_harness.Module<ProcessMgr>(), "sceKernelPowerTick", type));
        }

        Assert.Equal(display, Power.DisplayOn);
        Assert.Equal(running, !Power.Suspended);
    }

    /// <summary>Who lets the standby go: the program, its end, or (never) the player back at the screen.</summary>
    [Theory]
    [InlineData("unlock", true)]
    [InlineData("end", true)]
    [InlineData("player", false)]
    public void APowerLockHoldsTheStandbyAndNotTheDisplay(string release, bool suspends)
    {
        using var clock = ControlledGuestClock.Stop();
        Callback callback = StartShell();
        SetIdle(AutoSuspend);
        ProcessMgr installer = _application!.Hle.Modules.OfType<ProcessMgr>().Single();
        Assert.Equal(0, Call(installer, "sceKernelPowerLock", 0u));
        Assert.Equal(0, Call(installer, "sceKernelPowerLock", 0u));
        Wait(clock, AutoSuspend);
        Assert.False(Power.DisplayOn);
        Wait(clock, 15);
        Wait(clock, 100 * AutoSuspend);
        Assert.False(Power.Suspended);
        Assert.Contains("standby waits for the power locks of", Power.CaptureLine());

        // one of the two: still held
        Assert.Equal(0, Call(installer, "sceKernelPowerUnlock", 0u));
        Wait(clock, 1);
        Assert.False(Power.Suspended);

        if (release == "end")
        {
            _application.Terminate("the test");
        }
        else
        {
            if (release == "player")
            {
                Press(callback, VitaButtons.PowerButton);
            }

            Assert.Equal(0, Call(installer, "sceKernelPowerUnlock", 0u));
        }

        // asked for while it was locked: at once, without another wait
        Wait(clock, 0);
        Assert.Equal(suspends, Power.Suspended);
    }

    [Fact]
    public void AKernelPowerLockHoldsTheStandbyToo()
    {
        StartShell();
        SystemServicesVsh services = _harness.Module<SystemServicesVsh>();
        Assert.Equal(0, Call(services, "SuspendPowerLock", 0u));
        Assert.Equal(0, Call(_harness.Module<SystemMisc>(), "scePowerRequestSuspend"));
        Power.CheckIdle();
        Assert.False(Power.Suspended);
        Assert.Equal(0, Call(services, "SuspendPowerUnlock", 0u));
        Power.CheckIdle();
        Assert.True(Power.Suspended);
    }

    [Theory]
    [InlineData(VitaButtons.Cross, 128, false, true)]
    [InlineData(VitaButtons.None, 255, false, true)]
    [InlineData(VitaButtons.None, 128, true, true)]
    [InlineData(VitaButtons.None, 135, false, false)] // a controller at rest
    public void ThePlayersInputIsActivity(VitaButtons buttons, byte leftX, bool touch, bool active)
    {
        using var clock = ControlledGuestClock.Stop();
        StartShell();
        SetIdle(AutoSuspend);
        _input.Buttons = buttons;
        _input.LeftX = leftX;
        _input.Touches = touch ? [new TouchPoint(0, 0.5f, 0.5f)] : [];
        for (int i = 0; i < 3; i++)
        {
            Wait(clock, AutoSuspend / 2);
        }

        Assert.Equal(active, Power.DisplayOn);
    }

    [Fact]
    public void WithoutTheShellNothingGoesOffHoweverLongTheGameIsLeftAlone()
    {
        using var clock = ControlledGuestClock.Stop();
        StartShell(mode: 2); // the kernel's own, what a game started directly has
        SetIdle(AutoSuspend);
        Wait(clock, 100 * AutoSuspend);
        Assert.True(Power.DisplayOn);
        Assert.False(Power.Suspended);

        // none of that time counts once the shell takes over
        Assert.Equal(0, Call(_harness.Module<VshBridge>(), "vshPowerSetPowerSwMode", 4u));
        Wait(clock, AutoSuspend - 1);
        Assert.True(Power.DisplayOn);
        Wait(clock, 1);
        Assert.False(Power.DisplayOn);
    }

    [Theory]
    [InlineData(300, 300)]
    [InlineData(0, 0)]
    public void TheShellStartsFromTheUsersChoiceInSettings(int chosen, int displayOff)
    {
        using var clock = ControlledGuestClock.Stop();
        StartShell();
        VshBridge vsh = _harness.Module<VshBridge>();
        var registry = VitaSharp.Core.Firmware.Registry.For(Shell.Options.FsRoot);
        registry.Define("/CONFIG/POWER_SAVING/suspend_interval", VitaSharp.Core.Firmware.Registry.KeyType.Int, 4);
        Assert.True(registry.SetInt("/CONFIG/POWER_SAVING", "suspend_interval", chosen));
        Assert.Equal(0, Call(vsh, "sceAVConfigSetAutoSuspend2", 600));
        Assert.Equal(0, Call(vsh, "sceAVConfigClearAutoSuspend2"));
        if (displayOff == 0)
        {
            Wait(clock, 100_000);
            Assert.True(Power.DisplayOn);
            return;
        }

        Wait(clock, displayOff - 1);
        Assert.True(Power.DisplayOn);
        Wait(clock, 1);
        Assert.False(Power.DisplayOn);
        Shell.IsSystemProgram = false;
        Assert.Equal(unchecked((int)0x80010058), Call(vsh, "sceAVConfigClearAutoSuspend2"));
    }

    [Fact]
    public void NobodyReadsTheButtonsWhileTheDisplayIsOff()
    {
        Callback callback = StartShell();
        Shell.Vita.SetForeground(Shell);
        _input.Buttons = VitaButtons.Cross;
        Assert.Equal((uint)VitaButtons.Cross, ReadButtons());
        Press(callback, VitaButtons.PowerButton);
        Assert.Equal(0u, ReadButtons());
        Press(callback, VitaButtons.PowerButton);
        Assert.Equal((uint)VitaButtons.Cross, ReadButtons());
    }

    private uint ReadButtons()
    {
        uint data = _harness.Alloc(0x40);
        Call(_harness.Module<Ctrl>(), "sceCtrlPeekBufferPositiveExt2", 0, data, 1u);
        return GuestMemory.R32(data + 8);
    }

    [Fact]
    public void OnlySystemProgramsTurnTheDisplayOff()
    {
        StartShell();
        SystemMisc power = _harness.Module<SystemMisc>();
        ProgramAccess system = Shell.Access;
        Shell.Access = new ProgramAccess(0x210000101CC404D8UL, new byte[ProgramAccess.CapabilitySize], false);
        Assert.Equal(0, Call(power, "scePowerRequestDisplayOff"));
        Assert.True(Power.DisplayOn);
        Shell.Access = system;
        Assert.Equal(0, Call(power, "scePowerRequestDisplayOff"));
        Assert.False(Power.DisplayOn);
        Assert.Equal(0, Call(power, "scePowerRequestDisplayOn"));
        Assert.True(Power.DisplayOn);
    }

    [Fact]
    public void TheShellsScreenLockShowsOverASuspendedGame()
    {
        StartShell();
        var screen = new Screen();
        Shell.Gpu.Backend = screen;
        try
        {
            uint pixels = _harness.Alloc(64 * 64 * 4);
            uint frame = FrameBuffer(pixels);
            Display display = _harness.Module<Display>();
            Assert.Equal(0, SetPowerSave(1, 1));
            _harness.OnGuest(_ => Call(display, "sceDisplaySetFrameBuf", frame, 1u));
            Assert.Equal(0, SetPowerSave(0, 0));
            _harness.OnGuest(_ => Call(display, "sceDisplaySetFrameBuf", frame, 1u)); // the game's frames are the picture again
            Shell.Gpu.WaitFor(Shell.Gpu.Submitted);
            Assert.Equal([pixels], screen.Presents.Select(p => p.Frame.Address));
        }
        finally
        {
            Shell.Gpu.Backend = null;
        }
    }

    private uint FrameBuffer(uint pixels)
    {
        uint frame = _harness.Alloc(0x20);
        uint[] words = [0x18, pixels, 64, 0, 64, 64];
        for (uint i = 0; i < words.Length; i++)
        {
            GuestMemory.W32(frame + i * 4, words[i]);
        }

        return frame;
    }

    [Fact]
    public void TheScreenIsDarkWhileTheDisplayIsOffAndShowsTheSameFrameAfter()
    {
        Callback callback = StartShell();
        Shell.Vita.SetForeground(Shell);
        var screen = new Screen();
        Shell.Gpu.Backend = screen;
        try
        {
            uint pixels = _harness.Alloc(64 * 64 * 4);
            uint frame = FrameBuffer(pixels);
            Display display = _harness.Module<Display>();
            _harness.OnGuest(_ => Call(display, "sceDisplaySetFrameBuf", frame, 1u));
            Press(callback, VitaButtons.PowerButton);
            _harness.OnGuest(_ => Call(display, "sceDisplaySetFrameBuf", frame, 1u));
            Press(callback, VitaButtons.PowerButton);
            Shell.Gpu.WaitFor(Shell.Gpu.Submitted);
            // lit, dark when the display goes off, dark for the flip while it is off, lit again without a new flip
            Assert.Equal([pixels, 0u, 0u, pixels], screen.Presents.Select(p => p.Frame.Address));
        }
        finally
        {
            Shell.Gpu.Backend = null;
        }
    }
}
