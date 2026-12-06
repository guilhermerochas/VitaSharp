using System.Reflection;
using VitaSharp.Core;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using VitaSharp.Core.SaveState;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// Who answers a program's Near calls (FW 3.74): libSceNearUtil (sysmodule 0x2B) asks the shell for "nearutil:", the
/// shell starts the background application NPXS10032, and the module talks to its IPMI service "NearUtilService". With
/// the shell and that service running the program loads the firmware's client and the service answers; else the HLE stands
/// in for both (<see cref="NearHleTests"/>), unchanged. The firmware's client is only used when the service's server
/// already runs in another live process: otherwise it would wait up to 45 s for a service that may not start here, so
/// the HLE answers then too, also with the shell up. libipmi's client (libshellsvc 3.74) waits for a reply in 500 ms
/// timed waits and, after each timeout, checks the server is still there: the creator of "&lt;service&gt;ServerMP" is
/// still the process it connected to and that process did not crash. When NPXS10032 ends in the middle of a request,
/// that check is what lets the program's call return instead of waiting forever.
/// </summary>
[Collection("guest")]
public sealed class NearServiceTests : IDisposable
{
    private const uint NearUtilSysmodule = 0x2B;
    private const int SysmoduleFatal = unchecked((int)0x805A10FF);
    private const int ServicePid = 0x10077;

    private readonly HleHarness _harness;
    private Emulator? _shell;

    public NearServiceTests(GuestMemoryFixture fixture) => _harness = new HleHarness(fixture, "nearsvc");

    public void Dispose()
    {
        _shell?.Dispose();
        _harness.Dispose();
    }

    private SystemMisc Sysmodule => _harness.Module<SystemMisc>();

    private ThreadMgr Threads => _harness.Module<ThreadMgr>();

    /// <summary>A shell process next to the harness program (the program is then an application it runs).</summary>
    private void StartShell(bool up = true)
    {
        ConstructorInfo constructor = typeof(Emulator).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)
            .Single(c => c.GetParameters().Length == 2 && c.GetParameters()[0].ParameterType == typeof(Emulator));
        _shell = (Emulator)constructor.Invoke([_harness.Emu, null]);
        _shell.IsShell = true;
        _shell.IsSystemProgram = true;
        if (up)
        {
            _harness.Emu.Vita.MarkShellUp();
        }
    }

    /// <summary>A file at the firmware client's place that is not a module: loading it fails, so the result tells
    /// whether the sysmodule tried the firmware's client.</summary>
    private void PutUnloadableFirmwareClient()
    {
        string folder = Path.Combine(_harness.Root, "vs0", "sys", "external");
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "libSceNearUtil.suprx"), [0x4E, 0x4F, 0x54, 0x41, 0x4D, 0x4F, 0x44]);
    }

    private int LoadNearSysmodule()
    {
        int result = 0;
        _harness.OnGuest(_ => result = HleHarness.Call(Sysmodule, "sceSysmoduleLoadModule", NearUtilSysmodule));
        return result;
    }

    /// <summary>Initialize, then the neighbour count, through the HLE: both 0, answered at once.</summary>
    private NearUtil InitializeThroughTheHle()
    {
        NearUtil near = _harness.Module<NearUtil>();
        uint commId = _harness.Str("NPWR01234_00"), memory = _harness.Alloc(8), count = _harness.Word(5);
        GuestMemory.W32(memory, 0x81000000);
        GuestMemory.W32(memory + 4, 0x40000);
        Assert.Equal(0, HleHarness.Call(near, "sceNearInitialize", commId, memory, 1u));
        Assert.Equal(0, HleHarness.Call(near, "sceNearGetNeighbors", count, _harness.Word(_harness.Alloc(0x100))));
        Assert.Equal(0u, GuestMemory.R32(count));
        return near;
    }

    [Fact]
    public void WithTheShellUpButNoServiceTheHleAnswersAtOnce()
    {
        // (a) a game started from the shell before NPXS10032 runs: the firmware's client would wait up to 45 s for it
        StartShell();
        PutUnloadableFirmwareClient();
        Assert.Null(Sysmodule.ShellServiceClient(NearUtilSysmodule));
        Assert.Equal(0, LoadNearSysmodule());
        NearUtil near = InitializeThroughTheHle();
        string line = near.CaptureLine()!;
        Assert.StartsWith("near: answered by the HLE", line);
        Assert.EndsWith("route: shell up but NearUtilServiceServerMP not running at the sysmodule load, HLE", line);
    }

    [Fact]
    public void WithTheShellAndTheServiceRunningTheProgramLoadsTheFirmwareClient()
    {
        // (b) the service's server runs in another live process: the firmware's client is what the sysmodule loads
        // (this one is not a module, so the load fails)
        StartShell();
        PutUnloadableFirmwareClient();
        ServiceUp(_shell!.Pid);
        Assert.Equal("libSceNearUtil", Sysmodule.ShellServiceClient(NearUtilSysmodule));
        Assert.Equal(SysmoduleFatal, LoadNearSysmodule());
        Assert.Equal(SystemMisc.ShellServiceRouteKind.Firmware, Sysmodule.ShellServiceRoute(NearUtilSysmodule));
    }

    [Fact]
    public void AServerPipeOfAProcessThatIsGoneOrOfTheProgramItselfIsNotAService()
    {
        StartShell();
        ServiceUp(ServicePid); // no such process
        Assert.Null(Sysmodule.ShellServiceClient(NearUtilSysmodule));
        _harness.Emu.Vita.Objects.RemoveOwnedBy(ServicePid);
        ServiceUp(_harness.Emu.Pid); // the program's own pipe
        Assert.Null(Sysmodule.ShellServiceClient(NearUtilSysmodule));
    }

    [Fact]
    public void TheServiceEndingAfterTheLoadEndsTheClientsWaitByTheLibipmiRule()
    {
        // (c) loaded while the service ran; NPXS10032 ends with a request pending: the client's next check after a
        // 500 ms timeout finds the server gone and the call returns, without the 45 s of the connection attempts
        StartShell();
        MsgPipe server = ServiceUp(_shell!.Pid);
        Assert.Equal("libSceNearUtil", Sysmodule.ShellServiceClient(NearUtilSysmodule));
        uint name = _harness.Str(NearUtil.ServicePipe);
        int handle = HleHarness.Call(Threads, "sceKernelOpenMsgPipe", name);
        int connectedPid = HleHarness.Call(Threads, "sceKernelGetMsgPipeCreatorId", name);
        Assert.Equal(_shell.Pid, connectedPid);
        Assert.True(ServerStillThere(name, connectedPid));
        _harness.Emu.Vita.Objects.RemoveOwnedBy(_shell.Pid);
        Assert.False(ServerStillThere(name, connectedPid));
        uint buffer = _harness.Alloc(16), result = _harness.Alloc(4);
        Assert.Equal(SceError.MPP_DELETED, server.Receive(buffer, 16, MsgPipe.WaitAsap, new Ptr<uint>(result), default, false));
        Assert.Equal(SceError.OK, HleHarness.Call(Threads, "sceKernelCloseMsgPipe", handle));
        // a later load finds no service and stays on the HLE
        Assert.Null(Sysmodule.ShellServiceClient(NearUtilSysmodule));
    }

    /// <summary>
    /// The shell's side of a launch request, as the 3.74 shell reads them (sceAppMgrReceiveShellEvent, event 6): every
    /// request is taken, its URI kept, and for "nearutil:" the background application starts its service (here: the
    /// shell's process creates the server pipe). Stops at <see cref="Dispose"/>.
    /// </summary>
    private sealed class ShellAnsweringRequests : IDisposable
    {
        private const int LaunchRequestEvent = 6;
        private readonly NearServiceTests _owner;
        private readonly bool _startsTheService;
        private readonly Thread _thread;
        private volatile bool _stop;

        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Uris = new();

        public ShellAnsweringRequests(NearServiceTests owner, bool startsTheService)
        {
            _owner = owner;
            _startsTheService = startsTheService;
            _thread = new Thread(Run) { IsBackground = true, Name = "test shell" };
            _thread.Start();
        }

        private void Run()
        {
            VitaSystem vita = _owner._harness.Emu.Vita;
            while (!_stop)
            {
                byte[]? shellEvent = vita.TakeShellEvent();
                if (shellEvent == null)
                {
                    Thread.Sleep(1); // polls like the shell's event loop; no result depends on how long
                    continue;
                }

                if (BitConverter.ToInt32(shellEvent, 0) != LaunchRequestEvent)
                {
                    continue;
                }

                PendingLaunch? request = vita.TakePendingLaunch(BitConverter.ToInt32(shellEvent, 4));
                if (request?.Param is not { } uri)
                {
                    continue;
                }

                Uris.Enqueue(uri);
                if (_startsTheService && uri == "nearutil:")
                {
                    _owner.ServiceUp(_owner._shell!.Pid);
                }
            }
        }

        public void Dispose()
        {
            _stop = true;
            _thread.Join();
        }
    }

    [Fact]
    public void WithTheShellUpTheLoadAsksNearutilAndTakesTheFirmwareWhenTheServiceComesUp()
    {
        // a game started from the shell before NPXS10032 runs: on the Vita libSceNearUtil asks the shell for "nearutil:"
        // (as a program asks for "avmedia_service:"), the shell starts NPXS10032 in the background and its service answers
        StartShell();
        PutUnloadableFirmwareClient();
        Sysmodule.ShellServiceStartTimeoutMs = 120_000; // only a bound: the test shell answers as soon as it reads the request
        using (var shell = new ShellAnsweringRequests(this, startsTheService: true))
        {
            // the firmware's client is what the sysmodule loads once the service is up (this one is not a module)
            Assert.Equal(SysmoduleFatal, LoadNearSysmodule());
            Assert.Equal(["nearutil:"], shell.Uris.ToArray());
        }

        Assert.Equal(SystemMisc.ShellServiceRouteKind.Firmware, Sysmodule.ShellServiceRoute(NearUtilSysmodule));
        SystemMisc.ShellServiceRequest request = Sysmodule.ShellServiceRequestOf(NearUtilSysmodule)!.Value;
        Assert.Equal("nearutil:", request.Uri);
        Assert.True(request.ServiceCameUp);
    }

    [Fact]
    public void AServiceThatDoesNotComeUpInTimeLeavesTheHleAndTheCaptureSaysSo()
    {
        // the shell takes the request but nothing starts the service: after the bound the HLE answers, not the 45 s of
        // the firmware client's connection attempts
        StartShell();
        PutUnloadableFirmwareClient();
        Sysmodule.ShellServiceStartTimeoutMs = 50;
        using (var shell = new ShellAnsweringRequests(this, startsTheService: false))
        {
            Assert.Equal(0, LoadNearSysmodule());
            NearUtil near = InitializeThroughTheHle();
            string line = near.CaptureLine()!;
            Assert.StartsWith("near: answered by the HLE", line);
            Assert.Contains("; nearutil: asked the shell, NearUtilServiceServerMP not up after 50 ms;", line);
            Assert.EndsWith("route: shell up but NearUtilServiceServerMP not running at the sysmodule load, HLE", line);
        }

        Assert.Equal(SystemMisc.ShellServiceRouteKind.HleServiceNotRunning, Sysmodule.ShellServiceRoute(NearUtilSysmodule));
        Assert.False(Sysmodule.ShellServiceRequestOf(NearUtilSysmodule)!.Value.ServiceCameUp);
    }

    [Fact]
    public void TheCaptureOfTheFirmwareRouteSaysTheServiceWasAskedForAndHowLongItTook()
    {
        StartShell();
        PutUnloadableFirmwareClient();
        Sysmodule.ShellServiceStartTimeoutMs = 120_000;
        using (new ShellAnsweringRequests(this, startsTheService: true))
        {
            Assert.Equal(SysmoduleFatal, LoadNearSysmodule());
        }

        NearUtil near = _harness.Module<NearUtil>();
        var client = new Core.Loader.LoadedModule { Name = "SceNearUtil", Path = "vs0:sys/external/libSceNearUtil.suprx" };
        _harness.Emu.Kernel.Modules[0x7FF0] = client;
        try
        {
            string line = near.CaptureLine()!;
            Assert.StartsWith("near: answered by the firmware", line);
            Assert.Matches(@"; nearutil: asked the shell, NearUtilServiceServerMP up in \d+ ms; route: shell and NearUtilServiceServerMP up at the sysmodule load, firmware$", line);
        }
        finally
        {
            _harness.Emu.Kernel.Modules.TryRemove(0x7FF0, out _);
        }
    }

    [Fact]
    public void NoUriIsAskedWithoutAShellBeforeTheShellIsUpOrWithTheServiceRunning()
    {
        // without a shell
        Sysmodule.ShellServiceStartTimeoutMs = 120_000;
        Assert.Equal(0, LoadNearSysmodule());
        Assert.Equal(0, _harness.Emu.Vita.ShellEventCount);
        Assert.Null(Sysmodule.ShellServiceRequestOf(NearUtilSysmodule));
        Assert.Equal(0, HleHarness.Call(Sysmodule, "sceSysmoduleUnloadModule", NearUtilSysmodule));

        // a shell still booting: event 6 before its first service crashes its handler
        StartShell(up: false);
        Assert.Equal(0, LoadNearSysmodule());
        Assert.Equal(0, _harness.Emu.Vita.ShellEventCount);
        Assert.Null(Sysmodule.ShellServiceRequestOf(NearUtilSysmodule));
        Assert.Equal(0, HleHarness.Call(Sysmodule, "sceSysmoduleUnloadModule", NearUtilSysmodule));

        // the service already runs: nothing to ask for
        _harness.Emu.Vita.MarkShellUp();
        PutUnloadableFirmwareClient();
        ServiceUp(_shell!.Pid);
        Assert.Equal(SysmoduleFatal, LoadNearSysmodule());
        Assert.Equal(0, _harness.Emu.Vita.ShellEventCount);
        Assert.Null(Sysmodule.ShellServiceRequestOf(NearUtilSysmodule));
    }

    [Fact]
    public void WithoutAShellTheHleAnswersAsBefore()
    {
        PutUnloadableFirmwareClient();
        Assert.Null(Sysmodule.ShellServiceClient(NearUtilSysmodule));
        Assert.Equal(0, LoadNearSysmodule());
        NearUtil near = InitializeThroughTheHle();
        string line = near.CaptureLine()!;
        Assert.StartsWith("near: answered by the HLE", line);
        Assert.EndsWith("route: no shell, HLE", line);
    }

    /// <summary>
    /// Saves the sysmodule's state with the layout table a build of this day keeps, or (<paramref name="beforeTheRoutes"/>)
    /// as a build before the routes were kept wrote it: its SystemMisc has no <c>_shellServiceRoutes</c> (the saved
    /// field is given another name, which this build drops).
    /// </summary>
    private (byte[] Data, Dictionary<string, SnapshotLayout> Layouts) SaveSysmoduleState(bool beforeTheRoutes)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        var writer = new SnapshotWriter { UsedLayouts = used };
        ((ISnapshotState)Sysmodule).SaveState(writer);
        var table = new SnapshotWriter();
        table.Write(used.Count);
        foreach (string key in used)
        {
            SnapshotLayout layout = SnapshotLayouts.Current(key)!;
            if (beforeTheRoutes && key == typeof(SystemMisc).FullName)
            {
                SnapshotField[] fields = Array.ConvertAll(layout.Fields, field => field.Name == "_shellServiceRoutes" ? field with { Name = "_notInThisBuild" } : field);
                Assert.Contains(fields, field => field.Name == "_notInThisBuild");
                layout = layout with { Fields = fields };
            }

            layout.Write(table);
        }

        return (writer.Data.ToArray(), SnapshotLayouts.Read(new SnapshotReader(table.Data.ToArray())));
    }

    [Fact]
    public void AStateOfABuildBeforeTheRoutesLoadsAndTheCaptureSaysItsHleAnswered()
    {
        // SaveStateLegacyTests refused every older build for SystemMisc._shellServiceRoutes without [SnapshotMissing]
        Assert.Equal(0, LoadNearSysmodule());
        NearUtil near = InitializeThroughTheHle();
        (byte[] data, Dictionary<string, SnapshotLayout> layouts) = SaveSysmoduleState(beforeTheRoutes: true);
        Assert.Null(SnapshotLayouts.Incompatibility(layouts));
        ((ISnapshotState)Sysmodule).LoadState(new SnapshotReader(data) { Layouts = layouts });
        // the declared value (no route kept), with the sysmodule loaded: that build's HLE answered the load
        Assert.Equal(SystemMisc.ShellServiceRouteKind.HleOlderState, Sysmodule.ShellServiceRoute(NearUtilSysmodule));
        Assert.EndsWith("route: sysmodule 0x2B loaded in a save state of an older build (no route kept), HLE", near.CaptureLine()!);
        // a sysmodule that is no shell service, or one not loaded, has no route
        Assert.Equal(SystemMisc.ShellServiceRouteKind.NotLoaded, Sysmodule.ShellServiceRoute(0x14));
    }

    [Fact]
    public void AStateOfThisBuildKeepsTheRouteOfTheLoad()
    {
        Assert.Equal(0, LoadNearSysmodule());
        (byte[] data, Dictionary<string, SnapshotLayout> layouts) = SaveSysmoduleState(beforeTheRoutes: false);
        ((ISnapshotState)Sysmodule).LoadState(new SnapshotReader(data) { Layouts = layouts });
        Assert.Equal(SystemMisc.ShellServiceRouteKind.HleWithoutShell, Sysmodule.ShellServiceRoute(NearUtilSysmodule));
    }

    [Fact]
    public void ANearSysmoduleNeverLoadedHasNoRoute()
    {
        Assert.Equal(SystemMisc.ShellServiceRouteKind.NotLoaded, Sysmodule.ShellServiceRoute(NearUtilSysmodule));
    }

    [Fact]
    public void AShellStillBootingLeavesTheHleAnswering()
    {
        // event 6 before the shell's first service crashes its handler: no request reaches it before then
        StartShell(up: false);
        Assert.Null(Sysmodule.ShellServiceClient(NearUtilSysmodule));
    }

    [Fact]
    public void TheShellItselfKeepsTheHle()
    {
        StartShell();
        ServiceUp(_harness.Emu.Pid);
        Assert.Null(_shell!.Hle.Modules.OfType<SystemMisc>().Single().ShellServiceClient(NearUtilSysmodule));
    }

    [Fact]
    public void OtherSysmodulesKeepTheirRules()
    {
        StartShell();
        ServiceUp(_shell!.Pid);
        foreach (uint id in new uint[] { 0x14, 0x25, 0x29, 0x4A })
        {
            Assert.Null(Sysmodule.ShellServiceClient(id));
        }
    }

    /// <summary>NPXS10032's server pipe, created by its process.</summary>
    private MsgPipe ServiceUp(int pid = ServicePid)
    {
        var pipe = new MsgPipe { Name = NearUtil.ServicePipe, BufferSize = 0x1000 };
        _harness.Emu.Vita.Objects.Register(pipe);
        pipe.OwnerPid = pid;
        return pipe;
    }

    /// <summary>libipmi's check after a timed-out wait for the reply: the server pipe's creator is still the process
    /// it connected to, and that process did not crash.</summary>
    private bool ServerStillThere(uint name, int connectedPid)
    {
        int creator = HleHarness.Call(Threads, "sceKernelGetMsgPipeCreatorId", name);
        int crashed = HleHarness.Call(_harness.Module<AppMgr>(), "sceAppMgrIsPidShellAndCrashed", connectedPid);
        return creator == connectedPid && crashed == 0;
    }

    [Fact]
    public void TheServiceClosedInTheMiddleOfARequestEndsTheClientsWait()
    {
        MsgPipe server = ServiceUp();
        uint name = _harness.Str(NearUtil.ServicePipe);
        // the client connects: it opens the server pipe and keeps its creator
        int handle = HleHarness.Call(Threads, "sceKernelOpenMsgPipe", name);
        Assert.True(handle > 0);
        int connectedPid = HleHarness.Call(Threads, "sceKernelGetMsgPipeCreatorId", name);
        Assert.Equal(ServicePid, connectedPid);
        // the request is sent; the reply has not come, the wait times out and the server is still there
        Assert.True(ServerStillThere(name, connectedPid));
        // NPXS10032 ends with the request pending: its objects go with it
        _harness.Emu.Vita.Objects.RemoveOwnedBy(ServicePid);
        // the next check finds the server gone, so the client's call returns instead of waiting again
        Assert.False(ServerStillThere(name, connectedPid));
        // the client's handle stays valid and reports the deletion until it is closed
        uint buffer = _harness.Alloc(16), result = _harness.Alloc(4);
        Assert.Equal(SceError.MPP_DELETED, server.Receive(buffer, 16, MsgPipe.WaitAsap, new Ptr<uint>(result), default, false));
        Assert.Equal(SceError.OK, HleHarness.Call(Threads, "sceKernelCloseMsgPipe", handle));
        Assert.Null(_harness.Emu.Vita.Objects.Get<MsgPipe>(handle));
    }

    [Fact]
    public void AServiceStartedAgainIsANewServerForAnOldConnection()
    {
        ServiceUp();
        uint name = _harness.Str(NearUtil.ServicePipe);
        int connectedPid = HleHarness.Call(Threads, "sceKernelGetMsgPipeCreatorId", name);
        _harness.Emu.Vita.Objects.RemoveOwnedBy(ServicePid);
        // the shell starts NPXS10032 again for the next "nearutil:": another process creates the pipe
        ServiceUp(ServicePid + 0x10);
        Assert.False(ServerStillThere(name, connectedPid));
        Assert.True(ServerStillThere(name, ServicePid + 0x10));
    }

    [Fact]
    public void TheCaptureNamesTheFirmwareServiceWhenItsClientIsLoaded()
    {
        NearUtil near = _harness.Module<NearUtil>();
        Assert.Null(near.CaptureLine()); // never used: no line
        var client = new Core.Loader.LoadedModule { Name = "SceNearUtil", Path = "vs0:sys/external/libSceNearUtil.suprx" };
        _harness.Emu.Kernel.Modules[0x7FF0] = client;
        try
        {
            Assert.Contains("NearUtilServiceServerMP not up", near.CaptureLine());
            ServiceUp();
            string line = near.CaptureLine()!;
            Assert.StartsWith("near: answered by the firmware (client vs0:sys/external/libSceNearUtil.suprx", line);
            Assert.EndsWith("route: shell and NearUtilServiceServerMP up at the sysmodule load, firmware", line);
            Assert.Contains($"NearUtilServiceServerMP up in process 0x{ServicePid:X}", line);
        }
        finally
        {
            _harness.Emu.Kernel.Modules.TryRemove(0x7FF0, out _);
        }
    }
}
