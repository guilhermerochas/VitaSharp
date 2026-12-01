using VitaSharp.Core;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Loader;
using VitaSharp.Core.Memory;
using VitaSharp.Core.SaveState;

namespace VitaSharp.Tests;

/// <summary>
/// A "Gravar tudo" state of the whole console (a shell, an application it opened and the kernel process with a kernel
/// plugin) brought up where none of their programs is installed: every process comes back with its modules, threads and
/// memory, and the kernel appmgr's system state with them (the shell's event queue and a launch an application asked
/// for that the shell had not answered: <see cref="VitaSystem.SaveAppMgr"/>). Also the neighbours: a process that ended
/// before the save is not brought back, a process without its boot section is refused with its name, and a state of a
/// build before the appmgr section still opens.
/// </summary>
[Collection("guest")]
public sealed class SaveStateBootAllProcessesTests
{
    private const uint MarkerAddress = SyntheticTitle.Base + 0xF00;
    private const uint PluginLib = 0x0BAD7A63, PluginNid = 0x2468ACE3;

    private readonly GuestMemoryFixture _fixture;

    public SaveStateBootAllProcessesTests(GuestMemoryFixture fixture)
    {
        _fixture = fixture;
        for (uint address = SyntheticTitle.Base; address < SyntheticTitle.Base + 0x0010_0000; address += 0x1000)
        {
            if (fixture.Memory.FindBlock(address) is { } leftover)
            {
                fixture.Memory.Free(leftover.Address);
            }
        }
    }

    private static string[] Modules(Emulator process) =>
        process.Kernel.Modules.Values.OrderBy(m => m.Uid).Select(m => $"{m.Uid:X} {m.Name} {m.Path} {m.Segments[0].Address:X8}").ToArray();

    private static string[] Threads(Emulator process, string prefix) =>
        process.Kernel.Threads.Where(t => t.Name.StartsWith(prefix, StringComparison.Ordinal)).Select(t => $"{t.Uid:X} {t.Name}").OrderBy(n => n, StringComparer.Ordinal).ToArray();

    private static void WriteMarker(Emulator process, uint value)
    {
        using (AddressSpace.Use(process.Space))
        {
            GuestMemory.W32(MarkerAddress, value);
        }
    }

    private static Emulator StartApplication(HleHarness recorded, Emulator parent, string titleId, bool createdByProcessmgr = false)
    {
        using var started = new ManualResetEventSlim();
        Emulator app = parent.SpawnProcess(SyntheticTitle.Install(recorded.Root, titleId), "eboot.bin", [], started: _ => started.Set(),
            createdByProcessmgr: createdByProcessmgr);
        Assert.True(started.Wait(60_000), "the application did not start");
        HleHarness.Until(() => app.MainModule != null && app.Kernel.Threads.Any(), "the application's main thread");
        return app;
    }

    /// <summary>The state in <paramref name="path"/> rewritten without the sections <paramref name="drop"/> names (a
    /// state of an earlier build that did not write them).</summary>
    private static void DropSections(string path, Func<string, bool> drop)
    {
        SaveStateHeader header;
        var sections = new List<(string Name, byte[] Data)>();
        using (FileStream file = File.OpenRead(path))
        using (var reader = new SaveStateReader(file))
        {
            header = reader.Header;
            while (reader.Next(out string name, out _))
            {
                sections.Add((name, reader.ReadAll()));
            }
        }

        Assert.Contains(sections, section => drop(section.Name));
        using FileStream output = File.Create(path);
        using var writer = new SaveStateWriter(output, header);
        foreach ((string name, byte[] data) in sections)
        {
            if (!drop(name))
            {
                writer.Section(name, data);
            }
        }
    }

    private static string NewStatePath() => Path.Combine(Path.GetTempPath(), $"vitasharp-allproc-{Guid.NewGuid():N}.vss");

    /// <summary>The shell, an application and the kernel process with a plugin, with an event queued for the shell and
    /// a launch the application asked for still waiting for the shell's answer, saved together and booted on an empty
    /// data folder with the plugin option off: the three processes come back with the same modules (same UIDs and
    /// addresses), threads and memory, the launch entry is there for the shell's second stage, the queued events are
    /// the saved ones, and every process counts on. Before, the pending launch's application record (an entry without a
    /// process) refused the load ("the App record ... differs") and the queue and the launch were not in the state.</summary>
    [Fact]
    public void TheShellAnApplicationAndTheKernelComeBackWithTheAppMgrsPendingWork()
    {
        string statePath = NewStatePath();
        uint shellCounter, appCounter;
        string[] shellModules, appModules, kernelModules, shellThreads, appThreads;
        int appPid, appAppId, pendingId;
        byte[][] queuedEvents;
        try
        {
            using (var recorded = new HleHarness(_fixture, "allproc-rec", kernelPlugins: true))
            {
                Emulator shell = recorded.Emu;
                shell.LoadTitle(SyntheticTitle.Install(recorded.Root, "VSTS00001"));
                shell.Start();
                var builder = new SceModuleBuilder("AllProcPlugin");
                int returns9 = builder.ReturnConstant(9);
                builder.Export("AllProcPluginLib", PluginLib, 0x0001, (PluginNid, returns9));
                string dir = Path.Combine(recorded.Root, "ur0", "tai");
                Directory.CreateDirectory(dir);
                File.WriteAllBytes(Path.Combine(dir, "allproc.skprx"), builder.Build());
                shell.LoadModule("ur0:tai/allproc.skprx", kernel: true);

                Emulator app = StartApplication(recorded, shell, "VSTS00002");
                shellCounter = SaveStateBootFromStateTests.StartCounter(shell, "VsAllProcShell");
                appCounter = SaveStateBootFromStateTests.StartCounter(app, "VsAllProcApp");
                WriteMarker(shell, 0x5E11_0001);
                WriteMarker(app, 0xA990_0003);
                // the application asks for another title (shell event 6); the shell has not answered when the state is taken
                PendingLaunch pending = shell.Vita.RequestLaunchByName(app, "VSTS00009", "", 0x20000, "psgm:play?titleid=VSTS00009");
                pending.Callback = 0x1234;
                pendingId = pending.App.Uid;
                shell.Vita.PostShellEvent(ShellEvents.ShowLiveArea, app.AppId);
                HleHarness.Until(() => SaveStateBootFromStateTests.Read(shell, shellCounter) > 5 && SaveStateBootFromStateTests.Read(app, appCounter) > 5,
                    "the first counts of both processes");
                SaveStates.Save(shell, statePath, timeoutMs: 60_000);
                appPid = app.Pid;
                appAppId = app.AppId;
                shellModules = Modules(shell);
                appModules = Modules(app);
                kernelModules = Modules(Assert.IsType<Emulator>(shell.Vita.KernelProcess));
                shellThreads = Threads(shell, "VsAllProc");
                appThreads = Threads(app, "VsAllProc");
                var events = new List<byte[]>();
                while (shell.Vita.TakeShellEvent() is { } shellEvent)
                {
                    events.Add(shellEvent);
                }

                queuedEvents = [.. events];
                app.Stop();
                shell.Stop();
            }

            using var analyst = new HleHarness(_fixture, "allproc-run", kernelPlugins: false);
            Emulator again = analyst.Emu;
            Assert.False(Directory.Exists(Path.Combine(analyst.Root, "ux0", "app", "VSTS00001")));
            Assert.False(Directory.Exists(Path.Combine(analyst.Root, "ux0", "app", "VSTS00002")));
            SaveStates.BootFromState(again, statePath);
            SaveStates.Load(again, statePath);

            Emulator restoredApp = Assert.Single(again.Vita.Processes, p => !ReferenceEquals(p, again));
            Emulator kernel = Assert.IsType<Emulator>(again.Vita.KernelProcess);
            Assert.Equal(appPid, restoredApp.Pid);
            Assert.Equal(appAppId, restoredApp.AppId);
            Assert.Equal(shellModules, Modules(again));
            Assert.Equal(appModules, Modules(restoredApp));
            Assert.Equal(kernelModules, Modules(kernel));
            Assert.True(kernel.Linker.TryGetFunctionExport(PluginLib, PluginNid, out _), "the plugin's export is in the kernel's library database");
            Assert.Equal(shellThreads, Threads(again, "VsAllProc"));
            Assert.Equal(appThreads, Threads(restoredApp, "VsAllProc"));
            Assert.Equal(0x5E11_0001u, SaveStateBootFromStateTests.Read(again, MarkerAddress));
            Assert.Equal(0xA990_0003u, SaveStateBootFromStateTests.Read(restoredApp, MarkerAddress));

            // the launch waits for the shell's second stage as when saved: an entry without a process
            PendingLaunch restored = Assert.IsType<PendingLaunch>(again.Vita.GetPendingLaunch(pendingId));
            Assert.Equal("VSTS00009", restored.TitleId);
            Assert.Equal(0x20000, restored.Flags);
            Assert.Equal("psgm:play?titleid=VSTS00009", restored.Param);
            Assert.Equal(0x1234, restored.Callback);
            Assert.Null(again.Vita.ByAppId(pendingId));
            Assert.Same(restored.App, again.Kernel.Objects.Get<AppObject>(pendingId));
            Assert.Equal(queuedEvents.Length, again.Vita.ShellEventCount);
            foreach (byte[] queued in queuedEvents)
            {
                Assert.Equal(queued, again.Vita.TakeShellEvent());
            }

            uint shellLoaded = SaveStateBootFromStateTests.Read(again, shellCounter);
            uint appLoaded = SaveStateBootFromStateTests.Read(restoredApp, appCounter);
            HleHarness.Until(() => SaveStateBootFromStateTests.Read(again, shellCounter) > shellLoaded + 5
                && SaveStateBootFromStateTests.Read(restoredApp, appCounter) > appLoaded + 5, "counts of both processes after the boot");
            restoredApp.Stop();
            again.Stop();
        }
        finally
        {
            File.Delete(statePath);
        }
    }

    /// <summary>
    /// The shell (declared: sceAppMgrDeclareShellProcess2), an application it opened and a process that application
    /// started itself (a service with the launch flag 0x200000, in front, as the Browser's web engine) and a process a
    /// kernel caller made without an SceAppMgr entry, booted without their programs: the shell is the shell again
    /// (its events go to it), the process in front is the same, every process keeps the parent that started it (when it
    /// ends, the screen goes back to that parent, as SceAppMgr gives it back to the caller) and its launch flags (the
    /// status the shell reads, +0x74), and a new application of the name of the process without an entry does not replace
    /// it (SceAppMgr replaces only its own entries). Before, every
    /// other process came back as a child of the first one with no launch flags and an SceAppMgr entry: when the
    /// service ended the shell took the screen instead of the application, and the process without an entry was destroyed.
    /// </summary>
    [Fact]
    public void TheShellGetsTheApplicationsEventsAndEachProcessKeepsItsParentAndLaunchFlags()
    {
        const int ServiceFlags = 0x600000;
        string statePath = NewStatePath();
        int appPid, servicePid, hiddenPid;
        try
        {
            using (var recorded = new HleHarness(_fixture, "allproc-shellrec"))
            {
                Emulator shell = recorded.Emu;
                shell.LoadTitle(SyntheticTitle.Install(recorded.Root, "VSTS00001"));
                shell.IsShell = true;
                shell.Start();
                Emulator app = StartApplication(recorded, shell, "VSTS00002");
                Emulator service = StartApplication(recorded, app, "VSTS00003");
                service.LaunchFlags = ServiceFlags;
                Emulator hidden = StartApplication(recorded, shell, "VSTS00004", createdByProcessmgr: true);
                shell.Vita.SetForeground(service);
                appPid = app.Pid;
                servicePid = service.Pid;
                hiddenPid = hidden.Pid;
                SaveStates.Save(shell, statePath, timeoutMs: 60_000);
                shell.Stop();
            }

            using var analyst = new HleHarness(_fixture, "allproc-shellrun");
            Emulator again = analyst.Emu;
            SaveStates.BootFromState(again, statePath);
            SaveStates.Load(again, statePath);
            Emulator restoredApp = Assert.IsType<Emulator>(again.Vita.ByPid(appPid));
            Emulator restoredService = Assert.IsType<Emulator>(again.Vita.ByPid(servicePid));
            Emulator restoredHidden = Assert.IsType<Emulator>(again.Vita.ByPid(hiddenPid));

            Assert.True(again.IsShell, "the first process is the shell again");
            Assert.Same(again, again.Vita.Shell);
            Assert.Same(restoredService, again.Vita.Foreground);
            Assert.Same(again, restoredApp.Parent);
            Assert.Same(restoredApp, restoredService.Parent);
            Assert.Equal(ServiceFlags, restoredService.LaunchFlags);
            Assert.Equal(0, restoredApp.LaunchFlags);

            // the process a kernel caller made has no SceAppMgr entry: a new application of its name does not replace it
            Emulator sameName = StartApplication(analyst, again, "VSTS00004");
            Assert.True(restoredHidden.Running, "the process without an SceAppMgr entry was replaced by an application of its name");
            Assert.Same(restoredHidden, again.Vita.ByPid(hiddenPid));
            sameName.Terminate("ended by the test");
            HleHarness.Until(() => again.Vita.ByPid(sameName.Pid) == null, "the new application's release");
            again.Vita.SetForeground(restoredService);
            while (again.Vita.TakeShellEvent() != null)
            {
            }


            // the service ends: the screen goes back to the application that started it, and the shell is told
            restoredService.Terminate("ended by the test");
            Assert.Same(restoredApp, again.Vita.Foreground);
            HleHarness.Until(() => again.Vita.ByPid(servicePid) == null, "the service's release");
            var types = new List<int>();
            while (again.Vita.TakeShellEvent() is { } shellEvent)
            {
                Assert.Equal(servicePid, BitConverter.ToInt32(shellEvent, 4));
                types.Add(BitConverter.ToInt32(shellEvent, 0));
            }

            Assert.Equal([ShellEvents.AppTerminating, ShellEvents.AppEnded], types);

            // the PS button with the application in front: the shell is asked for that application's LiveArea
            again.Vita.OnPsButton();
            byte[] liveArea = Assert.IsType<byte[]>(again.Vita.TakeShellEvent());
            Assert.Equal(ShellEvents.ShowLiveArea, BitConverter.ToInt32(liveArea, 0));
            Assert.Equal(restoredApp.AppId, BitConverter.ToInt32(liveArea, 4));
            again.Stop();
        }
        finally
        {
            File.Delete(statePath);
        }
    }

    /// <summary>An application that ended before the save is not in the state: the boot brings up the shell alone, and
    /// the load runs it on.</summary>
    [Fact]
    public void AnApplicationThatEndedBeforeTheSaveIsNotBroughtBack()
    {
        string statePath = NewStatePath();
        try
        {
            uint counter;
            using (var recorded = new HleHarness(_fixture, "allproc-endrec"))
            {
                Emulator shell = recorded.Emu;
                shell.LoadTitle(SyntheticTitle.Install(recorded.Root, "VSTS00001"));
                shell.Start();
                Emulator app = StartApplication(recorded, shell, "VSTS00002");
                int appPid = app.Pid;
                // the application ends (its exit: the process is released), Stop only halts its threads
                app.Terminate("ended by the test");
                HleHarness.Until(() => shell.Vita.ByPid(appPid) == null, "the application's release");
                counter = SaveStateBootFromStateTests.StartCounter(shell, "VsAllProcAlone");
                HleHarness.Until(() => SaveStateBootFromStateTests.Read(shell, counter) > 5, "the first counts");
                SaveStates.Save(shell, statePath, timeoutMs: 60_000);
                shell.Stop();
            }

            using var analyst = new HleHarness(_fixture, "allproc-endrun");
            Emulator again = analyst.Emu;
            SaveStates.BootFromState(again, statePath);
            Assert.Single(again.Vita.Processes);
            SaveStates.Load(again, statePath);
            uint loaded = SaveStateBootFromStateTests.Read(again, counter);
            HleHarness.Until(() => SaveStateBootFromStateTests.Read(again, counter) > loaded + 5, "counts after the boot");
            again.Stop();
        }
        finally
        {
            File.Delete(statePath);
        }
    }

    /// <summary>A process of the state without its boot section (a build before those sections) cannot be brought up
    /// without its program: the boot refuses before anything is made, naming the process, and the emulator stays
    /// empty.</summary>
    [Fact]
    public void AProcessWithoutItsBootSectionIsRefusedWithItsName()
    {
        string statePath = NewStatePath();
        try
        {
            using (var recorded = new HleHarness(_fixture, "allproc-nobootrec"))
            {
                Emulator shell = recorded.Emu;
                shell.LoadTitle(SyntheticTitle.Install(recorded.Root, "VSTS00001"));
                shell.Start();
                Emulator app = StartApplication(recorded, shell, "VSTS00002");
                SaveStates.Save(shell, statePath, timeoutMs: 60_000);
                app.Stop();
                shell.Stop();
            }

            DropSections(statePath, name => name == "process1/boot");
            using var analyst = new HleHarness(_fixture, "allproc-nobootrun");
            SnapshotException refused = Assert.ThrowsAny<SnapshotException>(() => SaveStates.BootFromState(analyst.Emu, statePath));
            Assert.Contains("VSTS00002", refused.Message);
            Assert.Contains("no boot section", refused.Message);
            Assert.Null(analyst.Emu.MainModule);
            Assert.Single(analyst.Emu.Vita.Processes);
        }
        finally
        {
            File.Delete(statePath);
        }
    }

    /// <summary>A state of one process from a build before the appmgr section boots and loads as before, and keeps the
    /// running system's appmgr state.</summary>
    [Fact]
    public void AStateWithoutTheAppMgrSectionStillOpens()
    {
        string statePath = NewStatePath();
        try
        {
            uint counter;
            using (var recorded = new HleHarness(_fixture, "allproc-oldrec"))
            {
                Emulator emu = recorded.Emu;
                emu.LoadTitle(SyntheticTitle.Install(recorded.Root, "VSTS00001"));
                emu.Start();
                counter = SaveStateBootFromStateTests.StartCounter(emu, "VsAllProcOld");
                HleHarness.Until(() => SaveStateBootFromStateTests.Read(emu, counter) > 5, "the first counts");
                SaveStates.Save(emu, statePath, timeoutMs: 60_000);
                emu.Stop();
            }

            DropSections(statePath, name => name == "appmgr");
            using var analyst = new HleHarness(_fixture, "allproc-oldrun");
            Emulator again = analyst.Emu;
            SaveStates.BootFromState(again, statePath);
            again.Vita.PostShellEvent(ShellEvents.ShowLiveArea, again.AppId);
            SaveStates.Load(again, statePath);
            Assert.Equal(1, again.Vita.ShellEventCount);
            uint loaded = SaveStateBootFromStateTests.Read(again, counter);
            HleHarness.Until(() => SaveStateBootFromStateTests.Read(again, counter) > loaded + 5, "counts after the boot");
            again.Stop();
        }
        finally
        {
            File.Delete(statePath);
        }
    }
}
