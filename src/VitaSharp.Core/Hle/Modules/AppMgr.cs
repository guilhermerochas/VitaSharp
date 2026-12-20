using VitaSharp.Core.Memory;
using VitaSharp.Core.SaveState;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Hle.Modules;

/// <summary>
/// SceAppMgrUser (exported by SceDriverUser): the old-style application manager API without the trailing opt struct.
/// Mount functions register a short synthetic device ("am100:") in the VFS and write its name in the caller's 16-byte
/// mount point buffer; save data functions share AppUtil's helpers. Older entries live in <see cref="SystemMisc"/>.
/// </summary>
public sealed partial class AppMgr : HleModule
{
    const int ERR_PARAM = unchecked((int)0x80802002), ERR_NOT_FOUND = unchecked((int)0x80802012),
        ERR_APP_PARAM_READ = unchecked((int)0x80802015), ERR_NULL_POINTER = unchecked((int)0x80802016),
        ERR_NULL = unchecked((int)0x80800001), ERR_INVALID_VALUE = unchecked((int)0x80801000);
    const int ERRNO_ENOENT = unchecked((int)0x80010002), ERRNO_EINVAL = unchecked((int)0x80010016);


    readonly HashSet<string> _mounts = new(StringComparer.OrdinalIgnoreCase);

    AppUtil AppUtil => Emu.Hle.Modules.OfType<AppUtil>().First();

    /// <summary>Launch parameter (URI/string from whoever launched the app); only the first read returns it.</summary>
    public string? LaunchParam { get; set; }

    /// <summary>
    /// The application's info bar (the shell's status bar over it): visibility, colour and transparency bytes, which
    /// the kernel reports in SceAppMgrAppStatus +0x48/+0x49/+0x4A; the shell reads them every frame for the application
    /// in front (FW 3.74 shell 0x8127DF5E) and shows its bar from them. -1 until the application sets them: the
    /// defaults then come from param.sfo ATTRIBUTE, where bit 0x80 shows the bar (every system application with a
    /// screen has it, no game does), 0x100 makes it white (Friends, Email, Calendar) and 0x20 translucent (the
    /// in-game Store and Browser).
    /// The builds before it (07/11/2026) did not keep it: what the application set then is lost, so -1 (param.sfo).
    /// </summary>
    [SnapshotMissing(-1)]
    int _infobar = -1;

    internal (byte Visible, byte Color, byte Transparency) Infobar
    {
        get
        {
            int v = _infobar;
            if (v < 0)
            {
                uint a = Emu.ParamSfo?.GetUInt("ATTRIBUTE") ?? 0;
                v = ((a & 0x80) != 0 ? 1 : 0) | ((a & 0x100) != 0 ? 0x100 : 0) | ((a & 0x20) != 0 ? 0x10000 : 0);
            }
            return ((byte)v, (byte)(v >> 8), (byte)(v >> 16));
        }
    }

    /// <summary>sceAppMgrSetInfobarState(visibility, colour, transparency).</summary>
    internal void SetInfobar(int visible, int color, int transparency)
        => _infobar = (visible & 0xFF) | (color & 0xFF) << 8 | (transparency & 0xFF) << 16;

    int MountAlias(string device, string hostRel, uint mountPoint)
    {
        if (mountPoint == 0) return ERR_NULL_POINTER;
        Emu.Vfs.Mount(device, Path.Combine(Emu.Options.FsRoot, hostRel.Replace('/', Path.DirectorySeparatorChar)));
        lock (_mounts) _mounts.Add(device);
        GuestMemory.Fill(mountPoint, 0, 16);
        GuestMemory.WriteCString(mountPoint, device + ":", 16);
        return 0;
    }

    // ------------------------------------------------------------------ mounts

    [Hle]
    internal int sceAppMgrAppDataMount(int id, uint mountPoint)
    {
        // FW 3.74 appmgr asks ksceSblACMgrIsNonGameProgram (capability bit 3) about the caller of 112 (ux0:book) before
        // it looks at anything else: a retail game or a safe homebrew gets 0x80800009, the shell, the system programs and
        // an unsafe homebrew (every capability bit) mount it. The other ids of this call are not asked.
        if (id == 112 && Emu.Access?.IsNonGameProgram != true)
        {
            Log.WarnOnce($"mount-caller-sceAppMgrAppDataMount-{id}", $"sceAppMgrAppDataMount({id}): refused, the caller is not a non-game program (authority 0x{Emu.Access?.AuthorityId ?? 0:X16}, 0x80800009)");
            return ERR_NOT_ALLOWED;
        }

        string? rel = id switch
        {
            100 => Io.FirmwareLayout.Picture.Relative(), 101 => "ur0/user/00/psnfriend", 102 => "ur0/user/00/psnmsg", 103 => "ur0/user/00/near",
            105 => Io.FirmwareLayout.Music.Relative(), 108 => "ux0/calendar", 109 => Io.FirmwareLayout.Video.Relative(), 112 => "ux0/book", _ => null,
        };
        if (rel == null) return ERR_PARAM;
        return MountAlias($"am{id}", rel, mountPoint);
    }

    /// <summary>(int id, char mountPoint[16]): the media databases under ux0:mms (Photos mounts 400 at start): 400
    /// photo, then (by the folders' order, not seen called) 401 music and 402 video; each holds an AVContent.db.</summary>
    [Hle]
    int sceAppMgrMmsMount(int id, uint mountPoint)
    {
        string? rel = id switch { 400 => "ux0/mms/photo", 401 => Io.FirmwareLayout.MusicDatabase.Relative(), 402 => Io.FirmwareLayout.VideoDatabase.Relative(), _ => null };
        if (rel == null) return ERR_PARAM;
        Directory.CreateDirectory(Path.Combine(Emu.Options.FsRoot, rel.Replace('/', Path.DirectorySeparatorChar)));
        return MountAlias($"mms{id}", rel, mountPoint);
    }

    [Hle]
    int sceAppMgrWorkDirMount(int id, uint mountPoint)
    {
        string? rel = id switch
        {
            200 => "ur0/temp/sqlite", 201 => "ur0/temp/attach", 202 => Io.FirmwareLayout.PspEmulator.Relative(), 204 => "ur0/temp/checkout",
            206 => "ur0/temp/webbrowser", _ => null,
        };
        if (rel == null) return ERR_PARAM;
        return MountAlias($"am{id}", rel, mountPoint);
    }

    /// <summary>(int id, const char *titleId, char mountPoint[16]). SceAppMgr 3.74 (FUN_81020348, read in the module,
    /// study only) checks the title's form, then for 205 mounts ux0:cache/&lt;the calling process's title&gt; (the
    /// process entry's title replaces the argument's path), so a title only ever gets its own cache; 207 mounts
    /// ux0:temp/app_work/&lt;the argument&gt;/rec. The caller check of 205 (SceSblACMgrForDriver 456DA7AC) is not
    /// modeled as a refusal: apputil 3.74's cache0: mount calls 205 from inside a store game, so it passes for every
    /// class the emulator loads (games, homebrew, PSM, system programs).</summary>
    [Hle]
    int sceAppMgrWorkDirMountById(int id, string titleId, uint mountPoint)
    {
        if (titleId.Length != 9 || !Io.SafePath.IsName(titleId))
        {
            return ERR_PARAM;
        }

        string? rel = id switch
        {
            205 => Io.FirmwareLayout.ApplicationCache.Relative(CallerTitleId()),
            207 => $"ux0/temp/app_work/{titleId}/rec",
            _ => null,
        };
        if (rel == null)
        {
            return ERR_PARAM;
        }

        if (id == 205)
        {
            Log.Info($"sceAppMgrWorkDirMountById(205): {Io.FirmwareLayout.ApplicationCache.Guest(CallerTitleId())} (the caller's own cache; title asked {titleId})");
        }

        // appmgr makes the folder before it mounts it (FUN_81019698 with 1: getstat, then mkdir of each missing part)
        Directory.CreateDirectory(Path.Combine(Emu.Options.FsRoot, rel.Replace('/', Path.DirectorySeparatorChar)));
        return MountAlias($"am{id}", rel, mountPoint);
    }

    /// <summary>The calling process's title as appmgr's process entry keeps it: the title the launch named for the
    /// process (a PSM title for its runtime, a PSP bubble's for the PSP emulator), else the application's own.</summary>
    string CallerTitleId() => Emu.LaunchedTitleId ?? Emu.PsmLaunchTitleId ?? Emu.TitleId;

    /// <summary>
    /// Trophy data mounts, used by the shell's trophy server (shell.self, FW 3.74; the HLE SceNpTrophy keeps its own
    /// files). Targets as the server uses them: 300 = the application of a process (it opens
    /// trophy_sys0:sce_sys/trophy/&lt;NPCOMMID&gt;/TROPHY.TRP), 302 = ur0:user/00/trophy/data/sce_trop (TRPUSER.DAT),
    /// 303/304 = a title's data folder (TRPTITLE.DAT, TRPTRANS.DAT) and its _BK backup (title id "ABCD12345_67", an NP
    /// communication id).
    /// </summary>
    int TrophyMount(string device, string? hostDir, uint mountPoint)
    {
        if (mountPoint == 0) return ERR_NULL_POINTER;
        if (hostDir == null) return ERR_NOT_FOUND;
        Directory.CreateDirectory(hostDir);
        // each mount gets its own device (trophy_dat0:, trophy_dat1:...): the shell's trophy server keeps the user's
        // file (302) and a title's data (303) mounted at the same time and opens files through the names it got
        return MountUnique(device, hostDir, mountPoint);
    }

    /// <summary>Mounts <paramref name="hostDir"/> on the first free device of <paramref name="device"/>'s family
    /// ("theme0", "theme1"...), registers it as this process's mount and writes "device:" to the 16-byte
    /// <paramref name="mountPoint"/>.</summary>
    int MountUnique(string device, string hostDir, uint mountPoint)
    {
        lock (_mounts)
        {
            string prefix = device.TrimEnd('0');
            for (int i = 0; _mounts.Contains(device); i++)
            {
                device = $"{prefix}{i}";
            }

            _mounts.Add(device);
        }
        Emu.Vfs.Mount(device, hostDir);
        GuestMemory.Fill(mountPoint, 0, 16);
        GuestMemory.WriteCString(mountPoint, device + ":", 16);
        return 0;
    }

    string TrophyData(string rel) => Path.Combine(Emu.Options.FsRoot, "ur0", "user", "00", "trophy", "data", rel);

    /// <summary>The program authority ID FW 3.74 appmgr lets mount 110 (ux0:appmeta) besides the shell's.</summary>
    const ulong SecondShellAuthorityId = 0x280000000000002DUL;

    /// <summary>
    /// FW 3.74 appmgr's caller check for the mounts it keeps for the shell (the permission check of its mount syscalls
    /// and kernel entries, FUN_81015d88 and FUN_8101deb0 in the 3.74 module): the trophy data 302-304 only for the
    /// shell's program authority (0x2800000000000001), 110 (ux0:appmeta) also for 0x280000000000002D. It is asked
    /// before the arguments are read; anyone else gets 0x80800009.
    /// </summary>
    bool CallerIsShell(bool orSecondShell)
    {
        ulong authorityId = Emu.Access?.AuthorityId ?? 0;
        return authorityId == ShellAuthorityId || (orSecondShell && authorityId == SecondShellAuthorityId);
    }

    /// <summary>A mount refused because of who calls it (0x80800009), written once to the log for the capture.</summary>
    int RefuseMountCaller(string function, int id)
    {
        Log.WarnOnce($"mount-caller-{function}-{id}", $"{function}({id}): refused, the caller is not the shell (authority 0x{Emu.Access?.AuthorityId ?? 0:X16}, 0x80800009)");
        return ERR_NOT_ALLOWED;
    }

    /// <summary>psp2/appmgr.h (_sceAppMgrTrophyMount, which the wrapper calls directly): <c>int (int id, ScePID pid, char
    /// mount_point[16])</c>. FW 3.74 lets anyone mount 300 (an application's trophy configuration) and only the shell
    /// 302 (the user's trophy file), asked before the arguments (<see cref="CallerIsShell"/>).</summary>
    [Hle]
    [Hle("_sceAppMgrTrophyMount")]
    int sceAppMgrTrophyMount(int id, int pid, uint mountPoint)
    {
        if (id == 302 && !CallerIsShell(orSecondShell: false))
        {
            return RefuseMountCaller("sceAppMgrTrophyMount", id);
        }

        return TrophyMountOf(id, pid, mountPoint);
    }

    int TrophyMountOf(int id, int pid, uint mountPoint) => id switch
    {
        // the application of process pid (-1: the caller), read only for its trophy configuration: the shell's trophy
        // server (FW 3.74) installs a set from trophy_sys0:sce_sys/trophy/<NPCOMMID>/TROPHY.TRP
        300 when pid > 0 && Emu.Vita.TrophyApps.TryGetValue(pid, out var app) => TrophyMount("trophy_sys0", app, mountPoint),
        300 => (pid > 0 ? Emu.Vita.ByPid(pid) ?? Emu : Emu).Vfs.Resolve("app0:sce_sys/trophy") is { } conf && Directory.Exists(conf)
            ? TrophyMount("trophy_sys0", Path.GetDirectoryName(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(conf))), mountPoint)
            : mountPoint == 0 ? ERR_NULL_POINTER : ERR_NOT_FOUND,
        // the user's trophy file: the shell's trophy server (FW 3.74) mounts 302 and opens trophy_dat0:TRPUSER.DAT, and
        // checks ur0:user/00/trophy/data/sce_trop by path when it is missing
        302 => TrophyMount("trophy_dat0", TrophyData("sce_trop"), mountPoint),
        _ => ERR_PARAM,
    };

    /// <summary>psp2/appmgr.h: <c>int (int id, const char *title_id, char mount_point[16])</c>; the syscall adds an ignored
    /// opt. FW 3.74 keeps 303/304 (a title's trophy data and its backup) for the shell, asked before the arguments
    /// (<see cref="CallerIsShell"/>).</summary>
    [Hle]
    int sceAppMgrTrophyMountById(int id, uint titleId, uint mountPoint)
    {
        if (id is 303 or 304 && !CallerIsShell(orSecondShell: false))
        {
            return RefuseMountCaller("sceAppMgrTrophyMountById", id);
        }

        if (titleId == 0) return ERR_NULL_POINTER;
        string tid = GuestMemory.ReadCString(titleId, 16);
        if (tid.Length != 12 || tid[9] != '_' || !Io.SafePath.IsName(tid)) return ERR_PARAM;
        return id switch
        {
            303 => TrophyMount("trophy_dat0", TrophyData(tid), mountPoint),
            304 => TrophyMount("trophy_dbk0", TrophyData(tid + "_BK"), mountPoint),
            _ => ERR_PARAM,
        };
    }

    /// <summary>(ScePID pid): 1 when pid is the shell's process and it crashed. libipmi clients (SceDbUtilDcnClient...)
    /// poll it with their server's process (sceKernelGetMsgPipeCreatorId of the server pipe) to drop a dead connection.
    /// A shell that crashes ends the VitaSharp session, so a running caller never sees one: 0.</summary>
    [Hle] int sceAppMgrIsPidShellAndCrashed(int pid) => 0;

    [Hle] int _sceAppMgrTrophyMountById(int id, uint titleId, uint mountPoint, uint opt) => sceAppMgrTrophyMountByIdThroughEntry(id, titleId, mountPoint);

    [Hle]
    internal int sceAppMgrUmount(uint mountPoint)
    {
        if (mountPoint == 0) return ERR_NULL_POINTER;
        return Umount(GuestMemory.ReadCString(mountPoint, 16));
    }

    /// <summary>Takes away the mount named <paramref name="mountPoint"/> ("am100:" or "am100"), as sceAppMgrUmount
    /// does: not one of this process's mounts 0x80802012.</summary>
    internal int Umount(string mountPoint)
    {
        string dev = mountPoint.TrimEnd(':');
        lock (_mounts)
        {
            if (!_mounts.Remove(dev))
            {
                return ERR_NOT_FOUND;
            }

            if (dev.Equals(_pspSaveRootDevice, StringComparison.OrdinalIgnoreCase))
            {
                _pspSaveRootDevice = null;
            }
        }

        Emu.Vfs.Unmount(dev);
        return 0;
    }

    /// <summary>psp2/appmgr.h: <c>int (int id, const char *titleid, char *mount_point)</c>; the syscall adds an ignored
    /// opt. FW 3.60 accepts 104 (exact <c>ABCD12345_67</c> id), 106/107 (<c>ux0:psm/&lt;id&gt;/RO</c>, <c>/RW</c>) and
    /// 110 (<c>ux0:appmeta/&lt;id&gt;</c>, mounted by the shell's database rebuild for each folder it lists there, and by
    /// its installer as <c>new</c>, where it writes the metadata of the application it is installing; 3.74, 0x81020600:
    /// any name whose path is shorter than 0x40, else 0x80800001, and the folder is made when missing); the
    /// target of 104 is not documented, so it is rejected like an unknown id. FW 3.74 appmgr for the PSM mounts
    /// 106/107: the title ID must be a PSM one (four capitals, five digits) and the mount point given, else 0x80800001
    /// (the PSM runtime 1.00 asks with an empty ID on FW 3.74, see NID_9D6D8058); the folder is created when missing
    /// (the kernel makes the path before it mounts it). Before any of that, 3.74 asks who calls: 106/107 are only for a
    /// PSM program (ksceSblACMgrIsPSMProgram) or a system program (ksceSblACMgrIsSystemProgram), anyone else gets
    /// 0x80800009, also the kernel entry, which checks the current process the same way; 110 the same way only for the
    /// shell (<see cref="CallerIsShell"/>).</summary>
    [Hle]
    [Hle("_sceAppMgrAppDataMountById")]
    int sceAppMgrAppDataMountById(int id, uint titleId, uint mountPoint)
    {
        if (id is 106 or 107)
        {
            return PsmDataMount(id, titleId, mountPoint);
        }

        if (id == 110 && !CallerIsShell(orSecondShell: true))
        {
            return RefuseMountCaller("sceAppMgrAppDataMountById", id);
        }

        if (titleId == 0 || mountPoint == 0) return ERR_NULL_POINTER;
        string tid = GuestMemory.ReadCString(titleId, 0x40);
        if (id == 110 && Io.FirmwareLayout.ApplicationMetadata.Guest(tid).Length >= 0x40)
        {
            return ERR_NULL;
        }

        string? rel = id switch
        {
            // an installed application's metadata copy (param.sfo, icon, LiveArea) that the shell's database rebuild
            // (dbrecovery_plugin) reads for every entry of ux0:appmeta
            110 when Io.SafePath.IsName(tid) => Io.FirmwareLayout.ApplicationMetadata.Relative(tid),
            _ => null,
        };
        if (rel == null)
        {
            Log.WarnOnce($"appdatamountbyid-{id}", $"sceAppMgrAppDataMountById({id}, {tid}): unsupported id");
            return ERR_PARAM;
        }

        Directory.CreateDirectory(Path.Combine(Emu.Options.FsRoot, rel.Replace('/', Path.DirectorySeparatorChar)));
        return MountAlias($"am{id}", rel, mountPoint);
    }

    /// <summary>The PSM data mounts of sceAppMgrAppDataMountById: 106 the title's read-only content
    /// (ux0:psm/&lt;id&gt;/RO), 107 its writable data (ux0:psm/&lt;id&gt;/RW).</summary>
    int PsmDataMount(int id, uint titleId, uint mountPoint)
    {
        if (!MayMountPsmData())
        {
            Log.WarnOnce($"appdatamountbyid-caller-{id}", $"sceAppMgrAppDataMountById({id}): refused, the caller is neither a PSM program nor a system program (0x80800009)");
            return ERR_NOT_ALLOWED;
        }

        if (titleId == 0 || mountPoint == 0)
        {
            return ERR_NULL;
        }

        string tid = GuestMemory.ReadCString(titleId, 0x40);
        if (!IsPsmTitleId(tid))
        {
            return ERR_NULL;
        }

        string part = id == 106 ? Io.FirmwareLayout.PsmReadOnly : Io.FirmwareLayout.PsmWritable;
        Directory.CreateDirectory(Io.FirmwareLayout.PsmTitles.Host(Emu.Options.FsRoot, tid, part));
        int result = MountAlias($"am{id}", Io.FirmwareLayout.PsmTitles.Relative(tid, part), mountPoint);
        if (result == 0 && id == 106)
        {
            // the title's content is mounted read-only (its RO folder): no write, no write permission in its stats
            Emu.Vfs.MarkReadOnly($"am{id}");
        }

        return result;
    }

    /// <summary>Whether the calling process may use the PSM data mounts: a system program, or a PSM program for
    /// SceSblACMgr. A runtime a PSM title carries itself (Unity for PSM) counts as one: its SELF stays encrypted, so the
    /// emulator knows it by where the system starts it from (<see cref="Emulator.PsmRuntime"/>).</summary>
    bool MayMountPsmData() => Emu.Access.IsSystemProgram || Emu.PsmRuntime != PsmRuntimeKind.None;

    int _gameDataMounts;

    /// <summary>psp2/appmgr.h: <c>int (const char *app_path, const char *patch_path, const char *rif_path, char
    /// *mount_point)</c>. Installed applications are stored decrypted, so the app directory is mounted as is (a patch
    /// directory is not overlaid). A directory that is still a PFS image (Welcome Park in pd0:, whose guide movie the
    /// initial setup plays) is opened with its licence's title key as appmgr 3.74 does: the rif given, or the one the
    /// device keeps for the application when none is; a failure fails the mount.</summary>
    [Hle]
    int sceAppMgrGameDataMount(uint appPath, uint patchPath, uint rifPath, uint mountPoint)
    {
        if (appPath == 0 || mountPoint == 0) return ERR_NULL_POINTER;
        string app = GuestMemory.ReadCString(appPath, 0x400);
        var host = Emu.Vfs.Resolve(app);
        if (host == null || !Directory.Exists(host)) return ERR_NOT_FOUND;
        if (patchPath != 0 && GuestMemory.ReadCString(patchPath, 0x400) is { Length: > 0 } patch)
            Log.Info($"sceAppMgrGameDataMount: patch {patch} not overlaid");
        string? view = null;
        if (Package.Pfs.PfsApp0View.IsImage(host))
        {
            string rif = rifPath != 0 ? GuestMemory.ReadCString(rifPath, 0x400) : "";
            string? licence = rif.Length != 0 ? Emu.Vfs.Resolve(rif) : GameDataLicence(app, host);
            int error = Emu.OpenGameDataImage(app, host, licence, out view);
            if (error != 0)
            {
                return error;
            }
        }

        string dev = $"gd{Interlocked.Increment(ref _gameDataMounts)}";
        Emu.Vfs.Mount(dev, host);
        if (view != null)
        {
            Emu.Vfs.AddPfsView(dev, view);
        }

        Log.Info($"[gamedata] {Emu.TitleId}: {app} mounted as {dev}: ({(view != null ? "PFS image, decrypted" : "plain folder")})");
        lock (_mounts) _mounts.Add(dev);
        GuestMemory.Fill(mountPoint, 0, 16);
        GuestMemory.WriteCString(mountPoint, dev + ":", 16);
        return 0;
    }

    /// <summary>The licence appmgr uses when the game data mount names none: the one in license/app/&lt;the param.sfo's
    /// title&gt; of the application's own device; null when there is none.</summary>
    private string? GameDataLicence(string app, string host)
    {
        string sfo = Io.Vfs.ResolveCaseInsensitive(host, "sce_sys/param.sfo");
        string? device = Emu.Vfs.Resolve(app[..(app.IndexOf(':') + 1)]);
        if (device == null || !File.Exists(sfo))
        {
            return null;
        }

        return Io.FirmwareLayout.ApplicationLicenseFilesOnDevice(device, Package.Sfo.Load(sfo).TitleId).FirstOrDefault();
    }

    /// <summary>Syscall form: the 16-byte mount point goes to <c>SceAppMgrGameDataMountOpt.mount_point</c> (+0).</summary>
    [Hle]
    int _sceAppMgrGameDataMount(uint appPath, uint patchPath, uint rifPath, uint opt)
        => opt == 0 ? ERR_NULL_POINTER : sceAppMgrGameDataMountThroughEntry(appPath, patchPath, rifPath, GuestMemory.R32(opt));

    // SceAppMgrGenericMountContext (0x40): +0x00 title_id[16], +0x10 pass_code[32], +0x30 mount_drive[16]. The
    // passcode is not checked (no PFS keystone here).

    /// <summary>Additional content directory <c>addcont0:&lt;title_id&gt;</c> must exist; addcont0: itself is mounted at
    /// boot, so nothing else changes.</summary>
    int AddContMount(uint ctx)
    {
        if (ctx == 0) return ERR_NULL_POINTER;
        string id = GuestMemory.ReadCString(ctx, 16);
        var host = id.Length == 0 ? null : Emu.Vfs.Resolve("addcont0:" + id);
        return host != null && Directory.Exists(host) ? 0 : ERR_NOT_FOUND;
    }

    /// <summary>psp2/appmgr.h (_sceAppMgrAddContMount): <c>int (ScePID process_id, const SceAppMgrGenericMountContext *ctx)</c>.</summary>
    [Hle]
    [Hle("_sceAppMgrAddContMount")]
    int sceAppMgrAddContMount(int pid, uint ctx) => AddContMount(ctx);

    /// <summary>psp2/appmgr.h (_sceAppMgrAddContAddMount): <c>int (const SceAppMgrGenericMountContext *ctx, int force_mount_ux)</c>.</summary>
    [Hle]
    [Hle("_sceAppMgrAddContAddMount")]
    int sceAppMgrAddContAddMount(uint ctx, int forceMountUx) => AddContMount(ctx);

    /// <summary>psp2/appmgr.h (_sceAppMgrSaveDataAddMount): <c>int (const SceAppMgrGenericMountContext *ctx)</c>. Mounts
    /// the title's save data as savedata1:, like sceAppUtilSaveDataMount.</summary>
    [Hle]
    [Hle("_sceAppMgrSaveDataAddMount")]
    int sceAppMgrSaveDataAddMount(uint ctx)
    {
        if (ctx == 0) return ERR_NULL_POINTER;
        string tid = GuestMemory.ReadCString(ctx, 16);
        if (!Io.SafePath.IsName(tid))
        {
            return ERR_NOT_FOUND;
        }

        string dir = Emu.Vfs.SaveDataFolder(tid);
        if (!Directory.Exists(dir)) return ERR_NOT_FOUND;
        Emu.Vfs.MountExistingSaveData("savedata1", dir);
        return 0;
    }

    /// <summary>
    /// SceAppMgrBootParam (0x2C): +0 size, +4 reserved04[2] (zeroed on FW 3.60), +0xC reserved_0C[8] (left as is).
    /// The syscall copies <c>opt->boot_param_size</c> bytes (above 0x2C → PARAM) and ignores the selector.
    /// </summary>
    [Hle]
    int _sceAppMgrGetBootParam(uint selector, uint bootParam, uint opt)
    {
        if (bootParam == 0 || opt == 0) return ERR_NULL_POINTER;
        return BootParam(bootParam, GuestMemory.R32(opt));
    }

    /// <summary>Public wrapper (FW 3.60 SceDriverUser): <c>int (SceUInt32 selector, SceAppMgrBootParam *bootParam)</c>,
    /// the opt's boot_param_size taken from <c>bootParam->size</c>.</summary>
    [Hle]
    int sceAppMgrGetBootParam(uint selector, uint bootParam)
    {
        if (bootParam == 0) return ERR_NULL_POINTER;
        return BootParam(bootParam, GuestMemory.R32(bootParam));
    }

    static int BootParam(uint bootParam, uint size)
    {
        if (size > 0x2C) return ERR_PARAM;
        for (uint o = 4; o < Math.Min(size, 0xCu); o++) GuestMemory.Write(bootParam + o, (byte)0);
        return 0;
    }

    /// <summary>Public wrapper (FW 3.60 SceDriverUser): <c>int (const char *path, const char *title_id, int
    /// force_mount_ux, SceAppMgrGetSaveDataInfoResult *result)</c>, the result pointer moved into the opt.</summary>
    [Hle]
    int sceAppMgrGetSaveDataInfo(uint path, uint titleId, int forceMountUx, uint result)
    {
        if (result == 0) return ERR_NULL_POINTER;
        return SaveDataInfo(titleId, result);
    }

    /// <summary>
    /// psp2/appmgr.h: <c>int _sceAppMgrGetSaveDataInfo(const char *path, const char *title_id, int force_mount_ux,
    /// const SceAppMgrGetSaveDataInfoOpt *opt)</c>, result in <c>opt->result</c> (SceAppMgrGetSaveDataInfoResult,
    /// 0x1C).
    /// </summary>
    [Hle]
    int _sceAppMgrGetSaveDataInfo(uint path, uint titleId, int forceMountUx, uint opt)
    {
        if (titleId == 0 || opt == 0) return ERR_NULL_POINTER;
        uint result = GuestMemory.R32(opt);
        if (result == 0) return ERR_NULL_POINTER;
        return SaveDataInfo(titleId, result);
    }

    int SaveDataInfo(uint titleId, uint result)
    {
        if (titleId == 0) return ERR_NULL_POINTER;
        string tid = GuestMemory.ReadCString(titleId, 16);
        if (tid.Length != 9 || !Io.SafePath.IsName(tid)) return ERR_PARAM;
        string dir = Emu.Vfs.SaveDataFolder(tid);
        if (!Directory.Exists(dir)) return ERR_NOT_FOUND;
        long bytes = 0;
        try { bytes = new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length); }
        catch (IOException) { }
        GuestMemory.Fill(result, 0, 0x1C);
        GuestMemory.W32(result + 0x00, 4); // SCE_APPMGR_SAVE_DATA_STORAGE_USER (ux0:)
        GuestMemory.W32(result + 0x04, string.Equals(tid, Emu.TitleId, StringComparison.OrdinalIgnoreCase) ? 1u : 0u);
        GuestMemory.W32(result + 0x18, (uint)((bytes + 1023) / 1024));
        return 0;
    }

    /// <summary>No camera is ever in use by another process. The prototype is not documented (pointer or direct
    /// result), so nothing is written: the return value 0 reads as "inactive" either way.</summary>
    [Hle]
    [Hle("_sceAppMgrIsCameraActive")]
    int sceAppMgrIsCameraActive() => 0;

    /// <summary>(void) -> bool: the unit runs in development mode (a QA/test kit). The callers (NPXS10083/10084,
    /// libcdlg, np_message) branch on non-zero; a retail unit answers 0, like vshSblSsIsDevelopmentMode.</summary>
    [Hle] int sceAppMgrIsDevelopmentMode() => 0;

    /// <summary>(void) -> bool: a "game budget" application is present. Callers
    /// (NPXS10003 and other system apps) test non-zero; none ever runs here.</summary>
    [Hle] int sceAppMgrIsGameBudgetAppPresent() => 0;

    /// <summary>(int activated): an application (the shell's paf apps) tells appmgr whether its recommended screen
    /// orientation applies; the handheld screen does not rotate, so it is only acknowledged.</summary>
    [Hle] int sceAppMgrSetRecommendedScreenOrientationActivated(int activated) => 0;

    /// <summary>(int orientation 1/2): the shell reports the orientation it settled on from the accelerometer (after
    /// 24 steady frames of SceMotion NID_A408BC69); applications read it back through appmgr. Acknowledged.</summary>
    [Hle] int sceAppMgrSetRecommendedScreenOrientationForShell(int orientation) => 0;

    /// <summary>(void): the calling system program (Party) is the system's chat from now on (appmgr 0x81007d68; another
    /// program: 0x8080201F): it can have the voice ports and the microphone from behind (<see cref="Kernel.VitaSystem.RouteVoice"/>).</summary>
    [Hle]
    int sceAppMgrDeclareSystemChatApp()
    {
        if (!Emu.Access.IsSystemProgram && !Emu.Access.IsNonGameProgram)
        {
            return ErrorNotSystemProgram;
        }

        Emu.Vita.DeclareSystemChat(Emu.Pid);
        return 0;
    }

    /// <summary>(int enable): the system's chat asks appmgr to duck the other audio while it talks: acknowledged.</summary>
    [Hle] int sceAppMgrEnableDuckingOnSystemChat(int enable) => 0;

    /// <summary>(int state): whether the info bar shows above a common dialog; the shell draws its own bar.</summary>
    [Hle] int sceAppMgrSetInfobarStateForCommonDialog(int state) => 0;

    /// <summary>(int appId): which application's frames the shell composes behind its own (-1: none). The emulator
    /// composes the foreground process itself.</summary>
    [Hle] int sceAppMgrSetBackRenderPortOwner(int appId) => 0;

    /// <summary>(int appId): the caller's BGM is played by another application (Sign Up hands it to the shell, which
    /// plays signup.at9): when the kernel's routing picks the caller, the BGM goes to that application instead
    /// (appmgr 0x81008050 / 0x81005A7C; <see cref="Kernel.VitaSystem.BgmHolder"/>); 0 or less clears it.</summary>
    [Hle]
    int sceAppMgrSetBgmProxyApp(int appId)
    {
        Emu.Vita.BgmProxyApp = appId > 0 ? appId : -1;
        Emu.Vita.BgmProxyBy = appId > 0 ? Emu.AppId : -1;
        return 0;
    }

    /// <summary>(const char *appPath, SceAppMgrRifInfo *info 0x70, const void *opt 8): appmgr reads the license (rif)
    /// of the application at the path: its validity times at +0x50/+0x58 (0: no limit). System applications in vs0 have
    /// no license: 0x80800004, which the shell expects for them. A path of 0x124 characters or more: 0x8002710B.</summary>
    [Hle]
    int sceAppMgrCheckRifGD(uint appPath, uint info, uint opt)
    {
        string path = appPath != 0 ? GuestMemory.ReadCString(appPath, 0x125) : "";
        if (path.Length >= 0x124) return unchecked((int)0x8002710B);
        if (path.StartsWith("vs0:", StringComparison.OrdinalIgnoreCase)) return unchecked((int)0x80800004);
        if (info != 0) GuestMemory.Fill(info, 0, 0x70);
        return 0;
    }

    [Hle] int sceAppMgrPhotoMount(uint param) => AppUtil.MountPhoto();
    [Hle] int sceAppMgrPhotoUmount() => AppUtil.UmountPhoto() == 0 ? 0 : ERR_NOT_FOUND;

    // ------------------------------------------------------------------ parameters and events

    /// <summary>SceAppMgrAppParam (0x400): the launch parameter on the first read, then an empty string and APP_PARAM_READ.</summary>
    [Hle]
    int sceAppMgrGetAppParam(uint param)
    {
        if (param == 0) return ERR_NULL_POINTER;
        string? p = LaunchParam;
        LaunchParam = null;
        if (p == null) { GuestMemory.Write(param, (byte)0); return ERR_APP_PARAM_READ; }
        GuestMemory.WriteCString(param, p, 0x400);
        return 0;
    }

    /// <summary>FW 3.60 kernel: <c>int (void *param)</c> filling a 0x440-byte block (the 0x400 launch parameter at +0,
    /// then launch bookkeeping, left zero here); same results as GetAppParam. The kernel gates it behind a permission
    /// check whose outcome for a game process is not known (NOEXEC 0x8080201F when denied).</summary>
    [Hle]
    int sceAppMgrGetAppParam2(uint param)
    {
        if (param == 0) return ERR_NULL_POINTER;
        GuestMemory.Fill(param, 0, 0x440);
        string? p = LaunchParam;
        LaunchParam = null;
        if (p == null) return ERR_APP_PARAM_READ;
        GuestMemory.WriteCString(param, p, 0x400);
        return 0;
    }

    const int AppParamContentId = 100, AppParamTitle = 101;
    const int AppParamStringMax = 0x400, AppParamTitleMax = 0x80;

    /// <summary>
    /// <c>int sceAppMgrAppParamSetString(int param, const char *value)</c> (FW 3.74 driver_us 0x5B07C10B, the kernel's
    /// SceAppMgr 0x5957390F): the PSM runtime gives the process the CONTENT_ID (100) and TITLE (101) of the PSM title
    /// it runs, which sceAppMgrAppParamGetString then returns. The syscall copies the string (up to 0x400 bytes, an
    /// unterminated one 0x8002710B); another param, or a caller that is not a PSM runtime, is 0x80800009; a NULL value,
    /// a title of 0x80 characters or more, or a content ID not of the form XXYYYY-AAAA00000_00-ZZZZZZZZZZZZZZZZ is
    /// 0x80801000. The PSM runtime's libpsm sets the title from the localized name in the app's app.info
    /// (&lt;name&gt;&lt;localized_item locale value&gt;) and aborts the app (0x103) when this call fails; an app.info
    /// without a name gives it NULL, so the failure is logged with what that app.info has.
    /// </summary>
    [Hle]
    int sceAppMgrAppParamSetString(int param, uint value)
    {
        string? text = null;
        if (value != 0)
        {
            text = GuestMemory.ReadCString(value, AppParamStringMax);
            if (text.Length >= AppParamStringMax)
            {
                return ERR_TOO_LONG;
            }
        }

        if (param is not (AppParamContentId or AppParamTitle) || !Emu.Access.IsPsmRuntime)
        {
            return ERR_NOT_ALLOWED;
        }

        bool valid = param == AppParamTitle
            ? text is { Length: < AppParamTitleMax }
            : text != null && IsContentId(text);
        if (!valid)
        {
            LogRefusedAppParam(param, text);
            return ERR_INVALID_VALUE;
        }

        SystemMisc sys = Emu.Hle.Modules.OfType<SystemMisc>().First();
        lock (sys.AppParamOverrides)
        {
            sys.AppParamOverrides[param] = text!;
        }

        return 0;
    }

    /// <summary>A content ID as appmgr checks it: 36 characters, XXYYYY-AAAA00000_00-ZZZZZZZZZZZZZZZZ (X and A capital
    /// letters, Y and Z capital letters or digits, 0 digits).</summary>
    internal static bool IsContentId(string id)
    {
        if (id.Length != 36 || id[6] != '-' || id[16] != '_' || id[19] != '-')
        {
            return false;
        }

        ReadOnlySpan<char> span = id.AsSpan();
        return span[..2].IndexOfAnyExceptInRange('A', 'Z') < 0
            && IsUpperAlphanumeric(span[2..6])
            && span[7..11].IndexOfAnyExceptInRange('A', 'Z') < 0
            && span[11..16].IndexOfAnyExceptInRange('0', '9') < 0
            && span[17..19].IndexOfAnyExceptInRange('0', '9') < 0
            && IsUpperAlphanumeric(span[20..]);
    }

    static bool IsUpperAlphanumeric(ReadOnlySpan<char> span)
    {
        foreach (char c in span)
        {
            if (c is not ((>= 'A' and <= 'Z') or (>= '0' and <= '9')))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The log line (and so the F8 capture) of a refused PSM title or content ID: the value, and for the title
    /// what the running PSM title's app.info has (its default locale and names), the reason the runtime gave none.</summary>
    void LogRefusedAppParam(int param, string? text)
    {
        string what = param == AppParamTitle ? "TITLE" : "CONTENT_ID";
        string shown = text == null ? "NULL" : $"\"{text}\" ({text.Length} chars)";
        string appInfo = "";
        if (param == AppParamTitle)
        {
            appInfo = "; " + DescribePsmAppInfo();
        }

        Log.Warn($"PSM: sceAppMgrAppParamSetString({param} {what}, {shown}) refused (0x{ERR_INVALID_VALUE:X8}), the runtime aborts the app{appInfo}");
    }

    /// <summary>What the app.info of the running PSM title gives the runtime: its default locale and whether it has a
    /// name (&lt;name&gt;&lt;localized_item&gt;) for it. The runtime reads it from the app's read-only mount (am106:, the
    /// application data mount 106), before it names the title with sceAppMgrInitSafeMemoryById.</summary>
    string DescribePsmAppInfo()
    {
        string guest = _psmTitleId != null
            ? Io.FirmwareLayout.PsmTitles.Guest(_psmTitleId, Io.FirmwareLayout.PsmReadOnly, Io.FirmwareLayout.PsmAppInfo)
            : "am106:" + Io.FirmwareLayout.PsmAppInfo;
        string? host = Emu.Vfs.Resolve(guest);
        if (host == null || Package.PsmAppInfo.Load(host) is not { } info)
        {
            return $"{guest}: not readable";
        }

        string name = info.Name(info.DefaultLocale);
        string found = name.Length > 0
            ? $"name \"{name}\""
            : "no <name><localized_item locale value> in it (the app's app.xml has no name; the console refuses it too)";
        return $"{guest}: default_locale \"{info.DefaultLocale}\", {found}";
    }

    // Application events (FW 3.74 kernel appmgr): one pending flag per event in the application's control block, not a
    // queue. Posting an event sets its flag (ACTIVATE and DEACTIVATE cancel each other), ReceiveEventNum counts the flags
    // set and ReceiveEvent takes them in a fixed order, writing {event, -1, 0x38 zero bytes}; with none it fails with
    // 0x80802020. The launch posts PARAM_NOTIFY: libpaf-based system applications (Settings, Friends) build their first
    // page only when it arrives, reading the launch parameter with sceAppMgrGetAppParam.
    public const uint EventActivate = 0x10000001, EventDeactivate = 0x10000002, EventResume = 0x10000003,
        EventRequestQuit = 0x20000001, EventParamNotify = 0x20000004;
    const int ERR_NO_APP_EVENT = unchecked((int)0x80802020);
    static readonly uint[] EventOrder = [EventActivate, EventDeactivate, EventResume, EventRequestQuit, EventParamNotify, 0x10000101, 0x10000102, 0x20000010];
    readonly HashSet<uint> _pendingEvents = new();

    /// <summary>Sets an application event's pending flag (kernel appmgr 0x81012C00).</summary>
    public void PostEvent(uint ev)
    {
        lock (_pendingEvents)
        {
            // an activate pending when the application is deactivated again (or the reverse) is dropped with it
            if (ev == EventActivate && _pendingEvents.Remove(EventDeactivate)) return;
            if (ev == EventDeactivate && _pendingEvents.Remove(EventActivate)) return;
            if (ev == 0x10000101) _pendingEvents.Remove(0x10000102);
            if (ev == 0x10000102) _pendingEvents.Remove(0x10000101);
            if (Array.IndexOf(EventOrder, ev) >= 0) _pendingEvents.Add(ev);
        }
    }

    /// <summary>(void *buf, SceSize size, SceOff offset): the application's safe memory (64 KiB kept across runs), the
    /// kernel side of sceAppUtilLoad/SaveSafeMemory and the same storage. Never written: zeros. The Browser restores its
    /// tabs from it at start; unimplemented, the buffer kept whatever was in it and the Browser freed garbage pointers.</summary>
    [Hle] int sceAppMgrLoadSafeMemory(uint buf, uint size, long offset) => AppUtil.LoadSafeMemoryKernel(buf, size, offset);
    [Hle] int sceAppMgrSaveSafeMemory(uint buf, uint size, long offset) => AppUtil.SaveSafeMemoryKernel(buf, size, offset);

    /// <summary>(SceAppMgrEvent *event, 0x40 bytes): takes the first pending application event.</summary>
    [Hle]
    int sceAppMgrReceiveEvent(uint appEvent)
    {
        if (appEvent == 0) return ERR_NULL_POINTER;
        uint ev;
        lock (_pendingEvents)
        {
            ev = EventOrder.FirstOrDefault(_pendingEvents.Contains);
            if (ev == 0) return ERR_NO_APP_EVENT;
            _pendingEvents.Remove(ev);
        }
        GuestMemory.W32(appEvent, ev);
        GuestMemory.W32(appEvent + 4, 0xFFFFFFFF);
        GuestMemory.Fill(appEvent + 8, 0, 0x38);
        return 0;
    }

    [Hle]
    int sceAppMgrReceiveEventNum(Ptr<int> eventNum)
    {
        if (eventNum.IsNull) return ERR_NULL_POINTER;
        lock (_pendingEvents) eventNum.Value = _pendingEvents.Count;
        return 0;
    }

    /// <summary>
    /// (int flags, const char *uri): a request to the shell, as in the FW 3.74 kernel appmgr (0x8100DCF4 / 0x8100DDA0,
    /// URI up to 0x822 characters): an application entry is made with the flags plus 0x100000 ("by URI") and the URI
    /// as its launch parameter, and the shell gets event 6 {application id}. Its handler (shell.self 0x8127D402) reads
    /// the URI with sceAppMgrPeekLaunchParamForShell and dispatches it by scheme ("avmedia_service:", "psnst:",
    /// "settings_dlg:"...), then starts the application (second stage, with its path) or cancels the entry.
    /// libScePhotoExport asks for "avmedia_service:" before it talks to the shell's SceAvMediaSrv.
    /// </summary>
    int LaunchByUri(string fn, int flags, uint uri, int parameterCallback = 0)
    {
        if (uri == 0)
        {
            return ERR_PARAM;
        }

        string u = GuestMemory.ReadCString(uri, 0x823);
        return LaunchUri(fn, flags, u, parameterCallback);
    }

    /// <summary>SceAppMgr 3.74's notification to a launch parameter's callback when the application entry holding it
    /// goes away before the parameter was taken (0x81000c18 → 0x810121fc).</summary>
    internal const int LaunchParameterDiscarded = unchecked((int)0x8080201B);

    /// <summary>The same request from a library the HLE stands in for. <paramref name="parameterCallback"/> is the
    /// SceAppMgrLaunchParam's +0x10 callback (0: none): SceAppMgr 3.74 keeps it with the URI in the new entry's launch
    /// parameter queue (0x8100dda0 → 0x8100b748 → 0x81012144) and notifies it with 0 when the launched application
    /// takes the parameter (_sceAppMgrGetAppParam) or with 0x8080201B when the entry is destroyed with the parameter
    /// still queued (0x810121fc).</summary>
    internal int LaunchUri(string fn, int flags, string u, int parameterCallback = 0)
    {
        if (u.Length > 0x822)
        {
            return unchecked((int)0x8002710B);
        }

        if (Emu.Vita.Shell == null)
        {
            Emu.UnansweredSystemRequest = u;
            string license = Emu.PsmLicenseProblem is { } problem ? $"; {problem}" : "";
            if (parameterCallback > 0 && Emu.Kernel.Objects.Get<Kernel.Callback>(parameterCallback) is { } callback)
            {
                // No shell takes the entry, so nothing will ever start for it: the firmware's end for such an entry is
                // its destruction, which tells the parameter's callback 0x8080201B. A caller that waits for that
                // callback (the PSM runtime after settings_dlg:recover_psm_license or psn::activation::psm) then goes
                // on as after the screen closed: it checks again and shows its own error when nothing changed.
                Emu.SystemRequestCanceled = true;
                callback.Notify(LaunchParameterDiscarded);
                Log.Warn($"{fn}({u}): no system shell runs, so the screen does not open; its entry is discarded and the "
                    + $"launch parameter's callback 0x{parameterCallback:X} gets 0x{LaunchParameterDiscarded:X8}, as SceAppMgr "
                    + $"tells it when the entry goes away{license}");
                return 0;
            }

            Emu.SystemRequestCanceled = false;
            Log.Warn($"{fn}({u}): no system shell runs, so the screen does not open and the title waits for it (on a Vita "
                + $"the shell opens it in front of the title){license}");
            return 0;
        }

        Log.Info($"{fn}(0x{flags:X}, {u})");
        Emu.Vita.RequestLaunchByUri(Emu, u, flags);
        return 0;
    }

    [Hle] int sceAppMgrLaunchAppByUri(int flags, uint uri) => LaunchByUri(nameof(sceAppMgrLaunchAppByUri), flags, uri);

    /// <summary>(const char *uri, SceAppMgrLaunchParam *param): the flags are param+4 (0x40 bytes, optional), +0x10 the
    /// callback of the launch parameter (SceAppMgr 3.74 0x8100dda0; see <see cref="LaunchUri"/>).</summary>
    [Hle]
    int sceAppMgrLaunchAppByUri2(uint uri, uint param) =>
        LaunchByUri(nameof(sceAppMgrLaunchAppByUri2), param != 0 ? (int)GuestMemory.R32(param + 4) : 0, uri,
            param != 0 ? (int)GuestMemory.R32(param + 0x10) : 0);

    // ------------------------------------------------------------------ system parameters, paths, processes

    [Hle] int sceAppMgrSystemParamGetInt(uint id, Ptr<int> value) => AppUtil.sceAppUtilSystemParamGetIntThroughEntry(id, value);
    [Hle] int sceAppMgrSystemParamGetString(uint id, uint buf, uint size) => AppUtil.sceAppUtilSystemParamGetStringThroughEntry(id, buf, size);

    /// <summary>
    /// <c>int (SceAppMgrDateTimeConf *conf)</c>, 0x14 bytes kept by the kernel for the shell (FW 3.60): +0 date format,
    /// +4 time format, +8 unknown (written 0), +0xC time zone (minutes), +0x10 summer time; libSceAppUtil reads
    /// system params 4..7 from these offsets. NULL → 0x80801001.
    /// </summary>
    [Hle]
    [Hle("_sceAppMgrSystemParamDateTimeGetConf")]
    int sceAppMgrSystemParamDateTimeGetConf(uint conf)
    {
        if (conf == 0) return unchecked((int)0x80801001);
        var reg = AppUtil.SystemRegistry(Emu);
        GuestMemory.W32(conf + 0x00, (uint)AppUtil.SystemParamInt(4, reg));
        GuestMemory.W32(conf + 0x04, (uint)AppUtil.SystemParamInt(5, reg));
        GuestMemory.W32(conf + 0x08, 0);
        GuestMemory.W32(conf + 0x0C, (uint)AppUtil.SystemParamInt(6, reg));
        GuestMemory.W32(conf + 0x10, (uint)AppUtil.SystemParamInt(7, reg));
        return 0;
    }

    /// <summary>
    /// <c>int (const char drive[16], int *mediaType)</c> (FW 3.60 kernel): looks the drive up in the process's mount
    /// table and classifies its target: ux0 = 4, gro0/grw0 (game card) = 3, ur0/vs0 = 2, anything else 1. A drive that
    /// is not one of the process's mounts (a raw "ux0:", say) is 0x80800002. Here every app mount lives under the
    /// emulated ux0 except the system partitions, so the host path decides.
    /// </summary>
    [Hle]
    int sceAppMgrGetMediaTypeFromDrive(uint drive, Ptr<int> mediaType)
    {
        if (drive == 0 || mediaType.IsNull) return ERR_NULL;
        string dev = GuestMemory.ReadCString(drive, 16);
        int colon = dev.IndexOf(':');
        if (colon >= 0) dev = dev[..colon];
        bool processMount = dev.ToLowerInvariant() is "app0" or "savedata0" or "savedata1" or "addcont0" or "photo0"
            || dev.StartsWith("trophy_", StringComparison.OrdinalIgnoreCase);
        lock (_mounts) processMount |= _mounts.Contains(dev);
        var host = processMount ? Emu.Vfs.Resolve(dev + ":") : null;
        if (host == null) return unchecked((int)0x80800002);
        string root = Path.GetFullPath(Emu.Options.FsRoot), full = Path.GetFullPath(host);
        string first = full.StartsWith(root, StringComparison.OrdinalIgnoreCase)
            ? full[root.Length..].TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0].ToLowerInvariant()
            : "ux0"; // titles run from a folder outside the data root are installed apps too
        mediaType.Value = first switch { "ux0" => 4, "gro0" or "grw0" => 3, "ur0" or "vs0" => 2, _ => 1 };
        return 0;
    }

    /// <summary>Partition 1 = "ur0:user/00", 2 = "ux0:user/00"; at most 32 bytes are written.</summary>
    [Hle]
    int sceAppMgrGetUserDirPath(int partition, uint path, uint maxLen)
    {
        if (path == 0) return ERR_NULL_POINTER;
        if (partition is not (1 or 2) || maxLen < 32) return ERR_PARAM;
        GuestMemory.WriteCString(path, partition == 1 ? "ur0:user/00" : "ux0:user/00", 32);
        return 0;
    }

    /// <summary>Capacity and free space of the host drive behind a device, capped at 64 GiB like a memory card; for the
    /// system software the difference is what the device's files take.</summary>
    [Hle]
    int sceAppMgrGetDevInfo(uint dev, Ptr<ulong> maxSize, Ptr<ulong> freeSize)
    {
        if (dev == 0) return ERRNO_EINVAL;
        string d = GuestMemory.ReadCString(dev, 32);
        if (!d.Contains(':')) d += ":";
        var host = Emu.Vfs.Resolve(d);
        if (host == null) return ERRNO_ENOENT;
        (ulong total, ulong free) = Emu.IsSystemProgram ? DeviceCapacity.ForTheSystem(d, host) : DeviceCapacity.Of(host);
        maxSize.TrySet(total);
        freeSize.TrySet(free);
        return 0;
    }

    /// <summary>Paths here are already "raw": copied as is (like Vita3K).</summary>
    [Hle]
    int sceAppMgrGetRawPath(uint path, uint resolved, int size)
    {
        if (path == 0 || resolved == 0) return ERR_NULL_POINTER;
        GuestMemory.WriteCString(resolved, GuestMemory.ReadCString(path, Math.Max(size, 1)), size);
        return 0;
    }

    [Hle]
    int sceAppMgrConvertVs0UserDrivePath(uint src, uint dst, int len)
    {
        if (src == 0 || dst == 0) return ERR_NULL_POINTER;
        GuestMemory.WriteCString(dst, GuestMemory.ReadCString(src, Math.Max(len, 1)), len);
        return 0;
    }

    /// <summary>The process running the application <paramref name="name"/> (title id), among the system's processes.</summary>
    [Hle]
    int sceAppMgrGetIdByName(Ptr<int> pid, uint name)
    {
        if (pid.IsNull || name == 0) return ERR_NULL_POINTER;
        string tid = GuestMemory.ReadCString(name, 32);
        var p = Emu.Vita.ByAppName(tid);
        if (p == null) return ERR_NOT_FOUND;
        pid.Value = p.Pid;
        return 0;
    }

    [Hle]
    int sceAppMgrGetNameById(int pid, uint name)
    {
        if (name == 0) return ERR_NULL_POINTER;
        if (Emu.Vita.ByPid(pid) is not { } p) return ERR_NOT_FOUND;
        GuestMemory.WriteCString(name, p.TitleId, 32);
        return 0;
    }

    /// <summary>The handheld is always held in landscape (SCE_APPMGR_SCREEN_ORIENTATION_LANDSCAPE = 1).</summary>
    [Hle]
    int sceAppMgrGetRecommendedScreenOrientation(Ptr<uint> orientation)
    {
        if (orientation.IsNull) return ERR_NULL_POINTER;
        orientation.Value = 1;
        return 0;
    }

    // ------------------------------------------------------------------ save data (AppMgr variant)
    // SceAppMgrSaveDataData (0x4C): size, slotId, slotParam*, reserved[32], files* (+0x2C), fileNum (+0x30),
    // mountPoint (+0x34), requiredSizeKB* (+0x44). SceAppMgrSaveDataDataDelete (0x44): same up to mountPoint, items of
    // 0x2C bytes (SceAppUtilSaveDataRemoveItem; FW 3.74 SceAppMgr, not the 0x40 of Vita3K). SceAppMgrSaveDataSlot (0x418): size, slotId, embedded
    // SceAppUtilSaveDataSlotParam (+8), mountPoint (+0x3C8). SceAppMgrSaveDataSlotDelete (0x18): size, slotId, mountPoint.

    [Hle]
    int sceAppMgrSaveDataDataSave(uint data)
    {
        if (data == 0) return ERR_NULL_POINTER;
        AppUtil.SaveFiles(GuestMemory.R32(data + 0x2C), GuestMemory.R32(data + 0x30));
        uint slotParam = GuestMemory.R32(data + 8);
        if (slotParam != 0) AppUtil.UpdateSlotAfterSave(GuestMemory.R32(data + 4), slotParam);
        uint required = GuestMemory.R32(data + 0x44);
        if (required != 0) GuestMemory.W32(required, 0);
        return 0;
    }

    /// <summary>SceAppMgrSaveDataDataDelete (0x44, the size first; FW 3.74 SceAppMgr 0x81029E3C refuses another size
    /// with 0x80800001): files* at +0x2C and fileNum at +0x30, items of 0x2C bytes (SceAppUtilSaveDataRemoveItem, as
    /// apputil passes them), removed by <see cref="AppUtil.RemoveItems"/>, which also removes or keeps the slot.</summary>
    [Hle]
    int sceAppMgrSaveDataDataRemove(uint data)
    {
        if (data == 0)
        {
            return ERR_NULL_POINTER;
        }

        if (GuestMemory.R32(data) != 0x44)
        {
            return AppUtil.ERR_APPMGR_INVALID;
        }

        // slot id at +4 (-1: none), slot param* at +8: the kernel removes or keeps the slot itself
        return AppUtil.RemoveItems(GuestMemory.R32(data + 0x2C), GuestMemory.R32(data + 0x30), (int)GuestMemory.R32(data + 4), GuestMemory.R32(data + 8), stampTime: false);
    }

    [Hle]
    int sceAppMgrSaveDataSlotCreate(uint data)
    {
        if (data == 0) return ERR_NULL_POINTER;
        return AppUtil.sceAppUtilSaveDataSlotCreateThroughEntry(GuestMemory.R32(data + 4), data + 8, 0);
    }

    [Hle]
    int sceAppMgrSaveDataSlotDelete(uint data)
    {
        if (data == 0) return ERR_NULL_POINTER;
        return AppUtil.sceAppUtilSaveDataSlotDeleteThroughEntry(GuestMemory.R32(data + 4), 0);
    }

    [Hle]
    int sceAppMgrSaveDataSlotGetParam(uint data)
    {
        if (data == 0) return ERR_NULL_POINTER;
        return AppUtil.sceAppUtilSaveDataSlotGetParamThroughEntry(GuestMemory.R32(data + 4), data + 8, 0);
    }

    [Hle]
    int sceAppMgrSaveDataSlotSetParam(uint data)
    {
        if (data == 0) return ERR_NULL_POINTER;
        return AppUtil.sceAppUtilSaveDataSlotSetParamThroughEntry(GuestMemory.R32(data + 4), data + 8, 0);
    }

    // FW 3.60 SceDriverUser wrappers below hand their struct to the syscall with an 8-byte opt holding the struct's own
    // size (+0); the kernel rejects a size above the struct (NO_MEMORY 0x8002710B) and its core a size other than the
    // exact one (0x80800001). Layouts come from the FW 3.60 SceAppMgr kernel module and its user, libSceAppUtil.

    const int ERR_SIZE = unchecked((int)0x8002710B);
    const int ERR_SLOT_NOT_FOUND = unchecked((int)0x8080108B), ERR_SLOT_RANGE = unchecked((int)0x80801084);
    const uint SlotMax = 256; // SCE_APPUTIL_SAVEDATA_SLOT_MAX

    static int CheckSize(uint data, uint size, bool exact = true)
    {
        if (data == 0) return ERR_NULL;
        uint s = GuestMemory.R32(data);
        if (s > size) return ERR_SIZE;
        return exact && s != size ? ERR_NULL : 0;
    }

    /// <summary>Same SceAppMgrSaveDataData (0x4C) as DataSave; the kernel shares the code and only adds a permission
    /// check for the "2" variant.</summary>
    [Hle]
    int sceAppMgrSaveDataDataSave2(uint data)
    {
        int r = CheckSize(data, 0x4C);
        return r < 0 ? r : sceAppMgrSaveDataDataSaveThroughEntry(data);
    }

    /// <summary>Same arguments as DataRemove (SceAppMgrSaveDataDataDelete, 0x44); see DataSave2.</summary>
    [Hle]
    int sceAppMgrSaveDataDataRemove2(uint data)
    {
        int r = CheckSize(data, 0x44);
        return r < 0 ? r : sceAppMgrSaveDataDataRemoveThroughEntry(data);
    }

    /// <summary>SceAppMgrSaveDataQuota (0x1C, from libSceAppUtil's GetQuota): +0 size, +4 quota KiB (out), +8 used KiB
    /// (out), +0xC mount point[16].</summary>
    [Hle]
    int sceAppMgrSaveDataGetQuota(uint data)
    {
        int r = CheckSize(data, 0x1C);
        if (r < 0) return r;
        return AppUtil.sceAppUtilSaveDataGetQuotaThroughEntry(new Ptr<uint>(data + 4), new Ptr<uint>(data + 8), data + 0xC);
    }

    /// <summary>SceAppMgrSaveDataSlotStatus (0x1C): +0 size, +4 slotId, +8 status (the first word of the slot's
    /// SceAppUtilSaveDataSlotParam), +0xC mount point[16]. A missing slot is 0x8080108B, an id past the slot table
    /// 0x80801084.</summary>
    int SlotStatusCheck(uint data, out uint slot)
    {
        slot = 0;
        int r = CheckSize(data, 0x1C);
        if (r < 0) return r;
        slot = GuestMemory.R32(data + 4);
        if (slot >= SlotMax) return ERR_SLOT_RANGE;
        return AppUtil.SlotExists(slot) ? 0 : ERR_SLOT_NOT_FOUND;
    }

    [Hle]
    int sceAppMgrSaveDataSlotGetStatus(uint data)
    {
        int r = SlotStatusCheck(data, out uint slot);
        if (r < 0) return r;
        var bytes = File.ReadAllBytes(AppUtil.SlotPath(slot));
        GuestMemory.W32(data + 8, bytes.Length >= 4 ? BitConverter.ToUInt32(bytes, 0) : 0);
        return 0;
    }

    [Hle]
    int sceAppMgrSaveDataSlotSetStatus(uint data)
    {
        int r = SlotStatusCheck(data, out uint slot);
        if (r < 0) return r;
        var path = AppUtil.SlotPath(slot);
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length < 4) Array.Resize(ref bytes, AppUtil.SlotParamSize);
        BitConverter.TryWriteBytes(bytes.AsSpan(0, 4), GuestMemory.R32(data + 8));
        File.WriteAllBytes(path, bytes);
        return 0;
    }

    /// <summary><c>int (unsigned slotId, void *buf)</c> (libSceAppUtil's slot search): the kernel always writes a
    /// 0x400-byte buffer whose start is the slot's SceAppUtilSaveDataSlotParam (0x34C).</summary>
    [Hle]
    int sceAppMgrSaveDataSlotFileGetParam(uint slot, uint buf)
    {
        if (buf == 0) return ERR_NULL;
        if (slot >= SlotMax) return ERR_SLOT_RANGE;
        GuestMemory.Fill(buf, 0, 0x400);
        if (!AppUtil.SlotExists(slot)) return ERR_SLOT_NOT_FOUND;
        AppUtil.ReadSlotParam(slot, buf);
        return 0;
    }

    /// <summary>SceAppMgrSaveDataMount (0x3C): +0 size, +4 16 bytes (title id), +0x14 mount point name ("savedata0"),
    /// rest unknown. The process's own savedata0: is mounted at boot, so this only validates the struct.</summary>
    [Hle]
    int sceAppMgrSaveDataMount(uint data)
    {
        int r = CheckSize(data, 0x3C);
        if (r < 0) return r;
        if (!Emu.Vfs.IsMounted("savedata0"))
            Emu.Vfs.MountOwnSaveData(Emu.TitleId);
        return 0;
    }

    /// <summary>SceAppMgrSaveDataUmount (0x14): +0 size, +4 mount point[16]. savedata0: stays mounted (games and the HLE
    /// AppUtil keep using it); savedata1: and the aliases mounted here are removed.</summary>
    [Hle]
    int sceAppMgrSaveDataUmount(uint data)
    {
        int r = CheckSize(data, 0x14);
        if (r < 0) return r;
        string dev = GuestMemory.ReadCString(data + 4, 16).TrimEnd(':');
        if (dev.Equals("savedata0", StringComparison.OrdinalIgnoreCase)) return 0;
        if (dev.Equals("savedata1", StringComparison.OrdinalIgnoreCase)) return Emu.Vfs.Unmount("savedata1") ? 0 : ERR_NOT_FOUND;
        lock (_mounts) if (!_mounts.Remove(dev)) return ERR_NOT_FOUND;
        Emu.Vfs.Unmount(dev);
        return 0;
    }

    // the slot file is one file per slot here: nothing to initialise, open or close
    [Hle] int sceAppMgrSaveDataSlotInit() => 0;
    [Hle] int sceAppMgrSaveDataSlotFileOpen() => 0;
    [Hle] int sceAppMgrSaveDataSlotFileClose() => 0;
    [Hle] int sceAppMgrUpdateSaveDataParam(uint path) => 0; // save data param.sfo is not generated

    [Hle] int sceAppMgrDrmOpen(uint param) { Log.Info("sceAppMgrDrmOpen"); return 0; }
    [Hle] int sceAppMgrDrmClose(uint param) => 0;
}
