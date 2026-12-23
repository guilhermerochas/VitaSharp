using VitaSharp.Core.Firmware;
using VitaSharp.Core.Io;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Loader;
using VitaSharp.Core.Loader.Self;
using VitaSharp.Core.Package;
using VitaSharp.Core.SaveState;
using VitaSharp.Core.Util;

namespace VitaSharp.Core;

/// <summary>
/// The program of a save state brought up without its files (<see cref="SaveStates.BootFromState"/>): the identity the
/// loader gave it and its modules as the state's memory holds them, then nothing runs until the state's threads are
/// loaded. A capture recorded on another computer re-runs this way where the game, its update and the user's plugins
/// are not installed (docs/notes/session-capture.md).
/// </summary>
public sealed partial class Emulator
{
    /// <summary>The program's identity and mounts as <see cref="LoadTitle"/> leaves them, from the state: app0 is the
    /// application's folder of THIS data folder (the guest path the state names; it may not exist here), never a host
    /// path of the computer that saved the state.</summary>
    internal void PrepareStateBoot(StateBootImage image)
    {
        using ProcessScope.Scope scope = ProcessScope.Enter(this);
        _launchParam = null;
        string guest = image.AppGuestPath.Length > 0 ? image.AppGuestPath : FirmwareLayout.Applications.Guest(image.TitleId);
        AppPath = Path.GetFullPath(FirmwareLayout.GuestToHost(Options.FsRoot, guest));
        if (!Directory.Exists(AppPath) && ModelSystemFiles.Holds(Options.FsRoot, AppPath) && Vfs.Resolve(guest) is { } modelFolder)
        {
            AppPath = Path.GetFullPath(modelFolder); // an application only this console model has
        }

        CurrentSelf = image.Self;
        Vfs.ClearApp0Overlays();
        // the game's folder of this data folder when it is installed here; else nothing is made: its files are not found
        Vfs.MountAsIs("app0", AppPath);
        Vfs.OverlayApp0ModelFiles(AppPath);
        ParamSfo = image.ParamSfo.Length > 0 ? new Sfo(image.ParamSfo) : null;
        TitleId = image.TitleId;
        Title = image.Title;
        Vfs.MountOwnSaveData(TitleId);
        Vfs.Mount("addcont0", FirmwareLayout.AddCont.Host(Options.FsRoot, TitleId));
        // the re-run of a capture: the files the recording read go over the title's mounts
        Capture.CapturedFiles.Active?.Apply(this);
        IsSystemProgram = image.IsSystemProgram;
        RunsOnSystemCore = image.RunsOnSystemCore;
        IsShell = image.IsShell;
        if (IsSystemProgram)
        {
            Vita.UseShellDatabase(Options.FsRoot); // as when the program starts; the state's shell has read its list already
        }

        LaunchedTitleId = image.LaunchedTitleId.Length > 0 ? image.LaunchedTitleId : null;
        ProgramAuthorityId = image.AuthorityId;
        Access = ProgramAccess.Of(image.AuthorityId, image.IsSystemProgram, image.RetailApplication);
        try
        {
            Gpu.Backend?.BeginTitle(TitleId);
        }
        catch (Exception e)
        {
            Log.Warn($"GPU backend title setup failed: {e.Message}");
        }

        Log.Info($"Boot from a save state: {TitleId} \"{Title}\" ({image.Modules.Count} modules from the state's memory, app0 at {guest})");
    }

    /// <summary>
    /// The first process of a state booted without its programs takes the pid and application id it had when the state
    /// was saved: the state's memory, kernel objects and the other processes' records name it by them. A new system
    /// gives its first process the same ids whether the session started with the shell or with a game, so this only moves
    /// anything for a state whose first process had others (saved from another process of the system, the shell then
    /// being one of the others). Only before anything is loaded; true when the ids moved.
    /// </summary>
    internal bool TakeStateIds(int pid, int appId)
    {
        if (pid == Pid && appId == AppId)
        {
            return false;
        }

        if (Parent != null || MainModule != null || Running)
        {
            throw new SnapshotException($"the ids of {Describe()} can change only before a state boots into it");
        }

        int oldPid = Pid;
        int oldAppId = AppId;
        Vita.MoveFirstProcess(this, oldPid, oldAppId, pid);
        Pid = pid;
        Vita.MoveFirstApp(this, appId);
        AppId = appId;
        Log.Info($"Boot from a save state: the first process takes the state's ids (pid 0x{oldPid:X} -> 0x{pid:X}, application 0x{oldAppId:X} -> 0x{appId:X})");
        return true;
    }

    /// <summary>
    /// Another process of a state of several processes (an application the shell had opened), brought up as a child of
    /// this one (the process that had started it) without reading its program: it takes the pid and application id it
    /// had (the state's memory and kernel objects name them), its identity, launch flags and mounts from its own boot
    /// image (<see cref="PrepareStateBoot"/>), and its address space; its modules follow once the state's memory is in
    /// place (<see cref="AddModuleFromState"/>). As for the first process, nothing runs: the state's load brings its
    /// threads. The system was told about it when it was created (the shell's events are in the state).
    /// </summary>
    internal Emulator AddProcessFromState(int pid, int appId, StateBootImage image, bool suspended)
    {
        Gpu.SharedByProcesses = true; // GPU scenes are arbitrated between the processes, as after a launch
        var child = new Emulator(this, null, pid, appId)
        {
            _background = image.Background,
            _withoutAppMgrEntry = image.WithoutAppMgrEntry,
            LaunchFlags = image.LaunchFlags,
        };
        _children.Add(child);
        child.Running = true;
        child.PrepareStateBoot(image);
        if (!ReferenceEquals(child.Space, Space))
        {
            child.Space.Label = child.Describe();
        }

        child._announced = true;
        child.Suspended = suspended;
        return child;
    }

    /// <summary>A module of the state, in the process that holds it (a kernel module: the kernel process), rebuilt from
    /// the state's memory (already restored) as the loader had placed it.</summary>
    internal LoadedModule AddModuleFromState(StateBootImage.ModuleEntry entry) =>
        entry.Kernel && !IsKernelProcess ? KernelHost.AddModuleFromState(entry) : RegisterStateModule(entry);

    private LoadedModule RegisterStateModule(StateBootImage.ModuleEntry entry)
    {
        using ProcessScope.Scope processScope = ProcessScope.Enter(this);
        LoadedModule loadedModule;
        using (ProcessScope.Enter(entry.Kernel ? KernelSpace.KernelPid : ProcessScope.CurrentPid))
        {
            loadedModule = ModuleLoader.FromMemory(entry.Path, entry.Segments, entry.SegmentFlags, entry.InfoSegment, entry.ModuleInfoAddress,
                Linker, entry.Kernel, entry.SyscallsForUsers);
            loadedModule.Uid = Kernel.Objects.Register(new ModuleObject(loadedModule));
        }

        loadedModule.ImageHash = entry.ImageHash;
        loadedModule.Started = entry.Started;
        Kernel.Modules[loadedModule.Uid] = loadedModule;
        CheckPendingVariables(loadedModule);
        return loadedModule;
    }

    /// <summary>The process as <see cref="Start"/> leaves it, without starting anything: the state's load brings its
    /// threads.</summary>
    internal void FinishStateBoot(StateBootImage image, LoadedModule main)
    {
        MainModule = main;
        Kernel.ProcessParam = image.ProcessParam != 0 ? image.ProcessParam : Linker.ProcessParam;
        Kernel.TlsInit = image.TlsInit;
        Kernel.TlsInitSize = image.TlsInitSize;
        Kernel.TlsAreaSize = image.TlsAreaSize;
        Running = true;
        if (Parent == null)
        {
            Vita.Power.Start(() => Host.Input, () => Vita.Shell != null);
        }
    }
}
