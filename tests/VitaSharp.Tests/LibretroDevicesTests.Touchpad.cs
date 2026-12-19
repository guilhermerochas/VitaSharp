using VitaSharp.Core.Host;
using VitaSharp.Core.Input;
using VitaSharp.HostDevices;
using VitaSharp.Libretro;

namespace VitaSharp.Tests;

/// <summary>The controller's touch pad in the core, with the desktop's rule (<see cref="InputMapper"/>): the fingers come
/// from a made-up controller.</summary>
public sealed unsafe partial class LibretroDevicesTests
{
    private readonly FakeTouchpad _pad = new();

    [Fact]
    public void ThePadsTouchpadTouchesTheFrontPanel()
    {
        HostServices host = LoadWithTouchpad();
        _pad.Touch(0, 0.25f, 0.75f);
        _pad.Touch(1, 1, 0);
        Call("retro_run");
        Assert.Equal([(0.25f, 0.75f), (1f, 0f)], Places(host, false));
        Assert.Empty(Places(host, true));

        _pad.Release(0);
        Call("retro_run");
        Assert.Equal([(1f, 0f)], Places(host, false));
        _pad.Release(1);
        Call("retro_run");
        Assert.Empty(Places(host, false));
    }

    /// <summary>L2: the rear panel. R2, with L2 or not: both.</summary>
    [Theory]
    [InlineData(true, false, false, true)]
    [InlineData(false, true, true, true)]
    [InlineData(true, true, true, true)]
    public void L2AndR2PutTheFingersOnTheOtherPanel(bool l2, bool r2, bool front, bool back)
    {
        HostServices host = LoadWithTouchpad();
        _pad.Touch(0, 0.5f, 0.25f);
        HoldTriggers(l2, r2);
        Call("retro_run");
        (float X, float Y)[] finger = [(0.5f, 0.25f)];
        Assert.Equal(front ? finger : [], Places(host, false));
        Assert.Equal(back ? finger : [], Places(host, true));
    }

    /// <summary>A PS TV's game has L2 and R2: not the one that places a finger, and both again without a finger.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void ATriggerThatPlacesAFingerIsNotTheGames(bool l2, bool r2)
    {
        CoreTouchpad.StartSource = _pad.Start;
        LoadWithPads("pstv");
        VitaButtons held = (l2 ? L2 : 0) | (r2 ? R2 : 0); // as a game has them
        HoldTriggers(l2, r2);
        Hold(0, RetroPadButton.B);
        Call("retro_run");
        Assert.Equal(VitaButtons.Cross | held, Buttons(1));

        _pad.Touch(0, 0.5f, 0.5f);
        Call("retro_run");
        Assert.Equal(VitaButtons.Cross, Buttons(1));
        Assert.Equal((0, 0), (RetroCore.Services!.Input!.GetController(0).L2Pressure, RetroCore.Services.Input.GetController(0).R2Pressure));

        _pad.Release(0);
        Call("retro_run");
        Assert.Equal(VitaButtons.Cross | held, Buttons(1));
    }

    /// <summary>The frontend's pointer keeps its own rule (R2 is the rear panel), next to a finger on the touch pad.</summary>
    [Fact]
    public void ThePointerAndTheTouchpadTouchTogether()
    {
        HostServices host = LoadWithTouchpad();
        Finger(0, -0x7FFF, 0x7FFF);
        _pad.Touch(0, 0.5f, 0.25f);
        Call("retro_run");
        Assert.Equal([(0f, 1f), (0.5f, 0.25f)], Places(host, false));
        Assert.Equal(RetroDeviceApi.DevicePointer, s_lastDevice); // RetroArch's raw input driver needs it last

        HoldTriggers(false, true);
        Call("retro_run");
        Assert.Equal([(0.5f, 0.25f)], Places(host, false));
        Assert.Equal([(0f, 1f), (0.5f, 0.25f)], Places(host, true));

        _pad.Release(0);
        Call("retro_run");
        Assert.Empty(Places(host, false));
        Assert.Equal([(0f, 1f)], Places(host, true));
    }

    /// <summary>With the option off no controller is read; it counts at once, both ways.</summary>
    [Fact]
    public void TheTouchpadIsAnOption()
    {
        Option(CoreOptions.Touchpad, "off");
        HostServices host = LoadWithTouchpad();
        _pad.Touch(0, 0.5f, 0.5f);
        HoldTriggers(true, false);
        Call("retro_run");
        Assert.Equal(0, _pad.Starts);
        Assert.Empty(Places(host, false));
        Assert.Empty(Places(host, true));
        Assert.Contains(LoggedByThisThread(), line => line.Contains("libretro: touchpad: off (option)", StringComparison.Ordinal));
        Assert.StartsWith("off (option)", CoreTouchpad.Describe(), StringComparison.Ordinal);

        ChooseTouchpad("on");
        Assert.Equal((1, false), (_pad.Starts, _pad.IsDisposed));
        Call("retro_run");
        Assert.Single(Places(host, true));

        ChooseTouchpad("off");
        Call("retro_run");
        Assert.True(_pad.IsDisposed);
        Assert.Empty(Places(host, true));

        ChooseTouchpad("on");
        s_optionsChanged = true; // another option
        Call("retro_run");
        Assert.Equal(2, _pad.Starts);
        Call("retro_unload_game");
        Assert.True(_pad.IsDisposed);
    }

    /// <summary>A controller without a touch pad, and a computer where none can be read, change nothing.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WithoutATouchpadNothingChanges(bool hasSource)
    {
        CoreTouchpad.StartSource = hasSource ? _pad.Start : static _ => null;
        _pad.HasTouchpad = false;
        LoadWithPads("pstv");
        HoldTriggers(true, true);
        Finger(0, 0, 0);
        Call("retro_run");
        HostServices host = RetroCore.Services!;
        Assert.Equal(L2, Buttons(1)); // the pointer has R2, as before
        Assert.Empty(Places(host, false));
        Assert.Equal([(0.5f, 0.5f)], Places(host, true));
    }

    /// <summary>An open dialog has the fingers: they press its buttons, and the game gets them only when they touch again.</summary>
    [Fact]
    public void ADialogHasTheFingersOfTheTouchpad()
    {
        HostServices host = LoadWithTouchpad();
        host.MessageDialog!.Open(new MessageDialogRequest("?", [new("OK", 1)]), static _ => { });
        Call("retro_run");
        _pad.Touch(0, 0.5f, 0.5f);
        HoldTriggers(false, true); // both panels
        Call("retro_run");
        Assert.Empty(Places(host, false));
        Assert.Empty(Places(host, true));
        Assert.Contains(LoggedByThisThread(), line => line.Contains("libretro: touchpad: touch at 480, 272 of 960x544 on both panels (R2), a dialog's", StringComparison.Ordinal));
        Assert.EndsWith("1 touches in this game, 1 of them a dialog's", CoreTouchpad.Describe(), StringComparison.Ordinal);
    }

    /// <summary>The log has the first touches and the capture's report how many there were.</summary>
    [Fact]
    public void TheLogHasTheFirstTouchesOfTheTouchpad()
    {
        LoadWithTouchpad();
        for (int touch = 0; touch < CoreTouchpad.LoggedTouches + 2; touch++)
        {
            _pad.Touch(0, 0.5f, 0.5f);
            HoldTriggers(touch == 1, false);
            Call("retro_run");
            Call("retro_run");
            _pad.Release(0);
            Call("retro_run");
        }

        string[] touches = [.. LoggedByThisThread().Where(line => line.Contains("libretro: touchpad: touch at", StringComparison.Ordinal))];
        Assert.Equal(CoreTouchpad.LoggedTouches, touches.Length);
        Assert.EndsWith("touch at 480, 272 of 960x544 on the screen", touches[0].TrimEnd(), StringComparison.Ordinal);
        Assert.EndsWith("on the rear panel (L2)", touches[1].TrimEnd(), StringComparison.Ordinal);
        Assert.Equal($"a made-up controller; {CoreTouchpad.LoggedTouches + 2} touches in this game, 0 of them a dialog's", CoreTouchpad.Describe());
        Assert.Contains("touchpad: a made-up controller; ", CoreCapture.Info(RetroCore.Emulator!), StringComparison.Ordinal);
    }

    /// <summary>From a report of the controller to the game's two panels, with the code that reads real ones.</summary>
    [Fact]
    public void AControllersReportTouchesTheGame()
    {
        using var hid = new FakeHid();
        hid.Plug(FakeHid.Entry(FakeHid.DualShock4));
        CoreTouchpad.StartSource = log => StartOn(hid, log);
        HostServices host = Load();
        FakeHidReader controller = hid.NextReader();
        controller.Send(FakeReport.DualShock4Usb((480, 230), (1440, 690)));
        Call("retro_run");
        Assert.Equal([(0.25f, 0.25f), (0.75f, 0.75f)], Places(host, false));
        Assert.Empty(Places(host, true));

        HoldTriggers(true, false);
        Call("retro_run");
        Assert.Empty(Places(host, false));
        Assert.Equal([(0.25f, 0.25f), (0.75f, 0.75f)], Places(host, true));
        Assert.Equal("DualShock 4: its touch pad is the Vita's screen", hid.NextLine());
        Assert.Contains("touchpad: DualShock 4: its touch pad is the Vita's screen, 1 reports, 2 fingers now; 1 touches in this game", CoreCapture.Info(RetroCore.Emulator!), StringComparison.Ordinal);

        controller.Send(FakeReport.DualShock4Usb(null));
        Call("retro_run");
        Assert.Empty(Places(host, true));
        Call("retro_unload_game");
        controller.EndWait();
        controller.WaitUntilClosed();
    }

    /// <summary>The log and the capture's report say that a controller could not be opened, and not which device it is.</summary>
    [Fact]
    public void TheCaptureSaysThatTheControllerWasRefused()
    {
        using var hid = new FakeHid { Refusal = "another program keeps it for itself (error 32)" };
        hid.Plug(FakeHid.Entry(FakeHid.DualSense));
        CoreTouchpad.StartSource = log => StartOn(hid, log);
        Load();
        Assert.Equal("DualSense: no touch pad, another program keeps it for itself (error 32)", hid.NextLine());
        Assert.Contains(s_log, static line => line.Contains("libretro: touchpad: DualSense: no touch pad, another program keeps it", StringComparison.Ordinal));
        string report = CoreCapture.Info(RetroCore.Emulator!);
        Assert.Contains("touchpad: DualSense: no touch pad, another program keeps it for itself (error 32); 0 touches", report, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeHid.Secret, report, StringComparison.Ordinal);
        Assert.DoesNotContain(s_log, static line => line.Contains(FakeHid.Secret, StringComparison.Ordinal));
    }

    /// <summary>The core's own source on made-up controllers, which are looked for once.</summary>
    private static HidTouchpads StartOn(FakeHid hid, Action<string> log)
    {
        return new HidTouchpads(hid, line =>
        {
            log(line);
            hid.Write(line);
        }, Timeout.Infinite);
    }

    private HostServices LoadWithTouchpad()
    {
        CoreTouchpad.StartSource = _pad.Start;
        return Load();
    }

    private static void ChooseTouchpad(string value)
    {
        Option(CoreOptions.Touchpad, value);
        s_optionsChanged = true;
        Call("retro_run");
    }

    private static void HoldTriggers(bool l2, bool r2)
    {
        s_input[(RetroApi.DeviceJoypad, 0, (uint)RetroPadButton.L2)] = l2 ? (short)1 : (short)0;
        s_input[(RetroApi.DeviceJoypad, 0, (uint)RetroPadButton.R2)] = r2 ? (short)1 : (short)0;
    }

    private static List<(float X, float Y)> Places(HostServices host, bool back)
    {
        return [.. host.Input!.GetTouches(back).Select(static touch => (touch.X, touch.Y))];
    }

    private sealed class FakeTouchpad : ITouchpadSource
    {
        private readonly PadSnapshot _state = new() { HasTouchpad = true };

        public int Starts { get; private set; }

        public bool IsDisposed { get; private set; }

        public bool HasTouchpad { get; set; } = true;

        public string Status => "a made-up controller";

        public ITouchpadSource? Start(Action<string> log)
        {
            Starts++;
            IsDisposed = false;
            return this;
        }

        public void Touch(int finger, float x, float y)
        {
            (_state.FingerDown[finger], _state.FingerX[finger], _state.FingerY[finger]) = (true, x, y);
        }

        public void Release(int finger) => _state.FingerDown[finger] = false;

        public void Read(PadSnapshot into)
        {
            _state.HasTouchpad = HasTouchpad;
            _state.CopyTo(into);
        }

        public void Dispose() => IsDisposed = true;
    }
}
