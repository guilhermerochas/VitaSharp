using VitaSharp.Core;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The end of a process and its threads. On the Vita the kill ends every thread of the process, and none runs after
/// it. VitaSharp started a thread of a process that was already being ended (its start task came after the end, or a
/// module_start / main thread was started then): the stop had passed, the thread ran on, the end's wait gave up after
/// 10 s and gave the memory back, and the thread crashed on it ("Prefetch abort: jump to unmapped address", seen in
/// AppNameTests when an application is ended or destroyed right after its launch). Now a process being ended starts
/// no thread, a stop is never undone by a start running at the same time, and the memory goes back only once the
/// threads have left. Synthetic titles next to a test shell.
/// </summary>
[Collection("guest")]
public sealed class ProcessEndThreadTests : IDisposable
{
    private readonly HleHarness _harness;
    private readonly Emulator _shell;
    private readonly List<Emulator> _apps = [];

    public ProcessEndThreadTests(GuestMemoryFixture fixture)
    {
        for (uint address = SyntheticTitle.Base; address < SyntheticTitle.Base + 0x0010_0000; address += 0x1000)
        {
            if (fixture.Memory.FindBlock(address) is { } leftover)
            {
                fixture.Memory.Free(leftover.Address);
            }
        }

        _harness = new HleHarness(fixture, "procend");
        _shell = _harness.Emu;
        _shell.LoadTitle(SyntheticTitle.Install(_harness.Root, "VSTS00001"));
        Assert.Equal(0, Call(_harness.Module<AppMgrShell>(), "sceAppMgrDeclareShellProcess2", _harness.Str("NPXS19999")));
    }

    public void Dispose()
    {
        foreach (Emulator app in _apps)
        {
            app.Stop();
        }

        _shell.Stop();
        _harness.Dispose();
    }

    private Emulator Launch(string folder)
    {
        SyntheticTitle.Install(_harness.Root, folder);
        Assert.Equal(0, Call(_harness.Module<SystemSoftware>(), "sceAppMgrLaunchAppByPath4", $"ux0:app/{folder}/eboot.bin", _harness.Str(folder), 0u, 0u, 0u, 0u));
        Emulator app = _shell.Vita.Processes.Last(p => !p.IsShell && p.TitleId == folder && p.Running);
        _apps.Add(app);
        return app;
    }

    /// <summary>The synthetic title's frame loop, as a thread of <paramref name="app"/>.</summary>
    private static GuestThread LoopThread(Emulator app)
    {
        using (AddressSpace.Use(app.Space))
        {
            return app.Kernel.CreateThread("vs-test-loop", SyntheticTitle.Base + 0x200, 0x10000100, 0x4000, 0, 0x70000);
        }
    }

    [Fact]
    public void AProcessBeingEndedStartsNoThread()
    {
        Emulator app = Launch("VSTS00002");
        GuestThread thread = LoopThread(app);

        app.Terminate("ended by the test");

        Assert.Equal(SceError.ERROR, thread.Start(0, 0));
        Assert.Equal(ThreadStatus.Dormant, thread.Status);
        Assert.True(thread.WaitForExit(0));
    }

    /// <summary>Holds the first end of a process at its log line (inside <see cref="Emulator.Terminate"/>, after it
    /// claimed the end) until the test lets it go; every other line goes to the sink that was there. The end's line is
    /// "Process &lt;process&gt; &lt;why&gt;; &lt;status&gt;; asked by &lt;requester&gt;" (Kernel/ProcessEndLedger.cs).</summary>
    private sealed class HoldFirstEnd(ILogSink? next, int holdThreadId, string holdSuffix) : ILogSink
    {
        public readonly ManualResetEventSlim Reached = new();
        public readonly ManualResetEventSlim Release = new();

        public void Write(LogLevel level, string thread, string message)
        {
            if (Environment.CurrentManagedThreadId == holdThreadId && message.Contains(holdSuffix + "; ", StringComparison.Ordinal))
            {
                Reached.Set();
                Release.Wait(TimeSpan.FromMinutes(2)); // a bound against a hang only: the test releases it
            }

            next?.Write(level, thread, message);
        }
    }

    /// <summary>Two ends of one process at the same time (a thread's crash and the shell's destroy, a failed start and
    /// a kill): the one that comes second returns at once, and from then on no thread of the process starts either.
    /// The second caller returned before the first had marked the process as ending, so a thread started right after
    /// it ran in a process whose memory was about to go.</summary>
    [Fact]
    public void ASecondEndWhileTheFirstRunsStartsNoThreadEither()
    {
        Emulator app = Launch("VSTS00002");
        GuestThread thread = LoopThread(app);
        const string FirstWhy = "ended by the first caller";
        ILogSink? saved = Log.Sink;
        var firstEnd = new Thread(() => app.Terminate(FirstWhy)) { IsBackground = true, Name = "first-end" };
        var hold = new HoldFirstEnd(saved, firstEnd.ManagedThreadId, " " + FirstWhy);
        Log.Sink = hold;
        try
        {
            firstEnd.Start();
            Assert.True(hold.Reached.Wait(TimeSpan.FromMinutes(2)), "the first end did not reach its log line");

            app.Terminate("ended by the second caller");

            Assert.Equal(SceError.ERROR, thread.Start(0, 0));
            Assert.Equal(ThreadStatus.Dormant, thread.Status);
        }
        finally
        {
            Log.Sink = saved;
            hold.Release.Set();
            firstEnd.Join();
        }

        Until(() => app.Vita.ByPid(app.Pid) == null, "the process's release");
        Assert.True(thread.WaitForExit(0));
    }

    /// <summary>A thread running the title's loop (it waits for the vblank in the host) when the process is ended
    /// stops, and the memory goes back only after: when <see cref="Emulator.Released"/> comes, every thread of the
    /// process has left and none crashed.</summary>
    [Fact]
    public void ARunningThreadStopsBeforeTheMemoryGoesBack()
    {
        Emulator app = Launch("VSTS00002");
        GuestThread thread = LoopThread(app);
        Assert.Equal(0, thread.Start(0, 0));
        Until(() => thread.Status == ThreadStatus.Running || thread.BlockedInHost, "the loop thread running");
        var fatal = new List<Exception>();
        app.Fatal += (_, e) => fatal.Add(e);
        bool allExitedAtRelease = false;
        app.ReleaseStarting += () => allExitedAtRelease = app.Kernel.Threads.All(t => t.WaitForExit(0));

        app.Terminate("ended by the test");

        Until(() => app.Vita.ByPid(app.Pid) == null, "the process's release");
        Assert.True(allExitedAtRelease, "the memory went back while a thread of the process still ran");
        Assert.Empty(fatal);
    }

    /// <summary>A module in the shell's process ends another title's application by name (the compat-layer bubble's vsh
    /// plugin ends PSPEMUCFW and relaunches it as the PSP emulator): the record names the ended process, the call, the
    /// shell's thread and the module that called, not only "ended by shell".</summary>
    [Fact]
    public unsafe void AnApplicationEndedFromAModuleOfTheShellNamesThatModule()
    {
        Emulator app = Launch("VSTS00003");
        _shell.Kernel.Modules[0x7FFF_0102] = new Core.Loader.LoadedModule
        {
            Name = "ShellPlugin",
            Segments = { [0] = new Core.Loader.SegmentInfo(0x81F0_0000, 0, 0x1000) },
        };

        _harness.OnGuest(thread =>
        {
            thread.Core.State->R[14] = 0x81F0_0201;
            Assert.Equal(0, Call(_harness.Module<AppMgrShell>(), "sceAppMgrDestroyAppByName", _harness.Str("VSTS00003")));
        }, "shell-plugin-thread");

        Until(() => app.Vita.ByPid(app.Pid) == null, "the process's release");
        string line = Assert.Single(_shell.Vita.ProcessEnds.Lines(), l => l.Contains("VSTS00003", StringComparison.Ordinal));
        Assert.Contains($"VSTS00003 (pid 0x{app.Pid:X}) ended by {_shell.Describe()} (sceAppMgrDestroyAppByName); killed (no status)", line);
        Assert.Contains($"asked by thread 'shell-plugin-thread' 0x", line);
        Assert.Contains($"of {_shell.Describe()}, called from ShellPlugin+0x200", line);
    }

    /// <summary>Applications ended or destroyed right after their launch (their start task may come after the end):
    /// when the release starts none of their threads runs, and nothing crashes.</summary>
    [Fact]
    public void ApplicationsEndedRightAfterTheirLaunchLeaveNoThreadBehind()
    {
        for (int i = 0; i < 8; i++)
        {
            Emulator app = Launch(i % 2 == 0 ? "VSTS00002" : "VSTS00003");
            var fatal = new List<Exception>();
            app.Fatal += (_, e) => fatal.Add(e);
            bool? allExitedAtRelease = null;
            app.ReleaseStarting += () => allExitedAtRelease = app.Kernel.Threads.All(t => t.WaitForExit(0));
            if (i % 2 == 0)
            {
                app.EndProcess(0);
            }
            else
            {
                Assert.Equal(0, Call(_harness.Module<AppMgrShell>(), "sceAppMgrDestroyAppByName", _harness.Str("VSTS00003")));
            }

            Until(() => app.Vita.ByPid(app.Pid) == null, "the process's release");
            Assert.True(allExitedAtRelease, $"run {i}: the memory went back while a thread of the ended process still ran");
            Assert.Empty(fatal);
        }
    }
}
