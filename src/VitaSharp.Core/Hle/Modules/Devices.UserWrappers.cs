using VitaSharp.Core.Memory;

namespace VitaSharp.Core.Hle.Modules;

// User wrappers and small device services of FW 3.74: avcodec_us.suprx and driver_us.suprx forward these to the
// kernel syscalls of the same name with an underscore (or, for the SceAvcodecUser entries, to the same kernel entry),
// arguments unchanged; the kernel side (bootimage SceAVConfig, SceCtrl, SceUdcd, SceHid, SceCodecEngineWrapper)
// answers for a handheld PCH-1000 without HDMI, USB host devices or external controllers.

public sealed partial class Videodec
{
    [Hle("sceAvcdecCsc")] int CscUser(uint dst, uint src) => CscThroughEntry(dst, src);
    [Hle("sceM4vdecCsc")] int M4vCscUser(uint dst, uint src) => CscThroughEntry(dst, src);
    [Hle("sceAvcdecDecodeNalAu")] int DecodeNalAuUser(uint ctrl, uint au, uint array) => DecodeNalAuThroughEntry(ctrl, au, array);
    [Hle("sceAvcdecDecodeNalAuWithWorkPicture")] int DecodeNalAuWithWorkUser(uint ctrl, uint au, uint array, uint work) => DecodeNalAuThroughEntry(ctrl, au, array);
    [Hle("sceAvcdecDecodeAuNalAuNongameapp")] int DecodeAuNalAuUser(uint ctrl, uint au, uint ready) => DecodeAuNalAuThroughEntry(ctrl, au, ready);
    [Hle("sceAvcdecDecodeWithWorkPicture")] int DecodeWithWorkUser(uint ctrl, uint au, uint array, uint work) => sceAvcdecDecodeThroughEntry(ctrl, au, array);
    [Hle("sceAvcdecDecodeSetUserDataSei1FieldMemSizeNongameapp")] int SetUserDataSeiMemSizeUser(uint ctrl, int size) => SetMode(ctrl, 5, size);
    [Hle("sceAvcdecGetSeiUserDataNongameapp")] int GetSeiUserDataUser(uint ctrl, uint data, uint info) => GetSeiUserDataThroughEntry(ctrl, data, info);
    [Hle("sceAvcdecRegisterCallbackNongameapp")] int RegisterCallbackUser(uint ctrl, uint callback, uint events) => RegisterCallbackThroughEntry(ctrl, callback, events);
    [Hle("sceAvcdecSetRecoveryPointSEIMode")] int SetRecoveryPointSeiModeUser(uint codecType, int mode) => SetLibraryMode("sceAvcdecSetRecoveryPointSEIMode", codecType, 2, mode, 1);
    [Hle("sceAvcdecUnregisterCallbackNongameapp")] int UnregisterCallbackUser(uint ctrl) => UnregisterCallbackThroughEntry(ctrl);
    [Hle("sceAvcdecUnregisterCallbackWithCbidInternal")]
    [Hle("sceAvcdecUnregisterCallbackWithCbidNongameapp")]
    int UnregisterCallbackWithCbidUser(uint ctrl, uint cbid) => UnregisterCallbackWithCbidThroughEntry(ctrl, cbid);
    [Hle("sceM4vdecCreateDecoder")] int M4vCreateDecoderUser(uint codecType, uint ctrl, uint query) => M4vCreateDecoderThroughEntry(codecType, ctrl, query);
    [Hle("sceM4vdecDecodeStop")] int M4vDecodeStopUser(uint ctrl, uint array) => M4vDecodeStopThroughEntry(ctrl, array);
    [Hle("sceVideodecQueryInstanceNongameapp")] int QueryInstanceUser(uint query) => QueryInstanceThroughEntry(query);
}

public sealed partial class AppMgr
{
    // driver_us.suprx: the same arguments to the syscall (a scratch option block added where the kernel reads one)
    [Hle("sceAppMgrAppMount")] int AppMountUser(uint param) => _sceAppMgrAppMountThroughEntry(param, 0);
    [Hle("sceAppMgrAppUmount")] int AppUmountUser(uint mountPoint) => _sceAppMgrAppUmountThroughEntry(mountPoint, 0);
    [Hle("sceAppMgrUmountByPid")] int UmountByPidUser(uint param) => _sceAppMgrUmountByPidThroughEntry(param);
    [Hle("sceAppMgrGetUserDirPathById")] int GetUserDirPathByIdUser(uint param, uint path) => _sceAppMgrGetUserDirPathByIdThroughEntry(param, path);
    [Hle("sceAppMgrGetVs0UserDataDrive")] int GetVs0UserDataDriveUser(uint id) => _sceAppMgrGetVs0UserDataDriveThroughEntry(id);
    [Hle("sceAppMgrGetVs0UserModuleDrive")] int GetVs0UserModuleDriveUser(uint id) => _sceAppMgrGetVs0UserDataDriveThroughEntry(id);
    [Hle("sceAppMgrGetSaveDataInfoForSpecialExport")] int GetSaveDataInfoForSpecialExportUser(uint path, uint accountId) => _sceAppMgrGetSaveDataInfoForSpecialExportThroughEntry(path, accountId, 0);
}

public sealed partial class AppMgrShell
{
    [Hle("sceAppMgrGetCurrentBgmState")] int GetCurrentBgmStateUser(uint pid, uint state) => _sceAppMgrGetCurrentBgmStateThroughEntry(pid, state);
    [Hle("sceAppMgrGetFgAppInfo")] int GetFgAppInfoUser(uint info) => _sceAppMgrGetFgAppInfoThroughEntry(info);
    [Hle("sceAppMgrGetRawPathOfApp0ByPidForShell")] int GetRawPathOfApp0ByPidUser(int pid, uint path) => _sceAppMgrGetRawPathOfApp0ByPidForShellThroughEntry(pid, path);
    [Hle("sceAppMgrLaunchVideoStreamingApp")] int LaunchVideoStreamingAppUser(uint extra, uint size, uint opt) => _sceAppMgrLaunchVideoStreamingAppThroughEntry(extra, size, opt);

    /// <summary>(SceUID appId): the shell ends an application by application id (as DestroyAppByAppId, shell only).</summary>
    [Hle]
    int sceAppMgrDestroyOtherAppByAppIdForShell(int appId)
    {
        if (!Emu.IsShell)
        {
            return ERR_SHELL_ONLY;
        }

        if (Emu.Vita.ByAppId(appId) is not { IsShell: false } p)
        {
            return ERR_NOT_FOUND;
        }

        p.Terminate("ended by the shell (sceAppMgrDestroyOtherAppByAppIdForShell)");
        return 0;
    }

    /// <summary>Whether an application other than the shell and the caller runs.</summary>
    [Hle] int sceAppMgrIsOtherAppPresent() => Emu.Vita.Processes.Any(p => !p.IsShell && p != Emu) ? 1 : 0;

    /// <summary>(int state): the form 1 of the impose (system menu) state, kept in the state block like form 2.</summary>
    [Hle]
    int sceAppMgrSetSystemImposeState(int state)
    {
        SetAppMgrState(0x14, state);
        return 0;
    }

    /// <summary>(int port, int a, int b): form 1 of taking the audio output exclusively.</summary>
    [Hle] int sceAppMgrAcquireSoundOutExclusive(int port, int a, int b) => sceAppMgrAcquireSoundOutExclusive2ThroughEntry(port, a, b, 0);
    [Hle] int sceAppMgrReleaseSoundOutExclusive(int port) => sceAppMgrReleaseSoundOutExclusive2ThroughEntry(port);

    /// <summary>(int priority): the music player takes the BGM port (the shell's playback).</summary>
    [Hle]
    int sceAppMgrAcquireBgmPortForMusicPlayer(int priority) // fixed 0x82 (appmgr 0x81007248)
    {
        Emu.BgmPriority = 0x82;
        return 0;
    }

    /// <summary>(int appId, int priority): BGM priority under a system chat (kept like SetBgmSubPriority).</summary>
    [Hle] int sceAppMgrSetBgmSubPriorityForSystemChat(int appId, int priority) => sceAppMgrSetBgmSubPriorityThroughEntry(appId, priority);

    /// <summary>(int mode): the shell tells appmgr the LiveArea mode (form of NotifyLiveBoardModeForShell).</summary>
    [Hle] int sceAppMgrSendLiveBoardMode(int mode) => sceAppMgrNotifyLiveBoardModeForShellThroughEntry(mode);

    /// <summary>(SceUID appId, int state): the info bar state of another application, set by the shell.</summary>
    [Hle]
    int sceAppMgrSetInfobarStateForShellByAppId(int appId, int visible, int color, int transparency)
    {
        if (!Emu.IsShell)
        {
            return ERR_SHELL_ONLY;
        }

        return Emu.Vita.ByAppId(appId) == null ? ERR_NOT_FOUND : 0;
    }
}

public sealed partial class SystemServicesVsh
{
    /// <summary>SCE_RTC_ERROR_INVALID_VALUE (0x80251000).</summary>
    const int RTC_ERR_INVALID_VALUE = unchecked((int)0x80251000);
    /// <summary>SceUdcd: no USB function driver is registered/active (0x8024300A).</summary>
    const int UDCD_ERR_DRIVER_NOT_ACTIVE = unchecked((int)0x8024300A);

    // ---- SceDrmBridge (driver_us user entries and the kernel bridge): PS Vita TV / Remote Play DRM helpers
    /// <summary>(SceRtcTick *tick): the trusted clock (as _vshRtcGetCurrentSecureTick).</summary>
    [Hle("sceDrmBridgeGetCurrentSecureTick")]
    [Hle("_sceDrmBridgeGetCurrentSecureTick")]
    int DrmBridgeGetCurrentSecureTick(uint tick)
    {
        if (tick == 0)
        {
            return RTC_ERR_INVALID_VALUE;
        }

        GuestMemory.Write(tick, Rtc.NowTick);
        return 0;
    }

    /// <summary>The Remote Play debug QA flag: off on a retail unit.</summary>
    [Hle("sceDrmBridgeIsAllowRemotePlayDebug")]
    [Hle("_sceDrmBridgeIsAllowRemotePlayDebug")]
    int DrmBridgeIsAllowRemotePlayDebug() => 0;

    /// <summary>The "mlnpsnl" authentication with the game card's security chip: no game card in the slot
    /// (0x80870001, as _vshSblGcAuthMgrMlnpsnlAuth1).</summary>
    [Hle("sceDrmBridgeMlnpsnlAuth1")]
    [Hle("_sceDrmBridgeMlnpsnlAuth1")]
    [Hle("sceDrmBridgeMlnpsnlAuth2")]
    [Hle("_sceDrmBridgeMlnpsnlAuth2")]
    int DrmBridgeMlnpsnlAuth(uint request, uint tick, uint response, uint opt) => NPDRM_ERR_INVALID;

    // ---- SceHid: consumer-control (media keys) and mouse hints; nothing is attached
    [Hle("sceHidConsumerControlEnumerate")] int HidConsumerEnumerate(uint handles, int count) => 0;
    [Hle("sceHidConsumerControlRead")] int HidConsumerRead(uint handle, uint reports, int n) => 0;
    [Hle("sceHidConsumerControlRegisterEnumHintCallback")]
    [Hle("sceHidConsumerControlRegisterReadHintCallback")]
    [Hle("sceHidConsumerControlUnregisterEnumHintCallback")]
    [Hle("sceHidConsumerControlUnregisterReadHintCallback")]
    [Hle("sceHidMouseRegisterEnumHintCallback")]
    [Hle("sceHidMouseRegisterReadHintCallback")]
    [Hle("sceHidMouseUnregisterEnumHintCallback")]
    [Hle("sceHidMouseUnregisterReadHintCallback")]
    int HidHintCallback(int cb) => 0;

    /// <summary>(int *intercept): whether keyboard input goes to the caller (sceHidKeyboardSetIntercept), 0 by default.</summary>
    [Hle]
    int sceHidKeyboardGetIntercept(uint intercept)
    {
        if (intercept == 0)
        {
            return USBDEVSERIAL_ERR_EINVAL;
        }

        GuestMemory.W32(intercept, 0);
        return 0;
    }

    // ---- SceUdcd: the USB device side (cable unplugged). The SceUdcd driver asks the access control manager
    // (ksceSblACMgrIsSystemProgram; the QA mini settings and USB serial capabilities pass too, none a retail
    // application's): others get 0x80010058.
    /// <summary>(SceUdcdDeviceInfo *info 0x40): the info of the active driver: none is active (0x8024300A).</summary>
    [Hle]
    int sceUdcdGetDeviceInfo(uint info) => Emu.Access.IsSystemProgram ? UDCD_ERR_DRIVER_NOT_ACTIVE : SBL_ERR_PERM;

    /// <summary>(const char *driverName): the state of a USB function driver: not registered/active (0x8024300A).</summary>
    [Hle]
    int sceUdcdGetDrvState(uint name) => Emu.Access.IsSystemProgram ? UDCD_ERR_DRIVER_NOT_ACTIVE : SBL_ERR_PERM;
}

public sealed partial class VshBridge
{
    /// <summary>(int *online): the AC adapter is connected (the syscon chip, as scePowerIsPowerOnline).</summary>
    [Hle]
    int sceAVConfigGetAcStatus(uint online)
    {
        if (!AvcAllowed)
        {
            return AVC_ERR_PERM;
        }

        if (online == 0)
        {
            return AVC_ERR_COPY;
        }

        GuestMemory.W32(online, Emu.Vita.Syscon.AcAdapter ? 1u : 0u);
        return 0;
    }

    /// <summary>(struct { uint size; uint ratio; } *ratio): NULL 0x803A0102; handheld 0x803A0109; size under 9 (else
    /// 0x803A0101); the ratio stored in the registry (/CONFIG/DISPLAY/hdmi_out_scaling_ratio, parts per 10^9), or
    /// 900000000 when missing or outside 0.8 .. 1.2.</summary>
    [Hle]
    int sceAVConfigHdmiGetOutScalingRatio(uint ratio)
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

        const int defaultRatio = 900_000_000;
        bool stored = Firmware.Registry.For(Emu.Options.FsRoot).TryGetInt("/CONFIG/DISPLAY", "hdmi_out_scaling_ratio", out int value);
        bool inRange = stored && value >= 800_000_000 && value <= 1_200_000_000;
        GuestMemory.W32(ratio + 4, (uint)(inRange ? value : defaultRatio));
        return 0;
    }

    /// <summary>(int mode): the colour space of the handheld's panel (FW 3.74: on a PS TV 0x803A0109). Mode 1 is
    /// ksceDisplaySetColorSpaceMode(0, 2) and SceCompat's mode 2; any other mode 0 for both; the display's answer.</summary>
    [Hle]
    int sceAVConfigSetDisplayColorSpaceMode(int mode)
    {
        if (!AvcAllowed)
        {
            return AVC_ERR_PERM;
        }

        if (AvcDolce)
        {
            return AVC_ERR_NOT_DOLCE;
        }

        uint colorSpace = mode == 1 ? 2u : 0u;
        int result = Emu.Hle.Modules.OfType<Display>().First().ksceDisplaySetColorSpaceModeThroughEntry(0, colorSpace);
        Emu.Hle.Modules.OfType<Compat>().FirstOrDefault()?.ksceCompatSetDisplayColorSpaceModeThroughEntry((int)colorSpace);
        return result;
    }
}

public sealed partial class CodecEngine
{
    int _rpcCalls, _clock = 166;
    bool _pmon;

    [Hle("_sceCodecEngineOpenUnmapMemBlock")] int OpenUnmapMemBlockSys(uint memBlock, uint size) => sceCodecEngineOpenUnmapMemBlockThroughEntry(memBlock, size);
    [Hle("_sceCodecEngineCloseUnmapMemBlock")] int CloseUnmapMemBlockSys(int uid) => sceCodecEngineCloseUnmapMemBlockThroughEntry(uid);
    [Hle("_sceCodecEngineAllocMemoryFromUnmapMemBlock")] uint AllocMemorySys(int uid, uint size, uint align) => sceCodecEngineAllocMemoryFromUnmapMemBlockThroughEntry(uid, size, align);
    [Hle("_sceCodecEngineFreeMemoryFromUnmapMemBlock")] int FreeMemorySys(int uid, uint p) => sceCodecEngineFreeMemoryFromUnmapMemBlockThroughEntry(uid, p);

    /// <summary>The codec engine's worker cores (the Vita's media processor has 4): the requested count is accepted
    /// within 1..4 (0x80600009 otherwise); decoding here runs on the host either way.</summary>
    [Hle("_sceCodecEngineChangeNumWorkerCores")]
    int ChangeNumWorkerCores(int n) => n is >= 1 and <= 4 ? 0 : ERR_INVALID_VALUE;
    [Hle("_sceCodecEngineChangeNumWorkerCoresDefault")] int ChangeNumWorkerCoresDefault() => 0;
    [Hle("_sceCodecEngineChangeNumWorkerCoresMax")] int ChangeNumWorkerCoresMax() => 0;

    /// <summary>(int mhz): the media processor clock, kept.</summary>
    [Hle("_sceCodecEngineSetClockFrequency")]
    int SetClockFrequency(int mhz)
    {
        if (mhz <= 0)
        {
            return ERR_INVALID_VALUE;
        }
        _clock = mhz;
        return 0;
    }

    /// <summary>The RPC calls made to the media processor since the last reset: none (decoding runs on the host).</summary>
    [Hle("_sceCodecEngineGetNumRpcCalled")] int GetNumRpcCalled() => _rpcCalls;
    [Hle("_sceCodecEngineResetNumRpcCalled")]
    int ResetNumRpcCalled()
    {
        _rpcCalls = 0;
        return 0;
    }

    /// <summary>(SceCodecEngineMemoryState *state): free/used of the open unmapped blocks (+0 free, +4 total).</summary>
    [Hle("_sceCodecEngineGetMemoryState")]
    int GetMemoryState(uint state)
    {
        if (state == 0)
        {
            return ERR_INVALID_VALUE;
        }

        uint free = 0, total = 0;
        lock (_blocks)
        {
            foreach (var b in _blocks.Values)
            {
                total += b.Size;
                foreach (var f in b.Free.Values)
                {
                    free += f;
                }
            }
        }

        GuestMemory.W32(state, free);
        GuestMemory.W32(state + 4, total);
        return 0;
    }

    // the performance monitor of the media processor: no load (the work runs on the host's CPU)
    [Hle("sceCodecEnginePmonStart")]
    [Hle("_sceCodecEnginePmonStart")]
    int PmonStart()
    {
        _pmon = true;
        return 0;
    }
    [Hle("sceCodecEnginePmonStop")]
    [Hle("_sceCodecEnginePmonStop")]
    int PmonStop()
    {
        _pmon = false;
        return 0;
    }
    [Hle("sceCodecEnginePmonReset")][Hle("_sceCodecEnginePmonReset")] int PmonReset() => 0;

    /// <summary>(SceCodecEnginePmonProcessorLoad *load): the average load of the media processor, 0%.</summary>
    [Hle("sceCodecEnginePmonGetProcessorLoad")]
    [Hle("_sceCodecEnginePmonGetProcessorLoad")]
    [Hle("_sceCodecEngineGetProcessorLoad")]
    int GetProcessorLoad(uint load)
    {
        if (load == 0)
        {
            return ERR_INVALID_VALUE;
        }

        GuestMemory.W32(load, 8);   // size
        GuestMemory.W32(load + 4, 0); // average load (%)
        return 0;
    }
}
