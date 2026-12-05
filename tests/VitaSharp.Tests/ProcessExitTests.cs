using VitaSharp.Core;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;

namespace VitaSharp.Tests;

/// <summary>
/// A process ending by itself (sceKernelExitProcess, SceLibc exit/_Exit/abort). On the Vita the process is gone and the
/// system takes the screen back (the shell's LiveArea). When the game is the only process (launched directly, no
/// shell), the end of the process is the end of the session: <see cref="Emulator.ProcessExited"/> tells the host, which
/// closes the window (desktop), ends the run (headless) or leaves the game screen (Android). Before this the emulator
/// only stopped its threads and the window stayed open on the last picture (vkQuake2's Quit, 14/11/2026).
/// </summary>
[Collection("guest")]
public sealed class ProcessExitTests(GuestMemoryFixture fixture) : IDisposable
{
    private readonly HleHarness _harness = new(fixture, "process-exit");

    public void Dispose() => _harness.Dispose();

    /// <summary>Calls the exit function on a guest thread, which it ends (GuestThreadExitException).</summary>
    private void ExitOnGuest(object module, string function, object?[] args)
    {
        _harness.OnGuest(_ =>
        {
            Assert.Throws<GuestThreadExitException>(() => HleHarness.Invoke(module, function, args));
        });
    }

    [Theory]
    [InlineData("sceKernelExitProcess", 0)]
    [InlineData("sceKernelExitProcess", 3)]
    [InlineData("_sceKernelExitProcessForUser", 7)]
    public void TheLastProcessExitingEndsTheSessionWithItsStatus(string function, int status)
    {
        Emulator emu = _harness.Emu;
        emu.Running = true;
        var statuses = new List<int>();
        emu.ProcessExited += s => statuses.Add(s);

        ExitOnGuest(_harness.Module<ProcessMgr>(), function, [status]);

        Assert.Equal([status], statuses);
        Assert.Equal(status, emu.LastProcessExitStatus);
        Assert.False(emu.Running);
        Assert.Null(emu.ExecRequest);
    }

    [Theory]
    [InlineData("exit", 0)]
    [InlineData("exit", 2)]
    [InlineData("_Exit", 4)]
    [InlineData("abort", 1)]
    public void LibcExitPathsEndTheSessionToo(string function, int expected)
    {
        Emulator emu = _harness.Emu;
        emu.Running = true;
        var statuses = new List<int>();
        emu.ProcessExited += s => statuses.Add(s);
        object?[] args = function == "abort" ? [] : [expected];

        ExitOnGuest(_harness.Module<Libc>(), function, args);

        Assert.Equal([expected], statuses);
        Assert.False(emu.Running);
    }

    [Fact]
    public void ASecondExitOfTheSameProcessEndsNothingMore()
    {
        // two threads calling exit (a crash handler and the main loop): the session ends once, with the first status
        Emulator emu = _harness.Emu;
        emu.Running = true;
        int raised = 0;
        emu.ProcessExited += _ => Interlocked.Increment(ref raised);
        ProcessMgr proc = _harness.Module<ProcessMgr>();

        ExitOnGuest(proc, "sceKernelExitProcess", [5]);
        ExitOnGuest(proc, "sceKernelExitProcess", [6]);

        Assert.Equal(1, raised);
        Assert.Equal(5, emu.LastProcessExitStatus);
    }

    [Fact]
    public void ASuspendedProgramResumesInsteadOfEndingTheSession()
    {
        // an application launched over the program that started it (sceAppMgrLaunchAppByUri and the like, no shell):
        // its exit restarts that program, the session goes on
        Emulator emu = _harness.Emu;
        emu.Running = true;
        string appDir = Path.Combine(_harness.Root, "ux0", "app", "TEST00001");
        emu.SuspendedPrograms.Push((appDir, "eboot.bin"));
        int raised = 0;
        int execs = 0;
        emu.ProcessExited += _ => raised++;
        emu.ExecRequested += () => execs++;

        ExitOnGuest(_harness.Module<ProcessMgr>(), "sceKernelExitProcess", [0]);

        Assert.Equal(0, raised);
        Assert.Null(emu.LastProcessExitStatus);
        Assert.Equal(1, execs);
        Assert.Equal(("app0:eboot.bin", appDir), (emu.ExecRequest?.Path, emu.ExecRequest?.AppDir));
        Assert.Empty(emu.SuspendedPrograms);
    }

    [Fact]
    public void TheFirstProcessEndingItselfByNameEndsTheSession()
    {
        // a plugin that hands its title over to the shell ends its own application with sceAppMgrDestroyAppByName (the
        // compat-layer bubble opened directly, 23/11/2026): with no shell the session is over, as for an exit. Before,
        // only the threads stopped: the window stayed open at 0 fps and nothing reached the log or the host.
        Emulator emu = _harness.Emu;
        emu.Running = true;
        var statuses = new List<int>();
        emu.ProcessExited += s => statuses.Add(s);

        Assert.Equal(0, HleHarness.Call(_harness.Module<AppMgrShell>(), "sceAppMgrDestroyAppByName", 0u));

        Assert.Equal([Emulator.KilledProcessStatus], statuses);
        Assert.Equal(Emulator.KilledProcessStatus, emu.LastProcessExitStatus);
        Assert.False(emu.Running);
    }

    [Fact]
    public void TheFirstProcessEndedByItsTitleIdEndsTheSessionOnce()
    {
        // named by its own title id (what the plugin passes), and a second end changes nothing
        Emulator emu = _harness.Emu;
        emu.TitleId = "TEST00002";
        emu.Running = true;
        int raised = 0;
        emu.ProcessExited += _ => raised++;
        AppMgrShell appMgr = _harness.Module<AppMgrShell>();
        uint name = _harness.Str(emu.TitleId);

        Assert.Equal(0, HleHarness.Call(appMgr, "sceAppMgrDestroyAppByName", name));
        HleHarness.Call(appMgr, "sceAppMgrDestroyAppByName", name);

        Assert.Equal(1, raised);
        Assert.False(emu.Running);
    }

    [Fact]
    public void AnEndedFirstProcessResumesASuspendedProgram()
    {
        // the program that launched it over itself comes back, as when it exits
        Emulator emu = _harness.Emu;
        emu.Running = true;
        string appDir = Path.Combine(_harness.Root, "ux0", "app", "TEST00001");
        emu.SuspendedPrograms.Push((appDir, "eboot.bin"));
        int raised = 0;
        emu.ProcessExited += _ => raised++;

        Assert.Equal(0, HleHarness.Call(_harness.Module<AppMgrShell>(), "sceAppMgrDestroyAppByName", 0u));

        Assert.Equal(0, raised);
        Assert.Equal(("app0:eboot.bin", appDir), (emu.ExecRequest?.Path, emu.ExecRequest?.AppDir));
    }

    /// <summary>A module the test calls from: the requester line names it with the offset of the return address.</summary>
    private const uint CallerCode = 0x81F0_0000;

    private void AddCallerModule(Emulator emu) => emu.Kernel.Modules[0x7FFF_0101] = new Core.Loader.LoadedModule
    {
        Name = "TestCaller",
        Segments = { [0] = new Core.Loader.SegmentInfo(CallerCode, 0, 0x1000) },
    };

    /// <summary>Runs <paramref name="body"/> on a guest thread whose return address (LR) is TestCaller+<paramref name="offset"/>
    /// (Thumb), as when that module's code made the call.</summary>
    private unsafe void FromCaller(uint offset, Action body)
    {
        _harness.OnGuest(thread =>
        {
            thread.Core.State->R[14] = CallerCode + offset + 1;
            body();
        }, "caller-thread");
    }

    [Fact]
    public void TheLogAndTheCaptureSayWhoEndedTheProcessFromWhichModuleWithWhichCode()
    {
        // a title that closes as soon as it opens (compat layer, 21/11/2026): the F8 capture says who asked for the end,
        // from which module and with which code, without the game
        Emulator emu = _harness.Emu;
        emu.TitleId = "TEST00007";
        emu.Running = true;
        AddCallerModule(emu);

        FromCaller(0x122, () => Assert.Throws<GuestThreadExitException>(() => HleHarness.Invoke(_harness.Module<ProcessMgr>(), "sceKernelExitProcess", [3])));

        string line = Assert.Single(emu.Vita.ProcessEnds.Lines());
        Assert.StartsWith(ProcessEndLedger.Prefix + "TEST00007 (pid 0x", line);
        Assert.Contains("exited (0x3); status 0x00000003", line);
        Assert.Contains("asked by thread 'caller-thread' 0x", line);
        Assert.Contains("called from TestCaller+0x122", line);
        // context.txt carries the line, report.txt's section reads it back
        Assert.Contains(line, Core.Capture.CaptureContext.Describe(emu, "stop"));
        List<string> section = Core.Capture.CaptureAnalyzer.ProcessEndsSection(["where: x", line]);
        Assert.Equal(2, section.Count);
        Assert.Equal("  " + line[ProcessEndLedger.Prefix.Length..], section[1]);
    }

    [Fact]
    public void AKillByNameIsRecordedWithTheCallAndNoStatus()
    {
        // sceAppMgrDestroyAppByName on itself: a kill has no exit status, the line names the call and the caller
        Emulator emu = _harness.Emu;
        emu.Running = true;
        AddCallerModule(emu);

        FromCaller(0x40, () => Assert.Equal(0, HleHarness.Call(_harness.Module<AppMgrShell>(), "sceAppMgrDestroyAppByName", 0u)));

        string line = Assert.Single(emu.Vita.ProcessEnds.Lines());
        Assert.Contains("ended itself (sceAppMgrDestroyAppByName); killed (no status); asked by thread 'caller-thread'", line);
        Assert.Contains("called from TestCaller+0x40", line);
    }

    [Fact]
    public void StoppingTheEmulatorIsNotAProcessExit()
    {
        // the host closing the window (X, the launcher's Stop) stops the emulator: that is not the game ending
        Emulator emu = _harness.Emu;
        emu.Running = true;
        int raised = 0;
        emu.ProcessExited += _ => raised++;

        emu.Stop();

        Assert.Equal(0, raised);
        Assert.Null(emu.LastProcessExitStatus);
    }
}
