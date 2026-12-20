using VitaSharp.Core.Memory;
using VitaSharp.Core.SaveState;

namespace VitaSharp.Core.Hle.Modules;

// SceHdmiForDriver (os0:kd/hdmi.skprx 3.74, read in the module, study only): the HDMI transmitter (an I2C chip) of the
// PS TV and the development kits, and its CEC link. Its settings answer 0x80370001 for a bad argument; the chip's
// settings answer 0x8037000B when the chip does not take them; a video mode outside the module's table, or one the
// chip refuses, 0x80370004; the audio mode needs a video mode first (0x80370006); the monitor information is 0x80370008
// until a monitor's EDID was read (the buffer zeroed); the raw EDID 0x80370002 before any read. The CEC calls answer
// 0x8037000E on a unit that is not a PS TV, and 0x8037000F while CEC is not running. The module keeps six callback
// slots, the CEC statistics block (0x20 bytes, reset with the time of the reset), the time the CEC was last active
// (a one-touch play within 8 s of it is refused while CEC is off) and a few plain settings. On the handheld there is
// no transmitter to answer and no monitor; every setting the module keeps is kept. The PS TV model has CEC with no
// device on the bus: it turns on and off, and a one-touch play is queued and counted, which is all the calls tell.
public sealed partial class SystemServicesVsh
{
    /// <summary>SceHdmi: a bad argument (0x80370001).</summary>
    const int HDMI_ERR_INVALID_ARGUMENT = unchecked((int)0x80370001);

    /// <summary>SceHdmi: no EDID read yet (0x80370002).</summary>
    const int HDMI_ERR_NO_EDID = unchecked((int)0x80370002);

    /// <summary>SceHdmi: a video mode outside the table or refused by the chip (0x80370004).</summary>
    const int HDMI_ERR_VIDEO_MODE = unchecked((int)0x80370004);

    /// <summary>SceHdmi: no video mode set (0x80370006).</summary>
    const int HDMI_ERR_NO_VIDEO_MODE = unchecked((int)0x80370006);

    /// <summary>SceHdmi: no monitor information (0x80370008).</summary>
    const int HDMI_ERR_NO_MONITOR = unchecked((int)0x80370008);

    /// <summary>SceHdmi: the transmitter did not take the setting (0x8037000B).</summary>
    const int HDMI_ERR_CHIP = unchecked((int)0x8037000B);

    /// <summary>SceHdmi: CEC is not available on this unit (0x8037000E).</summary>
    const int HDMI_ERR_CEC_UNSUPPORTED = unchecked((int)0x8037000E);

    /// <summary>SceHdmi: CEC is not running (0x8037000F).</summary>
    const int HDMI_ERR_CEC_OFF = unchecked((int)0x8037000F);

    const int HdmiCallbackSlots = 6, HdmiCecStatsWords = 8, HdmiMonitorInfoSize = 0xF4, HdmiEdidMinimum = 5;

    /// <summary>The window after the CEC was last active in which a one-touch play is checked (8 s, in microseconds).</summary>
    const ulong HdmiCecActiveWindowUs = 8_000_000;

    /// <summary>How long a one-touch play stays queued (the module's alarm, 5 s, in microseconds).</summary>
    const ulong HdmiCecPlayQueuedUs = 5_000_000;

    /// <summary>The statistics block's words: the time of the first play (two words) and the plays sent.</summary>
    const int HdmiCecStatsTimeLow = 2, HdmiCecStatsTimeHigh = 3, HdmiCecStatsPlays = 4;

    /// <summary>The video mode codes of the module's table (the first word of the mode block).</summary>
    static ReadOnlySpan<ushort> HdmiVideoModeCodes =>
    [
        0x8100, 0x8170, 0x8280, 0x82F0, 0x8300, 0x8370, 0x8480, 0x84F0, 0x8500, 0x8580, 0x8600, 0x8680, 0x8710,
        0x8730, 0x8790, 0x8B00, 0x8C00, 0x8D00, 0x8E00, 0x8F00,
    ];

    [SnapshotMissing] // states of builds before it: no callback, no video mode, nothing kept
    readonly uint[] _hdmiCallbacks = new uint[HdmiCallbackSlots];

    [SnapshotMissing]
    ushort _hdmiVideoMode;

    [SnapshotMissing]
    readonly uint[] _hdmiCecStats = new uint[HdmiCecStatsWords];

    [SnapshotMissing]
    ulong _hdmiCecLastActiveUs;

    /// <summary>CEC is running (the module's state bit 0).</summary>
    [SnapshotMissing]
    bool _hdmiCecOn;

    /// <summary>The last activity's one-touch play was counted (bit 0x1000; a new activity clears it).</summary>
    [SnapshotMissing]
    bool _hdmiCecActivityCounted;

    /// <summary>Until when a one-touch play is queued (bit 0x4000, cleared by a 5 s alarm), in process time.</summary>
    [SnapshotMissing]
    ulong _hdmiCecPlayQueuedUntilUs;

    [SnapshotMissing]
    bool _hdmiPoweredOn;

    [SnapshotMissing]
    uint _hdmiOutputSetting;

    [SnapshotMissing]
    uint _hdmiDisplaySetting;

    [SnapshotMissing]
    uint _hdmiMode;

    [SnapshotMissing]
    uint _hdmiControllerSetting;

    /// <summary>The mode bits of a monitor, as the transmitter's monitor information block has them (the bits SceAVConfig
    /// 3.74 tests).</summary>
    /// <param name="Modes60">+0x1C: bit 0 480p, bit 2 720p 60, bit 3 1080i 60.</param>
    /// <param name="Modes50">+0x24: bit 1 576p, bit 2 720p 50, bit 3 1080i 50.</param>
    /// <param name="Modes1080p">+0x2C: bit 0 1080p 24, bit 1 1080p 60.</param>
    internal readonly record struct HdmiMonitorModes(byte Modes60, byte Modes50, byte Modes1080p)
    {
        /// <summary>The host window: a monitor that accepts every mode of the module's table.</summary>
        public static HdmiMonitorModes Every => new(0x0D, 0x0E, 0x03);
    }

    /// <summary>The monitor on the PS TV model's HDMI port (null: none): the host's, not part of a state.</summary>
    [SnapshotIgnore]
    HdmiMonitorModes? _hdmiMonitor = HdmiMonitorModes.Every;

    /// <summary>A monitor is on the HDMI port: the PS TV model's output is the host window, a monitor that accepts
    /// every video and audio mode of the module's table. The handheld has no transmitter.</summary>
    internal bool HdmiMonitorPresent => Emu.Options.Model == ConsoleModel.PsTv && _hdmiMonitor != null;

    /// <summary>Puts another monitor (null: none) on the HDMI port, for the tests.</summary>
    internal void ConnectHdmiMonitor(HdmiMonitorModes? monitor)
    {
        _hdmiMonitor = monitor;
    }

    /// <summary>The callbacks, the video mode code and the plain settings, for the tests.</summary>
    internal (uint[] Callbacks, ushort VideoMode, uint Output, uint Display, uint Mode, uint Controller) HdmiKernelValues =>
        (_hdmiCallbacks, _hdmiVideoMode, _hdmiOutputSetting, _hdmiDisplaySetting, _hdmiMode, _hdmiControllerSetting);

    /// <summary>The size of the transmitter's monitor information block (ksceHdmiGetMonitorInfo).</summary>
    internal const int HdmiMonitorInfoBytes = HdmiMonitorInfoSize;

    /// <summary>ksceHdmiGetMonitorInfo(void *info): NULL 0x80370001; no monitor's EDID: the 0xF4 bytes zeroed,
    /// 0x80370008; with a monitor (the PS TV model), the block analysed from its EDID and 0 (hdmi.skprx 3.74).</summary>
    [Hle(Nid = 0x8EB0FD9C, Library = "SceHdmiForDriver", Default = true)]
    int ksceHdmiGetMonitorInfo(uint info)
    {
        if (info == 0)
        {
            return HDMI_ERR_INVALID_ARGUMENT;
        }

        return ReadHdmiMonitorInfo(GuestMemory.Span(info, HdmiMonitorInfoSize));
    }

    /// <summary>The monitor information block (0xF4 bytes) into <paramref name="block"/>: no monitor, zeroed and
    /// 0x80370008. The PS TV model's monitor accepts every mode of the table: the mode bits SceAVConfig tests to keep
    /// a resolution are set (+0x1C bits 0, 2, 3: 480p, 720p 60, 1080i 60; +0x24 bits 1, 2, 3: 576p, 720p 50, 1080i 50; +0x2C
    /// bits 0, 1: 1080p 24 and 60, SceAVConfig 3.74), every other field 0; 0.</summary>
    internal int ReadHdmiMonitorInfo(Span<byte> block)
    {
        block[..HdmiMonitorInfoSize].Clear();
        if (!HdmiMonitorPresent || _hdmiMonitor is not { } monitor)
        {
            return HDMI_ERR_NO_MONITOR;
        }

        block[0x1C] = monitor.Modes60;
        block[0x24] = monitor.Modes50;
        block[0x2C] = monitor.Modes1080p;
        return 0;
    }

    /// <summary>ksceHdmiSetVideoMode(const u16 *mode): NULL 0x80370004; the code is kept (one outside the table as no
    /// mode) and sent to the chip: on the handheld nothing takes it (0x80370004); on the PS TV model the monitor
    /// accepts every mode of the table (0).</summary>
    [Hle(Nid = 0x5A212BB3, Library = "SceHdmiForDriver", Default = true)]
    int ksceHdmiSetVideoMode(uint mode)
    {
        if (mode == 0)
        {
            return HDMI_ERR_VIDEO_MODE;
        }

        ushort code = GuestMemory.Read<ushort>(mode);
        bool known = HdmiVideoModeCodes.IndexOf(code) >= 0;
        _hdmiVideoMode = known ? code : (ushort)0;
        return known && HdmiMonitorPresent ? 0 : HDMI_ERR_VIDEO_MODE;
    }

    /// <summary>ksceHdmiSetAvMute(int on): a chip setting; the chip does not take it (0x8037000B).</summary>
    [Hle(Nid = 0xE66D5A4D, Library = "SceHdmiForDriver", Default = true)]
    int ksceHdmiSetAvMute(uint on)
    {
        return HDMI_ERR_CHIP;
    }

    /// <summary>ksceHdmiSetOutputEnable(int on): a chip setting; the chip does not take it (0x8037000B).</summary>
    [Hle(Nid = 0x99A3CABE, Library = "SceHdmiForDriver", Default = true)]
    int ksceHdmiSetOutputEnable(uint on)
    {
        return HDMI_ERR_CHIP;
    }

    /// <summary>ksceHdmiSetAudioMode(const u16 *mode): no video mode 0x80370006; a bad source (word 0 not 0 or 1)
    /// 0x80370001; else the chip does not take it (2, the module's raw chip failure), or, on the PS TV model, the
    /// monitor takes it (0).</summary>
    [Hle(Nid = 0x854EEB78, Library = "SceHdmiForDriver", Default = true)]
    int ksceHdmiSetAudioMode(uint mode)
    {
        if (_hdmiVideoMode == 0)
        {
            return HDMI_ERR_NO_VIDEO_MODE;
        }

        if (mode == 0 || GuestMemory.Read<ushort>(mode) > 1)
        {
            return HDMI_ERR_INVALID_ARGUMENT;
        }

        return HdmiMonitorPresent ? 0 : 2;
    }

    /// <summary>ksceHdmiSetBlankScreen(int on): a chip setting; the chip does not take it (0x8037000B).</summary>
    [Hle(Nid = 0x08AFFB03, Library = "SceHdmiForDriver", Default = true)]
    int ksceHdmiSetBlankScreen(uint on)
    {
        return HDMI_ERR_CHIP;
    }

    /// <summary>ksceHdmiRegisterCallback(int slot, void *callback): slot 0..5 and a callback (else 0x80370001); 0.</summary>
    [Hle(Nid = 0x0F12364A, Library = "SceHdmiForDriver")]
    int ksceHdmiRegisterCallback(uint slot, uint callback)
    {
        if (slot >= HdmiCallbackSlots || callback == 0)
        {
            return HDMI_ERR_INVALID_ARGUMENT;
        }

        _hdmiCallbacks[slot] = callback;
        return 0;
    }

    /// <summary>ksceHdmiUnregisterCallback(int slot): slot 0..5 (else 0x80370001); the module clears slot 0 whatever
    /// the slot (as its code does); 0.</summary>
    [Hle(Nid = 0xE331EC90, Library = "SceHdmiForDriver")]
    int ksceHdmiUnregisterCallback(uint slot)
    {
        if (slot >= HdmiCallbackSlots)
        {
            return HDMI_ERR_INVALID_ARGUMENT;
        }

        _hdmiCallbacks[0] = 0;
        return 0;
    }

    /// <summary>ksceHdmiSetTmdsOutput(int on): resets the chip's output stage; 0.</summary>
    [Hle(Nid = 0x0686FBD6, Library = "SceHdmiForDriver", Default = true)]
    int ksceHdmiSetTmdsOutput(uint on)
    {
        return 0;
    }

    /// <summary>ksceHdmiSetHdcp(int on): resets the chip's HDCP stage; 0.</summary>
    [Hle(Nid = 0xF20529CC, Library = "SceHdmiForDriver", Default = true)]
    int ksceHdmiSetHdcp(uint on)
    {
        return 0;
    }

    /// <summary>ksceHdmiResetTmdsOutput(int on): the output stage reset of 0x0686FBD6; 0.</summary>
    [Hle(Nid = 0xFAB3A2E9, Library = "SceHdmiForDriver", Default = true)]
    int ksceHdmiResetTmdsOutput(uint on)
    {
        return 0;
    }

    /// <summary>ksceHdmiGetEdid(void *buffer, uint size, u8 *length): NULL buffer or length, or a size under 5,
    /// 0x80370001; no EDID read yet 0x80370002.</summary>
    [Hle(Nid = 0x7AD0F6C9, Library = "SceHdmiForDriver", Default = true)]
    int ksceHdmiGetEdid(uint buffer, uint size, uint length)
    {
        if (buffer == 0 || length == 0 || size < HdmiEdidMinimum)
        {
            return HDMI_ERR_INVALID_ARGUMENT;
        }

        return HDMI_ERR_NO_EDID;
    }

    /// <summary>ksceHdmiGetSinkPhysicalAddress(): reads the sink's address from the chip; no answer (0x8037000B).</summary>
    [Hle(Nid = 0xFF5546D8, Library = "SceHdmiForDriver", Default = true)]
    int ksceHdmiGetSinkPhysicalAddress()
    {
        return HDMI_ERR_CHIP;
    }

    /// <summary>ksceHdmiPowerOn(): the first call asks the syscon to power the transmitter (accepted, 0); later ones 0.</summary>
    [Hle(Nid = 0xB04F5B6A, Library = "SceHdmiForDriver", Default = true)]
    int ksceHdmiPowerOn()
    {
        _hdmiPoweredOn = true;
        return 0;
    }

    /// <summary>ksceHdmiSetOutputSetting(int kind, uint value): kind 1 the output setting, kind 2 the display setting
    /// (other kinds nothing); 0.</summary>
    [Hle(Nid = 0x3126A070, Library = "SceHdmiForDriver")]
    int ksceHdmiSetOutputSetting(uint kind, uint value)
    {
        if (kind == 1)
        {
            _hdmiOutputSetting = value;
        }
        else if (kind == 2)
        {
            _hdmiDisplaySetting = value;
        }

        return 0;
    }

    /// <summary>ksceHdmiSetMode(int mode): 0 or 1 kept (others ignored); 0.</summary>
    [Hle(Nid = 0x47894820, Library = "SceHdmiForDriver")]
    int ksceHdmiSetMode(uint mode)
    {
        if (mode < 2)
        {
            _hdmiMode = mode;
        }

        return 0;
    }

    /// <summary>The unit has a CEC link: the PS TV model.</summary>
    bool HdmiCecSupported => Emu.Options.Model == ConsoleModel.PsTv;

    /// <summary>The CEC part of the F8 capture's hdmi: line: nothing while it is off.</summary>
    internal string HdmiCecCaptureText => _hdmiCecOn
        ? $", CEC on, no device, {_hdmiCecStats[HdmiCecStatsPlays]} one-touch plays"
        : "";

    /// <summary>ksceHdmiCecEnable(): CEC runs; 0, also when it already did. Not a PS TV: 0x8037000E.</summary>
    [Hle(Nid = 0xFA30ACFC, Library = "SceHdmiForDriver")]
    internal int ksceHdmiCecEnable()
    {
        if (!HdmiCecSupported)
        {
            return HDMI_ERR_CEC_UNSUPPORTED;
        }

        _hdmiCecOn = true;
        return 0;
    }

    /// <summary>ksceHdmiCecDisable(): CEC stops; 0, also when it was off. Not a PS TV: 0x8037000E.</summary>
    [Hle(Nid = 0x291F000B, Library = "SceHdmiForDriver")]
    internal int ksceHdmiCecDisable()
    {
        if (!HdmiCecSupported)
        {
            return HDMI_ERR_CEC_UNSUPPORTED;
        }

        _hdmiCecOn = false;
        return 0;
    }

    /// <summary>ksceHdmiCecWakeup(): wakes the module's CEC thread while CEC runs; 0. Not a PS TV: 0x8037000E.</summary>
    [Hle(Nid = 0xD929E4E5, Library = "SceHdmiForDriver")]
    int ksceHdmiCecWakeup()
    {
        return HdmiCecSupported ? 0 : HDMI_ERR_CEC_UNSUPPORTED;
    }

    /// <summary>ksceHdmiSetControllerSetting(uint value): kept; 0.</summary>
    [Hle(Nid = 0x05174BC2, Library = "SceHdmiForDriver")]
    int ksceHdmiSetControllerSetting(uint value)
    {
        _hdmiControllerSetting = value;
        return 0;
    }

    /// <summary>ksceHdmiCecOneTouchPlay(int kind): kind 1 and 2 need CEC running (0x8037000F); kind 0 is 0 more than
    /// 8 s after the CEC was last active, else 0x8037000F; other kinds 0x80370001. While CEC runs the play is queued for
    /// 5 s and the call is 0, with or without a device: kind 0 counts one play per activity, kind 1 none, kind 2 one
    /// unless a play is still queued (then it is 0 and nothing changes).</summary>
    [Hle(Nid = 0x4C31F5E8, Library = "SceHdmiForDriver")]
    internal int ksceHdmiCecOneTouchPlay(uint kind)
    {
        if (kind == 0)
        {
            ulong sinceActive = Emu.Kernel.ProcessTimeUs - _hdmiCecLastActiveUs;
            if (sinceActive > HdmiCecActiveWindowUs)
            {
                return 0;
            }
        }
        else if (kind > 2)
        {
            return HDMI_ERR_INVALID_ARGUMENT;
        }

        ulong now = Emu.Kernel.ProcessTimeUs;
        if (kind == 2 && now < _hdmiCecPlayQueuedUntilUs)
        {
            return 0;
        }

        if (!_hdmiCecOn)
        {
            return HDMI_ERR_CEC_OFF;
        }

        if (kind == 2)
        {
            CountCecPlay(now);
        }
        else if (kind == 0 && !_hdmiCecActivityCounted)
        {
            CountCecPlay(now);
            _hdmiCecActivityCounted = true;
        }

        _hdmiCecPlayQueuedUntilUs = now + HdmiCecPlayQueuedUs;
        return 0;
    }

    /// <summary>One more play in the statistics block (the counter stops at its largest value), with the time when none
    /// was kept.</summary>
    void CountCecPlay(ulong now)
    {
        if (_hdmiCecStats[HdmiCecStatsTimeLow] == 0 && _hdmiCecStats[HdmiCecStatsTimeHigh] == 0)
        {
            _hdmiCecStats[HdmiCecStatsTimeLow] = (uint)now;
            _hdmiCecStats[HdmiCecStatsTimeHigh] = (uint)(now >> 32);
        }

        if (_hdmiCecStats[HdmiCecStatsPlays] != uint.MaxValue)
        {
            _hdmiCecStats[HdmiCecStatsPlays]++;
        }
    }

    /// <summary>ksceHdmiCecSetActive(int active): nonzero records the time the CEC was last active; 0.</summary>
    [Hle(Nid = 0xEA486A37, Library = "SceHdmiForDriver")]
    int ksceHdmiCecSetActive(uint active)
    {
        if (active != 0)
        {
            _hdmiCecLastActiveUs = Emu.Kernel.ProcessTimeUs;
            _hdmiCecActivityCounted = false;
        }

        return 0;
    }

    /// <summary>ksceHdmiCecGetStats(uint *stats): NULL or a first word above 0x20 0x80370001; else the eight words of
    /// the statistics block; 0.</summary>
    [Hle(Nid = 0x93AA48AC, Library = "SceHdmiForDriver")]
    internal int ksceHdmiCecGetStats(uint stats)
    {
        if (stats == 0 || GuestMemory.R32(stats) > 0x20)
        {
            return HDMI_ERR_INVALID_ARGUMENT;
        }

        for (int word = 0; word < HdmiCecStatsWords; word++)
        {
            GuestMemory.W32(stats + (uint)(word * 4), _hdmiCecStats[word]);
        }

        return 0;
    }

    /// <summary>ksceHdmiCecResetStats(): the statistics block: size 0x20, counters 0, the reset time; 0.</summary>
    [Hle(Nid = 0x47B753EB, Library = "SceHdmiForDriver")]
    internal int ksceHdmiCecResetStats()
    {
        Array.Clear(_hdmiCecStats);
        _hdmiCecStats[0] = 0x20;
        ulong now = Emu.Kernel.ProcessTimeUs;
        _hdmiCecStats[2] = (uint)now;
        _hdmiCecStats[3] = (uint)(now >> 32);
        return 0;
    }

    /// <summary>ksceHdmiCecGetPowerStatus(): CEC not running (-1); running, the module polls the bus and is -1 only when
    /// another device took it: with no device 0.</summary>
    [Hle(Nid = 0x6D2D10D8, Library = "SceHdmiForDriver")]
    int ksceHdmiCecGetPowerStatus()
    {
        return _hdmiCecOn ? 0 : -1;
    }
}
