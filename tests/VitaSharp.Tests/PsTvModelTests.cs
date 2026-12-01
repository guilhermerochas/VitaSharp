using VitaSharp.Core.Hle;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Host;
using VitaSharp.Core.Input;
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
            Core.Firmware.Registry registry = Core.Firmware.Registry.For(harness.Emu.Options.FsRoot);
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
            Assert.Equal(AvcNoMonitorInfo, Call(vsh, "sceAVConfigHdmiGetMonitorInfo", monitor));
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
