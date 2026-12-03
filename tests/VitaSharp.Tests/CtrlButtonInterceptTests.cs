using System.Reflection;
using VitaSharp.Core;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Host;
using VitaSharp.Core.Memory;
using Xunit;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The system keyboard (IME) over an application, as SceCtrl 3.74 routes the buttons: libpaf's IME client calls
/// sceCtrlSetButtonIntercept(1) in the application when it opens the keyboard session and 0 when it closes it; the
/// driver hands the shell the raw buttons while the application reads only SCE_CTRL_INTERCEPTED (0x10000); a change
/// asked while a button is down waits until every button is released. Without it the shell's ime_plugin never saw the
/// Circle that closes the keyboard unless a full-panel touch region of the shell happened to be active.
/// </summary>
[Collection("guest")]
public sealed class CtrlButtonInterceptTests(GuestMemoryFixture fixture) : IDisposable
{
    private const int CtrlInvalidArg = unchecked((int)0x80340001);
    private const uint Intercepted = 0x10000;
    private const uint Circle = (uint)VitaButtons.Circle;
    private const uint Cross = (uint)VitaButtons.Cross;

    private sealed class ScriptedInput : IInputBackend
    {
        public ControllerState Pad = ControllerState.Neutral;
        public ControllerState GetController(int port) => Pad;
        public IReadOnlyList<TouchPoint> GetTouches(bool back) => [];
    }

    private readonly HleHarness _harness = new(fixture, "ctrl-intercept");
    private readonly ScriptedInput _input = new();
    private Emulator? _application;

    public void Dispose()
    {
        _application?.Dispose();
        _harness.Dispose();
    }

    /// <summary>The harness process is the shell; a second process of the same system is the application in front.</summary>
    private (Ctrl Shell, Ctrl Application) ShellAndApplication()
    {
        _harness.Emu.Host.Input = _input;
        _harness.Emu.IsShell = true;
        ConstructorInfo constructor = typeof(Emulator).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)
            .Single(c => c.GetParameters().Length == 2 && c.GetParameters()[0].ParameterType == typeof(Emulator));
        _application = (Emulator)constructor.Invoke([_harness.Emu, null]);
        _harness.Emu.Vita.SetForeground(_application);
        Assert.False(_application.IsShell);
        Assert.True(_application.IsForeground);
        Assert.False(_harness.Emu.IsForeground);
        return (_harness.Module<Ctrl>(), _application.Hle.Modules.OfType<Ctrl>().Single());
    }

    private void Press(uint buttons) => _input.Pad = new ControllerState { Buttons = (VitaButtons)buttons, Lx = 128, Ly = 128, Rx = 128, Ry = 128 };

    /// <summary>The buttons word one sceCtrlPeekBufferPositiveExt2 of <paramref name="ctrl"/> reads (the call libpaf uses).</summary>
    private uint Read(Ctrl ctrl)
    {
        uint buffer = _harness.Alloc(32);
        Assert.Equal(1, Call(ctrl, "sceCtrlPeekBufferPositiveExt2", 0, buffer, 1u));
        return GuestMemory.R32(buffer + 8);
    }

    private uint Intercept(Ctrl ctrl)
    {
        uint word = _harness.Word(0xFFFFFFFF);
        Assert.Equal(0, Call(ctrl, "sceCtrlGetButtonIntercept", new Ptr<uint>(word)));
        return GuestMemory.R32(word);
    }

    [Fact]
    public void TheShellGetsTheCircleThatClosesTheKeyboardAndTheApplicationNeverSeesIt()
    {
        (Ctrl shell, Ctrl application) = ShellAndApplication();

        // before the keyboard: the application in front reads the buttons, the shell behind it nothing
        Press(Circle);
        Assert.Equal(Circle, Read(application));
        Assert.Equal(0u, Read(shell));

        // the application opens the keyboard with Cross held: the interception waits for the release, the application
        // still sees the held button (with INTERCEPTED), the shell already gets the buttons
        Press(Cross);
        Assert.Equal(0, Call(application, "sceCtrlSetButtonIntercept", 1u));
        Assert.Equal(0u, Intercept(application));
        Assert.Equal(Cross | Intercepted, Read(application));
        Assert.Equal(Cross, Read(shell));

        // released: the interception is on
        Press(0);
        Assert.Equal(Intercepted, Read(application));
        Assert.Equal(1u, Intercept(application));

        // Circle while the keyboard is up: the shell's ime_plugin gets it (no touch region of the shell is active here)
        Press(Circle);
        Assert.Equal(Circle, Read(shell));
        Assert.Equal(Intercepted, Read(application));

        // the keyboard session closes with Circle still held: the application does not see that Circle
        Assert.Equal(0, Call(application, "sceCtrlSetButtonIntercept", 0u));
        Assert.Equal(Intercepted, Read(application));
        Assert.Equal(1u, Intercept(application));

        // released: the application has its buttons back and the shell none
        Press(0);
        Assert.Equal(0u, Read(application));
        Assert.Equal(0u, Intercept(application));
        Press(Circle);
        Assert.Equal(Circle, Read(application));
        Assert.Equal(0u, Read(shell));
    }

    [Fact]
    public void AnInterceptionAskedWithNoButtonDownIsImmediateAndTheSameValueDropsAWaitingChange()
    {
        (Ctrl shell, Ctrl application) = ShellAndApplication();
        Press(0);
        Assert.Equal(0, Call(application, "sceCtrlSetButtonIntercept", 1u));
        Assert.Equal(Intercepted, Read(application)); // the first sample with nothing held applies it
        Press(Square());
        Assert.Equal(Square(), Read(shell));

        // asking for "off" and again for "on" while the button is down leaves the interception on
        Assert.Equal(0, Call(application, "sceCtrlSetButtonIntercept", 0u));
        Assert.Equal(0, Call(application, "sceCtrlSetButtonIntercept", 1u));
        Press(0);
        Assert.Equal(Intercepted, Read(application));
        Assert.Equal(1u, Intercept(application));
    }

    [Fact]
    public void ABackgroundProcessChangesItsInterceptionAtOnce()
    {
        (Ctrl shell, Ctrl _) = ShellAndApplication();
        Press(Circle);
        Assert.Equal(0, Call(shell, "sceCtrlSetButtonIntercept", 1u)); // the shell is not the process in front
        Assert.Equal(1u, Intercept(shell));
        Assert.Equal(0, Call(shell, "sceCtrlSetButtonIntercept", 0u));
        Assert.Equal(0u, Intercept(shell));
    }

    [Fact]
    public void InvalidArgumentsAreRefused()
    {
        (Ctrl _, Ctrl application) = ShellAndApplication();
        Assert.Equal(CtrlInvalidArg, Call(application, "sceCtrlSetButtonIntercept", 2u));
        Assert.Equal(CtrlInvalidArg, Call(application, "sceCtrlGetButtonIntercept", new Ptr<uint>(0)));
        Assert.Equal(0u, Intercept(application));
    }

    private static uint Square() => (uint)VitaButtons.Square;
}
