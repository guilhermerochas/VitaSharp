using VitaSharp.Core.Memory;
using VitaSharp.Core.SaveState;

namespace VitaSharp.Core.Hle.Modules;

// SceAVConfig (os0:kd/bootimage.skprx, FW 3.74): the audio/video settings the shell changes. Every entry is for system
// programs only (0x80010058 otherwise). The HDMI calls and the master volume belong to the PS Vita TV: on a handheld
// (ksceSblAimgrIsDolce = 0) they answer 0x803A0109. A failed copy out is 0x803A0102. The volume keys, mute and output
// changes are posted to the module's event flag for its worker; here they change the state the getters report.
public sealed partial class VshBridge
{
    /// <summary>SceAVConfig: a volume outside 0..30 (0x803A0105).</summary>
    const int AVC_ERR_VOLUME_RANGE = unchecked((int)0x803A0105);

    const int AVC_ERR_NOT_DOLCE = unchecked((int)0x803A0109), AVC_ERR_COPY = unchecked((int)0x803A0102),
        AVC_ERR_PERM = unchecked((int)0x80010058), AVC_ERR_RANGE = unchecked((int)0x803A0103);

    /// <summary>SceAVConfig: a bad argument (size, resolution, mode; 0x803A0101).</summary>
    const int AVC_ERR_INVALID = unchecked((int)0x803A0101);

    /// <summary>SceAVConfig: no monitor information read yet (0x803A010A).</summary>
    const int AVC_ERR_NO_MONITOR_INFO = unchecked((int)0x803A010A);

    int _shutterVol = 1, _btVol, _btVolChanged, _brightness = 0x10000, _autoSuspend, _dimming, _connectedDevice;
    int _lastVolKey, _soundOutput, _muteRequests;

    bool AvcAllowed => Emu.IsSystemProgram;

    /// <summary>(int *device): the audio devices plugged in (bits: 4 headphones, 2 the dock, 0x400 a microphone, 0x100
    /// the handheld speaker); the emulated unit plays through its own speaker: 0x100.</summary>
    [Hle]
    int sceAVConfigGetConnectedAudioDevice(uint device)
    {
        if (device == 0)
        {
            return AVC_ERR_COPY;
        }

        GuestMemory.W32(device, (uint)(_connectedDevice | 0x100));
        return 0;
    }

    // ---- HDMI (PS TV only). Each entry checks, in the module's order: the caller (0x80010058), a NULL pointer
    // (0x803A0102), the module started (always here), then the unit is a PS TV (0x803A0109 on a handheld).

    /// <summary>The unit is a PS TV (<see cref="ConsoleModel.PsTv"/>): SceSblAIMgr's IsDolce, which every HDMI entry
    /// and the master volume test.</summary>
    bool AvcDolce => Emu.Options.Model == ConsoleModel.PsTv;

    /// <summary>The HDMI resolution code in use (-1 none), as sceAVConfigHdmiSetResolution keeps it: one the monitor has
    /// (<see cref="ResolveHdmiResolution"/>).</summary>
    [SnapshotMissing(-1)] // states of builds before the PS TV model: no resolution asked yet, as the module starts
    int _hdmiResolution = -1;

    /// <summary>The code sceAVConfigHdmiSetResolution was asked for when <see cref="_hdmiResolution"/> was kept, for the F8
    /// capture.</summary>
    [SnapshotMissing(-1)] // states of builds before it: the code kept is the code asked for
    int _hdmiResolutionAsked = -1;

    /// <summary>The HDMI RGB range mode last asked for (sceAVConfigHdmiSetRgbRangeMode, 0..2).</summary>
    [SnapshotMissing(0)] // states of builds before the PS TV model: the mode the module starts with
    int _hdmiRgbRange;

    /// <summary>The PS TV master volume (0..30), kept by sceAVConfigSetMasterVol.</summary>
    [SnapshotMissing(0)] // states of builds before the PS TV model: the value the module starts with
    int _masterVolume;

    /// <summary>The HDMI settings kept on a PS TV, for the tests.</summary>
    internal (int Resolution, int RgbRange, int MasterVolume) AvcHdmiValues => (_hdmiResolution, _hdmiRgbRange, _masterVolume);

    /// <summary>The resolution codes SceAVConfig accepts (480p .. 1080i and the automatic choice 0x10000000).</summary>
    static ReadOnlySpan<int> AvcHdmiResolutions => [AvcHdmi480p, 0x8480, 0x8500, 0x8580, AvcHdmi720p, 0x8680, 0x8710, 0x8730, AvcHdmiAutomatic];

    /// <summary>Resolution codes the module chooses itself, and the automatic choice.</summary>
    const int AvcHdmi480p = 0x8300, AvcHdmi720p = 0x8600, AvcHdmiAutomatic = 0x10000000;

    /// <summary>Where the monitor information block has its mode bits: 60 Hz, 50 Hz, 1080p.</summary>
    const int AvcMonitorModes60 = 0x1C, AvcMonitorModes50 = 0x24, AvcMonitorModes1080p = 0x2C;

    /// <summary>The mode bit of each resolution in the monitor information block, in the order SceAVConfig 3.74 tests
    /// them: from the resolution asked for to the end.</summary>
    static readonly (int Resolution, int Offset, int Bit)[] s_hdmiModeTests =
    [
        (AvcHdmi480p, AvcMonitorModes60, 1 << 0),
        (0x8500, AvcMonitorModes60, 1 << 3),
        (AvcHdmi720p, AvcMonitorModes60, 1 << 2),
        (0x8480, AvcMonitorModes50, 1 << 1),
        (0x8580, AvcMonitorModes50, 1 << 3),
        (0x8680, AvcMonitorModes50, 1 << 2),
        (0x8710, AvcMonitorModes1080p, 1 << 1),
        (0x8730, AvcMonitorModes1080p, 1 << 0),
    ];

    /// <summary>The resolution SceAVConfig 3.74 uses for the one asked for, by the monitor's mode bits: the one asked for
    /// when the monitor has it or one tested after it; else, and for the automatic choice, 720p when the monitor has any
    /// of 720p 60, 576p, 720p 50, 1080i 50, 1080p 24 and 1080p 60 (1080i 60 is not looked at), 480p otherwise.</summary>
    static int ResolveHdmiResolution(int asked, ReadOnlySpan<byte> monitorInfo)
    {
        bool reached = false;
        foreach ((int resolution, int offset, int bit) in s_hdmiModeTests)
        {
            reached |= resolution == asked;
            if (reached && (monitorInfo[offset] & bit) != 0)
            {
                return asked;
            }
        }

        bool above480p = (monitorInfo[AvcMonitorModes60] & 0x04) != 0
            || (monitorInfo[AvcMonitorModes50] & 0x0E) != 0
            || (monitorInfo[AvcMonitorModes1080p] & 0x03) != 0;
        return above480p ? AvcHdmi720p : AvcHdmi480p;
    }

    SystemServicesVsh HdmiKernel => Emu.Hle.Modules.OfType<SystemServicesVsh>().First();

    /// <summary>(struct { uint size; uint ratio; } *ratio): size under 9 (else 0x803A0101); the ratio, in parts per
    /// 10^9 (0.8 .. 1.2), scales both planes of the HDMI head (ksceDisplaySetScaleConf(ratio, 1, plane, 1)).</summary>
    [Hle]
    int sceAVConfigHdmiSetOutScalingRatio(uint ratio)
    {
        if (!AvcAllowed)
        {
            return AVC_ERR_PERM;
        }

        if (ratio == 0)
        {
            return AVC_ERR_COPY;
        }

        if (!AvcDolce)
        {
            return AVC_ERR_NOT_DOLCE;
        }

        if (GuestMemory.R32(ratio) >= 9)
        {
            return AVC_ERR_INVALID;
        }

        float scale = GuestMemory.R32(ratio + 4) / 1e9f;
        Display display = Emu.Hle.Modules.OfType<Display>().First();
        int result = display.SetScaleConf(scale, 1, 0, 1);
        if (result >= 0)
        {
            result = display.SetScaleConf(scale, 1, 1, 1);
        }

        return result;
    }

    /// <summary>The bytes of the transmitter's monitor information block SceAVConfig keeps and hands out (copied to
    /// info+4 by sceAVConfigHdmiGetMonitorInfo).</summary>
    const int AvcMonitorInfoKept = 0x38;

    /// <summary>The first bytes of the monitor information block read when the resolution was last applied.</summary>
    [SnapshotMissing] // states of builds before it: nothing read yet, as the module starts
    readonly byte[] _hdmiMonitorInfo = new byte[AvcMonitorInfoKept];

    /// <summary>The module's cache flag: a monitor information block was read (and kept) when a resolution was applied.</summary>
    [SnapshotMissing]
    bool _hdmiMonitorInfoKept;

    /// <summary>What the last sceAVConfigHdmiGetMonitorInfo answered (null: never called), for the F8 capture.</summary>
    [SnapshotMissing]
    int? _hdmiLastMonitorInfoResult;

    /// <summary>(struct { uint size; ... } *info, 0x40 bytes): size above 0x40 0x803A0101; before a resolution was
    /// applied (nothing kept) 0x803A010A; else the 0x38 bytes kept from the transmitter's monitor information, copied to
    /// info+4, and 0 (SceAVConfig 3.74).</summary>
    [Hle]
    int sceAVConfigHdmiGetMonitorInfo(uint info)
    {
        if (!AvcAllowed)
        {
            return AVC_ERR_PERM;
        }

        if (info == 0)
        {
            return AVC_ERR_COPY;
        }

        if (!AvcDolce)
        {
            return AVC_ERR_NOT_DOLCE;
        }

        int result;
        if (GuestMemory.R32(info) > 0x40)
        {
            result = AVC_ERR_INVALID;
        }
        else if (!_hdmiMonitorInfoKept)
        {
            result = AVC_ERR_NO_MONITOR_INFO;
        }
        else
        {
            _hdmiMonitorInfo.CopyTo(GuestMemory.Span(info + 4, AvcMonitorInfoKept));
            result = 0;
        }

        _hdmiLastMonitorInfoResult = result;
        return result;
    }

    /// <summary>(int resolution, int mode): a resolution of the module's list (else 0x803A0101), kept and sent to the
    /// transmitter, which the monitor accepts; 0. Applying it reads the transmitter's monitor information
    /// (ksceHdmiGetMonitorInfo) and, when one answers, keeps its first 0x38 bytes for sceAVConfigHdmiGetMonitorInfo and the
    /// resolution the monitor has (<see cref="ResolveHdmiResolution"/>); mode 1 keeps the one asked for without that test.
    /// Without a monitor the one asked for is kept.</summary>
    [Hle]
    int sceAVConfigHdmiSetResolution(int resolution, int mode)
    {
        if (!AvcAllowed)
        {
            return AVC_ERR_PERM;
        }

        if (!AvcDolce)
        {
            return AVC_ERR_NOT_DOLCE;
        }

        if (AvcHdmiResolutions.IndexOf(resolution) < 0)
        {
            return AVC_ERR_INVALID;
        }

        _hdmiResolutionAsked = resolution;
        _hdmiResolution = resolution;
        Span<byte> monitorInfo = stackalloc byte[SystemServicesVsh.HdmiMonitorInfoBytes];
        if (HdmiKernel.ReadHdmiMonitorInfo(monitorInfo) == 0)
        {
            monitorInfo[..AvcMonitorInfoKept].CopyTo(_hdmiMonitorInfo);
            _hdmiMonitorInfoKept = true;
            if (mode != 1)
            {
                _hdmiResolution = ResolveHdmiResolution(resolution, monitorInfo);
            }
        }

        return 0;
    }

    /// <summary>The F8 capture's HDMI line: the monitor, the resolution in use and the one asked for, whether the
    /// monitor information is kept and what sceAVConfigHdmiGetMonitorInfo last answered.</summary>
    internal string AvcHdmiCaptureLine()
    {
        if (!AvcDolce)
        {
            return "hdmi: none (handheld, no HDMI port)";
        }

        bool monitor = HdmiKernel.HdmiMonitorPresent;
        string resolution = _hdmiResolution < 0 ? "none asked" : $"0x{_hdmiResolution:X} ({DescribeKeptHdmiResolution(monitor)})";
        string last = _hdmiLastMonitorInfoResult is { } result ? $"0x{result:X8}" : "never called";
        string kept = _hdmiMonitorInfoKept
            ? $"yes (modes +0x1C 0x{_hdmiMonitorInfo[0x1C]:X2}, +0x24 0x{_hdmiMonitorInfo[0x24]:X2}, +0x2C 0x{_hdmiMonitorInfo[0x2C]:X2})"
            : "no";
        return $"hdmi: monitor {(monitor ? "yes" : "no")}, resolution {resolution}, monitor info kept {kept}, last sceAVConfigHdmiGetMonitorInfo {last}{HdmiKernel.HdmiCecCaptureText}";
    }

    /// <summary>The picture of the resolution in use and, when it is not the one asked for, what was asked: "automatic ->
    /// 720p ...". The automatic choice still kept (mode 1) is shown as 720p by the module.</summary>
    string DescribeKeptHdmiResolution(bool monitor)
    {
        int asked = _hdmiResolutionAsked < 0 ? _hdmiResolution : _hdmiResolutionAsked;
        if (asked == AvcHdmiAutomatic)
        {
            return monitor
                ? $"automatic -> {DescribeHdmiResolution(_hdmiResolution == AvcHdmiAutomatic ? AvcHdmi720p : _hdmiResolution)}"
                : "automatic, no monitor to choose by";
        }

        string picture = DescribeHdmiResolution(_hdmiResolution);
        return asked == _hdmiResolution ? picture : $"0x{asked:X} asked -> {picture}";
    }

    /// <summary>The picture of an SceAVConfig resolution code (the HDMI timings of the display module's table).</summary>
    static string DescribeHdmiResolution(int resolution) => resolution switch
    {
        0x8300 => "480p 60 Hz, 720x480, standard definition",
        0x8480 => "576p 50 Hz, 720x576, standard definition",
        0x8500 => "1080i 60 Hz, 1920x1080, 16:9",
        0x8580 => "1080i 50 Hz, 1920x1080, 16:9",
        0x8600 => "720p 60 Hz, 1280x720, 16:9",
        0x8680 => "720p 50 Hz, 1280x720, 16:9",
        0x8710 => "1080p 60 Hz, 1920x1080, 16:9",
        0x8730 => "1080p 24 Hz, 1920x1080, 16:9",
        _ => "automatic",
    };

    /// <summary>(int mode, ...): the RGB range 0..2 (else 0x803A0101), kept for the current resolution; 0.</summary>
    [Hle]
    int sceAVConfigHdmiSetRgbRangeMode(int mode, int a)
    {
        if (!AvcAllowed)
        {
            return AVC_ERR_PERM;
        }

        if (!AvcDolce)
        {
            return AVC_ERR_NOT_DOLCE;
        }

        if ((uint)mode > 2)
        {
            return AVC_ERR_INVALID;
        }

        _hdmiRgbRange = mode;
        return 0;
    }

    /// <summary>(int kind): only kind 2 (else 0x803A0101), passed to ksceHdmiCecOneTouchPlay.</summary>
    [Hle]
    int sceAVConfigHdmiCecCmdOneTouchPlay(int kind)
    {
        if (!AvcAllowed)
        {
            return AVC_ERR_PERM;
        }

        if (!AvcDolce)
        {
            return AVC_ERR_NOT_DOLCE;
        }

        return kind == 2 ? HdmiKernel.ksceHdmiCecOneTouchPlayThroughEntry(2) : AVC_ERR_INVALID;
    }

    /// <summary>(): ksceHdmiCecDisable on a PS TV.</summary>
    [Hle]
    int sceAVConfigHdmiCecDisable() => !AvcAllowed ? AVC_ERR_PERM : AvcDolce ? HdmiKernel.ksceHdmiCecDisableThroughEntry() : AVC_ERR_NOT_DOLCE;

    /// <summary>(): ksceHdmiCecEnable on a PS TV.</summary>
    [Hle]
    int sceAVConfigHdmiCecEnable() => !AvcAllowed ? AVC_ERR_PERM : AvcDolce ? HdmiKernel.ksceHdmiCecEnableThroughEntry() : AVC_ERR_NOT_DOLCE;

    /// <summary>(): ksceHdmiCecResetStats on a PS TV.</summary>
    [Hle]
    int sceAVConfigHdmiClearCecInfo() => !AvcAllowed ? AVC_ERR_PERM : AvcDolce ? HdmiKernel.ksceHdmiCecResetStatsThroughEntry() : AVC_ERR_NOT_DOLCE;

    /// <summary>(uint *info, 0x20 bytes): size up to 0x20 (else 0x803A0101); the CEC statistics (ksceHdmiCecGetStats).</summary>
    [Hle]
    int sceAVConfigHdmiGetCecInfo(uint info)
    {
        if (!AvcAllowed)
        {
            return AVC_ERR_PERM;
        }

        if (info == 0)
        {
            return AVC_ERR_COPY;
        }

        if (!AvcDolce)
        {
            return AVC_ERR_NOT_DOLCE;
        }

        return GuestMemory.R32(info) > 0x20 ? AVC_ERR_INVALID : HdmiKernel.ksceHdmiCecGetStatsThroughEntry(info);
    }

    // ---- the PS TV master volume (handheld: 0x803A0109; no NULL check before it)

    /// <summary>(int *vol): the master volume.</summary>
    [Hle]
    int sceAVConfigGetMasterVol(uint vol)
    {
        if (!AvcAllowed)
        {
            return AVC_ERR_PERM;
        }

        if (!AvcDolce)
        {
            return AVC_ERR_NOT_DOLCE;
        }

        if (vol == 0)
        {
            return AVC_ERR_COPY;
        }

        GuestMemory.W32(vol, (uint)_masterVolume);
        return 0;
    }

    /// <summary>(int vol): 0..30 (else 0x803A0103), kept and posted to the module's worker.</summary>
    [Hle]
    int sceAVConfigSetMasterVol(int vol)
    {
        if (!AvcAllowed)
        {
            return AVC_ERR_PERM;
        }

        if (!AvcDolce)
        {
            return AVC_ERR_NOT_DOLCE;
        }

        if ((uint)vol > 30)
        {
            return AVC_ERR_RANGE;
        }

        _masterVolume = vol;
        return 0;
    }

    /// <summary>(): stores the master volume in the registry (/CONFIG/SOUND/master_volume).</summary>
    [Hle]
    int sceAVConfigWriteMasterVol()
    {
        if (!AvcAllowed)
        {
            return AVC_ERR_PERM;
        }

        if (!AvcDolce)
        {
            return AVC_ERR_NOT_DOLCE;
        }

        Firmware.Registry.For(Emu.Options.FsRoot).SetInt("/CONFIG/SOUND", "master_volume", _masterVolume);
        return 0;
    }
    // ---- volumes
    /// <summary>The camera shutter sound volume the module keeps (+0x13C; no permission check, plain read).</summary>
    [Hle] int sceAVConfigGetShutterVol() => _shutterVol;

    /// <summary>(int *vol, int *changed): the Bluetooth headset volume and whether it changed since the last read
    /// (the module clears that flag as it reads it).</summary>
    [Hle]
    int sceAVConfigGetBtVol(uint vol, uint changed)
    {
        if (!AvcAllowed)
        {
            return AVC_ERR_PERM;
        }

        int v = _btVol, c = _btVolChanged;
        _btVolChanged = 0;
        if (vol == 0)
        {
            return AVC_ERR_COPY;
        }

        GuestMemory.W32(vol, (uint)v);
        if (changed == 0)
        {
            return AVC_ERR_COPY;
        }

        GuestMemory.W32(changed, (uint)c);
        return 0;
    }

    /// <summary>(int volume, ...): the system volume 0..30 (the shell's volume bar); kept for GetSystemVol.</summary>
    [Hle]
    int sceAVConfigSetSystemVol(int volume, int a1, int a2)
    {
        if (!AvcAllowed)
        {
            return AVC_ERR_PERM;
        }

        if ((uint)volume > 30)
        {
            return AVC_ERR_VOLUME_RANGE;
        }

        _systemVolume = volume;
        // the worker's set-volume event takes the mute off too: the shell sets the same volume again to bring the sound back
        Emu.Vita.SetSystemMute(false, Emu.Describe());
        Emu.Vita.SetSystemVolume(volume, Emu.Describe());
        return 0;
    }
    int _systemVolume = -1;

    /// <summary>(int volume): stores the system volume in the registry (/CONFIG/SOUND/main_volume) so it survives a
    /// restart.</summary>
    [Hle]
    int sceAVConfigWriteRegSystemVol(int volume)
    {
        if (!AvcAllowed)
        {
            return AVC_ERR_PERM;
        }

        Firmware.Registry.For(Emu.Options.FsRoot).SetInt("/CONFIG/SOUND", "main_volume", volume);
        return 0;
    }

    /// <summary>(int key): a volume key press from the shell (up/down/mute): the module's worker steps the volume.</summary>
    [Hle]
    int sceAVConfigSendVolKey(int key)
    {
        if (!AvcAllowed)
        {
            return AVC_ERR_PERM;
        }

        _lastVolKey = key;
        int v = CurrentSystemVolume();
        if ((key & 1) != 0 && v < 30)
        {
            _systemVolume = v + 1;
        }

        if ((key & 2) != 0 && v > 0)
        {
            _systemVolume = v - 1;
        }

        if (_systemVolume >= 0)
        {
            Emu.Vita.SetSystemVolume(_systemVolume, Emu.Describe());
        }

        return 0;
    }

    /// <summary>Mutes the output (the shell: both volume buttons held): SceAVConfig 3.74 (0x8100211c) sends its worker event
    /// 4, which sets the muted flag (read back by sceAVConfigGetVolCtrlEnable) and mutes the codec; the output is silent
    /// until the next sceAVConfigSetSystemVol.</summary>
    [Hle]
    int sceAVConfigMuteOn()
    {
        if (!AvcAllowed)
        {
            return AVC_ERR_PERM;
        }
        _muteRequests++;
        Emu.Vita.SetSystemMute(true, Emu.Describe());
        return 0;
    }

    /// <summary>(int what, int value): a registry setting changed that the module follows (0: the sound output
    /// 0..1, 1/2/4: speaker mute and outputs 0..1, 3: a delay up to 0x119BF us); out of range 0x80010016.</summary>
    [Hle]
    int sceAVConfigChangeReg(int what, int value)
    {
        if (!AvcAllowed)
        {
            return AVC_ERR_PERM;
        }

        if (what is 0 or 1 or 2 or 4 && (uint)value > 1)
        {
            return ERR_EINVAL;
        }

        if (what is < 0 or > 4)
        {
            return ERR_EINVAL;
        }

        if (what == 0)
        {
            _soundOutput = value;
        }

        return 0;
    }

    /// <summary>(int callback): drops the callback sceAVConfigRegisterCallback registered (which keeps none).</summary>
    [Hle] int sceAVConfigUnRegisterCallback(int cb) => AvcAllowed ? 0 : AVC_ERR_PERM;

    int CurrentSystemVolume()
    {
        if (_systemVolume >= 0)
        {
            return _systemVolume;
        }

        if (Emu.Vita.SystemVolume >= 0)
        {
            return Emu.Vita.SystemVolume;
        }

        return Firmware.Registry.For(Emu.Options.FsRoot).TryGetInt("/CONFIG/SOUND", "main_volume", out int v) && (uint)v <= 30 ? v : 20;
    }

    // ---- display brightness and the idle timers
    /// <summary>(int *max): the panel's maximum brightness (kscePowerGetDisplayMaxBrightness): 0x10000 on the OLED.</summary>
    [Hle]
    int sceAVConfigGetDisplayMaxBrightness(uint max)
    {
        if (!AvcAllowed)
        {
            return AVC_ERR_PERM;
        }

        if (max == 0)
        {
            return AVC_ERR_COPY;
        }

        GuestMemory.W32(max, 0x10000);
        return 0;
    }

    /// <summary>(int level): the screen brightness, capped at the maximum, kept (+0x154) and set on the panel.</summary>
    [Hle]
    int sceAVConfigSetDisplayBrightness(int level)
    {
        if (!AvcAllowed)
        {
            return AVC_ERR_PERM;
        }

        _brightness = (int)Math.Min((uint)level, 0x10000u);
        return 0;
    }

    /// <summary>(int seconds): the display off after that time without activity and the standby 15 s later, 0 = never
    /// (<see cref="Kernel.SystemPower.SetAutoSuspend"/>).</summary>
    [Hle]
    int sceAVConfigSetAutoSuspend(int seconds)
    {
        if (!AvcAllowed)
        {
            return AVC_ERR_PERM;
        }
        _autoSuspend = seconds;
        Emu.Vita.Power.SetAutoSuspend((uint)seconds, !AvcDolce, Emu.Describe());
        return 0;
    }

    /// <summary>(int seconds): another time for now, until sceAVConfigClearAutoSuspend2; not a tick.</summary>
    [Hle]
    int sceAVConfigSetAutoSuspend2(int seconds)
    {
        if (!AvcAllowed)
        {
            return AVC_ERR_PERM;
        }

        Emu.Vita.Power.SetIdleTimes((uint)seconds, !AvcDolce, Emu.Describe());
        return 0;
    }

    /// <summary>Back to the user's choice in Settings (/CONFIG/POWER_SAVING/suspend_interval; 180 s when the registry
    /// has none, as the module).</summary>
    [Hle]
    int sceAVConfigClearAutoSuspend2()
    {
        if (!AvcAllowed)
        {
            return AVC_ERR_PERM;
        }

        Firmware.Registry registry = Firmware.Registry.For(Emu.Options.FsRoot);
        int seconds = registry.TryGetInt("/CONFIG/POWER_SAVING", "suspend_interval", out int chosen) ? chosen : 180;
        Emu.Vita.Power.SetAutoSuspend((uint)seconds, !AvcDolce, Emu.Describe());
        return 0;
    }

    /// <summary>(int seconds): the screen auto-dim time; PS TV only on 3.74 (handheld: 0x803A0109). On a PS TV the
    /// time is kept and becomes ScePower's idle timer 1 (kscePowerSetIdleTimer(1, seconds * 10^6)); 0.</summary>
    [Hle]
    int sceAVConfigSetAutoDisplayDimming(int seconds)
    {
        if (!AvcAllowed)
        {
            return AVC_ERR_PERM;
        }

        if (!AvcDolce)
        {
            return AVC_ERR_NOT_DOLCE;
        }

        _dimming = seconds;
        Emu.Hle.Modules.OfType<PowerKernel>().FirstOrDefault()?.SetIdleTimer(1, (long)(uint)seconds * 1_000_000);
        return 0;
    }
}

// SceBbmc: the 3G modem (baseband) manager. Its kernel module starts its state only on a unit with a modem; on the
// Wi-Fi PCH-1000 that state pointer stays NULL and every entry answers 0x80330003 (not initialized). Callers that are
// not system programs (and have no QA/test flag) get 0x80010058 first.
public sealed partial class SystemServicesVsh
{
    const int BBMC_ERR_NO_MODEM = unchecked((int)0x80330003), BBMC_ERR_PERM = unchecked((int)0x80010058);

    int Bbmc() => Emu.IsSystemProgram ? BBMC_ERR_NO_MODEM : BBMC_ERR_PERM;

    [Hle("sceBbmcTurnOn", Default = true)]
    [Hle("sceBbmcTurnOff", Default = true)]
    [Hle("sceBbmcClearEvent", Default = true)]
    [Hle("sceBbmcSetLPMMode", Default = true)]
    [Hle("sceBbmcReserveOperationMode", Default = true)]
    [Hle("sceBbmcResumeSubscriberCallback", Default = true)]
    [Hle("sceBbmcUnsubscribeFeature", Default = true)]
    [Hle("sceBbmcSubscribeFeatureId", Default = true)]
    [Hle("sceBbmcNetworkScanStart", Default = true)]
    [Hle("sceBbmcNetworkScanAbort", Default = true)]
    [Hle("sceBbmcNetworkScanDone", Default = true)]
    [Hle("sceBbmcGetNetworkInfo", Default = true)]
    [Hle("sceBbmcNetGetRejectCause", Default = true)]
    [Hle("sceBbmcGetComFirmVersion", Default = true)]
    [Hle("sceBbmcGetDriverInfo", Default = true)]
    [Hle("sceBbmcGetFailureInfo", Default = true)]
    [Hle("sceBbmcIsAbleToRunUnderCurrentTemp", Default = true)]
    [Hle("sceBbmcVerifyPin", Default = true)]
    [Hle("sceBbmcUnblockPin", Default = true)]
    [Hle("sceBbmcGetPinStatus", Default = true)]
    [Hle("sceBbmcGetCKStatus", Default = true)]
    [Hle("sceBbmcDepersonalizeCK", Default = true)]
    [Hle("sceBbmcUnblockCK", Default = true)]
    [Hle("sceBbmcSimGetPLMNModeBit", Default = true)]
    [Hle("sceBbmcSetupGetValueStart", Default = true)]
    [Hle("sceBbmcSetupGetValueDone", Default = true)]
    [Hle("sceBbmcSetupSetValue", Default = true)]
    [Hle("sceBbmcSMSSend", Default = true)]
    [Hle("sceBbmcSMSGetListStart", Default = true)]
    [Hle("sceBbmcSMSGetListDone", Default = true)]
    [Hle("sceBbmcSMSReadStart", Default = true)]
    [Hle("sceBbmcSMSReadDone", Default = true)]
    [Hle("sceBbmcSMSReadAck", Default = true)]
    [Hle("sceBbmcPacketGetLastCallEndReason", Default = true)]
    [Hle("sceBbmcPacketReleasePDPContext", Default = true)]
    [Hle("sceBbmcPacketGetCurrentBearerTech", Default = true)]
    [Hle("sceBbmcPacketIfSetControlFlag", Default = true)]
    [Hle("sceBbmcPacketIfClearControlFlag", Default = true)]
    [Hle("sceBbmcPacketIfGetControlFlag", Default = true)]
    [Hle("sceBbmcGpsCellGetLocationInfoStart", Default = true)]
    [Hle("sceBbmcGpsCellGetLocationInfoDone", Default = true)]
    [Hle("sceBbmcGetFileRefreshDetail", Default = true)]
    [Hle("sceBbmcFileRefreshResponse", Default = true)]
    [Hle("sceBbmcDLUpdaterGetLatestArchiveVersion", Default = true)]
    [Hle("sceBbmcDLUpdaterGetArchiveVersion", Default = true)]
    [Hle("sceBbmcDLUpdaterCheckComVersion", Default = true)]
    int sceBbmcNoModem() => Bbmc();

    /// <summary>The modem's USB interface (for tethering a PC): with no modem state these return 0x80330003 at once
    /// (before any permission check: they are called from the USB settings).</summary>
    [Hle("sceBbmcUsbExtIfStart", Default = true)]
    [Hle("sceBbmcUsbExtIfStop", Default = true)]
    int sceBbmcUsbExtIf(int mode) => BBMC_ERR_NO_MODEM;
}
