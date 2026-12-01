using System.Diagnostics;
using VitaSharp.Core.Loader;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.SaveState;

public static partial class SaveStates
{
    /// <summary>The state's <see cref="StateBootImage"/>: how its program and modules were loaded.</summary>
    private const string BootSection = "boot";

    /// <summary>Whether the state in <paramref name="path"/> can be booted without its program's files (it has a boot
    /// section: saved by a build that writes one).</summary>
    public static bool CanBootFromState(string path)
    {
        try
        {
            using FileStream file = File.OpenRead(path);
            using var reader = new SaveStateReader(file);
            while (reader.Next(out string? name, out _))
            {
                if (name == BootSection)
                {
                    return true;
                }
            }
        }
        catch (Exception e) when (e is IOException or SnapshotException or InvalidDataException)
        {
        }

        return false;
    }

    /// <summary>
    /// Brings up, in a new <paramref name="emu"/> (nothing loaded, nothing started), the program the state in
    /// <paramref name="path"/> was saved in, without reading any of its files: the state's memory is put in place and
    /// every module the process and the kernel had loaded (the game's executable and modules, the firmware modules, the
    /// user's kernel plugins) is rebuilt from it in load order (<see cref="ModuleLoader.FromMemory"/>). No thread runs:
    /// <see cref="Load"/> with the same file follows and brings the state's threads, kernel objects and HLE state, as a
    /// load into the running game does. A capture re-runs this way on a computer that has neither the game nor the
    /// plugins (docs/notes/session-capture.md). A state of several processes (the shell and the applications it had
    /// opened) brings each other process up the same way (<see cref="Emulator.AddProcessFromState"/>, from its own boot
    /// section), with the pid and application id it had, before the memory is put back in each process's space.
    /// </summary>
    public static void BootFromState(Emulator emu, string path)
    {
        var sw = Stopwatch.StartNew();
        if (emu.MainModule != null || emu.Running)
        {
            throw new SnapshotException("a state boots only into an emulator with no program loaded");
        }

        SaveStateHeader header;
        var sections = new List<(string Name, byte[] Data)>();
        using (FileStream file = File.OpenRead(path))
        using (var reader = new SaveStateReader(file))
        {
            header = reader.Header;
            while (reader.Next(out string? name, out _))
            {
                sections.Add((name, reader.ReadAll()));
            }
        }

        byte[] boot = sections.FirstOrDefault(s => s.Name == BootSection).Data
            ?? throw new SnapshotException("the state has no boot section (saved by an earlier build): it loads only into the running game");
        var image = StateBootImage.Read(boot);
        (int firstPid, int firstAppId) = FirstProcessIds(sections);
        List<SavedProcess> others = OtherProcesses(sections);
        if (others.FirstOrDefault(other => other.Pid == firstPid || other.AppId == firstAppId) is { } clash)
        {
            throw new SnapshotException($"the state's process {clash.TitleId} (pid 0x{clash.Pid:X}) has the ids of its first process (pid 0x{firstPid:X}, application 0x{firstAppId:X})");
        }

        // the first process has the ids the state names it by (the same a new system gives it, unless the state was
        // saved from another process), before any object of the boot is made
        emu.TakeStateIds(firstPid, firstAppId);
        emu.PrepareStateBoot(image);
        if (SaveStateFile.Incompatibility(header, emu.TitleId) is { } why)
        {
            throw new SaveStateIncompatibleException(why);
        }

        if (image.Modules.Any(m => m.Kernel))
        {
            emu.Vita.KernelProcessFor(emu);
        }

        // the other processes exist before the memory goes back: their blocks are put in their own address spaces
        var processes = new List<(Emulator Process, StateBootImage Image)> { (emu, image) };
        // the objects made from here on (the processes' own, the modules) keep clear of the ids the state gives them
        // (the state's load puts its own object table in place)
        int highest = others.Count == 0 ? 0 : others.Max(other => Math.Max(other.Pid, other.AppId));
        highest = Math.Max(highest, Math.Max(firstPid, firstAppId));
        if (emu.Vita.Objects.NextUid < highest)
        {
            emu.Vita.Objects.NextUid = highest;
        }

        // each one as the child of the process that started it (the first process for a state of a build before the
        // parent was saved): the screen goes back to that parent when it ends, and it ends with it. The process list is in
        // creation order, so a parent comes before its children
        foreach (SavedProcess other in others)
        {
            Emulator parent = ParentOf(processes, other);
            processes.Add((parent.AddProcessFromState(other.Pid, other.AppId, other.Image, other.Suspended), other.Image));
        }

        var mains = new LoadedModule?[processes.Count];
        var shells = new List<LoadedModule>();
        int modules = 0;
        lock (s_gate)
        {
            RestoreMemory(emu, sections);
            for (int index = 0; index < processes.Count; index++)
            {
                (Emulator process, StateBootImage processImage) = processes[index];
                foreach (StateBootImage.ModuleEntry entry in processImage.Modules)
                {
                    LoadedModule module = process.AddModuleFromState(entry);
                    modules++;
                    if (entry.Uid == processImage.MainModuleUid && !entry.Kernel)
                    {
                        mains[index] = module;
                    }

                    if (entry.FirmwareShell)
                    {
                        shells.Add(module);
                    }
                }
            }
        }

        if (shells.Count > 0 && emu.Vita.KernelProcess is { } kernel)
        {
            kernel.FirmwareKernel.AdoptFromState(shells);
        }

        for (int index = 0; index < processes.Count; index++)
        {
            (Emulator process, StateBootImage processImage) = processes[index];
            LoadedModule main = mains[index]
                ?? throw new SnapshotException($"the main module (uid 0x{processImage.MainModuleUid:X}) of {process.Describe()} is not in its module list");
            process.FinishStateBoot(processImage, main);
        }

        SavedProcess? onScreen = others.FirstOrDefault(other => other.Foreground);
        if (onScreen != null)
        {
            emu.Vita.SetForegroundFromState(processes[others.IndexOf(onScreen) + 1].Process);
        }

        Log.Info($"Boot from a save state: {path}: {processes.Count} processes, {modules} modules rebuilt from its memory in {sw.ElapsedMilliseconds} ms (no file of the program read); loading the state");
    }

    /// <summary>
    /// The kernel process of a running system made like the state's, before a load puts the state's memory back: the
    /// kernel and its modules (the firmware kernel modules, the user's kernel plugins) are part of the console the state
    /// holds, not of the session's options. A state saved with the option "Enable Kernel Plugins" on (an Android
    /// capture of God of War Collection) has a kernel process (pid <see cref="Kernel.KernelSpace.KernelPid"/>) that a session
    /// started with it off does not have, and the load was refused ("the process record 0x10005 differs"); the other
    /// way, the session's kernel (and its modules) was not in the state ("loaded in this session after the state was
    /// saved"). Here the kernel process is created when the state has its record and the system has none, and ended,
    /// with its modules, when the state has none (its threads stop with it); the state's kernel modules themselves
    /// follow the memory (<see cref="AddStateKernelModules"/>, from the boot image: a state without one, of an earlier
    /// build, rebuilds none). Returns the state's boot image (null without one).
    /// </summary>
    private static StateBootImage? MatchKernelProcess(Emulator emu, List<(string Name, byte[] Data)> sections)
    {
        if (sections.FirstOrDefault(s => s.Name == ObjectsSection).Data is not { } objects)
        {
            return null;
        }

        bool savedKernel = KernelSnapshot.HasProcessRecord(objects, Kernel.KernelSpace.KernelPid);
        Emulator? kernel = emu.Vita.KernelProcess;
        if (savedKernel && kernel == null)
        {
            emu.Vita.KernelProcessFor(emu);
            Log.Info("Load state: the state has a kernel process and this session none: made here, its modules come from the state");
        }
        else if (!savedKernel && kernel != null)
        {
            // its modules go with it: their records leave the kernel's object table and every process's module list
            foreach (Emulator process in emu.Vita.ProcessesAndKernel)
            {
                foreach (LoadedModule module in process.Kernel.Modules.Values)
                {
                    if (module.IsKernel)
                    {
                        process.Kernel.Modules.TryRemove(module.Uid, out _);
                        process.Kernel.Objects.Remove(module.Uid);
                    }
                }
            }

            emu.Vita.EndKernelProcess();
            Log.Info("Load state: the state has no kernel process and this session one: it ended with its modules");
        }

        return StateBoot(sections);
    }

    /// <summary>The state's boot image (its <c>boot</c> section), null for a state of a build before it.</summary>
    private static StateBootImage? StateBoot(List<(string Name, byte[] Data)> sections)
    {
        byte[]? boot = sections.FirstOrDefault(s => s.Name == BootSection).Data;
        return boot == null ? null : StateBootImage.Read(boot);
    }

    /// <summary>The kernel modules of the state (<paramref name="image"/>) that the running system's kernel process
    /// does not have, rebuilt from the state's memory (already put back) as <see cref="BootFromState"/> does, so that
    /// the load finds them; the firmware kernel modules among them are adopted by the kernel's firmware module
    /// list.</summary>
    private static void AddStateKernelModules(Emulator emu, StateBootImage? image)
    {
        if (image == null || emu.Vita.KernelProcess is not { } kernel)
        {
            return;
        }

        var shells = new List<LoadedModule>();
        int added = 0;
        foreach (StateBootImage.ModuleEntry entry in image.Modules)
        {
            if (!entry.Kernel)
            {
                continue;
            }

            uint segment0 = entry.Segments.TryGetValue(0, out SegmentInfo saved) ? saved.Address : 0;
            bool loaded = kernel.Kernel.Modules.Values.Any(module => module.Path == entry.Path
                && (module.Segments.TryGetValue(0, out SegmentInfo here) ? here.Address : 0) == segment0);
            if (loaded)
            {
                continue;
            }

            LoadedModule module = kernel.AddModuleFromState(entry);
            added++;
            if (entry.FirmwareShell)
            {
                shells.Add(module);
            }
        }

        if (shells.Count > 0)
        {
            kernel.FirmwareKernel.AdoptFromState(shells);
        }

        if (added > 0)
        {
            Log.Info($"Load state: {added} kernel modules rebuilt from the state's memory ({shells.Count} of the firmware)");
        }
    }

    /// <summary>The process already brought up that started <paramref name="other"/>: the first process when the image
    /// names none (or it is the first one) or a process that is not in the state's list.</summary>
    private static Emulator ParentOf(List<(Emulator Process, StateBootImage Image)> processes, SavedProcess other)
    {
        int parentPid = other.Image.ParentPid;
        Emulator first = processes[0].Process;
        if (parentPid == 0 || parentPid == first.Pid)
        {
            return first;
        }

        foreach ((Emulator process, _) in processes)
        {
            if (process.Pid == parentPid)
            {
                return process;
            }
        }

        // started by a process that is not one of the state's (the kernel process): it hangs off the first one
        Log.Warn($"Boot from a save state: {other.TitleId} (pid 0x{other.Pid:X}) was started by process 0x{parentPid:X}, not in the state's process list: it goes under the first process");
        return first;
    }

    /// <summary>The pid and application id of the state's first process (its <c>sys</c> section), checked against the
    /// first entry of its process list when it has one.</summary>
    private static (int Pid, int AppId) FirstProcessIds(List<(string Name, byte[] Data)> sections)
    {
        byte[] system = sections.FirstOrDefault(s => s.Name == SysSection).Data
            ?? throw new SnapshotException($"the save state has no {SysSection} section");
        var sys = new SnapshotReader(system);
        sys.ReadString();
        sys.ReadInt64();
        int pid = sys.ReadInt32();
        int appId = sys.ReadInt32();
        byte[]? list = sections.FirstOrDefault(s => s.Name == ProcessesSection).Data;
        if (list != null)
        {
            var reader = new SnapshotReader(list);
            if (reader.ReadInt32() > 0)
            {
                int listedPid = reader.ReadInt32();
                int listedAppId = reader.ReadInt32();
                if (listedPid != pid || listedAppId != appId)
                {
                    throw new SnapshotException($"the state's first process is 0x{pid:X}/0x{appId:X} and its process list starts with 0x{listedPid:X}/0x{listedAppId:X}");
                }
            }
        }

        return (pid, appId);
    }

    /// <summary>A process of the state besides the first: its ids, its state at the save and its boot image.</summary>
    private sealed record SavedProcess(int Pid, int AppId, string TitleId, bool Suspended, bool Foreground, StateBootImage Image);

    /// <summary>The processes after the first one of the state's process list, each with its boot section; a state of
    /// one process (or without a list) has none. A state of several processes from a build that did not write their
    /// boot sections cannot be brought up without their programs.</summary>
    private static List<SavedProcess> OtherProcesses(List<(string Name, byte[] Data)> sections)
    {
        var others = new List<SavedProcess>();
        byte[]? list = sections.FirstOrDefault(s => s.Name == ProcessesSection).Data;
        if (list == null)
        {
            return others;
        }

        var reader = new SnapshotReader(list);
        int count = reader.ReadInt32();
        for (int index = 0; index < count; index++)
        {
            int pid = reader.ReadInt32();
            int appId = reader.ReadInt32();
            string titleId = reader.ReadStringNotNull();
            bool suspended = reader.ReadBool();
            bool foreground = reader.ReadBool();
            if (index == 0)
            {
                continue;
            }

            byte[] boot = sections.FirstOrDefault(s => s.Name == ProcessPrefix(index) + BootSection).Data
                ?? throw new SnapshotException($"the state's process {titleId} (pid 0x{pid:X}) has no boot section (saved by an earlier build): the state loads only into a system running the same applications");
            others.Add(new SavedProcess(pid, appId, titleId, suspended, foreground, StateBootImage.Read(boot)));
        }

        return others;
    }
}
