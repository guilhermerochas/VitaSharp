using VitaSharp.Core.Hle;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Loader;
using VitaSharp.Core.Util;
using Mutex = VitaSharp.Core.Kernel.Mutex;
using Semaphore = VitaSharp.Core.Kernel.Semaphore;

namespace VitaSharp.Core.SaveState;

/// <summary>
/// Save states: the kernel object table. Each object is a record {kind, UID, name, owner, open count, body}. The
/// process, application and module records of the running session are kept (the loaded modules must be the saved
/// ones, at the same addresses); every other object is recreated from the state.
/// </summary>
internal static class KernelSnapshot
{
    internal const string Thread = "thread", Sema = "sema", Evf = "evf", Mtx = "mutex", Cond = "cond", Pipe = "msgpipe",
        Rw = "rwlock", Cb = "callback", Timer = "timer", SEvent = "simpleevent", ThEvent = "threadevent",
        Block = "memblock", Async = "ioasync", Process = "process", App = "app", Module = "module", Data = "kerneldata",
        PluginHook = "pluginhook", PluginInjection = "plugininject", PluginShell = "pluginshell", UltRecord = "ult";

    /// <summary>The record kind of each type of kernel object the table can hold (the first entry the type is or derives
    /// from). Every concrete KernelObject has one (KernelSnapshotCoverageTests), except the ones marked
    /// <see cref="NeverInObjectTableAttribute"/>.</summary>
    private static readonly (Type Type, string Kind)[] s_kinds =
    [
        (typeof(GuestThread), Thread),
        (typeof(Semaphore), Sema),
        (typeof(EventFlag), Evf),
        (typeof(Mutex), Mtx),
        (typeof(CondVar), Cond),
        (typeof(MsgPipe), Pipe),
        (typeof(RwLock), Rw),
        (typeof(Callback), Cb),
        (typeof(TimerObject), Timer),
        (typeof(SimpleEvent), SEvent),
        (typeof(ThreadEventHandler), ThEvent),
        (typeof(MemBlock), Block),
        (typeof(IoAsyncOp), Async),
        (typeof(ProcessObject), Process),
        (typeof(AppObject), App),
        (typeof(ModuleObject), Module),
        (typeof(KernelData), Data),
        (typeof(PluginFramework.HookPatch), PluginHook),
        (typeof(PluginFramework.Injection), PluginInjection),
        (typeof(PluginFramework.FirmwareUserShell), PluginShell),
        (typeof(Ult.UltObject), UltRecord),
    ];

    /// <summary>The record kind objects of <paramref name="type"/> are saved as, or null when save states do not hold
    /// them.</summary>
    internal static string? KindOf(Type type)
    {
        foreach ((Type known, string kind) in s_kinds)
        {
            if (known.IsAssignableFrom(type))
            {
                return kind;
            }
        }

        return null;
    }

    /// <summary>How long a save waits for an object another host thread has locked before it lets the game go on and
    /// tries again (milliseconds): the threads are stopped, so one that keeps it may be waiting for the save.</summary>
    internal static int LockWaitMs { get; set; } = 500;

    /// <summary>The lock of an object while its record is written.</summary>
    private readonly ref struct ObjectLock(KernelObject kernelObject)
    {
        public void Dispose()
        {
            Monitor.Exit(kernelObject);
        }
    }

    /// <summary>Takes the lock of <paramref name="kernelObject"/> for its record, or gives up with the object and the
    /// threads that wait on it in the message (the save's log line).</summary>
    private static ObjectLock Lock(KernelObject kernelObject, string kind, Dictionary<GuestThread, GuestThread.SafeKind> kinds)
    {
        if (Monitor.TryEnter(kernelObject, LockWaitMs))
        {
            return new ObjectLock(kernelObject);
        }

        IEnumerable<string> threads = kinds.Keys.Where(t => ReferenceEquals(t.CurrentWaitSync, kernelObject))
            .Select(t => $"'{t.Name}' {t.ShortState()}{(t.Core.InThrottle ? ", pacing" : "")}");
        throw new SnapshotRetryException($"{kind} '{kernelObject.Name}' 0x{kernelObject.Uid:X8} is locked by a thread that does not let it go; waiting on it: {string.Join("; ", threads)}");
    }

    public static SnapshotWriter Save(Emulator emu, Dictionary<GuestThread, GuestThread.SafeKind> kinds)
    {
        ObjectTable table = emu.Kernel.Objects;
        var w = new SnapshotWriter();
        w.Write(table.NextUid);
        List<KernelObject> all = table.Snapshot();
        w.Write(all.Count);
        foreach (KernelObject kernelObject in all)
        {
            string kind = KindOf(kernelObject.GetType())
                ?? throw new SnapshotException($"kernel object {kernelObject.Name} ({kernelObject.GetType().Name}) is not supported by save states yet");
            using ObjectLock objectLock = Lock(kernelObject, kind, kinds);
            w.Write(kind);
            w.Write(kernelObject.Uid);
            w.Write(kernelObject.Name);
            w.Write(kernelObject.OwnerPid);
            w.Write(kernelObject.OpenCount);
            int at = w.BeginBlock();
            switch (kernelObject)
            {
                case GuestThread t:
                    // every process's threads are part of the state (the shell's and its applications' under the Vita
                    // shell, the kernel process's with the kernel's pid as their record owner)
                    if (!ReferenceEquals(t.Process.Vita, emu.Vita))
                    {
                        throw new SnapshotException($"thread {t.Name} belongs to another system");
                    }

                    t.WriteSnapshot(w, kinds.TryGetValue(t, out GuestThread.SafeKind k) ? k : GuestThread.SafeKind.Dormant);
                    break;
                case Semaphore s:
                    s.Save(w);
                    break;
                case EventFlag e:
                    e.Save(w);
                    break;
                case Mutex m:
                    m.Save(w);
                    break;
                case CondVar c:
                    c.Save(w);
                    break;
                case MsgPipe p:
                    p.Save(w);
                    break;
                case RwLock l:
                    l.Save(w);
                    break;
                case Callback c:
                    c.Save(w);
                    break;
                case TimerObject t:
                    t.Save(w);
                    break;
                case SimpleEvent e:
                    e.Save(w);
                    break;
                case ThreadEventHandler h:
                    h.Save(w);
                    break;
                case MemBlock b:
                    w.Write(b.Address);
                    w.Write(b.Size);
                    w.Write(b.Type);
                    w.Write(b.IsVm);
                    break;
                case KernelData d:
                    w.Write(d.Kind);
                    w.Write(d.Address);
                    w.Write(d.Size);
                    w.Write(d.Aux);
                    w.Write(d.References);
                    break;
                case IoAsyncOp a:
                    if (!a.Done && a.State is not IoAsyncState.InDevice)
                    {
                        // its host work is not done yet: the state waits for it (the I/O scheduler is not held)
                        throw new SnapshotRetryException("an asynchronous I/O request is being served");
                    }

                    w.Write(a.Fd);
                    w.Write(a.Result);
                    w.Write(a.Cancelled);
                    w.Write(a.Pattern);
                    w.Write(a.UserData);
                    // a request in the device (its result known, its completion time ahead): it completes after the
                    // load at the same guest time (states of builds before this have none)
                    w.Write(!a.Done);
                    if (!a.Done)
                    {
                        w.Write(GuestClock.ToMicroseconds(a.DueTicks));
                        w.Write(a.Param);
                    }

                    break;
                case PluginFramework.HookPatch hook:
                    hook.Save(w);
                    break;
                case PluginFramework.Injection injection:
                    injection.Save(w);
                    break;
                case PluginFramework.FirmwareUserShell shell:
                    shell.Save(w);
                    break;
                case Ult.UltObject ultObject:
                    ultObject.Save(w);
                    break;
                case ModuleObject mo:
                    w.Write(mo.Module.Path);
                    w.Write(mo.Module.Segments.TryGetValue(0, out SegmentInfo seg) ? seg.Address : 0);
                    // appended, read only when present: which of its export entries are in the library database
                    // (ksceKernelRegisterLibary / ksceKernelReleaseLibary change them after the load); a state of a
                    // build before it keeps the running session's
                    lock (mo.Module)
                    {
                        w.Write(mo.Module.ExportLibraries.Count);
                        foreach (ExportLibrary library in mo.Module.ExportLibraries)
                        {
                            w.Write(library.Registered);
                        }
                    }

                    break;
            }
            w.EndBlock(at);
        }
        return w;
    }

    /// <summary>The process a saved object of <paramref name="owner"/> goes back to: the kernel process for the kernel's
    /// pid, the running process with that pid (the shell or one of its applications), else the first process (states
    /// of builds before the kernel process name it for everything).</summary>
    private static Emulator OwnerProcess(Emulator emu, int owner)
    {
        if (owner == KernelSpace.KernelPid && emu.Vita.KernelProcess is { } kernelOwner)
        {
            return kernelOwner;
        }

        foreach (Emulator process in emu.Vita.Processes)
        {
            if (process.Pid == owner)
            {
                return process;
            }
        }

        return emu;
    }

    /// <summary>The modules that own service threads (<see cref="IServiceThreadOwner"/>), the kernel process's first.</summary>
    private static List<IServiceThreadOwner> ServiceThreadOwners(Emulator emu)
    {
        var owners = new List<IServiceThreadOwner>();
        IEnumerable<Emulator> processes = emu.Vita.KernelProcess is { } kernelProcess
            ? emu.Vita.ProcessesAndKernel.Prepend(emu).Prepend(kernelProcess)
            : emu.Vita.ProcessesAndKernel.Prepend(emu);
        var seen = new HashSet<Emulator>();
        foreach (Emulator process in processes)
        {
            if (!seen.Add(process))
            {
                continue;
            }

            foreach (HleModule hleModule in process.Hle.Modules)
            {
                if (hleModule is IServiceThreadOwner owner)
                {
                    owners.Add(owner);
                }
            }
        }

        return owners;
    }

    /// <summary>Puts each export entry of <paramref name="module"/> in or out of the library database as the state has
    /// it (<see cref="Linker.RestoreLibraryRegistration"/>).</summary>
    private static void RestoreLibraries(Linker linker, LoadedModule module, bool[] registered)
    {
        for (int i = 0; i < registered.Length; i++)
        {
            ExportLibrary library = module.ExportLibraries[i];
            lock (module)
            {
                if (library.Registered == registered[i])
                {
                    continue;
                }

                library.Registered = registered[i];
            }

            linker.RestoreLibraryRegistration(library, registered[i]);
        }
    }

    /// <summary>
    /// <summary>
    /// Whether the modules of the state's object table (<paramref name="objects"/>, the kernel.objects section) are the
    /// ones loaded in this session, as <see cref="Load(Emulator, SnapshotReader, out List{GuestThread})"/> matches them
    /// (by file and first segment's address), checked before anything stops: null when they are, else every difference
    /// (modules the state has and this session does not, and the other way round). The firmware's own kernel modules
    /// this session shows are no difference when the state has none of them (a build before them, or a moment before
    /// the first other kernel module loaded): the load shows them again later, as at that moment. The kernel process
    /// is console state the load makes like the state's (<c>SaveStates.MatchKernelProcess</c>): when only the state has
    /// it, its kernel modules are rebuilt from the state's memory, and when only this session has it, its kernel
    /// modules end with it; neither is a difference. With a kernel process on both sides, every kernel module still
    /// counts (two different plugin lists are refused).
    /// </summary>
    internal static string? ModuleDifference(Emulator emu, byte[] objects) => ModuleDifference(emu, objects, out _, out _);

    /// <summary>
    /// <see cref="ModuleDifference(Emulator, byte[])"/>, with the module manager's preloads of this build the state does
    /// not have (<paramref name="absentPreloads"/>, <see cref="LoadedModule.LoaderPreload"/>): no difference, as the
    /// firmware's kernel modules above. A state of a build before a preload (libSceFt2 and libshellsvc for games since
    /// 14/11/2026) is of a process that did not have it: its memory has no module there and its program never called
    /// it, so the load unloads it (<see cref="UnloadAbsentPreloads"/>) and the process is the saved one. A module the
    /// program loaded itself still counts. <paramref name="moduleLists"/>: the state's modules and this session's, for
    /// the log and the F8 capture.
    /// </summary>
    internal static string? ModuleDifference(Emulator emu, byte[] objects, out List<LoadedModule> absentPreloads, out string moduleLists)
    {
        var saved = new List<(string Name, string Path, uint Segment, int Owner)>();
        bool stateKernel = false;
        var r = new SnapshotReader(objects);
        r.ReadInt32();
        int count = r.ReadInt32();
        for (int i = 0; i < count; i++)
        {
            string kind = r.ReadStringNotNull();
            int uid = r.ReadInt32();
            string name = r.ReadStringNotNull();
            int owner = r.ReadInt32();
            r.ReadInt32();
            SnapshotReader block = r.ReadBlock();
            if (kind == Module)
            {
                saved.Add((name, block.ReadStringNotNull(), block.ReadUInt32(), owner));
            }
            else if (kind == Process && uid == KernelSpace.KernelPid)
            {
                stateKernel = true;
            }
        }

        FirmwareKernelModules? firmware = emu.FirmwareKernelIfShown;
        var unmatched = new List<LoadedModule>();
        var session = emu.Kernel.Objects.Snapshot().OfType<ModuleObject>().Select(mo => mo.Module).ToList();
        var stateNames = new Dictionary<(string Path, uint Segment), string>();
        var stateModules = new List<string>(saved.Count);
        for (int i = 0; i < saved.Count; i++)
        {
            (string name, string path, uint segment, int _) = saved[i];
            string shown = StateModuleName(session, name, path, i + 1);
            stateNames[(path, segment)] = shown;
            stateModules.Add($"{shown} at 0x{segment:X8}");
        }

        var sessionModules = new List<string>();
        foreach (ModuleObject mo in emu.Kernel.Objects.Snapshot().OfType<ModuleObject>())
        {
            sessionModules.Add(Describe(mo.Module) + (mo.Module.LoaderPreload ? " preload" : ""));
            uint segment = mo.Module.Segments.TryGetValue(0, out SegmentInfo segmentInfo) ? segmentInfo.Address : 0;
            int index = saved.FindIndex(s => s.Path == mo.Module.Path && s.Segment == segment);
            if (index >= 0)
            {
                saved.RemoveAt(index);
            }
            else
            {
                unmatched.Add(mo.Module);
            }
        }

        bool sessionKernel = emu.Vita.KernelProcess != null;
        if (stateKernel && !sessionKernel)
        {
            saved.RemoveAll(s => s.Owner == KernelSpace.KernelPid);
        }
        else if (!stateKernel && sessionKernel)
        {
            unmatched.RemoveAll(module => module.IsKernel);
        }

        bool stateHasFirmware = firmware != null && firmware.Modules.Count > 0 && unmatched.Count(firmware.Modules.Contains) < firmware.Modules.Count;
        if (firmware != null && !stateHasFirmware)
        {
            unmatched.RemoveAll(firmware.Modules.Contains);
        }

        absentPreloads = unmatched.FindAll(module => module.LoaderPreload);
        unmatched.RemoveAll(module => module.LoaderPreload);
        moduleLists = $"state modules: {string.Join(", ", stateModules)}; session modules: {string.Join(", ", sessionModules)}";
        if (saved.Count == 0 && unmatched.Count == 0)
        {
            return null;
        }

        var why = new List<string>();
        if (saved.Count > 0)
        {
            // each with where the state has it and where this session has it (the same file), if anywhere
            why.Add($"{saved.Count} module(s) of the state are not loaded the same way here: "
                + string.Join(", ", saved.Select(s => $"{stateNames[(s.Path, s.Segment)]}: state at 0x{s.Segment:X8}, {HereAt(session, s.Path)}")));
        }

        if (unmatched.Count > 0)
        {
            why.Add($"{unmatched.Count} module(s) were loaded here and are not in the state: "
                + string.Join(", ", unmatched.Select(Describe)));
        }

        return string.Join("; ", why) + "; restart the game and load the state again";
    }

    /// <summary>A module as the module checks name it: "name (path at 0x first segment)"; a plugin by its label only
    /// ("plugin N (kernel, file hash) at 0x first segment"), never by its module name or path.</summary>
    internal static string Describe(LoadedModule module)
    {
        uint segment = FirstSegment(module);
        if (module.PluginLabel.Length > 0)
        {
            return $"{module.PluginLabel} at 0x{segment:X8}";
        }

        return $"{module.Name} ({module.Path} at 0x{segment:X8})";
    }

    private static uint FirstSegment(LoadedModule module) => module.Segments.TryGetValue(0, out SegmentInfo segmentInfo) ? segmentInfo.Address : 0;

    /// <summary>Where this session has the module of <paramref name="path"/>: "here at 0x..." (each copy), or "not
    /// loaded here".</summary>
    private static string HereAt(List<LoadedModule> session, string path)
    {
        var here = session.Where(module => module.Path == path).Select(module => $"0x{FirstSegment(module):X8}").ToList();
        return here.Count == 0 ? "not loaded here" : "here at " + string.Join(" and ", here);
    }

    /// <summary>
    /// How the module checks name a module of the state (its object <paramref name="name"/> and file
    /// <paramref name="path"/>): a plugin by the label of this session's module of the same file (its place in load
    /// order and a short hash of the file), never by its name or path; a module this session does not have and that
    /// is neither the firmware's nor the title's (it may be a plugin this session did not load) by its place in the
    /// state's list (<paramref name="stateIndex"/>) and a short hash of its path. The firmware's partitions and the
    /// title's mount are names the firmware fixes (os0:, vs0:, app0:), which is why they are compared by name.
    /// </summary>
    internal static string StateModuleName(List<LoadedModule> session, string name, string path, int stateIndex)
    {
        LoadedModule? same = session.FirstOrDefault(module => module.Path == path);
        if (same != null)
        {
            return same.PluginLabel.Length > 0 ? same.PluginLabel : $"{name} ({path})";
        }

        foreach (string device in new[] { "os0:", "vs0:", "app0:" })
        {
            if (path.StartsWith(device, StringComparison.OrdinalIgnoreCase))
            {
                return $"{name} ({path})";
            }
        }

        string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(path)))[..8].ToLowerInvariant();
        return $"module {stateIndex} of the state ({hash})";
    }

    /// <summary>
    /// With every thread stopped, before the state's memory is restored: unloads the module manager's preloads of this
    /// build the state does not have (<see cref="ModuleDifference(Emulator, byte[], out List{LoadedModule}, out string)"/>),
    /// from the process that holds each (module list, library database, translated code, segments), so the state's
    /// process is restored as it was saved, without them. Returns them.
    /// </summary>
    internal static List<LoadedModule> UnloadAbsentPreloads(Emulator emu, IReadOnlyList<Emulator> processes, byte[] objects)
    {
        ModuleDifference(emu, objects, out List<LoadedModule> absentPreloads, out _);
        foreach (LoadedModule module in absentPreloads)
        {
            Emulator holder = processes.FirstOrDefault(process => process.Kernel.Modules.Values.Contains(module)) ?? emu;
            string described = Describe(module);
            holder.UnloadModule(module);
            Log.Info($"Load state: {described}, preloaded by this build's module manager, is not in the state (a build before the preload saved it): unloaded, as at the saved moment");
        }

        return absentPreloads;
    }

    /// <summary>Whether the state's object table (<paramref name="objects"/>, the kernel.objects section) has the record
    /// of process <paramref name="pid"/> (the kernel process: <see cref="KernelSpace.KernelPid"/>).</summary>
    internal static bool HasProcessRecord(byte[] objects, int pid)
    {
        var r = new SnapshotReader(objects);
        r.ReadInt32();
        int count = r.ReadInt32();
        for (int i = 0; i < count; i++)
        {
            string kind = r.ReadStringNotNull();
            int uid = r.ReadInt32();
            r.ReadStringNotNull();
            r.ReadInt32();
            r.ReadInt32();
            r.ReadBlock();
            if (kind == Process && uid == pid)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Replaces the object table; returns the restored live threads, to start once everything else is loaded.
    /// The saved service threads this session does not run are given to their owners at once (a load of the object
    /// table alone; a state load gives them after the modules' states, <see cref="AdoptServiceThreads"/>).</summary>
    public static List<GuestThread> Load(Emulator emu, SnapshotReader r)
    {
        List<GuestThread> live = Load(emu, r, out List<GuestThread> unclaimed);
        AdoptServiceThreads(emu, unclaimed);
        return live;
    }

    /// <summary>
    /// Save states (<see cref="IServiceThreadOwner"/>): gives each saved service thread the running session did not have
    /// to its owner, once the modules' states are loaded (an owner knows its loaded state: which callout context a
    /// thread serves, which process a worker is of). Fails the load when no owner takes one.
    /// </summary>
    internal static void AdoptServiceThreads(Emulator emu, List<GuestThread> threads)
    {
        if (threads.Count == 0)
        {
            return;
        }

        List<IServiceThreadOwner> owners = ServiceThreadOwners(emu);
        foreach (GuestThread thread in threads)
        {
            bool adopted = false;
            foreach (IServiceThreadOwner owner in owners)
            {
                using (ProcessScope.Enter(thread.Process))
                {
                    adopted = owner.AdoptServiceThread(thread);
                }

                if (adopted)
                {
                    break;
                }
            }

            if (!adopted)
            {
                throw new SnapshotException($"the service thread '{thread.Name}' does not exist in this session yet; let the game start further, then load the state");
            }
        }
    }

    /// <summary>The running session's live service thread a saved one is: the one of the same name in the same process
    /// (the shell's and an application's GXM display queues are both "SceGxmDisplayQueue"), else, for a state of a
    /// build before the kernel process, the kernel process's (its service threads were the application process's
    /// then).</summary>
    private static GuestThread? RunningServiceThread(List<KernelObject> current, GuestThread saved, HashSet<GuestThread> kept)
    {
        GuestThread? other = null;
        foreach (KernelObject o in current)
        {
            if (o is not GuestThread { HostBody: not null, IsLive: true } running || running.Name != saved.Name || kept.Contains(running))
            {
                continue;
            }

            if (ReferenceEquals(running.Process, saved.Process))
            {
                return running;
            }

            if (running.Process.IsKernelProcess && other == null)
            {
                other = running;
            }
        }

        return other;
    }

    /// <summary>Replaces the object table; returns the restored live threads, to start once everything else is loaded,
    /// and, in <paramref name="unclaimed"/>, the saved service threads the running session does not run (for
    /// <see cref="AdoptServiceThreads"/>).</summary>
    public static List<GuestThread> Load(Emulator emu, SnapshotReader r, out List<GuestThread> unclaimed, IReadOnlySet<int>? pendingApps = null)
    {
        unclaimed = new List<GuestThread>();
        ObjectTable table = emu.Kernel.Objects;
        List<KernelObject> current = table.Snapshot();
        // which process's list each loaded module is in (the lists are rebuilt from the saved UIDs below)
        var moduleProcess = new Dictionary<LoadedModule, Emulator>();
        foreach (Emulator process in emu.Vita.ProcessesAndKernel.Prepend(emu))
        {
            foreach (LoadedModule loaded in process.Kernel.Modules.Values)
            {
                moduleProcess.TryAdd(loaded, process);
            }
        }
        int next = r.ReadInt32();
        int n = r.ReadInt32();
        var objects = new List<KernelObject>(n);
        var live = new List<GuestThread>();
        var condGiveBack = new List<(GuestThread T, int Mutex, int Count)>();
        var modulesSeen = new HashSet<ModuleObject>();
        var hostKept = new HashSet<GuestThread>();
        List<IServiceThreadOwner> owners = ServiceThreadOwners(emu);
        var libraryRegistrations = new List<(ModuleObject Module, bool[] Registered)>();
        for (int i = 0; i < n; i++)
        {
            string kind = r.ReadStringNotNull();
            int uid = r.ReadInt32();
            string name = r.ReadStringNotNull();
            int owner = r.ReadInt32(), open = r.ReadInt32();
            SnapshotReader b = r.ReadBlock();
            KernelObject o;
            switch (kind)
            {
                case Thread:
                {
                    // a thread goes back to the process that owned it (the kernel process's: states of builds before
                    // it have none)
                    Emulator threadProcess = OwnerProcess(emu, owner);
                    var t = GuestThread.ReadSnapshot(threadProcess, b, out GuestThread.SafeKind k, out int cm, out int cc);
                    if (k == GuestThread.SafeKind.HostBody)
                    {
                        // a module's service thread: the running session's own one carries on under the saved UID
                        GuestThread? host = RunningServiceThread(current, t, hostKept);
                        if (host != null)
                        {
                            t.Dispose();
                            hostKept.Add(host);
                            host.Rekey(uid);
                            o = host;
                            break;
                        }

                        // not running here (made after the moment this session is at): its owner takes the saved record
                        // back once the modules' states are loaded (AdoptServiceThreads), and it starts with the restored
                        // threads
                        unclaimed.Add(t);
                        live.Add(t);
                        o = t;
                        break;
                    }
                    if (k is GuestThread.SafeKind.Parked or GuestThread.SafeKind.Reissue)
                    {
                        live.Add(t);
                    }

                    if (cm != 0)
                    {
                        condGiveBack.Add((t, cm, cc));
                    }

                    o = t;
                    break;
                }
                case Sema:
                {
                    var s = new Semaphore { Name = name };
                    s.Load(b);
                    o = s;
                    break;
                }
                case Evf:
                {
                    var e = new EventFlag { Name = name };
                    e.Load(b);
                    o = e;
                    break;
                }
                case Mtx:
                {
                    var m = new Mutex { Name = name };
                    m.Load(b);
                    o = m;
                    break;
                }
                case Cond:
                {
                    var c = new CondVar { Name = name };
                    c.Load(b);
                    o = c;
                    break;
                }
                case Pipe:
                {
                    var p = new MsgPipe { Name = name };
                    p.Load(b);
                    o = p;
                    break;
                }
                case Rw:
                {
                    var l = new RwLock { Name = name };
                    l.Load(b);
                    o = l;
                    break;
                }
                case Cb:
                {
                    var c = new Callback { Name = name };
                    c.Load(b);
                    o = c;
                    break;
                }
                case Timer:
                {
                    Emulator timerProcess = OwnerProcess(emu, owner);
                    var t = new TimerObject { Name = name, Clock = () => timerProcess.Kernel.ProcessTimeUs };
                    t.Load(b);
                    o = t;
                    break;
                }
                case SEvent:
                {
                    var e = new SimpleEvent { Name = name };
                    e.Load(b);
                    o = e;
                    break;
                }
                case ThEvent:
                {
                    var h = new ThreadEventHandler { Name = name };
                    h.Load(b);
                    o = h;
                    break;
                }
                case Block:
                    o = new MemBlock { Name = name, Address = b.ReadUInt32(), Size = b.ReadUInt32(), Type = b.ReadUInt32(), IsVm = b.ReadBool() };
                    break;
                case Data:
                    o = new KernelData { Name = name, Kind = b.ReadStringNotNull(), Address = b.ReadUInt32(), Size = b.ReadUInt32(), Aux = b.ReadUInt32(), References = b.ReadInt32() };
                    break;
                case Async:
                {
                    var op = new IoAsyncOp
                    { Name = name, Fd = b.ReadInt32(), Result = b.ReadInt64(), Done = true, Cancelled = b.ReadBool(), Pattern = b.ReadUInt32(), UserData = b.ReadUInt64() };
                    if (!b.AtEnd && b.ReadBool())
                    {
                        op.Done = false;
                        op.State = IoAsyncState.InDevice;
                        op.DueTicks = GuestClock.FromMicroseconds(b.ReadInt64());
                        op.Param = b.ReadUInt32();
                    }

                    o = op;
                    break;
                }
                case PluginHook:
                    o = PluginFramework.HookPatch.Load(b, name);
                    break;
                case PluginInjection:
                    o = PluginFramework.Injection.Load(b, name);
                    break;
                case PluginShell:
                    o = PluginFramework.FirmwareUserShell.Load(b, name);
                    break;
                case UltRecord:
                    o = Ult.LoadObject(b, name);
                    break;
                case App when pendingApps != null && pendingApps.Contains(uid):
                    // a launch an application asked for and the shell had not answered: its entry has no process yet
                    // (the appmgr section puts the launch back on it)
                    o = new AppObject(null) { Name = name };
                    break;
                case Process or App:
                    o = current.FirstOrDefault(x => x.Uid == uid && (kind == Process ? x is ProcessObject : x is AppObject))
                        ?? throw new SnapshotException($"the {kind} record 0x{uid:X} differs from this session's");
                    break;
                case Module:
                {
                    string path = b.ReadStringNotNull();
                    uint seg0 = b.ReadUInt32();
                    // found by file and address, not by UID: a session that booted the program directly (or reached
                    // it through a LoadExec at another moment) numbered its objects differently; the module takes
                    // the saved UID, which the game's memory and the HLE state hold
                    ModuleObject mo = current.OfType<ModuleObject>().FirstOrDefault(x => !modulesSeen.Contains(x) && x.Module.Path == path
                        && (x.Module.Segments.TryGetValue(0, out SegmentInfo segmentInfo) ? segmentInfo.Address : 0) == seg0)
                        ?? throw new SnapshotException($"module {StateModuleName(current.OfType<ModuleObject>().Select(x => x.Module).ToList(), name, path, 0)} is not loaded the same way in this session; restart the game and load the state again");
                    modulesSeen.Add(mo);
                    if (!b.AtEnd)
                    {
                        bool[] registered = new bool[b.ReadInt32()];
                        for (int library = 0; library < registered.Length; library++)
                        {
                            registered[library] = b.ReadBool();
                        }

                        if (registered.Length != mo.Module.ExportLibraries.Count)
                        {
                            throw new SnapshotException($"module {Describe(mo.Module)} has {mo.Module.ExportLibraries.Count} export entries here, the state {registered.Length}");
                        }

                        libraryRegistrations.Add((mo, registered));
                    }

                    o = mo;
                    break;
                }
                default:
                    throw new SnapshotException($"unknown kernel object kind {kind}");
            }
            o.Uid = uid;
            o.OwnerPid = owner;
            o.OpenCount = open;
            objects.Add(o);
        }
        // the firmware's own kernel modules this session shows and the state does not have (a state of a build before
        // they were shown, or of a moment before the first other kernel module loaded) are shown again later, as then;
        // any other module loaded here after the save refuses the state (ModuleDifference refused it before anything stopped)
        FirmwareKernelModules? firmware = emu.FirmwareKernelIfShown;
        bool firmwareUnsaved = false;
        foreach (ModuleObject mo in current.OfType<ModuleObject>())
        {
            if (modulesSeen.Contains(mo))
            {
                continue;
            }

            if (firmware != null && firmware.Modules.Contains(mo.Module))
            {
                firmwareUnsaved = true;
                continue;
            }

            throw new SnapshotException($"module {Describe(mo.Module)} was loaded in this session after the state was saved; restart the game and load the state again");
        }

        if (firmwareUnsaved)
        {
            if (firmware!.Modules.Any(module => modulesSeen.Any(seen => ReferenceEquals(seen.Module, module))))
            {
                throw new SnapshotException("the state holds some of the firmware's kernel modules and not others; restart the game and load the state again");
            }
        }

        // the old threads ended; their records and every other old object go (a module may still hold an old thread
        // object, so their CPU state is not freed)
        table.Clear();
        foreach (KernelObject o in objects)
        {
            table.Put(o);
        }

        // the running session's timers that the state does not have stop firing in guest time
        var kept = new HashSet<KernelObject>(objects);
        foreach (KernelObject o in current)
        {
            if (o is TimerObject oldTimer && !kept.Contains(oldTimer))
            {
                oldTimer.Retire();
            }
        }

        // the running session's service threads that the state does not have (made after the save) go: their owners
        // make new ones when they need them, as from the saved moment
        foreach (KernelObject o in current)
        {
            if (o is GuestThread { HostBody: not null, IsLive: true } service && !hostKept.Contains(service)
                && owners.FirstOrDefault(serviceOwner => serviceOwner.ReleaseServiceThread(service)) != null)
            {
                service.RequestStop();
            }
        }

        // the kernel process's record stays (a state saved before the kernel was one process for the whole system has
        // none: its kernel modules were the process's)
        if (emu.Vita.KernelProcess is { } kernelProcess && table.Get<ProcessObject>(KernelSpace.KernelPid) == null)
        {
            emu.Vita.RegisterKernelProcess(kernelProcess);
        }

        table.NextUid = next;
        // the module lists follow the UIDs the modules took: the kernel modules are the kernel process's
        Emulator kernelModules = emu.Vita.KernelProcess ?? emu;
        foreach (Emulator process in moduleProcess.Values.Distinct())
        {
            process.Kernel.Modules.Clear();
        }

        kernelModules.Kernel.Modules.Clear();
        foreach (ModuleObject mo in modulesSeen)
        {
            mo.Module.Uid = mo.Uid;
            Emulator holder = mo.Module.IsKernel ? kernelModules : moduleProcess.GetValueOrDefault(mo.Module) ?? emu;
            holder.Kernel.Modules[mo.Uid] = mo.Module;
        }

        // the library database as saved: the entries registered or released after the modules loaded
        foreach ((ModuleObject mo, bool[] registered) in libraryRegistrations)
        {
            Emulator holder = mo.Module.IsKernel ? kernelModules : moduleProcess.GetValueOrDefault(mo.Module) ?? emu;
            RestoreLibraries(holder.Linker, mo.Module, registered);
        }
        foreach (KernelObject o in objects)
        {
            switch (o)
            {
                case Mutex m:
                    m.Resolve(table);
                    break;
                case CondVar c:
                    c.Resolve(table);
                    break;
                case RwLock l:
                    l.Resolve(table);
                    break;
                case Callback c:
                    c.Resolve(table);
                    break;
                case TimerObject timer:
                    timer.ResolveRegistrations(table);
                    timer.ArmLoaded(); // its armed event fires again in guest time
                    break;
                case EventObject e:
                    e.ResolveRegistrations(table);
                    break;
                case Ult.UltObject ultObject:
                    ultObject.Resolve(table);
                    break;
            }
        }

        foreach ((GuestThread? t, int _, int c) in condGiveBack)
        {
            t._condReissueCount = c;
        }

        if (firmwareUnsaved)
        {
            firmware!.ForgetForState(kernelModules.Linker);
        }

        return live;
    }
}
