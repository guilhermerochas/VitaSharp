using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Hle.Modules;

/// <summary>
/// The application manager services the shell uses to run applications (SceAppMgr kernel, FW 3.74): the application
/// records (one per process, its UID the application id), their status, bringing one to the front, ending it, and the
/// queue of events SceAppMgr sends the shell. Layouts are read from the firmware's own appmgr (embedded in
/// os0:kd/bootimage.skprx): SceAppMgrAppStatus is 0x80 bytes filled from the kernel's application entry, a shell
/// event is 0x40 bytes with its type first.
/// </summary>
public sealed partial class AppMgrShell : HleModule
{
    private const int ErrorNotTheShell = unchecked((int)0x8080201C);

    const int ERR_NOT_FOUND = unchecked((int)0x80802012), ERR_NULL = unchecked((int)0x80802016),
        ERR_NO_EVENT = unchecked((int)0x80802013), ERR_NAME = unchecked((int)0x8080201C);

    /// <summary>
    /// SceAppMgrAppStatus (0x80) as the kernel fills it (FW 3.74 appmgr, the function shared by GetStatusByAppId and
    /// GetStatusByName): +0x0C the application name (title id, 0x20), +0x30 application id, +0x34 process id, +0x38
    /// "in the foreground" (the entry's state is 2), +0x3C running, +0x44 the application id again (the shell stores this
    /// one and compares it with later statuses), +0x48/+0x49/+0x4A the info bar (AppMgr.Infobar), +0x50 the name of the application that plays its BGM (empty: none), +0x71 the application
    /// type byte and +0x74 its flags. libipmi only lets a process create an IPC server when +0x74 bit 0 is set or
    /// the type is 2: the shell's.
    /// </summary>
    const int ServiceLaunchFlag = 0x200000;

    internal static void WriteStatus(Emulator p, uint st)
    {
        GuestMemory.Fill(st, 0, 0x80);
        GuestMemory.WriteCString(st + 0x0C, p.AppName, 0x20); // the entry's name: the title its launch named
        GuestMemory.W32(st + 0x30, (uint)p.AppId);
        GuestMemory.W32(st + 0x34, (uint)p.Pid);
        GuestMemory.W32(st + 0x38, p.IsForeground ? 1u : 0u);
        GuestMemory.W32(st + 0x3C, p.Running ? 1u : 0u);
        GuestMemory.W32(st + 0x44, (uint)p.AppId); // the id the shell keeps for the running application (and compares)
        if (!p.IsShell && p.Hle.Modules.OfType<AppMgr>().FirstOrDefault() is { } mgr)
        {
            var (visible, color, transparency) = mgr.Infobar;
            GuestMemory.Write(st + 0x48, visible);
            GuestMemory.Write(st + 0x49, color);
            GuestMemory.Write(st + 0x4A, transparency);
        }
        // +0x50: the application its BGM is played by (sceAppMgrSetBgmProxyApp; appmgr 0x810070D4 copies that entry's
        // name), empty for none. The shell's music core follows this name to decide which of its players goes with the
        // application in front; with the title id itself here, opening the Browser after a game switched the home
        // screen music player off and nothing switched it back on
        if (p.AppId == p.Vita.BgmProxyBy && p.Vita.ByAppId(p.Vita.BgmProxyApp) is { } player)
            GuestMemory.WriteCString(st + 0x50, player.TitleId, 0x20);
        if (p.IsShell)
        {
            GuestMemory.Write(st + 0x71, (byte)2);
            GuestMemory.W32(st + 0x74, 1);
        }
        // a system service the shell started for a request (flags 0x200000: "avmedia_service:" starts NPXS10036
        // AvMediaService with 0x600000) serves IPC like the shell (its SceAvMediaSrv)
        else if ((p.LaunchFlags & ServiceLaunchFlag) != 0) GuestMemory.W32(st + 0x74, 1);
    }

    int Status(Emulator? p, uint st)
    {
        if (st == 0) return ERR_NULL;
        if (p == null) return ERR_NOT_FOUND;
        WriteStatus(p, st);
        return 0;
    }

    /// <summary>(const char *name, SceAppMgrAppStatus *status): name is a title id, NULL for the calling process. As in
    /// the FW 3.74 kernel appmgr (0x8101065C): only a system program may name another application (0x8080201C
    /// otherwise), a NULL status is 0x80802016 and an application that is not running 0x80802012. The Browser tells
    /// "not running" (it then starts its web engine) from other failures by that last code.</summary>
    [Hle]
    [Hle("_sceAppMgrGetStatusByName")]
    int sceAppMgrGetStatusByName(uint name, uint status)
    {
        if (name != 0 && !Emu.IsSystemProgram) return ERR_NAME;
        if (status == 0) return ERR_NULL;
        if (name == 0) return Status(Emu, status);
        string tid = GuestMemory.ReadCString(name, 0x20);
        return Status(Emu.Vita.ByAppName(tid), status);
    }

    /// <summary>(SceUID appId, SceAppMgrAppStatus *status). An application still waiting for the shell's second launch
    /// stage has its entry already: name, application id and, at +4, its launch flags (the shell's event 6 handler
    /// tests bit 0x100000 there).</summary>
    [Hle]
    [Hle("_sceAppMgrGetStatusByAppId")]
    int sceAppMgrGetStatusByAppId(int appId, uint status)
    {
        if (status != 0 && Emu.Vita.ByAppId(appId) == null && Emu.Vita.GetPendingLaunch(appId) is { } pl)
        {
            GuestMemory.Fill(status, 0, 0x80);
            GuestMemory.W32(status + 4, (uint)pl.Flags);
            GuestMemory.WriteCString(status + 0x0C, pl.TitleId, 0x20);
            GuestMemory.W32(status + 0x30, (uint)appId);
            GuestMemory.W32(status + 0x34, unchecked((uint)-1));
            GuestMemory.W32(status + 0x44, (uint)appId);
            return 0;
        }
        // the Browser passes its own id to its web engine with a pseudo id ("Parent_app_id:" was -1)
        return Status(Application(appId), status);
    }

    /// <summary>(SceUID pid, SceAppMgrAppStatus *status).</summary>
    [Hle]
    [Hle("_sceAppMgrGetStatusById")]
    int sceAppMgrGetStatusById(int pid, uint status) => Status(Emu.Vita.ByPid(pid), status);

    /// <summary>
    /// The application an id stands for. Ids >= 0 are themselves while that application exists; the kernel's pseudo ids
    /// (FW 3.74 appmgr 0x81002BD8): -2 the caller's own application, -4 the application in front (entry state 2).
    /// </summary>
    Emulator? Application(int appId) => appId switch
    {
        -2 => Emu,
        -4 => Emu.Vita.Foreground,
        >= 0 => Emu.Vita.ByAppId(appId),
        _ => null,
    };

    /// <summary>(SceUID appId): the process of an application, pseudo ids included. The shell takes the first
    /// sceShellUtilLock only from itself (-2) or from the application in front (-4) and answers 0x80101807 to any other:
    /// Settings locks the PS button before it applies a theme.</summary>
    [Hle]
    int sceAppMgrGetProcessIdByAppIdForShell(int appId) => Application(appId)?.Pid ?? ERR_NOT_FOUND;

    /// <summary>(const char *name): the shell announces itself ("NPXS19999"); SceAppMgr's shell events go to it.</summary>
    [Hle]
    int sceAppMgrDeclareShellProcess2(uint name)
    {
        Emu.IsShell = true;
        Log.Info($"{Emu.Describe()} is the shell ({GuestMemory.ReadCString(name, 0x20)})");
        // SceAVConfig applies the registry's volume at boot: the output follows the system volume from here on
        if (Emu.Vita.SystemVolume < 0)
        {
            bool stored = Firmware.Registry.For(Emu.Options.FsRoot).TryGetInt("/CONFIG/SOUND", "main_volume", out int volume) && (uint)volume <= 30;
            Emu.Vita.SetSystemVolume(stored ? volume : 20, "the registry when the shell started");
        }

        // its home screen music is pd0:data/systembgm/home.at9 (factory data, in no system update)
        if (!Firmware.FirmwareInstaller.HasFactoryData(Emu.Options.FsRoot))
            Log.Warn("No pd0 (factory data): the home screen has no music. install-firmware --pd0 copies Vita3K's.");
        return 0;
    }

    /// <summary>(SceUID appId): the shell brings an application to the front (after launching it, or from its LiveArea).</summary>
    [Hle]
    int sceAppMgrActivateApp(int appId)
    {
        if (Emu.Vita.ByAppId(appId) is not { } p) return ERR_NOT_FOUND;
        p.Resume();
        Emu.Vita.SetForeground(p);
        return 0;
    }

    /// <summary>(SceUID appId): the shell sends an application to the background (after the PS button: its LiveArea
    /// comes up): the application is suspended and the shell takes the screen and the input.</summary>
    [Hle]
    int sceAppMgrDeactivateApp(int appId)
    {
        if (Emu.Vita.ByAppId(appId) is not { } p) return ERR_NOT_FOUND;
        if (p != Emu)
        {
            p.Suspend();
            if (p.IsForeground) Emu.Vita.SetForeground(Emu);
        }
        return 0;
    }

    /// <summary>(SceUID appId): ends an application (the shell closing it from its LiveArea).</summary>
    [Hle]
    int sceAppMgrDestroyAppByAppId(int appId)
    {
        if (Emu.Vita.ByAppId(appId) is not { } p) return ERR_NOT_FOUND;
        p.Terminate("closed by the shell");
        return 0;
    }

    const int ERR_NOT_SHELL = unchecked((int)0x8080201F);

    /// <summary>(SceAppMgrAppMgrState *state): the kernel's 0x80-byte state block (FW 3.74 appmgr 0x81008CDC copies it
    /// under its lock; only the shell may ask). libpaf reads +8 and treats a negative value as "not set".</summary>
    [Hle]
    [Hle("_sceAppMgrGetAppMgrState")]
    int sceAppMgrGetAppMgrState(uint state)
    {
        if (state == 0) return ERR_NULL;
        lock (Emu.Vita.AppMgrState) Emu.Vita.AppMgrState.CopyTo(GuestMemory.Span(state, 0x80));
        return 0;
    }

    void SetAppMgrState(int offset, int value)
    {
        lock (Emu.Vita.AppMgrState) BitConverter.TryWriteBytes(Emu.Vita.AppMgrState.AsSpan(offset), value);
    }

    /// <summary>(int enable): the registry's chat-priority setting the shell passes on; kept in the state block (+0).</summary>
    [Hle]
    int sceAppMgrEnablePrioritizingSystemChat(int enable)
    {
        SetAppMgrState(0, enable);
        Emu.Vita.RouteVoice();
        return 0;
    }

    /// <summary>(int state): kept in the state block (+0x14) for libpaf's next sceAppMgrGetAppMgrState.</summary>
    [Hle] int sceAppMgrSetSystemImposeState2(int state) { SetAppMgrState(0x14, state); return 0; }

    /// <summary>(int appId): the application id an id stands for (<see cref="Application"/>). The shell's music player
    /// asks for -4 and -2. -1 when there is none; only the shell may ask (0x8080201F).</summary>
    [Hle]
    int sceAppMgrGetAppIdByAppId(int appId)
    {
        if (!Emu.IsShell) return ERR_NOT_SHELL;
        return Application(appId)?.AppId ?? -1;
    }

    /// <summary>(SceAppMgrBgmState *state, 0x20 bytes; FW 3.74 appmgr 0x81007844, from the kernel's BGM routing):
    /// +0 the process whose BGM is heard (-1 none), +4 its BGM priority (0xFFFF: it has none and gets the BGM as the
    /// process in front), +8 the highest BGM sub-priority set (sceAppMgrSetBgmSubPriority; 0 none), +0xC that
    /// process's application id. The shell's music player compares +8 with the priority it asks for before it plays.</summary>
    [Hle]
    [Hle("_sceAppMgrGetCurrentBgmState2")]
    int sceAppMgrGetCurrentBgmState2(uint state)
    {
        if (state == 0) return ERR_NULL;
        GuestMemory.Fill(state, 0, 0x20);
        var holder = Emu.Vita.BgmHolder(out int priority);
        GuestMemory.W32(state, (uint)(holder?.Pid ?? -1));
        GuestMemory.W32(state + 4, (uint)priority);
        GuestMemory.W32(state + 0xC, (uint)(holder?.AppId ?? -1));
        return 0;
    }

    /// <summary>(int priority): a system program sets its BGM priority (appmgr 0x81007450; negative: 0x8080201A).
    /// The shell's music player asks 0x80 at boot and 0 once its home screen is up.</summary>
    [Hle]
    int sceAppMgrAcquireBgmPortWithPriority(int priority)
    {
        if (priority < 0) return unchecked((int)0x8080201A);
        Emu.BgmPriority = priority;
        return 0;
    }

    /// <summary>The shell restores its own BGM settings after an application gave the port back.</summary>
    [Hle] int sceAppMgrRestoreBgmSettingForShell() => 0;

    /// <summary>(int enable, int suspendApplication): the shell's power save mode, set when the display goes off (FW 3.74
    /// appmgr 0x81009A78; only the shell, else 0x8080201C). On with the second argument set (the POWER button, not the
    /// idle timeout), the application in front is suspended (0x8100AC48); off, it runs again. It stays the one in front,
    /// and the shell, with the music it plays, goes on.</summary>
    [Hle]
    int sceAppMgrSetPowerSaveMode(int enable, int suspendApplication)
    {
        if (!Emu.IsShell)
        {
            return ErrorNotTheShell;
        }

        Emu.Vita.Power.NotePowerSaveMode(enable != 0, suspendApplication != 0, Emu.Describe());
        if (Emu.Vita.Foreground is { IsShell: false } application)
        {
            if (enable != 0 && suspendApplication != 0)
            {
                application.Suspend();
            }
            else
            {
                application.Resume();
            }
        }

        return 0;
    }

    /// <summary>(const char *name): ends an application by title id; NULL ends the calling application. The first-boot
    /// setup (initialsetup.self, NPXS10062) ends itself this way once the user finishes it: the shell then gets its
    /// application-ended event and takes the screen back. Without it the setup process stayed in front, no longer
    /// drawing, and the screen stayed black.</summary>
    [Hle]
    int sceAppMgrDestroyAppByName(uint name)
    {
        Emulator? p = Emu;
        if (name != 0)
        {
            string tid = GuestMemory.ReadCString(name, 0x20);
            p = Emu.Vita.ByAppName(tid);
        }
        if (p == null) return ERR_NAME;
        p.Terminate(p == Emu ? "ended itself (sceAppMgrDestroyAppByName)" : $"ended by {Emu.Describe()} (sceAppMgrDestroyAppByName)");
        return 0;
    }

    /// <summary>(SceUID appId, char path[0x100]): where an application's app0: is mounted from ("ux0:app/TITLEID").</summary>
    [Hle]
    int sceAppMgrGetRawPathOfApp0ByAppIdForShell(int appId, uint path)
    {
        if (path == 0) return ERR_NULL;
        if (Emu.Vita.ByAppId(appId) is not { AppPath.Length: > 0 } p) return ERR_NOT_FOUND;
        GuestMemory.WriteCString(path, GuestPath(p.AppPath), 0x100);
        return 0;
    }

    /// <summary>The guest path ("ux0:app/X") of a host folder inside the emulated filesystem.</summary>
    string GuestPath(string host)
    {
        // a folder outside the emulated file system (an application started from a host folder) is an installed one
        return Io.FirmwareLayout.HostToGuest(Emu.Options.FsRoot, host)
            ?? Io.FirmwareLayout.Applications.Guest(Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(host))));
    }

    /// <summary>
    /// (int flags, const char *name, const char *param): starts an application by title id. As in the FW 3.74 kernel
    /// appmgr (syscall 0xDAC0AF12 → 0x8100D89C), whoever calls it, the shell included, it is a request to the shell: the
    /// application's entry is made with its flags and parameter, the shell gets event 6 {application id} and the call
    /// returns 0. The shell's handler (shell.self 0x8127D402 → 0x8127AC1E) decides and starts it with
    /// sceAppMgrLaunchAppByName2ndStage, or cancels it (sceAppMgrLaunchAppCancel) while it is not ready. That holds for
    /// the shell's own requests too: it asks for NPXS10079, the background download service, this way ("RemoteDownload")
    /// and starts it from its event 6 like any other. VitaSharp started the shell's requests at once, as background
    /// processes the shell had never asked the kernel for. Started directly, Content Manager (Music's "Start [Content
    /// Manager]" asks for NPXS10026) opened the shell's shared framebuffer without ever being activated, and the shell's
    /// frame loop waited for it: the whole system stopped presenting. Only with no shell up does the application start
    /// at once, in the background.
    /// </summary>
    [Hle]
    int sceAppMgrLaunchAppByName(int flags, uint name, uint param)
    {
        if (name == 0) return ERR_NULL;
        string tid = GuestMemory.ReadCString(name, 0x20);
        var running = Emu.Vita.ByAppName(tid);
        bool shellUp = Emu.Vita.Shell != null;
        if (running != null && !shellUp)
        {
            return Emu.IsShell ? running.AppId : 0;
        }

        string? dir = Io.FirmwareLayout.FindApplication(guest => Emu.Vfs.Resolve(guest), tid);
        if (dir == null) return unchecked((int)0x80800006);
        string? launchParam = param != 0 ? GuestMemory.ReadCString(param, 0x400) : null;
        // the kernel does not look for a running process of the title (0x8100D89C): the request goes to the shell,
        // whose handler starts the title by the second stage, and the new process replaces the older one of the name
        // (Emulator.ReplaceApplicationsOfTheSameName). A plugin in the shell starts the PSP emulator for a bubble by
        // LaunchAppByPath4 and then asks for the bubble's title this way
        if (shellUp)
        {
            Log.Info($"sceAppMgrLaunchAppByName(0x{flags:X}, {tid}) from {Emu.Describe()}");
            Emu.Vita.RequestLaunchByName(Emu, tid, dir, flags, launchParam);
            if (Emu.IsShell)
            {
                // the shell's first service request: the host's launch requests can follow (Runner's --launch-app)
                Emu.Vita.MarkShellUp();
            }

            return 0;
        }
        Emulator app;
        try
        {
            app = Emu.SpawnProcess(dir, "eboot.bin", [], background: true);
        }
        catch (ProcessLoadException e)
        {
            return e.Error;
        }

        // the parameter reaches the application as its launch parameter (sceAppMgrGetAppParam)
        if (launchParam != null) app.Hle.Modules.OfType<AppMgr>().First().LaunchParam = launchParam;
        Log.Info($"sceAppMgrLaunchAppByName(0x{flags:X}, {tid}): background process {app.Describe()}");
        return 0;
    }

    /// <summary>
    /// (const char *name, const char *param, SceAppMgrLaunchParam *launchParam): a system program starts a helper
    /// application by title id itself, without the shell (FW 3.74 kernel appmgr 0x8100D5E4: only system programs,
    /// 0x8080201F otherwise; the 0x40-byte launch parameters must have +0x20..+0x3F zero, 0x80802002 otherwise; +4 the
    /// launch flags, +0xC a callback of the caller; the kernel starts the application directly, 0x8100BD48, and returns
    /// 0 or the error). The Browser starts its web engine process this way (NPXS10083 SceWebKitProcess, flags 0x20000,
    /// param "Parent_app_id:..."), with a callback its "SceWebCoreProcessWatcher" uses to find the new process
    /// (sceAppMgrGetStatusByName) once it is running; without it the Browser waited for ever ("Please wait...").
    /// The callback is notified when the application has started and again when it is gone.
    /// </summary>
    [Hle]
    int sceAppMgrLaunchAppByName2(uint name, uint param, uint launchParam)
    {
        if (!Emu.IsSystemProgram) return ERR_NOT_SHELL;
        if (name == 0) return ERR_NULL;
        int flags = 0, callback = 0;
        if (launchParam != 0)
        {
            for (uint i = 0x20; i < 0x40; i++)
                if (GuestMemory.Read<byte>(launchParam + i) != 0) return unchecked((int)0x80802002);
            flags = (int)GuestMemory.R32(launchParam + 4);
            callback = (int)GuestMemory.R32(launchParam + 0xC);
        }
        string tid = GuestMemory.ReadCString(name, 0x20);
        var objects = Emu.Kernel.Objects;
        void Notify() => objects.Get<Kernel.Callback>(callback)?.Notify(0);
        if (Emu.Vita.ByAppName(tid) != null)
        {
            Notify();
            return 0;
        }
        string? dir = Io.FirmwareLayout.FindApplication(guest => Emu.Vfs.Resolve(guest), tid);
        if (dir == null) return unchecked((int)0x80800006);
        string? launchString = param != 0 ? GuestMemory.ReadCString(param, 0x400) : null;
        Emulator app;
        try
        {
            app = Emu.SpawnProcess(dir, "eboot.bin", [], background: true, started: _ => Notify());
        }
        catch (ProcessLoadException e)
        {
            return e.Error;
        }

        app.Hle.Modules.OfType<AppMgr>().First().LaunchParam = launchString ?? "";
        app.Released += Notify;
        Log.Info($"sceAppMgrLaunchAppByName2({tid}, flags 0x{flags:X}, \"{launchString}\") from {Emu.Describe()}: {app.Describe()}");
        return 0;
    }

    /// <summary>(SceUID appId, const char *path, int flags, int ?, launch parameters 0x80): the shell starting an
    /// application another application asked for (event 6). The process takes the reserved application id and starts
    /// as one launched from the home screen: the shell gets its created/launched events and activates it. path names
    /// the executable (the shell passes it for some system applications; NULL takes the application's eboot.bin). The
    /// launch parameters point at +0x28 to where the new application's status goes, as in LaunchAppByPath4.</summary>
    [Hle]
    int sceAppMgrLaunchAppByName2ndStage(int appId, uint path, int flags, int arg3, uint launchParam)
    {
        if (Emu.Vita.TakePendingLaunch(appId) is not { } pl) return ERR_NOT_FOUND;
        string dir = pl.Dir, self = "eboot.bin";
        if (path != 0 && Emu.Vfs.Resolve(GuestMemory.ReadCString(path, 0x100)) is { } host && File.Exists(host))
        {
            dir = Path.GetDirectoryName(host)!;
            self = Path.GetFileName(host);
        }
        // a request by URI names no application: the shell passes its path
        if (dir.Length == 0) return ERR_NOT_FOUND;
        // a request by URI names no title: the application is the one whose executable the shell chose
        string name = pl.TitleId.Length > 0 ? pl.TitleId : Path.GetFileName(Path.TrimEndingDirectorySeparator(dir));
        if (pl.TitleId.Length == 0)
        {
            Emu.Vita.AppRequests.Asked(name, "a URI request");
        }

        if (Emu.Vita.RunningApplication(name) is { } running)
        {
            if ((pl.Flags & RestartLaunchFlag) == 0)
            {
                return GiveLaunchToRunning(running, name, pl, launchParam);
            }

            running.Destroy(RestartDestroyReason, $"ended to start again ({name} asked for with flags 0x{pl.Flags:X})");
        }

        Emulator app;
        try
        {
            // the process is the requested title's, also when the shell starts another executable for it (the PSP
            // emulator for a bubble of the PSP type): the kernel knows it by that title
            app = Emu.SpawnProcess(dir, self, [], reservedApp: pl.App, processTitleId: pl.TitleId);
        }
        catch (ProcessLoadException e)
        {
            // the reserved application id goes with the process that could not load
            return e.Error;
        }

        Emu.Vita.AppRequests.Started(name);
        app.LaunchFlags = flags; // before its code runs (the process loads on a task)
        if (pl.Param != null) app.Hle.Modules.OfType<AppMgr>().First().LaunchParam = pl.Param;
        // SceAppMgr 3.74 (0x81002794's tail): once the process is created, the entry's callback gets its ID
        if (pl.Callback > 0)
        {
            Emu.Kernel.Objects.Get<Kernel.Callback>(pl.Callback)?.Notify(app.Pid);
        }

        Log.Info($"sceAppMgrLaunchAppByName2ndStage(0x{appId:X}, flags 0x{flags:X}): {pl.TitleId} as {app.Describe()}");
        if (launchParam != 0 && GuestMemory.R32(launchParam) >= 0x2C && GuestMemory.R32(launchParam + 0x28) is var status and not 0)
            WriteStatus(app, status);
        return 0;
    }

    /// <summary>A launch flag: an application of the name that runs is destroyed first (reason 1) and the title starts
    /// again (FW 3.74 kernel appmgr 0x8100BF4C).</summary>
    private const int RestartLaunchFlag = 0x400000, RestartDestroyReason = 1;

    /// <summary>
    /// The title asked for already runs: FW 3.74 kernel appmgr makes no second process (0x8100E9BC → 0x81011C24). The
    /// launch parameter goes to the running application with the "param" event, the request's entry is dropped, its
    /// callback gets the running process's ID and the caller the running application's status, with +0x2C set. VitaSharp
    /// started a second process that destroyed the first: the shell asks for its daily checker again when an application
    /// without a name ends, so each replacement asked for the next one.
    /// </summary>
    private int GiveLaunchToRunning(Emulator running, string name, Kernel.PendingLaunch request, uint launchParam)
    {
        Emu.Vita.AppRequests.Reused(name);
        Log.Info($"sceAppMgrLaunchAppByName2ndStage(0x{request.App.Uid:X}): {name} already runs as {running.Describe()}, which gets the parameter \"{request.Param}\"");
        if (!string.IsNullOrEmpty(request.Param))
        {
            AppMgr target = running.Hle.Modules.OfType<AppMgr>().First();
            target.LaunchParam = request.Param;
            target.PostEvent(AppMgr.EventParamNotify);
        }

        if (request.Callback > 0)
        {
            Emu.Kernel.Objects.Get<Kernel.Callback>(request.Callback)?.Notify(running.Pid);
        }

        if (launchParam != 0 && GuestMemory.R32(launchParam) >= 0x2C && GuestMemory.R32(launchParam + 0x28) is var status and not 0)
        {
            WriteStatus(running, status);
            GuestMemory.W32(status + 0x2C, 1);
        }

        // the launch finished, as for a new process: the shell activates the application its page waits for
        Emu.Vita.PostShellEvent(Kernel.ShellEvents.AppLaunched, running.AppId);
        return 0;
    }

    /// <summary>(SceUID appId): the shell declines a launch another application asked for.</summary>
    [Hle]
    int sceAppMgrLaunchAppCancel(int appId)
    {
        if (Emu.Vita.TakePendingLaunch(appId) is not { } pl) return ERR_NOT_FOUND;
        Log.Info($"sceAppMgrLaunchAppCancel(0x{appId:X}): {pl.TitleId} not started");
        return 0;
    }

    /// <summary>(SceUID appId, char param[0x400]): the launch parameter of an application, without taking it (the
    /// shell reads it for the launches applications ask for).</summary>
    [Hle]
    [Hle("_sceAppMgrPeekLaunchParamForShell")]
    int sceAppMgrPeekLaunchParamForShell(int appId, uint param)
    {
        if (param == 0) return ERR_NULL;
        string? p;
        if (Emu.Vita.GetPendingLaunch(appId) is { } pl) p = pl.Param;
        else if (Emu.Vita.ByAppId(appId) is { } e) p = e.Hle.Modules.OfType<AppMgr>().FirstOrDefault()?.LaunchParam;
        else return ERR_NOT_FOUND;
        GuestMemory.WriteCString(param, p ?? "", 0x400);
        return 0;
    }

    /// <summary>(SceUID appId, const char *param): replaces an application's launch parameter.</summary>
    [Hle]
    [Hle("_sceAppMgrOverwriteLaunchParamForShell")]
    int sceAppMgrOverwriteLaunchParamForShell(int appId, uint param)
    {
        string? p = param != 0 ? GuestMemory.ReadCString(param, 0x400) : null;
        if (Emu.Vita.GetPendingLaunch(appId) is { } pl) { pl.Param = p; return 0; }
        if (Emu.Vita.ByAppId(appId)?.Hle.Modules.OfType<AppMgr>().FirstOrDefault() is not { } mgr) return ERR_NOT_FOUND;
        mgr.LaunchParam = p;
        return 0;
    }

    /// <summary>(void *request 0x40): requests from applications for the shell to show a notification
    /// (sceAppMgrSendNotificationRequest). The shell polls it every frame and handles a request whenever the call
    /// succeeds, so with none queued it must fail (0x80802013).</summary>
    [Hle] int sceAppMgrReceiveNotificationRequestForShell(uint request) => TakeNotification(request);

    // display composition settings the shell gives for itself: VitaSharp shows the foreground process whole
    [Hle] int sceAppMgrSetDisplayMergeConf(int a, int b) => 0;
    [Hle] int sceAppMgrRestoreDisplaySettingForShell() => 0;
    [Hle] int sceAppMgrSetShellScreenOrientation(int a, int b) => 0;

    /// <summary>Number of queued shell events (returned directly).</summary>
    [Hle] int sceAppMgrReceiveShellEventNum() => Emu.IsShell ? Emu.Vita.ShellEventCount : 0;

    /// <summary>(SceAppMgrShellEvent *event, 0x40 bytes): takes the oldest shell event.</summary>
    [Hle]
    [Hle("_sceAppMgrReceiveShellEvent")]
    int sceAppMgrReceiveShellEvent(uint ev)
    {
        if (ev == 0) return ERR_NULL;
        if (!Emu.IsShell || Emu.Vita.TakeShellEvent() is not { } e) return ERR_NO_EVENT;
        e.CopyTo(GuestMemory.Span(ev, e.Length));
        return 0;
    }

    /// <summary>(int appId, SceDisplayFrameBuf *dst): copies what the application shows (its last framebuffer) into the
    /// caller's buffer, scaled to its size (IFTU, the display's scaler) or 1:1 (DMAC). The shell captures the application
    /// it suspends this way for the gate of its LiveArea (on failure it clears the thumbnail: black). Application ids as
    /// in GetAppIdByAppId (-2 the caller, -4 the application in front).</summary>
    [Hle]
    [Hle("_sceAppMgrCaptureFrameBufIFTUByAppId")]
    int sceAppMgrCaptureFrameBufIFTUByAppId(int appId, uint dst) => Capture(appId, dst, scale: true);

    [Hle]
    [Hle("_sceAppMgrCaptureFrameBufDMACByAppId")]
    int sceAppMgrCaptureFrameBufDMACByAppId(int appId, uint dst) => Capture(appId, dst, scale: false);

    int Capture(int appId, uint dst, bool scale)
    {
        if (dst == 0) return ERR_NULL;
        Emulator? p = appId switch { -2 => Emu, < 0 => Emu.Vita.Foreground, _ => Emu.Vita.ByAppId(appId) };
        if (p == null) return ERR_NOT_FOUND;
        if (GuestMemory.R32(dst) is not (0x18 or 0x1C)) return ERR_NULL;
        uint dBase = GuestMemory.R32(dst + 4), dPitch = GuestMemory.R32(dst + 8), dFmt = GuestMemory.R32(dst + 12);
        uint dW = GuestMemory.R32(dst + 16), dH = GuestMemory.R32(dst + 20);
        if (dBase == 0 || dW == 0 || dH == 0 || dPitch < dW) return ERR_NULL;
        // a system program that draws into the shell's shared framebuffer has no framebuffer of its own: what it shows is
        // the shell's frame (the shell captures it with appId -5 right after the PS button, while it is still in front)
        var srcProcess = p;
        if (p.Hle.Modules.OfType<Display>().FirstOrDefault()?.Current is not { } src)
        {
            if (SharedFb.ComposerOf(p) is not { } shell || shell.Hle.Modules.OfType<Display>().FirstOrDefault()?.Current is not { } composed)
                return ERR_NOT_FOUND;
            (srcProcess, src) = (shell, composed);
        }
        uint w = scale ? dW : Math.Min(dW, src.Width), h = scale ? dH : Math.Min(dH, src.Height);
        // the framebuffer is in the application's address space (the GPU writes a rendered surface back there before the
        // callback), the thumbnail in the caller's
        var callerSpace = Emu.Space;
        long seq = Emu.Gpu.Submit(new Gpu.CallbackCommand
        {
            Space = srcProcess.Space,
            ReadAddress = src.Address, ReadSize = src.Pitch * src.Height * 4,
            WriteAddress = dBase, WriteSize = dPitch * dH * 4,
            Action = () =>
            {
                for (uint y = 0; y < h; y++)
                {
                    uint sy = scale ? y * src.Height / dH : y;
                    for (uint x = 0; x < w; x++)
                    {
                        uint sx = scale ? x * src.Width / dW : x;
                        uint v = GuestMemory.R32(src.Address + (sy * src.Pitch + sx) * 4);
                        if (src.Format == Gpu.DisplayPixelFormat.A2B10G10R10) // 10-bit channels to 8 bits
                            v = ((v >> 2) & 0xFF) | (((v >> 12) & 0xFF) << 8) | (((v >> 22) & 0xFF) << 16) | 0xFF000000;
                        if (dFmt == (uint)Gpu.DisplayPixelFormat.A2B10G10R10)
                            v = ((v & 0xFF) << 2) | (((v >> 8) & 0xFF) << 12) | (((v >> 16) & 0xFF) << 22) | 0xC0000000;
                        using (AddressSpace.Use(callerSpace)) GuestMemory.W32(dBase + (y * dPitch + x) * 4, v);
                    }
                }
            },
        });
        Emu.Gpu.WaitFor(seq);
        return 0;
    }
}
