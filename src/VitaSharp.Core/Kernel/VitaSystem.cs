using System.Diagnostics.CodeAnalysis;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Kernel;

/// <summary>
/// The process a host thread is working for: a guest thread's own process, or the one a host-side operation (loading a
/// new process's modules from the shell's launch call, say) declared with <see cref="Enter"/>. Kernel objects and guest
/// memory blocks created on the thread are owned by it, and go away with the process; guest memory is accessed in its
/// address space (<see cref="Memory.AddressSpace.Current"/>).
/// </summary>
public static class ProcessScope
{
    [SuppressMessage("Style", "IDE1006", Justification = "[ThreadStatic]: t_camelCase; .editorconfig cannot select the attribute")]
    [ThreadStatic] private static int t_pid;

    /// <summary>The current process id; 0 = the system (host threads that belong to no process).</summary>
    public static int CurrentPid => t_pid != 0 ? t_pid : GuestThread.Current?.Pid ?? 0;

    /// <summary>Makes <paramref name="process"/> the current process of this host thread (and its address space the one
    /// guest memory accesses use, also in the tasks the thread starts) until the result is disposed.</summary>
    public static Scope Enter(Emulator process)
    {
        var s = new Scope(t_pid, Memory.AddressSpace.Enter(process.Space));
        t_pid = process.Pid;
        return s;
    }

    /// <summary>Only the process id (ownership of kernel objects and blocks); guest memory stays in the thread's space.</summary>
    public static PidScope Enter(int pid)
    {
        var s = new PidScope(t_pid);
        t_pid = pid;
        return s;
    }

    public readonly struct Scope(int previous, Memory.AddressSpace.FlowScope space) : IDisposable
    {
        public void Dispose()
        {
            t_pid = previous;
            space.Dispose();
        }
    }

    public readonly struct PidScope(int previous) : IDisposable
    {
        public void Dispose() => t_pid = previous;
    }
}

/// <summary>The kernel's record of a process (its UID is the process id).</summary>
public sealed class ProcessObject(Emulator process) : KernelObject
{
    public Emulator Process { get; } = process;
}

/// <summary>
/// SceAppMgr shell event types (FW 3.74 appmgr: each has its own posting function; the shell's event loop dispatches on
/// them). Only those VitaSharp posts are named; their payloads follow the kernel's posting code.
/// </summary>
public static class ShellEvents
{
    /// <summary>An application process was created: +4 process id, +8 application id.</summary>
    public const int AppCreated = 2;
    /// <summary>A launch requested by the shell finished: +4 the application id, -1 when it failed (the shell then
    /// reads the application's status and app0 path and activates it).</summary>
    public const int AppLaunched = 0xA;
    /// <summary>An application process ended (<see cref="VitaSystem.PostAppEnded"/>): +4 pid, +8 state, +0x14 application
    /// id, +0xC/+0x18 -1, +0x20 the title id.</summary>
    public const int AppEnded = 4;
    /// <summary>An application is being destroyed (<see cref="VitaSystem.PostAppTerminating"/>): the layout of
    /// <see cref="AppEnded"/>, posted when the destruction starts, before the process is gone.</summary>
    public const int AppTerminating = 3;
    /// <summary>An application asked for another one to start (sceAppMgrLaunchAppByName): +4 and +8 its application
    /// id (kernel appmgr 0x8101410C); the shell answers with sceAppMgrLaunchAppByName2ndStage or LaunchAppCancel.</summary>
    public const int LaunchRequest = 6;
    /// <summary>Every application but one was ended: +4 the process id and +8 the application id of the one that stays
    /// (kernel appmgr 0x810141F8); the shell closes the LiveAreas of the others (shell.self 0x8127D974).</summary>
    public const int OtherAppsEnded = 8;
    /// <summary>Bring up the LiveArea of the running application +4 (the PS button while it is in front).</summary>
    public const int ShowLiveArea = 0x10;
}

/// <summary>SceAppMgr's record of the application a process runs (its UID is the application id the shell uses). An
/// application another application asked for has its record before its process (<see cref="PendingLaunch"/>).</summary>
public sealed class AppObject(Emulator? process) : KernelObject
{
    public Emulator? Process { get; internal set; } = process;
}

/// <summary>
/// An application one application asked to start (sceAppMgrLaunchAppByName: Music's "Start [Content Manager]"). In
/// the FW 3.74 kernel appmgr (0x8100D89C) the call creates the application's entry, with its launch flags and
/// parameter, and posts shell event 6 {application id}; the shell's handler (shell.self 0x8127D402) reads its status
/// and launch parameter (sceAppMgrPeekLaunchParamForShell) and either starts it with
/// sceAppMgrLaunchAppByName2ndStage or drops it with sceAppMgrLaunchAppCancel. The process exists only after the
/// second stage.
/// </summary>
public sealed class PendingLaunch
{
    public required AppObject App;
    public required string TitleId, Dir;
    public int Flags;
    public string? Param;

    /// <summary>The requester's callback the entry keeps (+0x1BB4 of the 3.74 entry, the kernel's debug launch
    /// NID_1B6C2FED): notified with the new process's ID once the second stage created it; 0 none.</summary>
    public int Callback;
}

/// <summary>
/// What the processes of one emulated PS Vita share: the guest address space, the GPU, the host devices, one kernel
/// object table (a single UID space and the system-wide namespace that sceKernelOpen* searches, so the IPC objects a
/// server creates are found by its clients in other processes) and the display, which shows the foreground process.
/// <para>
/// The first process (the game run directly, or the shell) creates it. Every other process is a further
/// <see cref="Emulator"/> with its own kernel state, HLE modules, linker and mounts, placed apart in the shared address
/// space (executables are relocatable and the allocator hands each process free ranges), the way the Vita kernel
/// runs the shell and an application side by side.
/// </para>
/// </summary>
public sealed partial class VitaSystem
{
    public ObjectTable Objects { get; } = new();

    /// <summary>The power button, the power callbacks, standby and power off (ScePower), for every process.</summary>
    public SystemPower Power { get; } = new();

    /// <summary>The syscon chip (battery, AC adapter, RTC, scratchpad, the event bits), for every process and the
    /// kernel (<see cref="SysconChip"/>).</summary>
    public SysconChip Syscon { get; } = new();

    /// <summary>The Wi-Fi driver's state and callback slots (SceWlanBt), for every process (<see cref="WlanState"/>).
    /// </summary>
    public WlanState Wlan { get; } = new();

    /// <summary>What ScePower keeps for the system (clocks, modes, brightness, idle timers), for every process and
    /// the kernel (<see cref="ScePowerState"/>).</summary>
    public ScePowerState PowerState => Power.Modes;

    /// <summary>SceRtc's clocks, time zone and alarms, for every process and the kernel (<see cref="RtcClocks"/>).
    /// </summary>
    public RtcClocks RtcClocks { get; } = new();

    /// <summary>The plugin configuration's *KERNEL modules were loaded (or tried) into the kernel: the plugin loader
    /// loads them once, at boot, and every process then sees them; a later process, or a LoadExec, does not load (or
    /// retry) them.</summary>
    internal bool KernelPluginsLoaded { get; set; }

    /// <summary>The firmware HLE functions a kernel plugin's hook took (by library and function NID): the hook's thunk,
    /// where every process's imports of the function go, as on the Vita every caller reaches the one hooked kernel
    /// function (<see cref="Hle.HleRegistry.Redirect"/>).</summary>
    internal System.Collections.Concurrent.ConcurrentDictionary<(uint LibNid, uint Nid), uint> HookRedirects { get; } = new();

    /// <summary>What the plugin hooks of the system did: each hook, its calls and continuations
    /// (<see cref="Hle.Modules.PluginHookStats"/>).</summary>
    internal Hle.Modules.PluginHookStats PluginHooks { get; } = new();

    private readonly object _kernelGate = new();
    private Emulator? _kernelProcess;

    // the host tasks processes run on their own (a child's start, a child's LoadExec, the end that joins a terminated
    // process's threads and frees its memory): the system ends after them
    private readonly List<Task> _processTasks = new();

    /// <summary>True while the system's end waits for the tasks of <see cref="TrackProcessTask"/> (tests).</summary>
    internal bool WaitingForProcessTasks => Volatile.Read(ref _waitingForProcessTasks);

    private bool _waitingForProcessTasks;

    private bool _ending;

    /// <summary>
    /// The system is ending (the first process's <see cref="Emulator.Dispose"/> began): no process starts any more. A
    /// child's start runs on a host task (<see cref="Emulator.SpawnProcess"/>); one that came after the stop made the
    /// child running again and created its main thread, which no stop ever reached: it went on running guest code
    /// after the system ended, storing into memory its process no longer held (the next tests' kernel blocks).
    /// </summary>
    internal bool Ending => Volatile.Read(ref _ending);

    /// <summary>The system's end begins (<see cref="Ending"/>).</summary>
    internal void BeginEnd()
    {
        Volatile.Write(ref _ending, true);
    }

    /// <summary>A process works on the host task <paramref name="task"/> (it starts, re-executes or ends there):
    /// <see cref="WaitForProcessTasks"/> waits for it.</summary>
    internal void TrackProcessTask(Task task)
    {
        lock (_processTasks)
        {
            _processTasks.RemoveAll(tracked => tracked.IsCompleted);
            _processTasks.Add(task);
        }
    }

    /// <summary>
    /// The system ends (the first process's <see cref="Emulator.Dispose"/>): waits for the tasks of its processes,
    /// also those they start meanwhile (a start that fails terminates the child). A process end left running after
    /// the system frees by its pid, and pids are unique only within one system: in a guest memory a later system
    /// uses, it freed that system's blocks with the same owner (a thread's return trap, then reallocated to another
    /// block). Each task is bounded (a process's threads 10 s, the GPU 5 s); the limit here only guards against a
    /// hang.
    /// </summary>
    internal void WaitForProcessTasks()
    {
        var limit = System.Diagnostics.Stopwatch.StartNew();
        Volatile.Write(ref _waitingForProcessTasks, true);
        try
        {
            while (true)
            {
                Task[] tasks;
                lock (_processTasks)
                {
                    _processTasks.RemoveAll(tracked => tracked.IsCompleted);
                    tasks = [.. _processTasks];
                }

                if (tasks.Length == 0)
                {
                    return;
                }

                int left = (int)Math.Max(0, 60_000 - limit.ElapsedMilliseconds);
                if (left == 0 || !Task.WaitAll(tasks, left))
                {
                    Log.Warn($"system end: {tasks.Count(task => !task.IsCompleted)} process tasks did not finish in time");
                    return;
                }
            }
        }
        catch (AggregateException e)
        {
            Log.Warn($"system end: a process task failed: {e.InnerException?.Message}");
        }
        finally
        {
            Volatile.Write(ref _waitingForProcessTasks, false);
        }
    }

    /// <summary>
    /// The kernel process (<see cref="KernelSpace.KernelPid"/>): the one kernel of the system, created when the first
    /// kernel module loads (a *KERNEL plugin at boot, ksceKernelLoadModule, the firmware's kernel modules shown to
    /// kernel code). Every kernel module lives there, once, whichever process asked for it: its module list, its
    /// linker (whose syscall exports every process's imports bind to), its threads (module_start, the threads kernel
    /// code creates) and the process event handlers. It is not one of <see cref="Processes"/> (no application, no
    /// display, no input) and it outlives every process, LoadExec included, until the system ends. Null until then.
    /// </summary>
    public Emulator? KernelProcess => Volatile.Read(ref _kernelProcess);

    /// <summary>The kernel process, created now from <paramref name="from"/> (any process of this system) when it does
    /// not exist yet.</summary>
    internal Emulator KernelProcessFor(Emulator from)
    {
        if (Volatile.Read(ref _kernelProcess) is { } existing)
        {
            return existing;
        }

        lock (_kernelGate)
        {
            if (_kernelProcess == null)
            {
                Emulator kernel = from.CreateKernelProcess();
                kernel.Linker.ExportsChanged += KernelExportsChanged;
                Volatile.Write(ref _kernelProcess, kernel);
            }

            return _kernelProcess;
        }
    }

    /// <summary>Registers the kernel process's record under <see cref="KernelSpace.KernelPid"/>.</summary>
    internal void RegisterKernelProcess(Emulator kernel)
    {
        if (DataAbortHandlerRegistered)
        {
            kernel.Code.ArmDataAborts();
        }

        Objects.Put(new ProcessObject(kernel) { Uid = KernelSpace.KernelPid, OwnerPid = KernelSpace.KernelPid });
    }

    /// <summary>The kernel process ends with the system (the first process's <see cref="Emulator.Dispose"/>).</summary>
    internal void EndKernelProcess()
    {
        Emulator? kernel;
        lock (_kernelGate)
        {
            kernel = _kernelProcess;
            _kernelProcess = null;
        }

        if (kernel == null)
        {
            return;
        }

        kernel.Linker.ExportsChanged -= KernelExportsChanged;
        kernel.ReleaseKernelProcess();
        Objects.Remove(KernelSpace.KernelPid);
    }

    /// <summary>A kernel module's exports came or went: every process's imports of them bind again, in its own space
    /// (a process loaded before the module bound them to the HLE).</summary>
    private void KernelExportsChanged(IReadOnlyList<(uint LibNid, uint Nid)> functions)
    {
        foreach (Emulator process in Processes)
        {
            using (ProcessScope.Enter(process))
            {
                process.Linker.RebindKernelImports(functions);
            }
        }
    }

    /// <summary>Every process with the kernel process (code patches and hooks reach all of them).</summary>
    public IReadOnlyList<Emulator> ProcessesAndKernel
    {
        get
        {
            Emulator[] processes = Processes.ToArray();
            return KernelProcess is { } kernel ? [.. processes, kernel] : processes;
        }
    }

    /// <summary>marlin_hci.skprx's "SceMarlinHciMutex" (one kernel module for every process): 0 until the first
    /// SceMarlinHci call makes the one the module's boot start creates, -1 after the module's stop entry deleted it.
    /// Guarded by <see cref="MarlinHciGate"/>.</summary>
    internal int MarlinHciMutex { get; set; }

    internal object MarlinHciGate { get; } = new();

    /// <summary>The SVC numbers of the HLE functions, the same in every process (kernel memory, whose stubs hold
    /// them, is shared).</summary>
    public Hle.HleIndexTable HleIndexes { get; } = new();

    private readonly object _lock = new();
    private readonly List<Emulator> _processes = new();
    private Emulator? _foreground;

    /// <summary>Raised (off the lock) when another process takes the display and the input.</summary>
    public event Action<Emulator>? ForegroundChanged;

    public IReadOnlyList<Emulator> Processes
    {
        get
        {
            lock (_lock)
            {
                return _processes.ToArray();
            }
        }
    }

    /// <summary>The process on screen: its frames are displayed and it receives the buttons and touches.</summary>
    public Emulator? Foreground
    {
        get
        {
            lock (_lock)
            {
                return _foreground;
            }
        }
    }

    public bool IsForeground(Emulator emulator) => ReferenceEquals(Volatile.Read(ref _foreground), emulator) || _foreground == null;

    /// <summary>A kernel module registered a data abort handler (<see cref="GuestThread.ArmDataAborts"/>): every process,
    /// also the ones started later, checks its guest accesses (<see cref="BlockCache.DataAbortGuards"/>).</summary>
    /// <summary>The CPU exceptions delivered to guest exception handlers and their outcomes (F8 capture, log).</summary>
    public CpuExceptionLedger CpuExceptions { get; } = new();

    /// <summary>The first VMSR that left the VFP round-to-nearest mode (F8 capture "vfp rounding:", log).</summary>
    public RoundingModeNotice RoundingMode { get; } = new();

    /// <summary>Why each process ended and who asked for it (F8 capture "process-end:", log).</summary>
    public ProcessEndLedger ProcessEnds { get; } = new();

    /// <summary>The applications asked for by name or URI and what became of them (F8 capture "app-request:", log).</summary>
    public AppLaunchLedger AppRequests { get; } = new();

    internal bool DataAbortHandlerRegistered { get; set; } = Environment.GetEnvironmentVariable(EnvVars.DataAbortGuards) == "1";

    /// <summary><see cref="EnvVars.DataAbortGuards"/>=0 (measurement): the guards are never switched on.</summary>
    internal static bool DataAbortGuardsOff { get; } = Environment.GetEnvironmentVariable(EnvVars.DataAbortGuards) == "0";

    internal int Register(Emulator emulator)
    {
        if (DataAbortHandlerRegistered)
        {
            emulator.Code.ArmDataAborts();
        }

        int pid = Objects.Register(new ProcessObject(emulator));
        lock (_lock)
        {
            _processes.Add(emulator);
            _foreground ??= emulator;
        }
        return pid;
    }

    /// <summary>The application id of process <paramref name="emulator"/> (an <see cref="AppObject"/> it owns).</summary>
    internal int RegisterApp(Emulator emulator)
    {
        using ProcessScope.Scope scope = ProcessScope.Enter(emulator);
        return Objects.Register(new AppObject(emulator));
    }

    /// <summary>A process of a save state booted without its programs (<see cref="SaveState.SaveStates.BootFromState"/>):
    /// it takes the pid it had when the state was saved.</summary>
    internal int RegisterAs(Emulator emulator, int pid)
    {
        if (!Objects.TryRegisterAs(new ProcessObject(emulator), pid))
        {
            throw new SaveState.SnapshotException($"the state's process 0x{pid:X} cannot take its pid here: another object holds it");
        }

        lock (_lock)
        {
            _processes.Add(emulator);
            _foreground ??= emulator;
        }

        return pid;
    }

    /// <summary>The application id a process of a save state booted without its programs had (<see cref="RegisterAs"/>).</summary>
    internal int RegisterAppAs(Emulator emulator, int appId)
    {
        using ProcessScope.Scope scope = ProcessScope.Enter(emulator);
        if (!Objects.TryRegisterAs(new AppObject(emulator), appId))
        {
            throw new SaveState.SnapshotException($"the state's application 0x{appId:X} cannot take its id here: another object holds it");
        }

        return appId;
    }

    /// <summary>The first process of a save state booted without its programs, moved from the ids it got here to the ones
    /// it had when the state was saved (<see cref="Emulator.TakeStateIds"/>): its process and application records leave
    /// their old uids before taking the state's (one of the new ids may be one of the old ones). Throws when another
    /// object holds one of them.</summary>
    internal void MoveFirstProcess(Emulator emulator, int oldPid, int oldAppId, int pid)
    {
        Objects.Remove(oldPid);
        Objects.Remove(oldAppId);
        if (!Objects.TryRegisterAs(new ProcessObject(emulator), pid))
        {
            throw new SaveState.SnapshotException($"the state's first process 0x{pid:X} cannot take its pid here: another object holds it");
        }
    }

    /// <summary>The application record of the first process of a save state, under the id it had (after
    /// <see cref="MoveFirstProcess"/>, once the process has its pid).</summary>
    internal void MoveFirstApp(Emulator emulator, int appId)
    {
        using ProcessScope.Scope scope = ProcessScope.Enter(emulator);
        if (!Objects.TryRegisterAs(new AppObject(emulator), appId))
        {
            throw new SaveState.SnapshotException($"the state's first application 0x{appId:X} cannot take its id here: another object holds it");
        }
    }

    /// <summary>The process on screen when a state booted without its programs was saved: nothing runs yet and nothing
    /// is shown (the state's load brings the display), so the process takes the screen without being told.</summary>
    internal void SetForegroundFromState(Emulator emulator)
    {
        lock (_lock)
        {
            _foreground = emulator;
        }
    }

    public Emulator? ByAppId(int appId) => Objects.Get<AppObject>(appId)?.Process;

    /// <summary>The process of the application named <paramref name="name"/> (<see cref="Emulator.AppName"/>, the title
    /// id its launch named), as SceAppMgr's calls by name look it up.</summary>
    public Emulator? ByAppName(string name) =>
        Processes.FirstOrDefault(p => string.Equals(p.AppName, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The running application of a name as SceAppMgr looks it up for a launch (FW 3.74 kernel appmgr 0x8100397C
    /// and 0x81011C24): one that has an entry and is not being destroyed.</summary>
    public Emulator? RunningApplication(string name) =>
        name.Length == 0 ? null : Processes.FirstOrDefault(p => p.IsRunningApplication && string.Equals(p.AppName, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>processmgr 3.74 (0x81000F3C): as a process is destroyed, every callback registered for its end is
    /// notified with its ID.</summary>
    internal void NotifyProcessTermination(int pid)
    {
        foreach (Callback callback in Objects.All<Callback>())
        {
            int registrations = callback.TakeTerminationWatches(pid);
            for (int i = 0; i < registrations; i++)
            {
                callback.Notify(pid);
            }
        }
    }

    private readonly Dictionary<int, PendingLaunch> _pendingLaunches = new();

    /// <summary>Reserves the application id of a launch another application asked for (<see cref="PendingLaunch"/>).</summary>
    public PendingLaunch AddPendingLaunch(Emulator caller, string titleId, string dir, int flags, string? param)
    {
        int uid;
        var app = new AppObject(null);
        using (ProcessScope.Enter(caller))
        {
            uid = Objects.Register(app);
        }

        var pl = new PendingLaunch { App = app, TitleId = titleId, Dir = dir, Flags = flags, Param = param };
        lock (_pendingLaunches)
        {
            _pendingLaunches[uid] = pl;
        }

        return pl;
    }

    /// <summary>An application asking the shell to open a URI (sceAppMgrLaunchAppByUri: "psgm:play?titleid=...",
    /// "settings_dlg:"...): a request without an application (flags | 0x100000) and shell event 6; the shell decides and
    /// starts it with sceAppMgrLaunchAppByName2ndStage.</summary>
    public PendingLaunch RequestLaunchByUri(Emulator caller, string uri, int flags)
    {
        PendingLaunch pendingLaunch = AddPendingLaunch(caller, "", "", flags | 0x100000, uri);
        Log.Info($"Launch by URI (0x{flags:X}, {uri}) from {caller.Describe()}: request 0x{pendingLaunch.App.Uid:X} for the shell");
        PostShellEvent(ShellEvents.LaunchRequest, pendingLaunch.App.Uid, pendingLaunch.App.Uid);
        return pendingLaunch;
    }

    /// <summary>An application asking the shell to start another one by title id (sceAppMgrLaunchAppByName from an
    /// application): its entry with the flags and parameter, and shell event 6.</summary>
    public PendingLaunch RequestLaunchByName(Emulator caller, string titleId, string dir, int flags, string? param)
    {
        PendingLaunch pendingLaunch = AddPendingLaunch(caller, titleId, dir, flags, param);
        int asked = AppRequests.Asked(titleId, caller.Describe());
        Log.Info($"Launch of {titleId} (0x{flags:X}, \"{param}\") asked by {caller.Describe()}, request {asked} for it: application id 0x{pendingLaunch.App.Uid:X} waits for the shell");
        PostShellEvent(ShellEvents.LaunchRequest, pendingLaunch.App.Uid, pendingLaunch.App.Uid);
        return pendingLaunch;
    }

    private readonly ManualResetEventSlim _shellUp = new();

    /// <summary>Set once the shell has started its first resident background service (sceAppMgrLaunchAppByName from
    /// the shell: NPXS10079 on FW 3.74), which it does after its boot screen and database update, with its home and lock
    /// screens built. A launch request (shell event 6) handled before that crashes the 3.74 shell: its handler calls the
    /// applauncher_plugin through an interface that is not loaded yet (a jump to 0 from 0x812787E0).</summary>
    public bool ShellUp => _shellUp.IsSet;

    internal void MarkShellUp() => _shellUp.Set();

    /// <summary>Waits up to <paramref name="timeoutMs"/> for <see cref="ShellUp"/>.</summary>
    public bool WaitShellUp(int timeoutMs) => _shellUp.Wait(timeoutMs);

    public PendingLaunch? GetPendingLaunch(int appId)
    {
        lock (_pendingLaunches)
        {
            return _pendingLaunches.GetValueOrDefault(appId);
        }
    }

    /// <summary>Takes a pending launch out (its second stage, or its cancellation).</summary>
    public PendingLaunch? TakePendingLaunch(int appId)
    {
        lock (_pendingLaunches)
        {
            return _pendingLaunches.Remove(appId, out PendingLaunch? pendingLaunch) ? pendingLaunch : null;
        }
    }

    /// <summary>Gives a process the application record reserved for it.</summary>
    internal int ClaimApp(AppObject app, Emulator emulator)
    {
        app.Process = emulator;
        app.OwnerPid = emulator.Pid;
        return app.Uid;
    }

    /// <summary>The process that declared itself the shell (sceAppMgrDeclareShellProcess2).</summary>
    public Emulator? Shell => Processes.FirstOrDefault(p => p.IsShell);

    /// <summary>pid -> host folder of an installed application: while a system program installs that application's
    /// trophy set in the shell's trophy server for it (<see cref="Hle.Np.TrophyServerBridge.InstallStoredTitles"/>),
    /// sceAppMgrTrophyMount(300, pid) mounts this application instead of the program's own.</summary>
    public readonly System.Collections.Concurrent.ConcurrentDictionary<int, string> TrophyApps = new();

    /// <summary>The read-only system partitions (os0 0x200, vs0 0x300) mounted again with read-write permission (2) by
    /// _vshIoMount / ksceIoMount: writes to them work until a mount with another permission (FW 3.74 iofilemgr keeps
    /// the read-only flag, 0x1000, in the mount point; file managers remount this way).</summary>
    public readonly System.Collections.Concurrent.ConcurrentDictionary<uint, bool> WritableMounts = new();

    /// <summary>SceAppMgr's global state block (0x80 bytes, _sceAppMgrGetAppMgrState copies it whole): +0 prioritize
    /// system chat, +4 system impose state, +8 initialised to -1, +0xC audio routing, +0x10 recommended screen
    /// orientation, +0x14 system impose state 2.</summary>
    public readonly byte[] AppMgrState = InitialAppMgrState();

    /// <summary>The shell shows a system screen over every application (sceAppMgrSetSystemImposeState2(1): the 3.74
    /// shell sets it when its lock screen comes up and clears it with 0 once it is unlocked): the shell's frames are on
    /// top and the buttons and the touch panels are the shell's, also while an application is in front (one the shell
    /// started behind its lock screen for a launch request).</summary>
    public bool ShellImposesSystemUi
    {
        get
        {
            lock (AppMgrState)
            {
                return BitConverter.ToInt32(AppMgrState, 0x14) != 0;
            }
        }
    }

    private static byte[] InitialAppMgrState()
    {
        byte[] s = new byte[0x80];
        BitConverter.TryWriteBytes(s.AsSpan(8), -1);
        return s;
    }

    /// <summary>SceSharedFb: the system software's framebuffers, created by the shell and drawn into by the system
    /// programs it composites.</summary>
    public Hle.Modules.SharedFb.Registry SharedFbs { get; } = new();

    // ---- the shell's overlay plane: while another process is in front, a frame the shell shows (the on-screen keyboard
    // of its ime_plugin, notifications) is a plane the display blends over that process's frame with the shell frame's
    // alpha. The shell shows such frames only while it has something to overlay; a frame older than this many vblanks
    // is no longer on screen.
    private const long ShellOverlayVBlanks = 60;
    private Gpu.DisplayFrame? _shellOverlay;
    private long _shellOverlayVBlank;

    /// <summary>The shell showed <paramref name="frame"/> (null: no framebuffer) while not in front.</summary>
    public void SetShellOverlay(Gpu.DisplayFrame? frame, long vblank)
    {
        lock (_lock)
        {
            if (_shellOverlay == null && frame != null)
            {
                Log.Info($"Shell overlay plane on: 0x{frame.Value.Address:X8} {frame.Value.Width}x{frame.Value.Height}");
            }

            _shellOverlay = frame;
            _shellOverlayVBlank = vblank;
        }
    }

    /// <summary>The shell frame to blend over the frame the process in front shows now, if any.</summary>
    public Gpu.DisplayFrame? ShellOverlay(long vblank)
    {
        lock (_lock)
        {
            if (_shellOverlay == null)
            {
                return null;
            }

            if (vblank - _shellOverlayVBlank <= ShellOverlayVBlanks && _foreground is { IsShell: false })
            {
                return _shellOverlay;
            }

            _shellOverlay = null;
            Log.Info("Shell overlay plane off");
            return null;
        }
    }

    // ---- the shell's touch regions (sceTouchSetRegion / ActivateRegion, regions above 0): while one is active over an
    // application in front, the contacts inside it are the shell's (its status bar, its on-screen keyboard)
    private readonly Dictionary<(int Port, int Region), (ushort X, ushort Y, ushort W, ushort H, bool Active, int Attr)> _shellTouchRegions = new();

    /// <summary>The rectangle is (x, y, width, height) in panel coordinates: the status bar's region 1 grows from
    /// (0, 0, 1920, 1) to (0, 0, 1920, 64) with the bar, the keyboard's region 2 is (0, 594, 1920, 494).</summary>
    public void SetShellTouchRegion(int port, int region, ushort x, ushort y, ushort w, ushort h)
    {
        lock (_shellTouchRegions)
        {
            bool known = _shellTouchRegions.TryGetValue((port, region), out (ushort X, ushort Y, ushort W, ushort H, bool Active, int Attr) r);
            _shellTouchRegions[(port, region)] = (x, y, w, h, known && r.Active, known ? r.Attr : 0);
        }
    }

    /// <summary>sceTouchClearRegion of the shell: the region's rectangle, activation and attribute are cleared.</summary>
    public void ClearShellTouchRegion(int port, int region)
    {
        lock (_shellTouchRegions)
        {
            _shellTouchRegions.Remove((port, region));
        }
    }

    /// <summary>Whether the shell keeps an entry for the region (set, activated, not cleared).</summary>
    internal bool HasShellTouchRegion(int port, int region)
    {
        lock (_shellTouchRegions)
        {
            return _shellTouchRegions.ContainsKey((port, region));
        }
    }

    public void ActivateShellTouchRegion(int port, int region, bool enable, int attr)
    {
        lock (_shellTouchRegions)
        {
            (ushort X, ushort Y, ushort W, ushort H, bool Active, int Attr) r = _shellTouchRegions.TryGetValue((port, region), out (ushort X, ushort Y, ushort W, ushort H, bool Active, int Attr) old) ? old : default;
            if (r.Active != enable || r.Attr != attr)
            {
                Log.Info($"Shell touch region {port}/{region} {(enable ? "on" : "off")} attr {attr}: ({r.X}, {r.Y}) {r.W}x{r.H}");
            }

            _shellTouchRegions[(port, region)] = r with
            {
                Active = enable,
                Attr = attr
            };
        }
    }

    /// <summary>True when the shell has an active touch region on <paramref name="port"/> over an application in front;
    /// only the contacts inside one are the shell's (<see cref="ShellTouchRegionAt"/>).</summary>
    public bool TouchClaimedByShell(int port)
    {
        if (Foreground is not { IsShell: false })
        {
            return false;
        }

        if (ShellImposesSystemUi)
        {
            return true;
        }

        lock (_shellTouchRegions)
        {
            foreach (((int Port, int Region) key, (ushort X, ushort Y, ushort W, ushort H, bool Active, int Attr) r) in _shellTouchRegions)
            {
                if (key.Port == port && r.Active)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Whether the panel point (x, y) of <paramref name="port"/> (panel coordinates) is in an active shell
    /// region over an application in front.</summary>
    public bool ShellTouchRegionAt(int port, int x, int y)
    {
        if (Foreground is not { IsShell: false })
        {
            return false;
        }

        if (ShellImposesSystemUi)
        {
            return true;
        }

        lock (_shellTouchRegions)
        {
            foreach (((int Port, int Region) key, (ushort X, ushort Y, ushort W, ushort H, bool Active, int Attr) r) in _shellTouchRegions)
            {
                if (key.Port == port && r.Active && x >= r.X && x < r.X + r.W && y >= r.Y && y < r.Y + r.H)
                {
                    return true;
                }
            }
        }

        return false;
    }
    /// <summary>True when the shell's overlay takes the buttons from the application in front (its on-screen keyboard).
    /// In FW 3.74 the controller driver always hands the shell (ACMgr IsSceShell) the raw buttons, and the application
    /// hides its own: libpaf's IME client calls sceCtrlSetButtonIntercept(1) when it opens the keyboard session and 0
    /// when the session closes (<see cref="Emulator.InterceptsButtons"/>). The touch-region and impose checks cover the
    /// shell's screens over applications that do not intercept.</summary>
    public bool ButtonsClaimedByShell()
    {
        if (Foreground is not { IsShell: false } front)
        {
            return false;
        }

        if (front.InterceptsButtons || ShellImposesSystemUi)
        {
            return true;
        }

        lock (_shellTouchRegions)
        {
            foreach (((int Port, int Region) key, (ushort X, ushort Y, ushort W, ushort H, bool Active, int Attr) r) in _shellTouchRegions)
            {
                if (key.Port == 0 && r.Active && r.H >= 256)
                {
                    return true;
                }
            }
        }

        return false;
    }
    /// <summary>While the trophy server bridge gives a trophy earned before (TrophyServerBridge), its unlock date
    /// (SceRtcTick): the shell's trophy server threads read it as the current tick, so the server records the date the
    /// trophy was earned. 0 = none.</summary>
    public long TrophyUnlockTick;

    /// <summary>The title whose LiveArea page the shell shows (null: its home screen, the bubble pages), for the
    /// diagnostics (Gravar tudo's context): see <see cref="NoteShellLiveArea"/>.</summary>
    public ShellPage? ShellLiveArea { get; private set; }

    public sealed record ShellPage(string TitleId, string Title);

    public void NoteShellLiveArea(string titleId, string title) => ShellLiveArea = new ShellPage(titleId, title);

    /// <summary>sceAppMgrSetBgmProxyApp: the application that plays the BGM (-1 none) for the one that asked
    /// (<see cref="BgmProxyBy"/>).</summary>
    public int BgmProxyApp = -1, BgmProxyBy = -1;

    /// <summary>The BGM priority value meaning "no candidate: the BGM goes to the application in front".</summary>
    public const int BgmNoPriority = 0xFFFF;

    /// <summary>
    /// The process whose BGM ports are heard, as the FW 3.74 kernel appmgr routes them (0x81005EF8, run on every
    /// acquire/release and every activation change): every application keeps a BGM priority
    /// (sceAppMgrAcquireBgmPort 0x100, ...ForMusicPlayer 0x82, ...WithPriority(p) p, sceAppMgrReleaseBgmPort 0); among
    /// the active ones (in front or running, not suspended by the PS button) the highest positive priority gets the
    /// BGM; with none, the BGM goes to the process in front (the shell on the home screen and the LiveArea). A process
    /// another one plays for (sceAppMgrSetBgmProxyApp) hands it to that player. <paramref name="priority"/> is the
    /// holder's priority, <see cref="BgmNoPriority"/> when it is the one in front by default. The other processes'
    /// BGM ports are muted by the kernel (SceAudioForDriver), which <see cref="BgmMuted"/> applies.
    /// </summary>
    public Emulator? BgmHolder(out int priority)
    {
        // runs on every BGM port output (Audio.ProfileGain): the list is walked under the lock, without a copy
        Emulator? best = null;
        Emulator? first = null;
        Emulator? fg;
        priority = BgmNoPriority;
        lock (_lock)
        {
            fg = _foreground;
            for (int i = 0; i < _processes.Count; i++)
            {
                Emulator p = _processes[i];
                first ??= p;
                if (!p.Suspended && p.BgmPriority > 0 && (best == null || p.BgmPriority > best.BgmPriority))
                {
                    best = p;
                }
            }
        }

        if (best != null)
        {
            priority = best.BgmPriority;
        }
        else
        {
            best = fg ?? first;
        }

        if (best != null && BgmProxyBy >= 0 && best.AppId == BgmProxyBy && ByAppId(BgmProxyApp) is { } player)
        {
            best = player;
        }

        return best;
    }

    /// <summary>The BGM ports of <paramref name="emulator"/> are silent: another process holds the BGM
    /// (<see cref="BgmHolder"/>). On the Vita the system music stops while an application runs and comes back on the
    /// home screen; the shell's music player itself makes no audio call when an application opens.</summary>
    public bool BgmMuted(Emulator emulator) => !ReferenceEquals(BgmHolder(out _), emulator);

    /// <summary>The system volume 0..30 SceAVConfig applies to the audio output (the shell's volume bar:
    /// sceAVConfigSetSystemVol, and the registry's /CONFIG/SOUND/main_volume when the shell starts); -1 while no system
    /// software set one (a game booted without the shell): the output then keeps its full level, as before.</summary>
    public int SystemVolume { get; private set; } = -1;

    /// <summary>The gain every audio output port applies for <see cref="SystemVolume"/> (1 while none is set).</summary>
    public float SystemVolumeGain { get; private set; } = 1f;

    /// <summary>The system volume when the system software first set one (the shell starting, from the registry): the
    /// level the output had before, so the gain is relative to it; -1 none yet.</summary>
    public int StartVolume { get; private set; } = -1;

    /// <summary>The codec's attenuation of each system volume 0..30, in register steps below 0x79: SceCodec 3.74
    /// (os0:kd/bootimage.skprx, FUN_810001f8) writes 0x79 - table[volume] to the output volume registers, 0 (volume 0)
    /// being mute. The first of the module's three tables (at 0x8100229a; the two others differ by up to 13 steps at the
    /// low end and are picked by the output in use).</summary>
    private static readonly byte[] s_codecAttenuation =
    [
        121, 71, 67, 63, 59, 56, 53, 50, 47, 45, 43, 41, 39, 37, 35, 33, 31, 29, 27, 25, 23, 21, 19, 17, 15, 13, 11, 9, 7, 5, 3,
    ];

    /// <summary>The output gain of system volume <paramref name="volume"/> (0..30), relative to
    /// <paramref name="startVolume"/> (the volume the shell started with: the level heard before, gain 1): below it the
    /// codec's table (<see cref="s_codecAttenuation"/>), one register step taken as 1 dB; at or above it 1 (never louder
    /// than before); 0 silent. The codec's step size is not in the firmware read here (the chip is not named), so the
    /// start is not attenuated: the level is relative to the start, the codec step unknown.</summary>
    public static float GainOfSystemVolume(int volume, int startVolume)
    {
        if (volume <= 0)
        {
            return 0f;
        }

        if (startVolume < 0)
        {
            return 1f;
        }

        int steps = s_codecAttenuation[Math.Min(volume, 30)] - s_codecAttenuation[Math.Clamp(startVolume, 0, 30)];
        if (steps <= 0)
        {
            return 1f;
        }

        return MathF.Pow(10f, -steps / 20f);
    }

    /// <summary>Puts back the system volume of a save state (-1: none, the full level).</summary>
    internal void RestoreSystemVolume(int volume, int startVolume)
    {
        SystemVolume = volume;
        StartVolume = startVolume;
        SystemVolumeGain = volume < 0 ? 1f : GainOfSystemVolume(volume, startVolume);
    }

    /// <summary>SceAVConfig sets the system volume (0..30) the output follows.</summary>
    public void SetSystemVolume(int volume, string by)
    {
        if (volume == SystemVolume)
        {
            return;
        }

        if (StartVolume < 0)
        {
            StartVolume = volume;
        }

        SystemVolume = volume;
        SystemVolumeGain = SystemMuted ? 0f : GainOfSystemVolume(volume, StartVolume);
        Log.Info(string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"[avconfig] system volume {volume}/30 (output gain {SystemVolumeGain:0.####} relative to the start {StartVolume}, codec step unknown) by {by}"));
    }
    /// <summary>The process holding the audio output alone (sceAppMgrAcquireSoundOutExclusive2/3), -1 none.</summary>
    public int SoundOutExclusiveOwner = -1;
    /// <summary>The process holding the input devices (sceAppMgrAcquireBtrm), -1 none.</summary>
    public int BtrmOwner = -1;
    /// <summary>Notification requests (0x40 bytes) applications sent the shell (sceAppMgrSendNotificationRequest).</summary>
    public readonly Queue<byte[]> NotificationRequests = new();

    // ---- SceAppMgr's events for the shell (sceAppMgrReceiveShellEvent): 0x40-byte records, first word the event type

    public const int ShellEventSize = 0x40;
    private readonly Queue<byte[]> _shellEvents = new();

    /// <summary>Queues a shell event: <paramref name="type"/> then the words from +4 (the kernel queue holds 180).</summary>
    public void PostShellEvent(int type, params ReadOnlySpan<int> words)
    {
        byte[] ev = new byte[ShellEventSize];
        BitConverter.TryWriteBytes(ev.AsSpan(0, 4), type);
        for (int i = 0; i < words.Length && 4 + i * 4 < ShellEventSize; i++)
        {
            BitConverter.TryWriteBytes(ev.AsSpan(4 + i * 4, 4), words[i]);
        }

        lock (_shellEvents)
        {
            if (_shellEvents.Count >= 180)
            {
                return;
            }

            _shellEvents.Enqueue(ev);
        }
        Log.Info($"Shell event {type} [{string.Join(", ", words.ToArray().Select(w => $"0x{w:X}"))}]");
    }

    /// <summary>
    /// The PS button was pressed with an application in front (seen by the shell's controller reads): noted for the
    /// capture. The button itself reaches the shell as ScePower's PS_PRESS event (<see cref="PowerButtonTracker"/>),
    /// on the LiveArea and the home screen as over an application, and the shell decides what it does (FW 3.74
    /// shell.self 0x8127B5AE).
    /// <para>Shell event 0x10 {application id} is an application leaving for its LiveArea
    /// (sceAppMgrExitToLiveboardForGameApp). It stands in for PS_PRESS only when the shell has no power callback: one
    /// that has not started its power manager yet, or that came from a save state of a build that did not keep the
    /// callbacks.</para>
    /// </summary>
    public void OnPsButton()
    {
        Emulator? fg = Foreground;
        if (fg == null || fg.IsShell || Shell == null)
        {
            return;
        }

        bool hears = Power.Callbacks.HearsButtons(Shell);
        Log.Info($"PS button: {fg.Describe()} goes to its LiveArea ({(hears ? "the shell's power callback" : "shell event 0x10: the shell has no power callback")})");
        NoteShellLiveArea(fg.TitleId, fg.Title);
        if (hears)
        {
            return;
        }

        PostShellEvent(ShellEvents.ShowLiveArea, fg.AppId);
    }

    /// <summary>
    /// An application process ended: shell event 4 as the FW 3.74 kernel appmgr builds it (0x81013FE4, called from the
    /// destroy path 0x81000860; same layout as event 3, the status change): +4 pid, +8 the entry's state (2 = in front),
    /// +0xC and +0x18 the ids of the application it was started for (-1 when none, entry flag bit 18 clear), +0x14 the
    /// application id, +0x1C a halfword of the entry (0 here; 1 makes the kernel drop the event with its pending
    /// create/status events), +0x20 the entry's 0x20-byte name (title id). The shell's handler (shell.self 0x8127DBD2)
    /// looks +0x18 up as an application (-1: none) and reads +8/+0x10; with zeros there (only pid and id written) it
    /// called sceAppMgrSetPowerSaveMode(1, 1) and showed its lock screen after every application end.
    /// </summary>
    public void PostAppEnded(int pid, int appId, int state, string titleId)
    {
        PostAppEndEvent(ShellEvents.AppEnded, pid, appId, state, titleId);
    }

    /// <summary>The destroy reason the FW 3.74 kernel appmgr gives an application another one ends
    /// (sceAppMgrDestroyAppByName, the shell closing it: 0x8100FDD0 and 0x8100FE64 pass 2).</summary>
    public const int DestroyReason = 2;

    /// <summary>
    /// An application is being destroyed: shell event 3 as the FW 3.74 kernel appmgr posts it from its destroy path
    /// (0x810014F4 → 0x81013EB0), at once, before the destroy call returns and long before the process is gone (event
    /// 4): the layout of event 4 with +8 the destroy reason. The shell's handler is the one of event 4 (shell.self
    /// 0x8127DBD2 with its "ended" flag clear): it drops the application's window. A plugin in the shell that destroys
    /// a running application and starts another one for the same title at once (sceAppMgrDestroyAppByName, then
    /// LaunchAppByPath4 and LaunchAppByName) relies on that order: with only event 4, which comes once the process is
    /// released, the shell still had the destroyed application's window when the launch request (event 6) came and
    /// switched to it, and the new process never came to the front.
    /// </summary>
    public void PostAppTerminating(int pid, int appId, int reason, string titleId)
    {
        PostAppEndEvent(ShellEvents.AppTerminating, pid, appId, reason, titleId);
    }

    private void PostAppEndEvent(int type, int pid, int appId, int state, string titleId)
    {
        Span<int> w = stackalloc int[15];
        w[0] = pid;
        w[1] = state;
        w[2] = -1;
        w[3] = 0;
        w[4] = appId;
        w[5] = -1;
        w[6] = 0;
        byte[] name = System.Text.Encoding.ASCII.GetBytes(titleId);
        Span<byte> nb = stackalloc byte[0x20];
        nb.Clear(); // locals are not zeroed in this assembly
        name.AsSpan(0, Math.Min(name.Length, 0x1F)).CopyTo(nb);
        System.Runtime.InteropServices.MemoryMarshal.Cast<byte, int>(nb).CopyTo(w[7..]);
        PostShellEvent(type, w);
    }

    public int ShellEventCount
    {
        get
        {
            lock (_shellEvents)
            {
                return _shellEvents.Count;
            }
        }
    }

    public byte[]? TakeShellEvent()
    {
        lock (_shellEvents)
        {
            return _shellEvents.TryDequeue(out byte[]? e) ? e : null;
        }
    }

    internal void Unregister(Emulator emulator)
    {
        Emulator? next = null;
        lock (_lock)
        {
            _processes.Remove(emulator);
            if (ReferenceEquals(_foreground, emulator))
            {
                next = emulator.Parent is { } p && _processes.Contains(p) ? p : _processes.LastOrDefault();
                _foreground = next;
            }
        }
        Objects.Remove(emulator.Pid);
        Objects.Remove(emulator.AppId);
        RouteVoice();
        if (next != null)
        {
            NotifyForeground(next);
        }
    }

    /// <summary>Gives the display and the input to <paramref name="emulator"/>.</summary>
    public void SetForeground(Emulator emulator)
    {
        lock (_lock)
        {
            if (ReferenceEquals(_foreground, emulator) || !_processes.Contains(emulator))
            {
                return;
            }

            _foreground = emulator;
        }

        RouteVoice();
        Log.Info($"Foreground process: {emulator.Describe()}");
        NotifyForeground(emulator);
    }

    private void NotifyForeground(Emulator emulator)
    {
        emulator.OnForeground();
        ForegroundChanged?.Invoke(emulator);
    }

    public Emulator? ByPid(int pid) => Objects.Get<ProcessObject>(pid)?.Process;
}
