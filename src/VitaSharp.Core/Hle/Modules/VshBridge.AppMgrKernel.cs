using VitaSharp.Core.Io;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using VitaSharp.Core.SaveState;

namespace VitaSharp.Core.Hle.Modules;

// SceAppMgrForDriver, the entries the VSH bridge calls (os0:bootimage SceAppMgr 3.74, read in the module, study only):
// the bridge checks the shell, copies the user arguments in and calls these. They run the bridge HLE's own state
// (cloud data registration, local backup targets, CAF and header keys) with the kernel's arguments (pointers and
// sizes instead of the bridge's option blocks), and the kernel side's own argument checks: a NULL or oversized
// argument is 0x80800001 where the module checks it.
public sealed partial class VshBridge
{
    /// <summary>SceAppMgr's kernel side: a NULL or oversized argument (0x80800001).</summary>
    const int APPMGR_KERNEL_ERR_ARGUMENT = unchecked((int)0x80800001);

    /// <summary>SceAppMgr's kernel side: a NULL rif info, or a caller that is not the program the call is for
    /// (0x80800009).</summary>
    const int APPMGR_KERNEL_ERR_CALLER = unchecked((int)0x80800009);

    /// <summary>SceAppMgr's kernel side: a NULL download queue status (0x80801001).</summary>
    const int APPMGR_KERNEL_ERR_QUEUE = unchecked((int)0x80801001);

    /// <summary>The largest cloud data the header covers (1 GiB).</summary>
    const uint CloudDataMaxSize = 0x40000000;

    /// <summary>ksceAppMgrAcInstGetAcdirParam(titleId, addcontId, result): as the bridge's call.</summary>
    [Hle(Nid = 0x474AABDF, Library = "SceAppMgrForDriver")]
    int ksceAppMgrAcInstGetAcdirParam(uint titleId, uint addcontId, uint result)
    {
        return _vshAppMgrAcInstGetAcdirParamThroughEntry(titleId, addcontId, result);
    }

    /// <summary>ksceAppMgrBgdlSetQueueStatus(status): NULL 0x80801001; the 0x700-byte status is taken; 0.</summary>
    [Hle(Nid = 0x5B1BE482, Library = "SceAppMgrForDriver")]
    int ksceAppMgrBgdlSetQueueStatus(uint status)
    {
        return status == 0 ? APPMGR_KERNEL_ERR_QUEUE : 0;
    }

    /// <summary>ksceAppMgrCheckContentInstallPeriod(pid, ...): as the bridge's call.</summary>
    [Hle(Nid = 0x193784A9, Library = "SceAppMgrForDriver")]
    int ksceAppMgrCheckContentInstallPeriod(int pid)
    {
        return vshAppMgrCheckContentInstallPeriodThroughEntry();
    }

    /// <summary>ksceAppMgrCheckPfsMounted(path): NULL or a path of 0x124 bytes or more 0x80800001; nothing is
    /// PFS-mounted (the emulator decrypts content on install): 0.</summary>
    [Hle(Nid = 0x0B1BEEE0, Library = "SceAppMgrForDriver")]
    int ksceAppMgrCheckPfsMounted(uint path)
    {
        if (path == 0 || GuestMemory.ReadCString(path, 0x125).Length >= 0x124)
        {
            return APPMGR_KERNEL_ERR_ARGUMENT;
        }

        return 0;
    }

    /// <summary>ksceAppMgrCloudDataClearMcId(?): as the bridge's call.</summary>
    [Hle(Nid = 0xEC408FEF, Library = "SceAppMgrForDriver")]
    int ksceAppMgrCloudDataClearMcId(int unused)
    {
        return vshAppMgrCloudDataClearMcIdThroughEntry();
    }

    /// <summary>ksceAppMgrCloudDataCreateHeader(setupKey, dataSize, digest, header): NULLs or more than 1 GiB
    /// 0x80800001; then as the bridge's call.</summary>
    [Hle(Nid = 0xED87F191, Library = "SceAppMgrForDriver")]
    int ksceAppMgrCloudDataCreateHeader(uint setupKey, uint dataSize, uint digest, uint header)
    {
        if (setupKey == 0 || digest == 0 || header == 0 || dataSize > CloudDataMaxSize)
        {
            return APPMGR_KERNEL_ERR_ARGUMENT;
        }

        return _vshAppMgrCloudDataCreateHeaderThroughEntry(setupKey, dataSize, digest, header);
    }

    /// <summary>ksceAppMgrCloudDataDstCreateMount(param, result): as the bridge's call.</summary>
    [Hle(Nid = 0xB3816B42, Library = "SceAppMgrForDriver")]
    int ksceAppMgrCloudDataDstCreateMount(uint param, uint result)
    {
        return param == 0 ? APPMGR_KERNEL_ERR_ARGUMENT : _vshAppMgrCloudDataDstCreateMountThroughEntry(param, result);
    }

    /// <summary>ksceAppMgrCloudDataGetMcId(?, mcId): as the bridge's call.</summary>
    [Hle(Nid = 0x1286AF64, Library = "SceAppMgrForDriver")]
    int ksceAppMgrCloudDataGetMcId(int unused, uint mcId)
    {
        if (mcId != 0)
        {
            GuestMemory.Write(mcId, _cloudMcId);
        }

        return 0;
    }

    /// <summary>ksceAppMgrCloudDataSetMcId(?, mcId): as the bridge's call.</summary>
    [Hle(Nid = 0x0B94BB90, Library = "SceAppMgrForDriver")]
    int ksceAppMgrCloudDataSetMcId(int unused, uint mcId)
    {
        return _vshAppMgrCloudDataSetMcIdThroughEntry(unused, mcId);
    }

    /// <summary>ksceAppMgrCloudDataSetupKey(key): as the bridge's call.</summary>
    [Hle(Nid = 0x2FAA6ABD, Library = "SceAppMgrForDriver")]
    int ksceAppMgrCloudDataSetupKey(uint key)
    {
        return key == 0 ? APPMGR_KERNEL_ERR_ARGUMENT : _vshAppMgrCloudDataSetupKeyThroughEntry(key);
    }

    /// <summary>ksceAppMgrCloudDataSrcMount(param, path, result): NULL path or result 0x80800001; online storage needs
    /// PSN (0x80802014).</summary>
    [Hle(Nid = 0x6D4D6FFE, Library = "SceAppMgrForDriver")]
    int ksceAppMgrCloudDataSrcMount(uint param, uint path, uint result)
    {
        return path == 0 || result == 0 ? APPMGR_KERNEL_ERR_ARGUMENT : APPMGR_ERR_ONLINE_STORAGE;
    }

    /// <summary>ksceAppMgrCloudDataVerifyHeader(header): as the bridge's call.</summary>
    [Hle(Nid = 0x55D48190, Library = "SceAppMgrForDriver")]
    int ksceAppMgrCloudDataVerifyHeader(uint header)
    {
        return header == 0 ? APPMGR_KERNEL_ERR_ARGUMENT : _vshAppMgrCloudDataVerifyHeaderThroughEntry(header);
    }

    /// <summary>ksceAppMgrDebugSettingNotifyUpdate(?): the module rereads the debug settings: 0.</summary>
    [Hle(Nid = 0x7554330F, Library = "SceAppMgrForDriver")]
    int ksceAppMgrDebugSettingNotifyUpdate(int unused)
    {
        return 0;
    }

    /// <summary>ksceAppMgrFakeSaveDataCreateMount(path, result): as the bridge's call.</summary>
    [Hle(Nid = 0x12FC3FA8, Library = "SceAppMgrForDriver")]
    int ksceAppMgrFakeSaveDataCreateMount(uint path, uint result)
    {
        return path == 0 ? APPMGR_KERNEL_ERR_ARGUMENT : _vshAppMgrFakeSaveDataCreateMountThroughEntry(path, 0, result);
    }

    /// <summary>ksceAppMgrGetPfsProcessStatus(): as the bridge's call.</summary>
    [Hle(Nid = 0xE72D2A4A, Library = "SceAppMgrForDriver")]
    int ksceAppMgrGetPfsProcessStatus()
    {
        return vshAppMgrGetPfsProcessStatusThroughEntry();
    }

    /// <summary>ksceAppMgrIsExclusiveProcessRunning(param): as the bridge's call.</summary>
    [Hle(Nid = 0xA888C2DC, Library = "SceAppMgrForDriver")]
    int ksceAppMgrIsExclusiveProcessRunning(uint param)
    {
        return _vshAppMgrIsExclusiveProcessRunningThroughEntry(param);
    }

    /// <summary>ksceAppMgrLocalBackupGetOfflineId(offlineId, type): as the bridge's call.</summary>
    [Hle(Nid = 0x61B13981, Library = "SceAppMgrForDriver")]
    int ksceAppMgrLocalBackupGetOfflineId(uint offlineId, uint type)
    {
        return _vshAppMgrLocalBackupGetOfflineIdThroughEntry(offlineId, type);
    }

    /// <summary>ksceAppMgrLocalBackupVerifyOfflineHeader(header): as the bridge's call.</summary>
    [Hle(Nid = 0x62E98C42, Library = "SceAppMgrForDriver")]
    int ksceAppMgrLocalBackupVerifyOfflineHeader(uint header)
    {
        return header == 0 ? APPMGR_KERNEL_ERR_ARGUMENT : _vshAppMgrLocalBackupVerifyOfflineHeaderThroughEntry(header);
    }

    /// <summary>ksceAppMgrRegisterPath(path, flags): NULL 0x80800001; as the bridge's call.</summary>
    [Hle(Nid = 0xB53FB98E, Library = "SceAppMgrForDriver")]
    int ksceAppMgrRegisterPath(uint path, int flags)
    {
        return path == 0 ? APPMGR_KERNEL_ERR_ARGUMENT : _vshAppMgrRegisterPathThroughEntry(path, flags, 0);
    }

    /// <summary>ksceAppMgrSaveDataLocalBackupTargetGetList(list): as the bridge's call.</summary>
    [Hle(Nid = 0x9B3F7D66, Library = "SceAppMgrForDriver")]
    int ksceAppMgrSaveDataLocalBackupTargetGetList(uint list)
    {
        return list == 0 ? APPMGR_KERNEL_ERR_ARGUMENT : _vshAppMgrSaveDataLocalBackupTargetGetListThroughEntry(list);
    }

    /// <summary>ksceAppMgrSaveDataLocalBackupTargetRemoveItem(item): as the bridge's call.</summary>
    [Hle(Nid = 0xC4EF95BB, Library = "SceAppMgrForDriver")]
    int ksceAppMgrSaveDataLocalBackupTargetRemoveItem(uint item)
    {
        return item == 0 ? APPMGR_KERNEL_ERR_ARGUMENT : _vshAppMgrSaveDataLocalBackupTargetRemoveItemThroughEntry(item);
    }

    /// <summary>ksceAppMgrSaveDataNotifyBackupFinished(param): as the bridge's call.</summary>
    [Hle(Nid = 0x6989B258, Library = "SceAppMgrForDriver")]
    int ksceAppMgrSaveDataNotifyBackupFinished(uint param)
    {
        return param == 0 ? APPMGR_KERNEL_ERR_ARGUMENT : _vshAppMgrSaveDataNotifyBackupFinishedThroughEntry(param);
    }

    /// <summary>ksceAppMgrSystemParamDateTimeSetConf(conf): as the bridge's call.</summary>
    [Hle(Nid = 0xA9AA3A68, Library = "SceAppMgrForDriver")]
    int ksceAppMgrSystemParamDateTimeSetConf(uint conf)
    {
        return _vshAppMgrSystemParamDateTimeSetConfThroughEntry(conf);
    }

    /// <summary>ksceAppMgrUpdateRifInfo(info): NULL 0x80800009; as the bridge's call.</summary>
    [Hle(Nid = 0x894BDCB8, Library = "SceAppMgrForDriver")]
    int ksceAppMgrUpdateRifInfo(uint info)
    {
        return info == 0 ? APPMGR_KERNEL_ERR_CALLER : _vshAppMgrUpdateRifInfoThroughEntry(info);
    }
}

public sealed partial class AppMgr
{
    /// <summary>NID_DCADB9FE(param): the photo mount's undo: a block whose first word is 4 unmounts photo0:, any other
    /// 0x80800001.</summary>
    [Hle(Nid = 0xDCADB9FE, Library = "SceAppMgrForDriver")]
    int ksceAppMgr_DCADB9FE(uint param)
    {
        if (param == 0 || GuestMemory.R32(param) != 4)
        {
            return unchecked((int)0x80800001);
        }

        return sceAppMgrPhotoUmountThroughEntry();
    }

    /// <summary>NID_0813AFCA(type, path, size): the signed-in account's NP folder: a NULL or short (below 0x20)
    /// buffer 0x80800001; no account is signed in on the unit's NP: an empty path.</summary>
    [Hle(Nid = 0x0813AFCA, Library = "SceAppMgrForDriver")]
    int ksceAppMgr_0813AFCA(int type, uint path, uint size)
    {
        if (path == 0 || size < 0x20)
        {
            return unchecked((int)0x80800001);
        }

        GuestMemory.Write(path, (byte)0);
        return 0;
    }

    /// <summary>The program authority IDs NID_1574E1A4 checks (high word, low word): the shell's 0x2800000000000001,
    /// 0x280000000000002D, and 0x2808000000000001.</summary>
    const uint ShellAuthorityHigh = 0x28000000, ShellAuthorityLow = 1, SecondShellAuthorityLow = 0x2D, MountAuthorityHigh = 0x28080000;

    /// <summary>The source folders NID_1574E1A4 mounts: id 900 an application or its patch, 901 a save data folder (as
    /// the overlay resolves them).</summary>
    static readonly string[] AppMountSources = [.. new[] { FirmwareLayout.Applications, FirmwareLayout.Patches, FirmwareLayout.GameCardApplications, FirmwareLayout.GameCardPatches }.Select(folder => $"{folder.Device}:/{folder.Folder}/")];

    /// <summary>
    /// The caller's right to NID_1574E1A4's <paramref name="id"/> (SceAppMgr 3.74 0x810232ec): 0x6A/0x6B a PSM program
    /// or a system program; 0xCD SceSblACMgrForDriver 456DA7AC; 600 ksceSblACMgrIsAllowedExtendedMemory; 0x6E-0x70,
    /// 0x12E-0x130, 500-505 and 900/901 by the caller's program authority ID (ksceKernelGetProcessSelfAuthInfo; 0x6E the
    /// shell's or 0x280000000000002D, 0x6F SceSblACMgrForDriver F5AE24AC, 0x70 a non-game program, 900/901
    /// 0x2808000000000001, the others the shell's). Any other id passes.
    /// </summary>
    bool MountByIdAllowed(uint id)
    {
        SystemServicesVsh services = Emu.Hle.Modules.OfType<SystemServicesVsh>().First();
        if (id is 0x6A or 0x6B)
        {
            if (services.ksceSblACMgrIsPSMProgramThroughEntry(0) != 0)
            {
                return true;
            }

            return Emu.Hle.Modules.OfType<ProcessmgrKernel>().First().ksceSblACMgrIsSystemProgramThroughEntry(0) != 0;
        }

        if (id == 0xCD)
        {
            return services.SblAcMgrIsNonGameOrSystemApplicationThroughEntry(0) != 0;
        }

        if (id == 600)
        {
            return services.ksceSblACMgrIsAllowedExtendedMemoryThroughEntry(0) != 0;
        }

        bool byAuthority = id is (>= 0x6E and <= 0x70) or (>= 0x12E and <= 0x130) or (>= 500 and <= 505) or 900 or 901;
        if (!byAuthority)
        {
            return true;
        }

        uint info;
        using (ProcessScope.Enter(KernelSpace.KernelPid))
        {
            info = Mem.Alloc(0x90, "kernel:SceAppMgrSelfAuthInfo", MemoryRegion.Kernel);
        }

        try
        {
            if (Emu.Hle.Modules.OfType<ProcessmgrKernel>().First().ksceKernelGetProcessSelfAuthInfoThroughEntry(0, info) < 0)
            {
                return false;
            }

            uint low = GuestMemory.R32(info);
            uint high = GuestMemory.R32(info + 4);
            return id switch
            {
                0x70 => services.ksceSblACMgrIsNonGameProgramThroughEntry(0) != 0,
                0x6F => services.SblAcMgrCapability80ThroughEntry(0) != 0,
                0x6E => high == ShellAuthorityHigh && (low == ShellAuthorityLow || low == SecondShellAuthorityLow),
                900 or 901 => high == MountAuthorityHigh && low == ShellAuthorityLow,
                _ => high == ShellAuthorityHigh && low == ShellAuthorityLow,
            };
        }
        finally
        {
            Mem.Free(info);
        }
    }

    /// <summary>The overlay's path for NID_1574E1A4's source: null when the overlay refuses it or it is not in the
    /// folders of its id (<see cref="AppMountSources"/>; 901: ux0:/user/NN/savedata/, grw0:/savedata/,
    /// ux0:/data/savedata).</summary>
    string? MountByIdSource(uint id, uint path)
    {
        const int PathSize = 0x124;
        uint resolved;
        using (ProcessScope.Enter(KernelSpace.KernelPid))
        {
            resolved = Mem.Alloc(PathSize, "kernel:SceAppMgrMountPath", MemoryRegion.Kernel);
        }

        try
        {
            GuestMemory.Fill(resolved, 0, PathSize);
            Fios2User fios = Emu.Hle.Modules.OfType<Fios2User>().First();
            if (fios.ksceFiosKernelOverlayResolveSyncThroughEntry(ProcessScope.CurrentPid, 0, path, resolved, PathSize) != 0)
            {
                return null;
            }

            string source = GuestMemory.ReadCString(resolved, PathSize);
            bool inFolder;
            if (id == 900)
            {
                inFolder = AppMountSources.Any(folder => source.StartsWith(folder, StringComparison.Ordinal));
            }
            else
            {
                bool userSaveData = source.StartsWith("ux0:/user/", StringComparison.Ordinal) && source.Length >= 0xC
                    && string.CompareOrdinal(source, 0xC, "/savedata/", 0, 10) == 0;
                inFolder = userSaveData || source.StartsWith("grw0:/savedata/", StringComparison.Ordinal)
                    || source.StartsWith("ux0:/data/savedata", StringComparison.Ordinal);
            }

            return inFolder ? source : null;
        }
        finally
        {
            Mem.Free(resolved);
        }
    }

    /// <summary>
    /// NID_1574E1A4(id, path, passcode, mount point out): a system program's PFS mount by id (SceAppMgr 3.74
    /// 0x810232ec). The caller's right to the id first (<see cref="MountByIdAllowed"/>, 0x80800009); only ids 900 (an
    /// application) and 901 (save data) mount, any other id, or a NULL path or output, is 0x80800001. The path goes
    /// through the overlay (ksceFiosKernelOverlayResolveSync) and must be in the id's folders
    /// (<see cref="MountByIdSource"/>), else 0x8080000C. Then the mount itself (<see cref="MountById"/>).
    /// The names of the comparisons are the firmware's own folder prefixes, fixed by the module.
    /// </summary>
    [Hle(Nid = 0x1574E1A4, Library = "SceAppMgrForDriver")]
    int ksceAppMgr_1574E1A4(uint id, uint path, uint passcode, uint result)
    {
        if (!MountByIdAllowed(id))
        {
            return unchecked((int)0x80800009);
        }

        if (id is not (900 or 901) || path == 0 || result == 0)
        {
            return unchecked((int)0x80800001);
        }

        if (MountByIdSource(id, path) == null)
        {
            return unchecked((int)0x8080000C);
        }

        return MountById(id, path, passcode, result);
    }

    /// <summary>The mounts NID_1574E1A4 made (SceAppMgr 3.74's list at 0x8108374c, records of 0x1D0 bytes): mount
    /// point to the caller's path as it was given.</summary>
    [SnapshotMissing] // states of builds before it: none
    readonly Dictionary<string, string> _mountsById = new(StringComparer.Ordinal);

    /// <summary>The mount point prefix of SceAppMgr 3.74 (0x81044c7c, "PD"), fixed by the module.</summary>
    const string MountByIdPrefix = "PD";

    /// <summary>The program authority ID NID_1574E1A4 mounts with (the record's first slot): 0x2F00000000000001.</summary>
    const uint MountByIdAuthorityLow = 1, MountByIdAuthorityHigh = 0x2F000000;

    /// <summary>The authority IDs the mount is approved for afterwards: 0x2800000000000001 and
    /// 0x2800000000007001.</summary>
    const uint ApprovedAuthorityHigh = 0x28000000, ApprovedShellLow = 1, ApprovedSecondLow = 0x7001;

    /// <summary>The PFS modes of the mount: 10 an application, 9 save data with its sealed key, 7 save data again
    /// after the keystone check.</summary>
    const uint PfsModeApplication = 10, PfsModeSaveData = 9, PfsModeSaveDataPlain = 7;

    /// <summary>The sizes of the sealed key (sce_sys/sealedkey) and the keystone (sce_sys/keystone) the module reads.</summary>
    const int SealedKeySize = 0x50, KeystoneSize = 0x60;

    /// <summary>SceAppMgr 3.74's errors of the mount: a short sealed key (0x80800043), a short keystone (0x80800005), a
    /// path already mounted (0x80800003), a keystone the passcode does not open (0x80800006).</summary>
    const int MountShortSealedKey = unchecked((int)0x80800043), MountShortKeystone = unchecked((int)0x80800005);
    const int MountAlreadyMounted = unchecked((int)0x80800003), MountBadPasscode = unchecked((int)0x80800006);

    /// <summary>
    /// The path normalization of SceAppMgr 3.74 (0x81015a44, 0x124 bytes): a host0: path stays as it is; repeated
    /// slashes become one, a ':' is followed by one slash, a trailing slash goes; "..", or a path of 0x124 bytes or
    /// more, is refused (null).
    /// </summary>
    internal static string? NormalizeMountPath(string path)
    {
        const int Limit = 0x124;
        if (path.Length >= Limit)
        {
            return null;
        }

        if (path.StartsWith("host0:", StringComparison.Ordinal))
        {
            return path;
        }

        var normalized = new System.Text.StringBuilder(path.Length + 1);
        int index = 0;
        while (index < path.Length)
        {
            char character = path[index];
            if (character == ':')
            {
                normalized.Append(':');
                index++;
                if (index >= path.Length || path[index] != '/')
                {
                    normalized.Append('/');
                }

                continue;
            }

            if (character == '/')
            {
                while (index < path.Length && path[index] == '/')
                {
                    index++;
                }

                if (index < path.Length)
                {
                    normalized.Append('/');
                }

                continue;
            }

            if (character == '.' && index + 1 < path.Length && path[index + 1] == '.')
            {
                return null;
            }

            normalized.Append(character);
            index++;
        }

        return normalized.Length >= Limit ? null : normalized.ToString();
    }

    /// <summary>
    /// NID_1574E1A4's mount (SceAppMgr 3.74 0x810232ec, after the checks). The output is cleared; the normalized path
    /// (<see cref="NormalizeMountPath"/>, refused 0x80800001) must not be the path of a mount already made (0x80800003).
    /// The mount point is "PD", ten hex digits of the secure processor's random number (SceSblSsMgrForDriver
    /// 4F9BFBE5) and "d"; the record's program authority ID 0x2F00000000000001 is the one kscePfsMount mounts with:
    /// id 900 in mode 10 without a key; id 901 with the key of the folder's sce_sys/sealedkey
    /// (<see cref="SaveDataKey"/>) in mode 9, then, when the mount's sce_sys/keystone is empty or passes
    /// ksceSblPostSsMgrVerifyKeystone (or ksceSblUtMgrHasFlag7 is set), unmounted and mounted again in mode 7. The
    /// output is the mount point with "0:" (its device); the mount's keystone is read (<see cref="ReadKeystone"/>); a
    /// path outside host0: and ux0:data needs the passcode (NULL 0x80800001), which
    /// ksceSblPostSsMgrVerifyKeystoneWithPasscode checks against the keystone (0x80800006). A failure up to there
    /// unmounts what was mounted and clears the output. Then the mount is approved for 0x2800000000000001 and
    /// 0x2800000000007001 (already approved passes) and the record joins the list; a failed approval answers its
    /// error and, as in the module, leaves the mount as it is.
    /// Not here: the save data's param.sfo account check (0x81017c74) that follows the passcode for id 901; it is
    /// reached only once the secure processor's sealed key decryption passes, which is not emulated.
    /// </summary>
    int MountById(uint id, uint path, uint passcode, uint result)
    {
        GuestMemory.Fill(result, 0, 16);
        string given = GuestMemory.ReadCString(path, 0x123);
        string? normalized = NormalizeMountPath(GuestMemory.ReadCString(path, 0x124));
        if (normalized == null)
        {
            return unchecked((int)0x80800001);
        }

        lock (_mountsById)
        {
            if (_mountsById.ContainsValue(normalized))
            {
                return MountAlreadyMounted;
            }
        }

        const uint ScratchSize = 0x30 + KeystoneSize + SealedKeySize + 0x124;
        uint scratch;
        using (ProcessScope.Enter(KernelSpace.KernelPid))
        {
            scratch = Mem.Alloc(ScratchSize, "kernel:SceAppMgrMountById", MemoryRegion.Kernel, 16);
        }

        var buffers = new MountByIdBuffers(scratch, scratch + 0x10, scratch + 0x20, scratch + 0x30, scratch + 0x30 + KeystoneSize,
            scratch + 0x30 + KeystoneSize + SealedKeySize);
        GuestMemory.Fill(scratch, 0, ScratchSize);
        try
        {
            SystemServicesVsh services = Emu.Hle.Modules.OfType<SystemServicesVsh>().First();
            IoFileMgr io = Emu.Hle.Modules.OfType<IoFileMgr>().First();
            int answer = services.ksceSblRngPseudoRandomNumberThroughEntry(buffers.Random, 8);
            if (answer < 0)
            {
                return answer;
            }

            string mountPoint = MountByIdPrefix + Convert.ToHexString(GuestMemory.ReadSpan(buffers.Random, 5)).ToLowerInvariant() + "d";
            GuestMemory.WriteCString(buffers.Point, mountPoint, 0x10);
            bool flag7 = services.ksceSblUtMgrHasFlagThroughEntry() != 0;
            answer = MountByIdPfs(services, io, id, path, passcode, result, mountPoint, flag7, buffers);
            if (answer < 0)
            {
                if (GuestMemory.Read<byte>(result) != 0)
                {
                    io.kscePfsUnmountThroughEntry(buffers.Point);
                }

                GuestMemory.Fill(result, 0, 16);
                return answer;
            }

            answer = io.kscePfsApproveThroughEntry(buffers.Point, 0, ApprovedShellLow, ApprovedAuthorityHigh);
            if (answer < 0)
            {
                return answer;
            }

            answer = io.kscePfsApproveThroughEntry(buffers.Point, 0, ApprovedSecondLow, ApprovedAuthorityHigh);
            if (answer < 0 && answer != unchecked((int)0x80010011))
            {
                return answer;
            }

            lock (_mountsById)
            {
                _mountsById[mountPoint] = given;
            }

            return 0;
        }
        finally
        {
            Mem.Free(scratch);
        }
    }

    /// <summary>The kernel buffers of one NID_1574E1A4 mount: the random number, the mount point, the key, the keystone,
    /// the sealed key and a path.</summary>
    readonly record struct MountByIdBuffers(uint Random, uint Point, uint Key, uint Keystone, uint SealedKey, uint Path);

    /// <summary>NID_1574E1A4's PFS mount and keystone checks (see <see cref="MountById"/>): 0, or the error, with
    /// <paramref name="result"/> naming the mount when one is still made.</summary>
    int MountByIdPfs(SystemServicesVsh services, IoFileMgr io, uint id, uint path, uint passcode, uint result, string mountPoint, bool flag7, MountByIdBuffers buffers)
    {
        int answer;
        if (id == 900)
        {
            answer = io.kscePfsMountThroughEntry(path, buffers.Point, MountByIdAuthorityLow, MountByIdAuthorityHigh, 0, PfsModeApplication);
            if (answer < 0)
            {
                return answer;
            }
        }
        else
        {
            answer = SaveDataKey(services, path, buffers);
            if (answer < 0)
            {
                return answer;
            }

            uint keyArgument = GuestMemory.ReadSpan(buffers.Key, 0x10).IndexOfAnyExcept((byte)0) >= 0 ? buffers.Key : 0;
            answer = io.kscePfsMountThroughEntry(path, buffers.Point, MountByIdAuthorityLow, MountByIdAuthorityHigh, keyArgument, PfsModeSaveData);
            if (answer < 0)
            {
                return answer;
            }

            WriteMountByIdResult(result, mountPoint);
            answer = ReadKeystone(result, buffers);
            if (answer < 0)
            {
                return answer;
            }

            bool remount = true;
            if (GuestMemory.ReadSpan(buffers.Keystone, KeystoneSize).IndexOfAnyExcept((byte)0) >= 0)
            {
                remount = services.ksceSblPostSsMgrVerifyKeystoneThroughEntry(buffers.Keystone, 0) == 0;
            }

            if (remount || flag7)
            {
                answer = io.kscePfsUnmountThroughEntry(buffers.Point);
                if (answer < 0)
                {
                    return answer;
                }

                GuestMemory.Fill(result, 0, 16);
                answer = io.kscePfsMountThroughEntry(path, buffers.Point, MountByIdAuthorityLow, MountByIdAuthorityHigh, keyArgument, PfsModeSaveDataPlain);
                if (answer < 0)
                {
                    return answer;
                }
            }
        }

        WriteMountByIdResult(result, mountPoint);
        answer = ReadKeystone(result, buffers);
        if (answer < 0)
        {
            return answer;
        }

        if (!IsPasscodeFreeSource(GuestMemory.ReadCString(path, 0x124)))
        {
            if (passcode == 0)
            {
                return unchecked((int)0x80800001);
            }

            if (services.ksceSblPostSsMgrVerifyKeystoneWithPasscodeThroughEntry(buffers.Keystone, passcode) < 0)
            {
                return MountBadPasscode;
            }
        }

        return 0;
    }

    /// <summary>The sources SceAppMgr 3.74 mounts without a passcode and whose sealed key it does not use (0x8101807c):
    /// host0: and ux0:data (with '/' or '\' after the drive). The prefixes are the module's own, fixed by it.</summary>
    static bool IsPasscodeFreeSource(string source)
    {
        return source.StartsWith("host0:", StringComparison.Ordinal) || source.StartsWith("ux0:data", StringComparison.Ordinal)
            || source.StartsWith("ux0:\\data", StringComparison.Ordinal) || source.StartsWith("ux0:/data", StringComparison.Ordinal);
    }

    /// <summary>The output of NID_1574E1A4: the mount point and "0:" (16 bytes).</summary>
    static void WriteMountByIdResult(uint result, string mountPoint)
    {
        GuestMemory.Fill(result, 0, 16);
        GuestMemory.WriteCString(result, mountPoint + "0:", 16);
    }

    /// <summary>
    /// The save data's key (SceAppMgr 3.74 0x81016ed4): "&lt;path&gt;/sce_sys/sealedkey" opened with the kernel's
    /// ksceIoOpen (0x10001) and its 0x50 bytes read (fewer 0x80800043, the open's error as it is), then
    /// ksceSblPostSsMgrDecryptSealedkey into the key; under host0: and ux0:data the key is cleared (no key).
    /// </summary>
    int SaveDataKey(SystemServicesVsh services, uint path, MountByIdBuffers buffers)
    {
        string sealedKeyPath = GuestMemory.ReadCString(path, 0x124) + "/sce_sys/sealedkey";
        int answer = ReadKernelFile(sealedKeyPath, 0x10001, 4, buffers.SealedKey, SealedKeySize, MountShortSealedKey);
        if (answer < 0)
        {
            return answer;
        }

        answer = services.ksceSblPostSsMgrDecryptSealedkeyThroughEntry(buffers.SealedKey, buffers.Key);
        if (answer < 0)
        {
            return answer;
        }

        if (IsPasscodeFreeSource(sealedKeyPath))
        {
            GuestMemory.Fill(buffers.Key, 0, 0x10);
        }

        return 0;
    }

    /// <summary>
    /// The mount's keystone (SceAppMgr 3.74 0x81016698): "&lt;mount&gt;sce_sys/keystone" resolved through the FIOS
    /// overlay for the calling process and its 0x60 bytes read with the kernel's ksceIoOpen (fewer 0x80800005; the
    /// overlay's or the open's error as it is).
    /// </summary>
    int ReadKeystone(uint result, MountByIdBuffers buffers)
    {
        string keystonePath = GuestMemory.ReadCString(result, 16) + "sce_sys/keystone";
        GuestMemory.Fill(buffers.Path, 0, 0x124);
        uint request = buffers.Path;
        GuestMemory.WriteCString(request, keystonePath, 0x40);
        uint resolved;
        using (ProcessScope.Enter(KernelSpace.KernelPid))
        {
            resolved = Mem.Alloc(0x124, "kernel:SceAppMgrKeystonePath", MemoryRegion.Kernel);
        }

        try
        {
            GuestMemory.Fill(resolved, 0, 0x124);
            Fios2User fios = Emu.Hle.Modules.OfType<Fios2User>().First();
            int answer = fios.ksceFiosKernelOverlayResolveSyncThroughEntry(ProcessScope.CurrentPid, 0, request, resolved, 0x124);
            if (answer != 0)
            {
                return answer;
            }

            return ReadKernelFile(GuestMemory.ReadCString(resolved, 0x124), 1, 0, buffers.Keystone, KeystoneSize, MountShortKeystone);
        }
        finally
        {
            Mem.Free(resolved);
        }
    }

    /// <summary>Reads <paramref name="size"/> bytes of <paramref name="path"/> with the kernel's ksceIoOpen (the
    /// module's flags and mode), ksceIoRead and ksceIoClose into <paramref name="buffer"/>: 0, the open's error, or
    /// <paramref name="shortRead"/> when fewer bytes come.</summary>
    int ReadKernelFile(string path, int flags, int mode, uint buffer, int size, int shortRead)
    {
        IoFileMgr io = Emu.Hle.Modules.OfType<IoFileMgr>().First();
        int fd = io.sceIoOpen(path, flags, mode);
        if (fd < 0)
        {
            return fd;
        }

        int count = io.sceIoReadThroughEntry(fd, buffer, (uint)size);
        io.sceIoCloseThroughEntry(fd);
        if (count < 0)
        {
            return count;
        }

        return count == size ? 0 : shortRead;
    }

    /// <summary>
    /// NID_324DD34E(titleid, type, path, arg size, args, option): launches a process through the process manager
    /// (SceAppMgr 3.74 0x81002794): the option is copied onto the stack (its size word says how many bytes, at most
    /// 0x40; none: a zeroed one of size 0x40), a type of 0x4000000 adds flags 0x180000 and the words 0x2E and 0xD at
    /// +0x2C / +0x30, and SceProcessmgrForKernel NID_5A57766C creates and starts it with the GXM debugging setting of
    /// the registry as the last argument (/DEVENV/TOOL vsh_uses_gxmdbg or game_uses_gxmdbg, absent on a retail
    /// unit: 0). Its result: the new process's ID or the process manager's error.
    /// </summary>
    [Hle(Nid = 0x324DD34E, Library = "SceAppMgrForDriver", Cost = HleCost.SchedulerWait)]
    int ksceAppMgr_324DD34E(uint titleId, uint type, uint path, uint argSize, uint args, uint option)
    {
        const int OptionSize = ProcessmgrKernel.ProcessOptionSize;
        Span<byte> options = stackalloc byte[OptionSize];
        options.Clear();
        if (option == 0)
        {
            BitConverter.TryWriteBytes(options, ProcessmgrKernel.ProcessOptionSize);
        }
        else
        {
            uint size = GuestMemory.R32(option);
            int copied = size > 0x3F ? ProcessmgrKernel.ProcessOptionSize : (int)size;
            GuestMemory.Span(option, copied).CopyTo(options);
            // the creation takes only a size of 0x40, which the copy keeps
            BitConverter.TryWriteBytes(options, size);
        }

        if (type == 0x4000000)
        {
            BitConverter.TryWriteBytes(options[0x2C..], 0x2Eu);
            BitConverter.TryWriteBytes(options[0x30..], 0xDu);
            BitConverter.TryWriteBytes(options[4..], BitConverter.ToUInt32(options[4..]) | 0x180000);
        }

        // the firmware's copy is on the calling kernel thread's stack; here a kernel block of its own for the call
        uint block;
        using (ProcessScope.Enter(KernelSpace.KernelPid))
        {
            block = Mem.Alloc(OptionSize, "kernel:SceAppMgrLaunchOption", MemoryRegion.Kernel);
        }

        try
        {
            options.CopyTo(GuestMemory.Span(block, OptionSize));
            ProcessmgrKernel processmgr = Emu.Hle.Modules.OfType<ProcessmgrKernel>().First();
            return processmgr.NID_5A57766CThroughEntry(titleId, type, path, argSize, args, block, GxmDebugging(Emu, KernelSpace.KernelPid));
        }
        finally
        {
            Mem.Free(block);
        }
    }

    /// <summary>
    /// The GXM debugging setting the module's launches give the process manager (SceAppMgr 3.74 0x81011454, for a
    /// process ID): a game program's is /DEVENV/TOOL game_uses_gxmdbg, the others' vsh_uses_gxmdbg (NID_324DD34E and
    /// NID_C4924946 ask for the kernel's process, so vsh_uses_gxmdbg); 1 when the key is in the registry and not 0,
    /// else 0 (a retail unit's registry has neither).
    /// </summary>
    internal static uint GxmDebugging(Emulator emu, int pid)
    {
        bool game = emu.Hle.Modules.OfType<SystemServicesVsh>().First().ksceSblACMgrIsGameProgramThroughEntry(pid) != 0;
        string name = game ? "game_uses_gxmdbg" : "vsh_uses_gxmdbg";
        return Firmware.Registry.For(emu.Options.FsRoot).TryGetInt("/DEVENV/TOOL", name, out int value) && value != 0 ? 1u : 0u;
    }

    /// <summary>
    /// NID_E8DB7942(mount point): takes away an application mount by its 16-byte mount point (SceAppMgr 3.74
    /// 0x81018864): only a caller with the kernel's program authority (0x2808000000000001; others 0x80800009); NULL
    /// 0x80800001; a mount point no mount has 0x80800002; else the mount is unmounted and dropped from the list, 0.
    /// </summary>
    [Hle(Nid = 0xE8DB7942, Library = "SceAppMgrForDriver")]
    int ksceAppMgr_E8DB7942(uint mountPoint)
    {
        if (CallerAuthorityId() != KernelAuthorityId)
        {
            return unchecked((int)0x80800009);
        }

        if (mountPoint == 0)
        {
            return unchecked((int)0x80800001);
        }

        string device = GuestMemory.ReadCString(mountPoint, 16).TrimEnd(':');
        lock (_mounts)
        {
            if (device.Length == 0 || !_mounts.Contains(device))
            {
                return unchecked((int)0x80800002);
            }
        }

        return Umount(device) == 0 ? 0 : unchecked((int)0x80800002);
    }

    /// <summary>The program authority of the calling thread's process (the kernel's for a kernel thread), as
    /// ksceKernelGetProcessSelfAuthInfo(0) gives it.</summary>
    ulong CallerAuthorityId()
    {
        if (GuestThread.Current is not { KernelMode: false } thread)
        {
            return KernelAuthorityId;
        }

        return KernelSpace.ProcessOf(Emu, thread.Pid)?.Access.AuthorityId ?? 0;
    }

    /// <summary>The kernel's program authority (SceSysmem's system root data).</summary>
    const ulong KernelAuthorityId = 0x2808000000000001UL;

    /// <summary>
    /// NID_504023C8(path, title ID, args, ?, flags, ?, argument list, launch parameters): the kernel's general launch
    /// of an application at a path (SceAppMgr 3.74 0x8100d25c), with no caller check of its own:
    /// <list type="bullet">
    /// <item>the argument list (NULL-terminated pointers to strings) is copied, each string with its terminator, into
    /// one 0x400-byte block: a string that fills the rest of it 0x8001005B; a list that runs past it
    /// stops the system in the firmware (here 0x8001005B too);</item>
    /// <item>a path in "app0:" is the calling application's: without one 0x8080201C, from the shell (its entry in the
    /// application list is of type 2) 0x8080201E; it is read in that application's own app0;</item>
    /// <item>then the launch of the rest of the module (<see cref="LaunchAtPath"/>): a path that names no program
    /// 0x80800006; the new application's id, the program getting the argument block.</item>
    /// </list>
    /// </summary>
    [Hle(Nid = 0x504023C8, Library = "SceAppMgrForDriver", Cost = HleCost.SchedulerWait)]
    int ksceAppMgr_504023C8(uint path, uint titleId, uint args, uint fourth, uint flags, uint sixth, uint argumentList, uint launchParam)
    {
        if (path == 0)
        {
            return ERR_NULL_POINTER;
        }

        int copied = ReadArgumentList(argumentList, out string[] arguments);
        if (copied < 0)
        {
            return copied;
        }

        string guestPath = GuestMemory.ReadCString(path, 0x400);
        if (guestPath.StartsWith("app0:", StringComparison.Ordinal))
        {
            if (GuestThread.Current is not { KernelMode: false } thread || KernelSpace.ProcessOf(Emu, thread.Pid) is not { } caller)
            {
                return unchecked((int)0x8080201C);
            }

            // the shell's entry in the application list is of type 2 (+0x138, set where SceAppMgr registers the
            // shell): it has no app0 of an application to read the path in
            if (caller.IsShell)
            {
                return unchecked((int)0x8080201E);
            }
        }

        return LaunchAtPath(guestPath, arguments);
    }

    /// <summary>The size of the block an argument list is copied into (NID_504023C8).</summary>
    internal const int ArgumentBlockSize = 0x400;

    /// <summary>
    /// The argument list of NID_504023C8 (NULL-terminated pointers to strings; 0: none): the strings in order, or
    /// 0x8001005B when they do not fit one <see cref="ArgumentBlockSize"/>-byte block with their terminators (a string
    /// that fills the rest of the block). The bytes used.
    /// </summary>
    internal static int ReadArgumentList(uint list, out string[] arguments)
    {
        var strings = new List<string>();
        int used = 0;
        for (uint entry = list; list != 0; entry += 4)
        {
            uint text = GuestMemory.R32(entry);
            if (text == 0)
            {
                break;
            }

            int room = ArgumentBlockSize - used;
            string value = GuestMemory.ReadCString(text, room);
            if (value.Length >= room)
            {
                arguments = [];
                return ArgumentsTooLong;
            }

            strings.Add(value);
            used += value.Length + 1;
        }

        arguments = [.. strings];
        return used;
    }

    /// <summary>The kernel's copy of a user string that fills its whole buffer (0x8001005B).</summary>
    const int ArgumentsTooLong = unchecked((int)0x8001005B);

    /// <summary>Starts the program at <paramref name="guestPath"/> (read in this process's file system) as a process
    /// of its own with <paramref name="arguments"/>: a path that names no program 0x80800006; the new application's
    /// id.</summary>
    int LaunchAtPath(string guestPath, string[] arguments)
    {
        string? host = Emu.Vfs.Resolve(guestPath);
        if (host == null || !File.Exists(host) || Path.GetDirectoryName(host) is not { } directory)
        {
            return unchecked((int)0x80800006);
        }

        try
        {
            Emulator app = Emu.SpawnProcess(directory, Path.GetFileName(host), arguments, background: true);
            return app.AppId;
        }
        catch (ProcessLoadException e)
        {
            return e.Error;
        }
    }

    /// <summary>NID_3B4F305B(?, out): the module's lock state: none held, 0.</summary>
    [Hle(Nid = 0x3B4F305B, Library = "SceAppMgrForDriver")]
    int ksceAppMgr_3B4F305B(uint first, uint output)
    {
        return 0;
    }

    /// <summary>NID_DD5BEEE3(out): the module's lock state: none held, 0.</summary>
    [Hle(Nid = 0xDD5BEEE3, Library = "SceAppMgrForDriver")]
    int ksceAppMgr_DD5BEEE3(uint output)
    {
        return 0;
    }

    /// <summary>NID_30947DF4(param, ?, ?, ?): the save data mount of a process at boot: as sceAppMgrSaveDataMount.</summary>
    [Hle(Nid = 0x30947DF4, Library = "SceAppMgrForDriver")]
    int ksceAppMgr_30947DF4(uint param, uint first, uint second, uint third)
    {
        return param == 0 ? ERR_NULL_POINTER : 0;
    }

    /// <summary>NID_EBFE1BE2(param, ?, ?, ?): its undo at exit.</summary>
    [Hle(Nid = 0xEBFE1BE2, Library = "SceAppMgrForDriver")]
    int ksceAppMgr_EBFE1BE2(uint param, uint first, uint second, uint third)
    {
        return param == 0 ? ERR_NULL_POINTER : 0;
    }
}
