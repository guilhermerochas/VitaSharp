using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Hle.Modules;

/// <summary>
/// Kernel services that only the system software calls (libpaf, libshellsvc, the system apps and the shell):
/// process/module queries, SceVshBridge, the hardware feature checks. They answer what a retail PS Vita
/// (PCH-1000, no debug features) answers; anything the system software asks that is not known yet is logged once.
/// </summary>
public sealed partial class SystemSoftware : HleModule
{
    // ------------------------------------------------------------------ SceLibKernel / SceProcessmgr

    /// <summary>SDK version the main module was built with (SceProcessParam +0xC).</summary>
    [Hle]
    uint sceKernelGetMainModuleSdkVersion()
    {
        uint pp = Emu.Linker.ProcessParam;
        if (pp == 0 || GuestMemory.R32(pp + 4) != 0x32505350 /* "PSP2" */) return SystemMisc.SystemSwVersion;
        return GuestMemory.R32(pp + 0xC);
    }

    /// <summary>The extra debug TTY's file descriptor: a retail unit has none (negative error, as without a debugger).</summary>
    [Hle] int sceKernelGetExtraTty() => unchecked((int)0x80020001);

    /// <summary>How many common dialogs the process may hold open at once; accepted.</summary>
    [Hle] int sceKernelCDialogSetLeaseLimit(int limit) => 0;

    /// <summary>Ends the process's common dialog session (the lease the dialog framework took): none is held here.</summary>
    [Hle] int sceKernelCDialogSessionClose() => 0;

    const int CoredumpInvalid = unchecked((int)0x800A0000), CoredumpAlreadyRegistered = unchecked((int)0x800A0002),
        CoredumpNotDumping = unchecked((int)0x800A0003);

    ProcessmgrKernel Processmgr => Emu.Hle.Modules.OfType<ProcessmgrKernel>().First();

    /// <summary>(handler, stack size, common): the process's core dump handler, which SceCoredump runs while it dumps the
    /// process (FW 3.74 0x81006abc): processmgr keeps it. NULL 0x800A0000; a second registration 0x800A0002; another
    /// error of processmgr's (a stack under 0x1000 bytes) 0x800A0000.</summary>
    [Hle]
    int sceCoredumpRegisterCoredumpHandler(uint handler, uint stackSize, uint common)
    {
        if (handler == 0)
        {
            return CoredumpInvalid;
        }

        int result = Processmgr.NID_21A6F0ECThroughEntry(handler, stackSize, common);
        if (result == 0)
        {
            _coredumpHandler = handler;
            return 0;
        }

        return result == CoredumpAlreadyRegistered ? CoredumpAlreadyRegistered : CoredumpInvalid;
    }

    /// <summary>The handler the process registered (in save states; processmgr's process object has the one that runs).</summary>
    uint _coredumpHandler;

    /// <summary>Unregisters it: processmgr's result (none registered: 0x800A0001).</summary>
    [Hle]
    int sceCoredumpUnregisterCoredumpHandler()
    {
        int result = Processmgr.NID_33B3D026ThroughEntry();
        if (result == 0)
        {
            _coredumpHandler = 0;
        }

        return result;
    }

    /// <summary>(const void *data, SceSize size): called by the core dump handler: appends to the dump's USER_INFO as much
    /// as fits (FW 3.74 SceCoredumpNounlink 0x8101254c) and returns how many bytes. Outside a dump 0x800A0003; data the
    /// process cannot read 0x800A0000.</summary>
    [Hle]
    int sceCoredumpWriteUserData(uint data, uint size)
    {
        lock (_coredumpUserLock)
        {
            if (!_coredumpRunning)
            {
                return CoredumpNotDumping;
            }

            int length = (int)Math.Min(size, (uint)(_coredumpUserData.Length - _coredumpUserWritten));
            if (length > 0 && (!KernelSpace.IsUserRange(data, (uint)length) || !GuestMemory.IsMapped(data) || !GuestMemory.IsMapped(data + (uint)length - 1)))
            {
                return CoredumpInvalid;
            }

            if (length > 0)
            {
                GuestMemory.ReadSpan(data, length).CopyTo(_coredumpUserData.AsSpan(_coredumpUserWritten));
            }

            _coredumpUserWritten += length;
            return length;
        }
    }

    /// <summary>The buffer of the dump being written; empty outside a dump.</summary>
    byte[] _coredumpUserData = [];

    /// <summary>A dump is taking the handler's data (a state of an older build may hold data without one).</summary>
    [SaveState.SnapshotIgnore]
    bool _coredumpRunning;

    [SaveState.SnapshotIgnore]
    int _coredumpUserWritten;

    [SaveState.SnapshotIgnore]
    readonly object _coredumpUserLock = new();

    /// <summary>The dump's buffer for the handler's data, of <paramref name="size"/> bytes.</summary>
    internal void BeginCoredumpUserData(int size)
    {
        lock (_coredumpUserLock)
        {
            _coredumpRunning = true;
            _coredumpUserData = new byte[size];
            _coredumpUserWritten = 0;
        }
    }

    /// <summary>Takes the buffer back: the handler's data from here on is refused.</summary>
    internal byte[] EndCoredumpUserData(out int written)
    {
        lock (_coredumpUserLock)
        {
            byte[] data = _coredumpUserData;
            written = _coredumpUserWritten;
            _coredumpRunning = false;
            _coredumpUserData = [];
            _coredumpUserWritten = 0;
            return data;
        }
    }

    // ------------------------------------------------------------------ SceSblSsUpdateMgr

    /// <summary>
    /// Versions of the firmware packages (spkg) installed in the unit's other processors, by package type. The shell
    /// checks at boot that they match what its system software expects and otherwise shows "A serious error has
    /// occurred" (0x80AF0002); the values are the ones the 3.74 shell compares against (read from its code).
    /// Unknown types report the system software version.
    /// </summary>
    static readonly Dictionary<int, uint> SpkgVersions = new() { [0x17] = 0x01000010 };

    /// <summary>The installed version of package <paramref name="type"/> (<see cref="SpkgVersions"/>).</summary>
    internal static uint SpkgVersion(int type) => SpkgVersions.GetValueOrDefault(type, SystemMisc.SystemSwVersion);

    /// <summary>(int type, SceSblUsSpkgInfo *info): info +0 size, +4 version.</summary>
    [Hle]
    int sceSblUsGetSpkgInfo(int type, uint info)
    {
        if (info == 0) return unchecked((int)0x80182005); // the shell's own "invalid argument" for this call
        GuestMemory.W32(info + 4, SpkgVersions.GetValueOrDefault(type, SystemMisc.SystemSwVersion));
        return 0;
    }

    // ------------------------------------------------------------------ SceAppMgr: the shell's application launches

    /// <summary>
    /// (const char *path, const char *titleId, flags, void *param, ?, launch parameters): the shell starting an application from its LiveArea
    /// gate (flags 0x2000000) or the initial setup at first boot. The application starts as a new process next to the
    /// caller (<see cref="Emulator.SpawnProcess"/>) and takes the display; the shell keeps running behind it. Only an
    /// executable that cannot be placed next to the caller (fixed addresses in use) falls back to replacing the caller
    /// (<see cref="Emulator.RequestLaunch"/>), which is started again when the application exits. An executable that
    /// cannot be loaded fails the call with the loader's error (<see cref="ProcessLoadException"/>): no application id.
    /// </summary>
    [Hle]
    int sceAppMgrLaunchAppByPath4(string path, uint titleId, uint flags, uint param, uint arg4, uint launchParam)
    {
        string? host = Emu.Vfs.Resolve(path);
        if (host == null || !File.Exists(host))
        {
            Log.Warn($"sceAppMgrLaunchAppByPath4({path}): not found");
            return unchecked((int)0x80800006); // SCE_APPMGR_ERROR_NOENT (inferred)
        }
        string tid = titleId != 0 ? GuestMemory.ReadCString(titleId, 16) : "";
        string dir = Path.GetDirectoryName(host)!, self = Path.GetFileName(host);
        if (!MultiProcess)
        {
            Log.Info($"sceAppMgrLaunchAppByPath4({path}, {tid}, flags 0x{flags:X}): switching process");
            Emu.RequestLaunch(dir, self, [], suspendCurrent: true);
            throw new Kernel.GuestThreadExitException(0, false);
        }
        Emulator launcher = Emu;
        Emulator app;
        try
        {
            // the process takes the title the launch names (the PSP emulator's process is the bubble's title)
            app = Emu.SpawnProcess(dir, self, [], cannotPlace: () => launcher.RequestLaunch(dir, self, [], suspendCurrent: true), processTitleId: tid);
        }
        catch (ProcessLoadException e)
        {
            // the console's launch fails with the loader's error and the shell shows its launch-error dialog
            Log.Warn($"sceAppMgrLaunchAppByPath4({path}, {tid}): the executable could not be loaded: 0x{e.Error:X8}");
            return e.Error;
        }

        // the launch parameter (up to 0x400 bytes) is what the application reads first with sceAppMgrGetAppParam: the
        // PSP emulator (vs0:app/NPXS10028) gets its title this way ("originalpath=...&selfpath=...&discid=...")
        if (param != 0) app.Hle.Modules.OfType<AppMgr>().First().LaunchParam = GuestMemory.ReadCString(param, 0x400);
        Log.Info($"sceAppMgrLaunchAppByPath4({path}, {tid}, flags 0x{flags:X}, param {(param != 0 ? Convert.ToHexString(GuestMemory.ReadSpan(param, 32)) : "null")}): new process {app.Describe()}, application id 0x{app.AppId:X}");
        // the sixth argument (the shell's launch parameters, 0x80 bytes, size first) points at +0x28 to where the
        // new application's SceAppMgrAppStatus goes: the shell takes the application id from it (+0x30)
        if (launchParam != 0 && GuestMemory.R32(launchParam) >= 0x2C && GuestMemory.R32(launchParam + 0x28) is var status and not 0)
            AppMgrShell.WriteStatus(app, status);
        return 0;
    }

    /// <summary>Launched applications run as their own process next to the shell (default), or replace it
    /// (<see cref="EnvVars.SingleProcess"/>=1: the earlier one-process-at-a-time model).</summary>
    static bool MultiProcess => Environment.GetEnvironmentVariable(EnvVars.SingleProcess) != "1";
}
