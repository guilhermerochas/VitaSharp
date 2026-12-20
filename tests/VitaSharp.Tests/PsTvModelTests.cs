using System.Numerics;
using System.Reflection;
using VitaSharp.Core.Capture;
using VitaSharp.Core.Hle;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Host;
using VitaSharp.Core.Input;
using VitaSharp.Core.Loader.Self;
using VitaSharp.Core.Memory;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The console model option (<see cref="ConsoleModel"/>): a PlayStation TV is told apart by its identity (product sub
/// code bit 0x200, what FW 3.74's SceSblAIMgr tests: ksceSblAimgrIsDolce / IsGenuineDolce = 1, IsGenuineVITA = 0), its
/// SceCtrl supports several controllers (sceCtrlIsMultiControllerSupported = 1, ports 1-4 listed by
/// sceCtrlGetControllerPortInfo and read from the host's controllers one by one) and sceCtrlSetActuator reaches the
/// controller's motors. The handheld default keeps every answer it had. Synthetic: a host with scripted controllers and
/// a recording vibration sink.
/// </summary>
[Collection("guest")]
public sealed class PsTvModelTests(GuestMemoryFixture fixture)
{
    /// <summary>Host controllers the test sets, and the vibration they were asked for.</summary>
    private sealed class TestPads(int count) : IInputBackend, IMultiControllerInput, IControllerVibration
    {
        public readonly ControllerState[] Pads = [ControllerState.Neutral, ControllerState.Neutral, ControllerState.Neutral, ControllerState.Neutral];
        public readonly List<(int Port, byte Small, byte Large)> Vibrations = [];

        public int ControllerCount => count;

        public ControllerState GetPad(int index) => Pads[index];

        public ControllerState GetController(int port) => Pads[0];

        public IReadOnlyList<TouchPoint> GetTouches(bool back) => [];

        public void SetVibration(int port, byte small, byte large) => Vibrations.Add((port, small, large));
    }

    private const int CtrlInvalidArgument = unchecked((int)0x80340001);
    private const byte Virtual = 2, DualShock3 = 4, Unpaired = 0, Physical = 1;

    private (HleHarness Harness, TestPads Pads) Make(ConsoleModel model, int controllers)
    {
        var harness = new HleHarness(fixture, "pstv", model: model);
        var pads = new TestPads(controllers);
        harness.Emu.Host.Input = pads;
        harness.Emu.Host.Vibration = pads;
        return (harness, pads);
    }

    private static uint Buttons(HleHarness harness, int port)
    {
        uint data = harness.Alloc(32);
        Assert.Equal(1, Call(harness.Module<Ctrl>(), "sceCtrlPeekBufferPositive", port, data, 1u));
        return GuestMemory.R32(data + 8);
    }

    [Fact]
    public void APsTvIsDolceByItsIdentity()
    {
        (HleHarness harness, _) = Make(ConsoleModel.PsTv, 1);
        using (harness)
        {
            SystemServicesVsh services = harness.Module<SystemServicesVsh>();
            Assert.Equal(1, Call(services, "ksceSblAimgrIsDolce"));
            Assert.Equal(1, Call(services, "ksceSblAimgrIsGenuineDolce"));
            Assert.Equal(0, Call(services, "ksceSblAimgrIsGenuineVITA"));
            Assert.Equal(ConsoleIdentity.PsTvProductSubCode, Call(services, "ksceSblAimgrGetProductSubCode"));
            Assert.Equal(0x200, ConsoleIdentity.PsTvProductSubCode & 0x200);
        }
    }

    [Fact]
    public void APsTvReadsEachControllerOnItsPortAndListsThem()
    {
        (HleHarness harness, TestPads pads) = Make(ConsoleModel.PsTv, 2);
        using (harness)
        {
            Ctrl ctrl = harness.Module<Ctrl>();
            Assert.Equal(1, Call(ctrl, "sceCtrlIsMultiControllerSupported"));
            uint info = harness.Alloc(16);
            Assert.Equal(0, Call(ctrl, "sceCtrlGetControllerPortInfo", info));
            Assert.Equal(new byte[] { Virtual, DualShock3, DualShock3, Unpaired, Unpaired }, GuestMemory.Span(info, 5).ToArray());

            pads.Pads[0].Buttons = VitaButtons.Cross;
            pads.Pads[1].Buttons = VitaButtons.Circle;
            Assert.Equal((uint)VitaButtons.Cross, Buttons(harness, 1));
            Assert.Equal((uint)VitaButtons.Circle, Buttons(harness, 2));
            Assert.Equal(0u, Buttons(harness, 3)); // nobody on port 3
        }
    }

    /// <summary>The controller's word and its 12 pressure bytes, as each family of functions gives them.</summary>
    private static (uint Buttons, byte[] Pressures) Sample(HleHarness harness, string function, int port)
    {
        uint data = harness.Alloc(32);
        GuestMemory.Fill(data, 0xAA, 32);
        Assert.Equal(1, Call(harness.Module<Ctrl>(), function, port, data, 1u));
        return (GuestMemory.R32(data + 8), GuestMemory.Span(data + 16, 12).ToArray());
    }

    private const uint LTrigger = 0x100, RTrigger = 0x200, L1 = 0x400, R1 = 0x800;

    /// <summary>The host's L (a controller's L1) with L2 halfway and R2 to the end.</summary>
    private static readonly ControllerState s_triggers = ControllerState.Neutral with
    {
        Buttons = VitaButtons.LTrigger | VitaButtons.L2 | VitaButtons.R2,
        L2Pressure = 130,
        R2Pressure = 255,
    };

    /// <summary>SceCtrl 3.74: L2 and R2 are 0x100 and 0x200 of the "2" functions, with their pressures at +20 and +21. The
    /// original functions have neither: there the two bits are L1 and R1.</summary>
    [Fact]
    public void APsTvsTriggersAreInTheTwoFunctionsOnly()
    {
        (HleHarness harness, TestPads pads) = Make(ConsoleModel.PsTv, 4);
        using (harness)
        {
            pads.Pads[0] = s_triggers;
            pads.Pads[3] = ControllerState.Neutral with { Buttons = VitaButtons.R2, R2Pressure = 255 };
            byte[] none = new byte[12];
            foreach (string function in new[] { "sceCtrlPeekBufferPositive2", "sceCtrlPeekBufferPositiveExt2", "sceCtrlReadBufferPositive2", "sceCtrlReadBufferPositiveExt2" })
            {
                (uint buttons, byte[] pressures) = Sample(harness, function, 1);
                Assert.Equal((function, L1 | LTrigger | RTrigger), (function, buttons));
                Assert.Equal(new byte[] { 0, 0, 0, 0, 130, 255, 0, 0, 0, 0, 0, 0 }, pressures);
            }

            foreach (string function in new[] { "sceCtrlPeekBufferPositive", "sceCtrlPeekBufferPositiveExt", "sceCtrlReadBufferPositive", "sceCtrlReadBufferPositiveExt" })
            {
                (uint buttons, byte[] pressures) = Sample(harness, function, 1);
                Assert.Equal((function, LTrigger), (function, buttons));
                Assert.Equal(none, pressures);
            }

            (uint negative, byte[] negativePressures) = Sample(harness, "sceCtrlPeekBufferNegative2", 1);
            Assert.Equal(~(L1 | LTrigger | RTrigger), negative);
            Assert.Equal(new byte[] { 130, 255 }, negativePressures[4..6]);

            Assert.Equal(0u, Sample(harness, "sceCtrlPeekBufferPositive2", 2).Buttons);
            Assert.Equal(RTrigger, Sample(harness, "sceCtrlPeekBufferPositive2", 4).Buttons);
            // port 0 has the buttons, not the pressures
            (uint first, byte[] firstPressures) = Sample(harness, "sceCtrlPeekBufferPositive2", 0);
            Assert.Equal(L1 | LTrigger | RTrigger, first);
            Assert.Equal(none, firstPressures);
        }
    }

    [Fact]
    public void AHandheldHasNoL2AndR2()
    {
        (HleHarness harness, TestPads pads) = Make(ConsoleModel.Handheld, 1);
        using (harness)
        {
            pads.Pads[0] = s_triggers;
            Assert.Equal((L1, 0), Two("sceCtrlPeekBufferPositive2"));
            Assert.Equal((L1, 0), Two("sceCtrlPeekBufferPositiveExt2"));
            Assert.Equal((LTrigger, 0), Two("sceCtrlPeekBufferPositive"));
            Assert.Equal((LTrigger, 0), Two("sceCtrlPeekBufferPositiveExt"));
        }

        (uint, int) Two(string function)
        {
            (uint buttons, byte[] pressures) = Sample(harness, function, 0);
            return (buttons, pressures.Sum(static pressure => pressure));
        }
    }

    /// <summary>The desktop always keeps the last input for a capture (F8), around the host's controllers.</summary>
    [Fact]
    public void ThePortsStayApartWithTheCapturesRecorder()
    {
        (HleHarness harness, TestPads pads) = Make(ConsoleModel.PsTv, 2);
        using (harness)
        {
            var events = new List<InputEvent>();
            harness.Emu.Host.Input = new InputRecorder(pads, null, events.Add);
            pads.Pads[0] = s_triggers;
            pads.Pads[1].Buttons = VitaButtons.Circle;
            uint info = harness.Alloc(16);
            Assert.Equal(0, Call(harness.Module<Ctrl>(), "sceCtrlGetControllerPortInfo", info));
            Assert.Equal(new byte[] { Virtual, DualShock3, DualShock3, Unpaired, Unpaired }, GuestMemory.Span(info, 5).ToArray());
            Assert.Equal(L1 | LTrigger | RTrigger, Sample(harness, "sceCtrlPeekBufferPositive2", 1).Buttons);
            Assert.Equal((uint)VitaButtons.Circle, Sample(harness, "sceCtrlPeekBufferPositive2", 2).Buttons);
            Assert.Equal(["1", "2"], events.Select(static e => e.Data.Split(' ')[0]));

            var playback = new InputPlayback(events);
            playback.Activate(0);
            harness.Emu.Host.Input = new InputRecorder(playback, null, static _ => { }); // a re-run records too
            Assert.Equal((L1 | LTrigger | RTrigger, (byte)130), Replayed(1));
            Assert.Equal(((uint)VitaButtons.Circle, (byte)0), Replayed(2));
        }

        (uint, byte) Replayed(int port)
        {
            (uint buttons, byte[] pressures) = Sample(harness, "sceCtrlPeekBufferPositive2", port);
            return (buttons, pressures[4]);
        }
    }

    [Fact]
    public void APsTvSendsTheActuatorToThePortsController()
    {
        (HleHarness harness, TestPads pads) = Make(ConsoleModel.PsTv, 2);
        using (harness)
        {
            Ctrl ctrl = harness.Module<Ctrl>();
            uint state = harness.Alloc(8);
            GuestMemory.Write(state, (byte)40);       // small motor
            GuestMemory.Write(state + 1, (byte)200);  // large motor
            Assert.Equal(0, Call(ctrl, "sceCtrlSetActuator", 2, state));
            GuestMemory.Write(state, (byte)0);
            GuestMemory.Write(state + 1, (byte)0);
            Assert.Equal(0, Call(ctrl, "sceCtrlSetActuator", 2, state));
            Assert.Equal(CtrlInvalidArgument, Call(ctrl, "sceCtrlSetActuator", 2, 0u));
            Assert.Equal(new (int, byte, byte)[] { (2, 40, 200), (2, 0, 0) }, pads.Vibrations);
        }
    }

    [Fact]
    public void TheHandheldKeepsItsSinglePadAndNoVibration()
    {
        (HleHarness harness, TestPads pads) = Make(ConsoleModel.Handheld, 2);
        using (harness)
        {
            Ctrl ctrl = harness.Module<Ctrl>();
            SystemServicesVsh services = harness.Module<SystemServicesVsh>();
            Assert.Equal(0, Call(services, "ksceSblAimgrIsDolce"));
            Assert.Equal(ConsoleIdentity.ProductSubCode, Call(services, "ksceSblAimgrGetProductSubCode"));
            Assert.Equal(0, Call(ctrl, "sceCtrlIsMultiControllerSupported"));
            uint info = harness.Alloc(16);
            Assert.Equal(0, Call(ctrl, "sceCtrlGetControllerPortInfo", info));
            Assert.Equal(new byte[] { Physical, Physical, Unpaired, Unpaired, Unpaired }, GuestMemory.Span(info, 5).ToArray());

            pads.Pads[0].Buttons = VitaButtons.Cross;
            pads.Pads[1].Buttons = VitaButtons.Circle;
            Assert.Equal((uint)VitaButtons.Cross, Buttons(harness, 0));
            Assert.Equal((uint)VitaButtons.Cross, Buttons(harness, 1)); // ports 0 and 1 are the built-in pad

            uint state = harness.Alloc(8);
            GuestMemory.Write(state + 1, (byte)200);
            Assert.Equal(0, Call(ctrl, "sceCtrlSetActuator", 1, state));
            Assert.Empty(pads.Vibrations);
        }
    }

    /// <summary>SceCtrl 3.74 hands the light bar to the controller driver (SceDs3, entries +0x24 and +0x28; read in the
    /// modules, study only): ports 1-4 are 0, with or without a controller on them; another port is 0x80340001.</summary>
    [Fact]
    public void APsTvTakesTheLightBarOfPortsOneToFour()
    {
        (HleHarness harness, _) = Make(ConsoleModel.PsTv, 1);
        using (harness)
        {
            Ctrl ctrl = harness.Module<Ctrl>();
            foreach (int port in new[] { 1, 2, 3, 4 })
            {
                Assert.Equal((port, 0), (port, Call(ctrl, "sceCtrlSetLightBar", port, (byte)255, (byte)128, (byte)0)));
                Assert.Equal((port, 0), (port, Call(ctrl, "sceCtrlResetLightBar", port)));
            }

            foreach (int port in new[] { -1, 0, 5 })
            {
                Assert.Equal((port, CtrlInvalidArgument), (port, Call(ctrl, "sceCtrlSetLightBar", port, (byte)255, (byte)128, (byte)0)));
                Assert.Equal((port, CtrlInvalidArgument), (port, Call(ctrl, "sceCtrlResetLightBar", port)));
            }
        }
    }

    /// <summary>The handheld accepts both, as it always did. (The console has no controller driver there: 0x80340021.)</summary>
    [Fact]
    public void TheHandheldKeepsAcceptingTheLightBar()
    {
        (HleHarness harness, _) = Make(ConsoleModel.Handheld, 1);
        using (harness)
        {
            Ctrl ctrl = harness.Module<Ctrl>();
            foreach (int port in new[] { 0, 1, 5 })
            {
                Assert.Equal((port, 0), (port, Call(ctrl, "sceCtrlSetLightBar", port, (byte)255, (byte)128, (byte)0)));
                Assert.Equal((port, 0), (port, Call(ctrl, "sceCtrlResetLightBar", port)));
            }
        }
    }

    private const int AvcNotDolce = unchecked((int)0x803A0109), AvcCopy = unchecked((int)0x803A0102),
        AvcInvalid = unchecked((int)0x803A0101), AvcRange = unchecked((int)0x803A0103), AvcNoMonitorInfo = unchecked((int)0x803A010A);

    private static uint SizedBlock(HleHarness harness, uint size, uint value)
    {
        uint block = harness.Alloc(0x40);
        GuestMemory.W32(block, size);
        GuestMemory.W32(block + 4, value);
        return block;
    }

    private static uint Halfword(HleHarness harness, ushort value)
    {
        uint word = harness.Alloc(4);
        GuestMemory.Write(word, value);
        return word;
    }

    [Fact]
    public void APsTvHasThePsTvBoardInItsHardwareInfo()
    {
        (HleHarness harness, _) = Make(ConsoleModel.PsTv, 1);
        using (harness)
        {
            Assert.Equal(0x700000, Call(harness.Module<SysconKernel>(), "ksceSysconGetHardwareInfo"));
            harness.Emu.IsSystemProgram = true;
            uint info = harness.Alloc(4);
            Assert.Equal(0, Call(harness.Module<VshBridge>(), "_vshSysconGetHardwareInfo", info));
            Assert.Equal(0x700000u, GuestMemory.R32(info));
        }
    }

    [Fact]
    public void APsTvHdmiTakesTheResolutionRangeScalingAndMasterVolume()
    {
        (HleHarness harness, _) = Make(ConsoleModel.PsTv, 1);
        using (harness)
        {
            harness.Emu.IsSystemProgram = true;
            VshBridge vsh = harness.Module<VshBridge>();
            Assert.Equal(0, Call(vsh, "sceAVConfigHdmiSetResolution", 0x8600, 1));
            Assert.Equal(AvcInvalid, Call(vsh, "sceAVConfigHdmiSetResolution", 0x1234, 1));
            Assert.Equal(0, Call(vsh, "sceAVConfigHdmiSetRgbRangeMode", 2, 0));
            Assert.Equal(AvcInvalid, Call(vsh, "sceAVConfigHdmiSetRgbRangeMode", 3, 0));
            Assert.Equal((0x8600, 2, 0), vsh.AvcHdmiValues);

            Assert.Equal(0, Call(vsh, "sceAVConfigHdmiSetOutScalingRatio", SizedBlock(harness, 8, 950_000_000)));
            Display display = harness.Module<Display>();
            Assert.Equal(0.95f, display.PlaneScale(1, 0), 4);
            Assert.Equal(0.95f, display.PlaneScale(1, 1), 4);
            Assert.Equal(AvcInvalid, Call(vsh, "sceAVConfigHdmiSetOutScalingRatio", SizedBlock(harness, 9, 950_000_000)));
            Assert.Equal(AvcCopy, Call(vsh, "sceAVConfigHdmiSetOutScalingRatio", 0u));

            uint ratio = SizedBlock(harness, 8, 0);
            Assert.Equal(0, Call(vsh, "sceAVConfigHdmiGetOutScalingRatio", ratio));
            Assert.Equal(900_000_000u, GuestMemory.R32(ratio + 4)); // nothing stored: the default
            var registry = Core.Firmware.Registry.For(harness.Emu.Options.FsRoot);
            // keys of the 3.74 template (the harness has no firmware installed)
            registry.Define("/CONFIG/DISPLAY/hdmi_out_scaling_ratio", Core.Firmware.Registry.KeyType.Int, 4);
            registry.Define("/CONFIG/SOUND/master_volume", Core.Firmware.Registry.KeyType.Int, 4);
            registry.SetInt("/CONFIG/DISPLAY", "hdmi_out_scaling_ratio", 1_100_000_000);
            Assert.Equal(0, Call(vsh, "sceAVConfigHdmiGetOutScalingRatio", ratio));
            Assert.Equal(1_100_000_000u, GuestMemory.R32(ratio + 4));
            registry.SetInt("/CONFIG/DISPLAY", "hdmi_out_scaling_ratio", 700_000_000);
            Assert.Equal(0, Call(vsh, "sceAVConfigHdmiGetOutScalingRatio", ratio));
            Assert.Equal(900_000_000u, GuestMemory.R32(ratio + 4)); // outside 0.8 .. 1.2: the default

            Assert.Equal(0, Call(vsh, "sceAVConfigSetMasterVol", 20));
            Assert.Equal(AvcRange, Call(vsh, "sceAVConfigSetMasterVol", 31));
            uint volume = harness.Alloc(4);
            Assert.Equal(0, Call(vsh, "sceAVConfigGetMasterVol", volume));
            Assert.Equal(20u, GuestMemory.R32(volume));
            Assert.Equal(0, Call(vsh, "sceAVConfigWriteMasterVol"));
            Assert.True(registry.TryGetInt("/CONFIG/SOUND", "master_volume", out int stored));
            Assert.Equal(20, stored);

            uint monitor = SizedBlock(harness, 0x40, 0);
            // SceAVConfig 3.74 (decomp, study only): applying the resolution above reads ksceHdmiGetMonitorInfo and, on
            // 0, keeps the block and sets the cache flag (SceAVConfig.c:4862-4870); with the flag set the getter copies
            // the kept bytes and answers 0 (:5213-5262). 0x803A010A only before any resolution was applied.
            Assert.Equal(0, Call(vsh, "sceAVConfigHdmiGetMonitorInfo", monitor));
            GuestMemory.W32(monitor, 0x41);
            Assert.Equal(AvcInvalid, Call(vsh, "sceAVConfigHdmiGetMonitorInfo", monitor));
            Assert.Equal(AvcInvalid, Call(vsh, "sceAVConfigHdmiCecCmdOneTouchPlay", 1));
            Assert.Equal(0, Call(vsh, "sceAVConfigHdmiClearCecInfo"));
            uint cec = SizedBlock(harness, 0x20, 0);
            Assert.Equal(0, Call(vsh, "sceAVConfigHdmiGetCecInfo", cec));
            Assert.Equal(0x20u, GuestMemory.R32(cec)); // the statistics block after the reset

            Assert.Equal(0, Call(vsh, "sceAVConfigSetAutoDisplayDimming", 30));
            Assert.Equal(AvcNotDolce, Call(vsh, "sceAVConfigSetDisplayColorSpaceMode", 1)); // the handheld panel only
        }
    }

    [Fact]
    public void MonitorInfoAfterTheResolutionIsApplied()
    {
        (HleHarness harness, _) = Make(ConsoleModel.PsTv, 1);
        using (harness)
        {
            VshBridge vsh = harness.Module<VshBridge>();
            uint monitor = SizedBlock(harness, 0x40, 0);
            GuestMemory.Fill(monitor + 4, 0xAA, 0x3C);

            // a game: refused before anything is looked at, the block untouched (the TestGame's
            // system/avconfig_hdmi_monitor_info_refused_to_game)
            Assert.Equal(unchecked((int)0x80010058), Call(vsh, "sceAVConfigHdmiGetMonitorInfo", monitor));
            Assert.Equal(unchecked((int)0x80010058), Call(vsh, "sceAVConfigHdmiSetResolution", 0x8600, 1));
            harness.Emu.IsSystemProgram = true;

            // nothing applied yet: the module's cache flag is clear (SceAVConfig.c:5229), the block untouched
            Assert.Equal(AvcNoMonitorInfo, Call(vsh, "sceAVConfigHdmiGetMonitorInfo", monitor));
            Assert.Equal(0xAAAAAAAAu, GuestMemory.R32(monitor + 4 + 0x1C));
            Assert.Contains("monitor info kept no, last sceAVConfigHdmiGetMonitorInfo 0x803A010A",
                Core.Capture.CaptureContext.HdmiLine(harness.Emu));

            // applying the resolution reads the transmitter's monitor information and keeps it (:4862-4870); the
            // getter copies the 0x38 kept bytes to info+4 and answers 0 (:5213-5262)
            Assert.Equal(0, Call(vsh, "sceAVConfigHdmiSetResolution", 0x8600, 1));
            Assert.Equal(0, Call(vsh, "sceAVConfigHdmiGetMonitorInfo", monitor));
            Assert.Equal(0x40u, GuestMemory.R32(monitor)); // the size word is not written
            Assert.Equal(0x0Du, GuestMemory.R32(monitor + 4 + 0x1C)); // 480p, 720p 60, 1080i 60
            Assert.Equal(0x0Eu, GuestMemory.R32(monitor + 4 + 0x24)); // 576p, 720p 50, 1080i 50
            Assert.Equal(0x03u, GuestMemory.R32(monitor + 4 + 0x2C)); // 1080p 24 and 60
            Assert.Equal(0u, GuestMemory.R32(monitor + 4));
            Assert.Equal(0u, GuestMemory.R32(monitor + 4 + 0x34)); // the last kept word
            Assert.Equal(0xAAAAAAAAu, GuestMemory.R32(monitor + 4 + 0x38)); // nothing past the 0x38 bytes

            // the size check comes before the cache
            GuestMemory.W32(monitor, 0x41);
            Assert.Equal(AvcInvalid, Call(vsh, "sceAVConfigHdmiGetMonitorInfo", monitor));
            Assert.Equal(AvcCopy, Call(vsh, "sceAVConfigHdmiGetMonitorInfo", 0u));

            string line = Core.Capture.CaptureContext.HdmiLine(harness.Emu);
            Assert.Equal("hdmi: monitor yes, resolution 0x8600 (720p 60 Hz, 1280x720, 16:9), monitor info kept yes "
                + "(modes +0x1C 0x0D, +0x24 0x0E, +0x2C 0x03), last sceAVConfigHdmiGetMonitorInfo 0x803A0101", line);
        }
    }

    private const int CecOff = unchecked((int)0x8037000F);

    private static (uint Size, ulong FirstPlayUs, uint Plays) CecStatistics(HleHarness harness)
    {
        uint stats = SizedBlock(harness, 0x20, 0);
        Assert.Equal(0, Call(harness.Module<SystemServicesVsh>(), "ksceHdmiCecGetStats", stats));
        return (GuestMemory.R32(stats), GuestMemory.Read<ulong>(stats + 8), GuestMemory.R32(stats + 16));
    }

    /// <summary>hdmi.skprx 3.74 (read in the module, study only): a PS TV turns CEC on and off and sends the one-touch play
    /// whether or not a device answers: the call only queues it. One already queued (5 s) is not counted again.</summary>
    [Fact]
    public void CecTurnsOnAndSendsWithNobodyOnTheBus()
    {
        using var clock = ControlledGuestClock.Stop();
        (HleHarness harness, _) = Make(ConsoleModel.PsTv, 1);
        using (harness)
        {
            SystemServicesVsh services = harness.Module<SystemServicesVsh>();
            VshBridge vsh = harness.Module<VshBridge>();
            harness.Emu.IsSystemProgram = true;
            Assert.Equal(CecOff, Call(vsh, "sceAVConfigHdmiCecCmdOneTouchPlay", 2));
            Assert.Equal(-1, Call(services, "ksceHdmiCecGetPowerStatus"));
            Assert.Equal(0, Call(services, "ksceHdmiCecWakeup"));
            Assert.DoesNotContain("CEC on", CaptureContext.HdmiLine(harness.Emu));

            Assert.Equal(0, Call(vsh, "sceAVConfigHdmiCecEnable"));
            Assert.Equal(0, Call(vsh, "sceAVConfigHdmiCecEnable"));
            Assert.Equal(0, Call(services, "ksceHdmiCecWakeup"));
            Assert.Equal(0, Call(services, "ksceHdmiCecGetPowerStatus")); // the bus is free: the poll is not refused
            Assert.Equal(0, Call(vsh, "sceAVConfigHdmiClearCecInfo"));
            (_, ulong reset, uint none) = CecStatistics(harness);
            Assert.Equal(0u, none);

            Assert.Equal(0, Call(vsh, "sceAVConfigHdmiCecCmdOneTouchPlay", 2));
            Assert.Equal(0, Call(vsh, "sceAVConfigHdmiCecCmdOneTouchPlay", 2)); // still queued
            Assert.Equal((0x20u, reset, 1u), CecStatistics(harness));
            Assert.Contains("CEC on, no device, 1 one-touch plays", CaptureContext.HdmiLine(harness.Emu));
            clock.AdvanceTo(harness.Emu.Kernel.ProcessTimeUs + 5_000_001);
            Assert.Equal(0, Call(vsh, "sceAVConfigHdmiCecCmdOneTouchPlay", 2));
            Assert.Equal(2u, CecStatistics(harness).Plays);

            Assert.Equal(0, Call(services, "ksceHdmiCecOneTouchPlay", 1u)); // kind 1 is not counted
            Assert.Equal(2u, CecStatistics(harness).Plays);
            Assert.Equal(unchecked((int)0x80370001), Call(services, "ksceHdmiCecOneTouchPlay", 3u));

            Assert.Equal(0, Call(vsh, "sceAVConfigHdmiClearCecInfo"));
            Assert.Equal(0u, CecStatistics(harness).Plays);
            Assert.Equal(0, Call(vsh, "sceAVConfigHdmiCecDisable"));
            Assert.Equal(0, Call(vsh, "sceAVConfigHdmiCecDisable"));
            Assert.Equal(CecOff, Call(services, "ksceHdmiCecOneTouchPlay", 1u));
            Assert.Equal(-1, Call(services, "ksceHdmiCecGetPowerStatus"));
        }
    }

    /// <summary>Kind 0 sends within 8 s of the CEC's last activity and counts one play per activity.</summary>
    [Fact]
    public void CecCountsOnePlayPerActivity()
    {
        using var clock = ControlledGuestClock.Stop();
        (HleHarness harness, _) = Make(ConsoleModel.PsTv, 1);
        using (harness)
        {
            SystemServicesVsh services = harness.Module<SystemServicesVsh>();
            Assert.Equal(0, Call(services, "ksceHdmiCecSetActive", 1u));
            Assert.Equal(CecOff, Call(services, "ksceHdmiCecOneTouchPlay", 0u));
            Assert.Equal(0, Call(services, "ksceHdmiCecEnable"));
            Assert.Equal(0, Call(services, "ksceHdmiCecOneTouchPlay", 0u));
            Assert.Equal(0, Call(services, "ksceHdmiCecOneTouchPlay", 0u));
            Assert.Equal(1u, CecStatistics(harness).Plays);
            Assert.Equal(0, Call(services, "ksceHdmiCecSetActive", 1u));
            Assert.Equal(0, Call(services, "ksceHdmiCecOneTouchPlay", 0u));
            Assert.Equal(2u, CecStatistics(harness).Plays);
            Assert.Equal(0, Call(services, "ksceHdmiCecSetActive", 1u));
            clock.AdvanceTo(harness.Emu.Kernel.ProcessTimeUs + 8_000_001);
            Assert.Equal(0, Call(services, "ksceHdmiCecOneTouchPlay", 0u)); // too late: nothing sent
            Assert.Equal(2u, CecStatistics(harness).Plays);
        }
    }

    private const int Automatic = 0x10000000;

    /// <summary>
    /// SceAVConfig 3.74, sceAVConfigHdmiSetResolution (read in the module, study only). With a monitor and mode 0 (what
    /// the Settings application passes with the automatic choice) the resolution kept is one the monitor has: automatic is
    /// 0x8600 (720p) when the monitor has 720p 60, 720p 50, 1080i 50, 576p, 1080p 24 or 1080p 60, else 0x8300 (480p); one asked
    /// for by its code stays when the monitor has it or a mode tested after it, else it is chosen like the automatic one.
    /// Mode 1 (the Settings application's other choices) applies what was asked without the test.
    /// </summary>
    [Theory]
    // automatic: the host window, 720p only, 480p only, 1080i 60 only (not one of the tested bits), 576p, 1080p 24
    [InlineData(Automatic, 0, 0x0D, 0x0E, 0x03, 0x8600, "0x8600 (automatic -> 720p 60 Hz, 1280x720, 16:9)")]
    [InlineData(Automatic, 0, 0x05, 0x00, 0x00, 0x8600, "0x8600 (automatic -> 720p 60 Hz, 1280x720, 16:9)")]
    [InlineData(Automatic, 0, 0x01, 0x00, 0x00, 0x8300, "0x8300 (automatic -> 480p 60 Hz, 720x480, standard definition)")]
    [InlineData(Automatic, 0, 0x09, 0x00, 0x00, 0x8300, "0x8300 (automatic -> 480p 60 Hz, 720x480, standard definition)")]
    [InlineData(Automatic, 0, 0x01, 0x02, 0x00, 0x8600, "0x8600 (automatic -> 720p 60 Hz, 1280x720, 16:9)")]
    [InlineData(Automatic, 0, 0x01, 0x00, 0x01, 0x8600, "0x8600 (automatic -> 720p 60 Hz, 1280x720, 16:9)")]
    // by its code: the monitor has it, has not, has one tested after it
    [InlineData(0x8600, 0, 0x05, 0x00, 0x00, 0x8600, "0x8600 (720p 60 Hz, 1280x720, 16:9)")]
    [InlineData(0x8600, 0, 0x01, 0x00, 0x00, 0x8300, "0x8300 (0x8600 asked -> 480p 60 Hz, 720x480, standard definition)")]
    [InlineData(0x8710, 0, 0x05, 0x00, 0x00, 0x8600, "0x8600 (0x8710 asked -> 720p 60 Hz, 1280x720, 16:9)")]
    [InlineData(0x8500, 0, 0x05, 0x00, 0x00, 0x8500, "0x8500 (1080i 60 Hz, 1920x1080, 16:9)")]
    // mode 1: not tested; automatic stays automatic, its picture is 720p
    [InlineData(0x8600, 1, 0x01, 0x00, 0x00, 0x8600, "0x8600 (720p 60 Hz, 1280x720, 16:9)")]
    [InlineData(Automatic, 1, 0x01, 0x00, 0x00, Automatic, "0x10000000 (automatic -> 720p 60 Hz, 1280x720, 16:9)")]
    public void TheResolutionKeptIsOneTheMonitorHas(int asked, int mode, int modes60, int modes50, int modes1080p, int kept, string described)
    {
        (HleHarness harness, _) = Make(ConsoleModel.PsTv, 1);
        using (harness)
        {
            harness.Emu.IsSystemProgram = true;
            var monitor = new SystemServicesVsh.HdmiMonitorModes((byte)modes60, (byte)modes50, (byte)modes1080p);
            harness.Module<SystemServicesVsh>().ConnectHdmiMonitor(monitor);
            VshBridge vsh = harness.Module<VshBridge>();
            Assert.Equal(0, Call(vsh, "sceAVConfigHdmiSetResolution", asked, mode));
            Assert.Equal($"0x{kept:X}", $"0x{vsh.AvcHdmiValues.Resolution:X}");
            Assert.Contains($"hdmi: monitor yes, resolution {described}, monitor info kept yes", CaptureContext.HdmiLine(harness.Emu));
        }
    }

    /// <summary>Without a monitor SceAVConfig 3.74 keeps the code as it was asked, reads no monitor information and
    /// answers 0: there is nothing to choose the automatic resolution by.</summary>
    [Theory]
    [InlineData(Automatic, "0x10000000 (automatic, no monitor to choose by)")]
    [InlineData(0x8600, "0x8600 (720p 60 Hz, 1280x720, 16:9)")]
    public void WithoutAMonitorTheResolutionIsKeptAsAsked(int asked, string described)
    {
        (HleHarness harness, _) = Make(ConsoleModel.PsTv, 1);
        using (harness)
        {
            harness.Emu.IsSystemProgram = true;
            harness.Module<SystemServicesVsh>().ConnectHdmiMonitor(null);
            VshBridge vsh = harness.Module<VshBridge>();
            Assert.Equal(0, Call(vsh, "sceAVConfigHdmiSetResolution", asked, 0));
            Assert.Equal(asked, vsh.AvcHdmiValues.Resolution);
            Assert.Equal(AvcNoMonitorInfo, Call(vsh, "sceAVConfigHdmiGetMonitorInfo", SizedBlock(harness, 0x40, 0)));
            Assert.Contains($"hdmi: monitor no, resolution {described}, monitor info kept no", CaptureContext.HdmiLine(harness.Emu));
        }
    }

    [Fact]
    public void TheTransmitterReadsThePsTvMonitorAndNoneOnTheHandheld()
    {
        (HleHarness tv, _) = Make(ConsoleModel.PsTv, 1);
        using (tv)
        {
            uint info = tv.Alloc(0x100);
            GuestMemory.Fill(info, 0xAA, 0x100);
            SystemServicesVsh services = tv.Module<SystemServicesVsh>();
            Assert.Equal(unchecked((int)0x80370001), Call(services, "ksceHdmiGetMonitorInfo", 0u));
            Assert.Equal(0, Call(services, "ksceHdmiGetMonitorInfo", info));
            Assert.Equal(0x0Du, GuestMemory.R32(info + 0x1C));
            Assert.Equal(0x0Eu, GuestMemory.R32(info + 0x24));
            Assert.Equal(0x03u, GuestMemory.R32(info + 0x2C));
            Assert.Equal(0u, GuestMemory.R32(info + 0xF0));
            Assert.Equal(0xAAAAAAAAu, GuestMemory.R32(info + 0xF4)); // 0xF4 bytes only
        }

        (HleHarness handheld, _) = Make(ConsoleModel.Handheld, 1);
        using (handheld)
        {
            uint info = handheld.Alloc(0x100);
            GuestMemory.Fill(info, 0xAA, 0x100);
            Assert.Equal(unchecked((int)0x80370008), Call(handheld.Module<SystemServicesVsh>(), "ksceHdmiGetMonitorInfo", info));
            Assert.Equal(0u, GuestMemory.R32(info + 0x1C));
            Assert.Equal(0u, GuestMemory.R32(info + 0xF0));
            Assert.Equal("hdmi: none (handheld, no HDMI port)", Core.Capture.CaptureContext.HdmiLine(handheld.Emu));
        }
    }

    [Fact]
    public void APsTvMonitorAcceptsEveryVideoAndAudioModeOfTheTable()
    {
        (HleHarness harness, _) = Make(ConsoleModel.PsTv, 1);
        using (harness)
        {
            SystemServicesVsh services = harness.Module<SystemServicesVsh>();
            Assert.Equal(0, Call(services, "ksceHdmiSetVideoMode", Halfword(harness, 0x8600)));
            Assert.Equal(0, Call(services, "ksceHdmiSetAudioMode", Halfword(harness, 0)));
            Assert.Equal(unchecked((int)0x80370004), Call(services, "ksceHdmiSetVideoMode", Halfword(harness, 0x1234)));
        }
    }

    [Fact]
    public void TheHandheldRefusesHdmiInTheModuleOrderAndSetsItsPanelColorSpace()
    {
        (HleHarness harness, _) = Make(ConsoleModel.Handheld, 1);
        using (harness)
        {
            Assert.Equal(0, Call(harness.Module<SysconKernel>(), "ksceSysconGetHardwareInfo"));
            SystemServicesVsh services = harness.Module<SystemServicesVsh>();
            Assert.Equal(unchecked((int)0x80370004), Call(services, "ksceHdmiSetVideoMode", Halfword(harness, 0x8600)));

            VshBridge vsh = harness.Module<VshBridge>();
            Assert.Equal(unchecked((int)0x80010058), Call(vsh, "sceAVConfigHdmiSetResolution", 0x8600, 1));
            harness.Emu.IsSystemProgram = true;
            Assert.Equal(AvcNotDolce, Call(vsh, "sceAVConfigHdmiSetResolution", 0x8600, 1));
            Assert.Equal(AvcCopy, Call(vsh, "sceAVConfigHdmiSetOutScalingRatio", 0u)); // NULL is checked first
            Assert.Equal(AvcCopy, Call(vsh, "sceAVConfigHdmiGetOutScalingRatio", 0u));
            Assert.Equal(AvcCopy, Call(vsh, "sceAVConfigHdmiGetMonitorInfo", 0u));
            Assert.Equal(AvcCopy, Call(vsh, "sceAVConfigHdmiGetCecInfo", 0u));
            Assert.Equal(AvcNotDolce, Call(vsh, "sceAVConfigHdmiSetOutScalingRatio", SizedBlock(harness, 8, 950_000_000)));
            Assert.Equal(AvcNotDolce, Call(vsh, "sceAVConfigGetMasterVol", 0u)); // no NULL check before the model check
            Assert.Equal(AvcNotDolce, Call(vsh, "sceAVConfigSetMasterVol", 20));
            Assert.Equal(AvcNotDolce, Call(vsh, "sceAVConfigSetAutoDisplayDimming", 30));
            Assert.Equal(AvcNotDolce, Call(vsh, "sceAVConfigHdmiCecEnable"));

            Assert.Equal(0, Call(vsh, "sceAVConfigSetDisplayColorSpaceMode", 1));
            Assert.Equal(2u, harness.Module<Display>().HeadColorSpaceMode);
            Assert.Equal(2, harness.Module<Compat>().DisplayColorSpaceMode);
            Assert.Equal(0, Call(vsh, "sceAVConfigSetDisplayColorSpaceMode", 0));
            Assert.Equal(0u, harness.Module<Display>().HeadColorSpaceMode);
        }
    }

    /// <summary>A host controller turned and tilted: what a PS TV's own motion sensor must not show.</summary>
    private sealed class TiltedController : IMotionSource
    {
        private ulong _us = 1000;

        public bool HasSensors => true;

        public int ReadSamples(Span<MotionSample> dest)
        {
            _us += 5000;
            dest[0] = new MotionSample(_us, new Vector3(0.6f, 0f, -0.8f), new Vector3(0f, 1.5f, 0f), new Vector3(0f, 20f, -40f));
            return 1;
        }
    }

    private static float[] Floats(uint address, int count)
    {
        float[] values = new float[count];
        for (int i = 0; i < count; i++)
        {
            values[i] = GuestMemory.Read<float>(address + (uint)i * 4);
        }

        return values;
    }

    private static readonly float[] s_identity = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];

    private static readonly ProgramAccess s_systemSoftware =
        ProgramAccess.Of(0x2800000000000001UL, fromSystemSoftware: true, retailApplication: true);

    private const int MotionNull = unchecked((int)0x80360001), MotionNotSystem = unchecked((int)0x80360002),
        MotionNotSampling = unchecked((int)0x80360206), MotionNotCalibrated = unchecked((int)0x80360105);

    /// <summary>
    /// A PS TV loads SceMotionDevDummy in SceMotionDev's place (3.74, read in the module, study only): its records hold
    /// no sample, so SceMotion (driver_us) keeps the values it starts with: no acceleration, no turn, the identity
    /// orientation and matrices, no basic orientation, time and counter 0. The calls themselves succeed.
    /// </summary>
    [Fact]
    public void APsTvsOwnMotionSensorIsAtZero()
    {
        (HleHarness harness, _) = Make(ConsoleModel.PsTv, 1);
        using (harness)
        {
            harness.Emu.Host.Motion = new TiltedController();
            Sensors motion = harness.Module<Sensors>();
            uint state = harness.Alloc(0x100);
            uint records = harness.Alloc(0x80);
            Assert.Equal(MotionNotSampling, Call(motion, "sceMotionGetState", state));
            Assert.Equal(0, Call(motion, "sceMotionStartSampling"));
            Assert.Equal(0, Call(motion, "sceMotionMagnetometerOn"));
            for (int read = 0; read < 2; read++)
            {
                GuestMemory.Fill(state, 0xAA, 0x100);
                Assert.Equal(0, Call(motion, "sceMotionGetState", state));
                Assert.Equal(0u, GuestMemory.R32(state));
                Assert.Equal(new float[9], Floats(state + 4, 9));
                Assert.Equal(new float[] { 0, 0, 0, 1 }, Floats(state + 40, 4));
                Assert.Equal(s_identity, Floats(state + 56, 16));
                Assert.Equal(s_identity, Floats(state + 120, 16));
                Assert.Equal(new float[3], Floats(state + 188, 3));
                Assert.Equal(0UL, GuestMemory.Read<ulong>(state + 200));
                Assert.Equal(0, GuestMemory.Read<byte>(state + 244));

                GuestMemory.Fill(records, 0xAA, 0x80);
                Assert.Equal(0, Call(motion, "sceMotionGetSensorState", records, 2));
                Assert.All(GuestMemory.Span(records, 0x80).ToArray(), static value => Assert.Equal(0, value));
            }

            Assert.Equal(0, Call(motion, "sceMotionGetBasicOrientation", records));
            Assert.Equal(new float[3], Floats(records, 3));
            Assert.Equal(0, Call(motion, "sceMotionGetPackedStateExt", 0, records));
            Assert.Equal(0x0200020002000200UL, GuestMemory.Read<ulong>(records)); // the centre of the four
            GuestMemory.Fill(records, 0xAA, 0x30);
            Assert.Equal(0, Call(motion, "sceMotionGetDeviceLocation", records));
            Assert.Equal(new float[12], Floats(records, 12));

            Assert.False(harness.Emu.Host.MotionDemand.Active); // nothing to ask the host's sensors for
            Assert.Contains("source none (PS TV)", Sensors.ContextLine(harness.Emu));
            Assert.Contains("no motion sensor", CaptureContext.ModelLine(harness.Emu));
        }
    }

    /// <summary>The program can still turn the reference heading, and the reset takes it back.</summary>
    [Fact]
    public void APsTvsOrientationTurnsOnlyByTheProgram()
    {
        (HleHarness harness, _) = Make(ConsoleModel.PsTv, 1);
        using (harness)
        {
            harness.Emu.Host.Motion = new TiltedController();
            Sensors motion = harness.Module<Sensors>();
            uint state = harness.Alloc(0x100);
            Assert.Equal(0, Call(motion, "sceMotionStartSampling"));
            Assert.Equal(0, Call(motion, "sceMotionRotateYaw", MathF.PI));
            Assert.Equal(0, Call(motion, "sceMotionGetState", state));
            Assert.Equal(1f, MathF.Abs(GuestMemory.Read<float>(state + 44)), 4);
            Assert.Equal(-1f, GuestMemory.Read<float>(state + 56), 4);
            Assert.Equal(0, Call(motion, "sceMotionReset"));
            Assert.Equal(0, Call(motion, "sceMotionGetState", state));
            Assert.Equal(new float[] { 0, 0, 0, 1 }, Floats(state + 40, 4));
        }
    }

    /// <summary>SceMotionDevDummy's own entries: every record of the read asked for, zeroed, and the calibrations that
    /// turn a raw value into itself (1.0 on the diagonal).</summary>
    [Fact]
    public void APsTvsMotionDriverAnswersZeroedData()
    {
        (HleHarness harness, _) = Make(ConsoleModel.PsTv, 1);
        using (harness)
        {
            harness.Emu.Host.Motion = new TiltedController();
            Sensors motion = harness.Module<Sensors>();
            uint block = harness.Alloc(0x400);
            uint updated = harness.Alloc(4);
            GuestMemory.Fill(block, 0xAA, 0x400);
            GuestMemory.W32(updated, 1);
            Assert.Equal(3, Call(motion, "sceMotionDevRead", block, 3, updated));
            Assert.Equal(0u, GuestMemory.R32(updated));
            Assert.All(GuestMemory.Span(block, 3 * 0xF0).ToArray(), static value => Assert.Equal(0, value));
            Assert.Equal(0xAAAAAAAAu, GuestMemory.R32(block + 3 * 0xF0));
            Assert.Equal(MotionNull, Call(motion, "sceMotionDevRead", block, 3, 0u)); // the dummy needs the third one
            Assert.Equal(MotionNull, Call(motion, "sceMotionDevRead", block, 0x41, updated));

            Assert.Equal(MotionNotSystem, Call(motion, "sceMotionDevGetMeasMode", block));
            Assert.Equal(MotionNotSystem, Call(motion, "sceMotionDevReadForMagnCalib", block, 1, 0));
            harness.Emu.Access = s_systemSoftware;
            GuestMemory.Fill(block, 0xAA, 0x400);
            Assert.Equal(2, Call(motion, "sceMotionDevReadForMagnCalib", block, 2, 0));
            Assert.All(GuestMemory.Span(block, 2 * 0xF0).ToArray(), static value => Assert.Equal(0, value));
            GuestMemory.Fill(block, 0xAA, 0x400);
            Assert.Equal(0, Call(motion, "sceMotionDevGetMeasMode", block));
            Assert.Equal(0UL, GuestMemory.Read<ulong>(block));

            float[] gyro = new float[0x6C / 4];
            gyro[0x10 / 4] = gyro[0x24 / 4] = gyro[0x38 / 4] = 1f;
            Assert.Equal(0, Call(motion, "sceMotionDevGetGyroCalibData", block));
            Assert.Equal(gyro, Floats(block, gyro.Length));
            float[] accelerometer = new float[0x60 / 4];
            accelerometer[0x04 / 4] = accelerometer[0x18 / 4] = accelerometer[0x2C / 4] = 1f;
            Assert.Equal(0, Call(motion, "sceMotionDevGetAccCalibData", block));
            Assert.Equal(accelerometer, Floats(block, accelerometer.Length));

            GuestMemory.Fill(block, 0xAA, 0x34);
            GuestMemory.W32(updated, 7);
            Assert.Equal(0, Call(motion, "sceMotionDevUpdateMagnCalibData", block, updated));
            Assert.Equal(0u, GuestMemory.R32(updated)); // nothing kept, no version
            Assert.Equal(0, Call(motion, "sceMotionDevGetCurrentMagnCalibData", block));
            Assert.All(GuestMemory.Span(block, 0x34).ToArray(), static value => Assert.Equal(0, value));

            SystemServicesVsh services = harness.Module<SystemServicesVsh>();
            Assert.Equal(0, Call(services, "MotionDevIsOldFirmware"));
            GuestMemory.W32(updated, 7);
            Assert.Equal(0, Call(services, "MotionDevIsActive", updated));
            Assert.Equal(7u, GuestMemory.R32(updated)); // not written
            Assert.Equal(0, Call(services, "MotionDevEnterUpdateMode"));
            Assert.Equal(0, Call(services, "MotionDevWriteCalibration", block, block, block, 0));
            Assert.Equal(0, Call(services, "MotionDevStartWakeUp")); // no update mode to be in
            Assert.Equal(0, Call(services, "MotionDevLeaveUpdateMode"));
            Assert.Equal(0, Call(services, "MotionDevLeaveUpdateMode"));
        }
    }

    /// <summary>The handheld has the sensor: it reads the host's, and its calibration stays what SceMotionDev 3.74 has
    /// without factory records (zeros: the module clears the block before it copies the records it finds).</summary>
    [Fact]
    public void TheHandheldKeepsItsMotionSensor()
    {
        (HleHarness harness, _) = Make(ConsoleModel.Handheld, 1);
        using (harness)
        {
            harness.Emu.Host.Motion = new TiltedController();
            Sensors motion = harness.Module<Sensors>();
            uint state = harness.Alloc(0x100);
            Assert.Equal(0, Call(motion, "sceMotionStartSampling"));
            Assert.True(harness.Emu.Host.MotionDemand.Active);
            Assert.Equal(0, Call(motion, "sceMotionGetState", state));
            Assert.Equal(new float[] { 0.6f, 0f, -0.8f, 0f, 1.5f, 0f }, Floats(state + 4, 6));
            Assert.NotEqual(0u, GuestMemory.R32(state));
            Assert.Equal(0, Call(motion, "sceMotionGetDeviceLocation", state));
            Assert.Equal(-32f, GuestMemory.Read<float>(state));
            GuestMemory.Fill(state, 0xAA, 0x100);
            Assert.Equal(0, Call(motion, "sceMotionDevGetGyroCalibData", state));
            Assert.Equal(new float[0x6C / 4], Floats(state, 0x6C / 4));
            harness.Emu.Access = s_systemSoftware;
            Assert.Equal(MotionNotCalibrated, Call(motion, "sceMotionDevGetCurrentMagnCalibData", state));
            Assert.Equal(0, Call(motion, "sceMotionDevGetMeasMode", state));
            Assert.Equal(7u, GuestMemory.R32(state));
            Assert.Contains("source live", Sensors.ContextLine(harness.Emu));
        }
    }

    private const int CameraParam = unchecked((int)0x802E0000), CameraNotOpen = unchecked((int)0x802E0004),
        CameraNoAttribute = unchecked((int)0x802E000C), CameraNotMounted = unchecked((int)0x802E0010);

    /// <summary>SceCameraDummy 3.74, which a PS TV loads in SceCamera's place (read in the module, study only): the user
    /// calls check the camera (0 or 1), the pointer and the structure's size (0x28..0x30 open, 0x18..0x48 read), else
    /// 0x802E0000, and then answer 0x802E0010 with nothing written; the gain stays an unknown attribute.</summary>
    [Fact]
    public void APsTvHasNoCameras()
    {
        (HleHarness harness, _) = Make(ConsoleModel.PsTv, 1);
        using (harness)
        {
            Camera camera = harness.Module<Camera>();
            uint block = harness.Alloc(0x60);
            foreach ((string function, uint smallest, uint largest) in new[] { ("sceCameraOpen", 0x28u, 0x30u), ("sceCameraRead", 0x18u, 0x48u) })
            {
                foreach (uint size in new[] { smallest, largest })
                {
                    GuestMemory.Fill(block, 0xAA, 0x60);
                    GuestMemory.W32(block, size);
                    Assert.Equal((function, size, CameraNotMounted), (function, size, Call(camera, function, 1, block)));
                    Assert.All(GuestMemory.Span(block + 4, 0x5C).ToArray(), static value => Assert.Equal(0xAA, value));
                }

                foreach (uint size in new[] { smallest - 1, largest + 1 })
                {
                    GuestMemory.W32(block, size);
                    Assert.Equal((function, size, CameraParam), (function, size, Call(camera, function, 1, block)));
                }

                Assert.Equal(CameraParam, Call(camera, function, 1, 0u));
                GuestMemory.W32(block, largest);
                Assert.Equal(CameraParam, Call(camera, function, 2, block));
            }

            foreach (string function in new[] { "sceCameraStart", "sceCameraStop", "sceCameraIsActive", "sceCameraClose" })
            {
                Assert.Equal((function, CameraNotMounted), (function, Call(camera, function, 0)));
                Assert.Equal((function, CameraParam), (function, Call(camera, function, 2)));
            }

            foreach (string attribute in new[] { "Saturation", "Brightness", "Contrast", "Sharpness", "Reverse", "Effect", "EV", "Zoom",
                "AntiFlicker", "ISO", "WhiteBalance", "Backlight", "Nightmode", "ExposureCeiling", "AutoControlHold", "ImageQuality",
                "NoiseReduction", "SharpnessOff" })
            {
                GuestMemory.W32(block, 0xAAAAAAAA);
                Assert.Equal((attribute, CameraNotMounted), (attribute, Call(camera, "sceCameraSet" + attribute, 0, 1)));
                Assert.Equal((attribute, CameraNotMounted), (attribute, Call(camera, "sceCameraGet" + attribute, 0, block)));
                Assert.Equal((attribute, CameraParam), (attribute, Call(camera, "sceCameraSet" + attribute, 2, 1)));
                Assert.Equal((attribute, CameraParam), (attribute, Call(camera, "sceCameraGet" + attribute, 0, 0u)));
                Assert.Equal(0xAAAAAAAAu, GuestMemory.R32(block));
            }

            Assert.Equal(CameraNotMounted, Call(camera, "sceCameraGetDeviceLocation", 0, block));
            Assert.Equal(0xAAAAAAAAu, GuestMemory.R32(block));
            Assert.Equal(CameraParam, Call(camera, "sceCameraGetDeviceLocation", 0, 0u));
            Assert.Equal(CameraNoAttribute, Call(camera, "sceCameraSetGain", 0, 1));
            Assert.Equal(CameraNoAttribute, Call(camera, "sceCameraGetGain", 0, block));
            Assert.Contains("no cameras", CaptureContext.ModelLine(harness.Emu));
        }
    }

    /// <summary>SceCameraDummy's kernel entries answer 0x802E0010 before they look at an argument; the suspend and resume steps
    /// and the owner process are 0, and the plain word has no answer.</summary>
    [Fact]
    public void APsTvsCameraDriverHasNoCameras()
    {
        (HleHarness harness, _) = Make(ConsoleModel.PsTv, 1);
        using (harness)
        {
            Camera camera = harness.Module<Camera>();
            uint block = harness.Alloc(0x60);
            int entries = 0;
            foreach (MethodInfo method in typeof(Camera).GetMethods(BindingFlags.Instance | BindingFlags.NonPublic))
            {
                HleAttribute? entry = method.GetCustomAttributes<HleAttribute>().FirstOrDefault();
                if (entry?.Library != "SceCameraForDriver" || method.ReturnType == typeof(void))
                {
                    continue;
                }

                object[] arguments = method.GetParameters().Select(parameter => parameter.ParameterType == typeof(int) ? (object)-1 : block).ToArray();
                int expected = entry.Nid is 0x45EB69C9 or 0xF7A0C99F or 0xE81EADE1 ? 0 : CameraNotMounted;
                Assert.Equal((method.Name, expected), (method.Name, Call(camera, method.Name, arguments)));
                entries++;
            }

            Assert.Equal(24, entries); // the module's 25 less the one without an answer
        }
    }

    [Fact]
    public void TheHandheldKeepsItsCameras()
    {
        (HleHarness harness, _) = Make(ConsoleModel.Handheld, 1);
        using (harness)
        {
            Camera camera = harness.Module<Camera>();
            uint block = harness.Alloc(0x60);
            GuestMemory.W32(block, 0x48);
            Assert.Equal(CameraNotOpen, Call(camera, "sceCameraStart", 0));
            Assert.Equal(CameraNotOpen, Call(camera, "sceCameraRead", 1, block));
            Assert.Equal(CameraNotOpen, Call(camera, "sceCameraGetZoom", 0, block));
            Assert.Equal(0, Call(camera, "sceCameraGetDeviceLocation", 0, block));
            Assert.DoesNotContain("no cameras", CaptureContext.ModelLine(harness.Emu));
        }
    }

    [Fact]
    public void TheCaptureNamesTheModelAndWhatChangesOnIt()
    {
        (HleHarness tv, _) = Make(ConsoleModel.PsTv, 1);
        using (tv)
        {
            string line = Core.Capture.CaptureContext.ModelLine(tv.Emu);
            Assert.StartsWith("model: PS TV (VTE-1000)", line);
            Assert.Contains("ports 1-4", line);
            Assert.Contains("HDMI", line);
        }

        (HleHarness handheld, _) = Make(ConsoleModel.Handheld, 1);
        using (handheld)
        {
            Assert.StartsWith("model: PS Vita handheld (PCH-1000)", Core.Capture.CaptureContext.ModelLine(handheld.Emu));
        }
    }

    [Fact]
    public void TheModelOptionNamesThePsTv()
    {
        Assert.Equal(ConsoleModel.PsTv, ConsoleIdentity.ParseModel("pstv"));
        Assert.Equal(ConsoleModel.PsTv, ConsoleIdentity.ParseModel(" PSTV "));
        Assert.Equal(ConsoleModel.PsTv, ConsoleIdentity.ParseModel("vte-1000"));
        Assert.Equal(ConsoleModel.Handheld, ConsoleIdentity.ParseModel(null));
        Assert.Equal(ConsoleModel.Handheld, ConsoleIdentity.ParseModel("vita"));
        Assert.Equal(ConsoleModel.Handheld, ConsoleIdentity.ParseModel("pch-1000"));
    }
}
