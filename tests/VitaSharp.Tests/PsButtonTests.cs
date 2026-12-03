using System.Reflection;
using VitaSharp.Core;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Host;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Loader.Self;
using VitaSharp.Core.SaveState;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The PS button as ScePower 3.74 hands it to the shell: its button thread notifies the power callbacks with PS_PRESS,
/// PS_HOLD, PS+START or PS+POWER, and the shell's callback picks the LiveArea, the page index or the quick menu. Before
/// this, only shell event 0x10 for the application in front was posted: with the shell itself in front (an
/// application's LiveArea) the button did nothing.
/// </summary>
[Collection("guest")]
public sealed class PsButtonTests(GuestMemoryFixture fixture) : IDisposable
{
    private const long Second = 1_000_000;

    private sealed class ScriptedInput : IInputBackend
    {
        public ControllerState Pad = ControllerState.Neutral;
        public ControllerState GetController(int port) => Pad;
        public IReadOnlyList<TouchPoint> GetTouches(bool back) => [];
    }

    private readonly HleHarness _harness = new(fixture, "ps-button");
    private readonly ScriptedInput _input = new();
    private Emulator? _application;
    private long _nowUs;

    private SystemPower Power => _harness.Emu.Vita.Power;

    public void Dispose()
    {
        _application?.Dispose();
        _harness.Dispose();
    }

    /// <summary>The harness process is the shell, a system program; an application of the same system is in front.</summary>
    private Emulator ShellAndApplication()
    {
        Emulator shell = _harness.Emu;
        shell.Host.Input = _input;
        shell.IsShell = true;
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

    /// <summary>The shell's power callback (shell.self "SceShellPower"), registered and with nothing pending.</summary>
    private Callback RegisterShellCallback()
    {
        int uid = 0;
        ThreadMgr threadmgr = _harness.Module<ThreadMgr>();
        _harness.OnGuest(_ => uid = Call(threadmgr, "sceKernelCreateCallback", "SceShellPower", 0u, 0x81000001u, 0u));
        Assert.Equal(0, Call(_harness.Module<SystemMisc>(), "scePowerRegisterCallback", uid));
        Callback callback = _harness.Emu.Kernel.Objects.Get<Callback>(uid)!;
        callback.NotifyCount = 0;
        return callback;
    }

    /// <summary>Holds <paramref name="buttons"/> for <paramref name="heldUs"/> and releases them, seen by the button
    /// thread and by the shell's controller reads, as a host does. Returns the events the callback was told.</summary>
    private uint Press(Callback callback, VitaButtons buttons, long heldUs = Second / 10)
    {
        uint events = 0;
        foreach ((VitaButtons down, long atUs) in new[] { (buttons, 0L), (buttons, heldUs), (VitaButtons.None, heldUs + 1) })
        {
            _input.Pad = new ControllerState { Buttons = down, Lx = 128, Ly = 128, Rx = 128, Ry = 128 };
            Power.OnButtons(down, _nowUs + atUs);
            Call(_harness.Module<Ctrl>(), "sceCtrlPeekBufferPositiveExt2", 0, _harness.Alloc(32), 1u);
            if (callback.NotifyCount > 0)
            {
                events |= (uint)callback.NotifyArg & ~PowerEvents.BatteryOnline;
                callback.NotifyCount = 0;
            }
        }

        _nowUs += 10 * Second;
        return events;
    }

    [Fact]
    public void ThePressReachesTheShellOverAnApplicationAndOnItsLiveArea()
    {
        ShellAndApplication();
        Callback callback = RegisterShellCallback();

        // over the application: the shell shows its LiveArea, from this event alone
        Assert.Equal(PowerEvents.ButtonPsPress, Press(callback, VitaButtons.PsButton));
        Assert.Null(_harness.Emu.Vita.TakeShellEvent());

        // on the LiveArea the shell is in front: the same event opens the index of open pages
        _harness.Emu.Vita.SetForeground(_harness.Emu);
        Assert.Equal(PowerEvents.ButtonPsPress, Press(callback, VitaButtons.PsButton));
        Assert.Null(_harness.Emu.Vita.TakeShellEvent());
    }

    [Theory]
    [InlineData(VitaButtons.PsButton, Second - 1, PowerEvents.ButtonPsPress)]
    [InlineData(VitaButtons.PsButton, Second, PowerEvents.ButtonPsHold)]
    [InlineData(VitaButtons.PsButton | VitaButtons.Start, Second / 10, PowerEvents.ButtonPsStartPress)]
    [InlineData(VitaButtons.PsButton | VitaButtons.PowerButton, Second / 10, PowerEvents.ButtonPsPowerPress)]
    [InlineData(VitaButtons.PsButton | VitaButtons.Start, 3 * Second, PowerEvents.ButtonPsStartPress)]
    public void EachUseOfTheButtonIsOneEvent(VitaButtons buttons, long heldUs, uint expected)
    {
        ShellAndApplication();
        Callback callback = RegisterShellCallback();
        Assert.Equal(expected, Press(callback, buttons, heldUs));
        Assert.Equal(PowerEvents.ButtonPsPress, Press(callback, VitaButtons.PsButton)); // the next press is its own
    }

    [Fact]
    public void ThePushTimeIsTheShells()
    {
        ShellAndApplication();
        Callback callback = RegisterShellCallback();
        _harness.Emu.IsSystemProgram = true;
        Assert.Equal(0, Call(_harness.Module<VshBridge>(), "vshPowerSetPsButtonPushTime", 3_000_000));
        Assert.Equal(PowerEvents.ButtonPsPress, Press(callback, VitaButtons.PsButton, 2 * Second));
        Assert.Equal(PowerEvents.ButtonPsHold, Press(callback, VitaButtons.PsButton, 3 * Second));
    }

    /// <summary>A shell with no power callback (a save state of a build that did not keep them) still gets the LiveArea
    /// of the application in front.</summary>
    [Fact]
    public void AShellWithoutACallbackIsAskedForTheLiveArea()
    {
        Emulator application = ShellAndApplication();
        Press(new Callback(), VitaButtons.PsButton);
        byte[] shellEvent = Assert.IsType<byte[]>(_harness.Emu.Vita.TakeShellEvent());
        Assert.Equal(ShellEvents.ShowLiveArea, BitConverter.ToInt32(shellEvent, 0));
        Assert.Equal(application.AppId, BitConverter.ToInt32(shellEvent, 4));
    }

    [Fact]
    public void AShellBroughtUpFromASaveStateKeepsItsButtons()
    {
        ShellAndApplication();
        Callback callback = RegisterShellCallback();
        ISnapshotState services = _harness.Module<SystemMisc>();
        var writer = new SnapshotWriter();
        services.SaveState(writer);

        Power.Callbacks.RemoveProcess(_harness.Emu); // a fresh session: nothing registered
        Assert.Equal(0u, Press(callback, VitaButtons.PsButton));
        services.LoadState(new SnapshotReader(writer.Data.ToArray()));
        Assert.Equal(PowerEvents.ButtonPsPress, Press(callback, VitaButtons.PsButton));
    }
}
