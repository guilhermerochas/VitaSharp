using System.Runtime.CompilerServices;
using VitaSharp.Core;
using VitaSharp.Core.Capture;
using VitaSharp.Core.Hle;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>A disposed emulator is garbage: nothing process-wide (statics, events, the shared guest memory) keeps a
/// session alive after it ends, so a host that closes a game and opens another in the same process (Android, the
/// test host) does not retain the first.</summary>
[Collection("guest")]
public sealed class EmulatorLifetimeTests(GuestMemoryFixture fixture)
{
    private const int Sessions = 3;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private WeakReference CreateAndDisposeHarness()
    {
        var harness = new HleHarness(fixture, "lifetime");
        var weak = new WeakReference(harness.Emu);
        harness.Dispose();
        return weak;
    }

    /// <summary>A session whose modules import a function with a guest-code implementation: the module loader asks
    /// the HLE framework for the routine (<see cref="HleFramework.GetHleGuestCode(uint)"/>), which
    /// writes the routines once per address space and registry.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private WeakReference CreateHarnessUsingGuestCode()
    {
        var harness = new HleHarness(fixture, "lifetime-guest-code");
        var weak = new WeakReference(harness.Emu);
        uint nid = NidDatabase.LookupName("sceKernelLockLwMutex").First(entry => entry.Library == "SceLibKernel").Nid;
        if (HleGuestCode.Enabled)
        {
            Assert.NotEqual(0u, harness.Emu.Hle.GetHleGuestCode(nid));
        }
        harness.Dispose();
        return weak;
    }

    /// <summary>A session whose system software started a registry callback: SceRegMgr listens to the registry, which
    /// is one per data folder and outlives the session.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private WeakReference CreateHarnessWatchingTheRegistry()
    {
        var harness = new HleHarness(fixture, "lifetime-registry");
        var weak = new WeakReference(harness.Emu);
        Emulator emu = harness.Emu;
        byte[] capability = new byte[VitaSharp.Core.Loader.Self.ProgramAccess.CapabilitySize];
        capability[0] = 0x40;
        emu.Access = new VitaSharp.Core.Loader.Self.ProgramAccess(0x2800000000000025UL, capability, false);
        ThreadMgr threadmgr = harness.Module<ThreadMgr>();
        RegMgrSystem regmgr = harness.Module<RegMgrSystem>();
        int callback = 0;
        harness.OnGuest(_ =>
        {
            callback = HleHarness.Call(threadmgr, "sceKernelCreateCallback", "lifetime-registry-cb", 0u, 0x81000001u, 0u);
        });
        Assert.Equal(0, HleHarness.Call(regmgr, "sceRegMgrRegisterCallback", callback));
        Assert.Equal(0, HleHarness.Call(regmgr, "sceRegMgrStartCallback", callback));
        harness.Dispose();
        return weak;
    }

    /// <summary>A session that ran a guest thread (every session does): its core sat in the process-wide lag ledger.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private WeakReference CreateHarnessRunningAThread()
    {
        var harness = new HleHarness(fixture, "lifetime-thread");
        var weak = new WeakReference(harness.Emu);
        harness.OnGuest(_ =>
        {
        });
        harness.Dispose();
        return weak;
    }

    /// <summary>A guest thread of <paramref name="harness"/>'s session makes an HLE call while an F8 recording collects
    /// them, through the same entry the dispatcher uses (<see cref="GuestThread"/>): the trace keeps a buffer for the
    /// thread, and the call holds the session's function (its implementation is bound to the session's module).</summary>
    private static void RecordACall(HleHarness harness, string threadName)
    {
        uint nid = NidDatabase.LookupName("sceKernelLockLwMutex").First(entry => entry.Library == "SceLibKernel").Nid;
        HleFunction function = harness.Emu.Hle.GetFunction(harness.Emu.Hle.GetHleFunctionIndex(nid, 0, "SceLibKernel"));
        Assert.NotNull(function.Invoke);
        GuestThread thread = harness.Emu.Kernel.CreateThread(threadName, 0, 0x10000100, 0x10000, 0, 0x70000);
        HleCallTrace.ThreadBuffer? buffer = null;
        int slot = HleCallTrace.Enter(thread, ref buffer, function, 1, 2, 3, 4, 0x81000001);
        Assert.True(slot >= 0);
        HleCallTrace.Returned(buffer!, slot, 0);
    }

    /// <summary>A session that ended after an F8 recording traced its HLE calls (the trace stays until the next
    /// recording begins).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private WeakReference CreateHarnessRecordingCalls(int index)
    {
        var harness = new HleHarness(fixture, "lifetime-call-trace");
        var weak = new WeakReference(harness.Emu);
        RecordACall(harness, "traced-" + index);
        harness.Dispose();
        return weak;
    }

    private static void CollectEverything()
    {
        for (int i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        GC.Collect();
    }

    private static int CountAlive(List<WeakReference> sessions)
    {
        int alive = 0;
        foreach (WeakReference session in sessions)
        {
            if (session.IsAlive)
            {
                alive++;
            }
        }
        return alive;
    }

    /// <summary>Several sessions one after the other (close the game, open another): none of the ended ones stays.</summary>
    [Fact]
    public void EndedSessionsAreCollected()
    {
        var sessions = new List<WeakReference>();
        for (int i = 0; i < Sessions; i++)
        {
            sessions.Add(CreateAndDisposeHarness());
        }
        CollectEverything();
        Assert.Equal(0, CountAlive(sessions));
    }

    /// <summary>Sessions that placed the HLE guest-code routines (every title importing one of their functions): the
    /// routines' table forgets an ended session's registry, so none of them stays.</summary>
    [Fact]
    public void EndedSessionsThatPlacedGuestCodeAreCollected()
    {
        var sessions = new List<WeakReference>();
        for (int i = 0; i < Sessions; i++)
        {
            sessions.Add(CreateHarnessUsingGuestCode());
        }
        CollectEverything();
        Assert.Equal(0, CountAlive(sessions));
    }

    /// <summary>Ending one session forgets only its own routines: a session still running keeps the block it placed
    /// (its modules' imports point there), with no second copy written.</summary>
    [Fact]
    public void EndingASessionKeepsTheGuestCodeOfTheOthers()
    {
        if (!HleGuestCode.Enabled)
        {
            return;
        }

        uint nid = NidDatabase.LookupName("sceKernelLockLwMutex").First(entry => entry.Library == "SceLibKernel").Nid;
        using var running = new HleHarness(fixture, "lifetime-guest-code-running");
        uint placed = running.Emu.Hle.GetHleGuestCode(nid);
        var ending = new HleHarness(fixture, "lifetime-guest-code-ending");
        Assert.NotEqual(0u, ending.Emu.Hle.GetHleGuestCode(nid));
        ending.Dispose();

        Assert.NotEqual(0u, placed);
        Assert.Equal(placed, running.Emu.Hle.GetHleGuestCode(nid));
    }

    /// <summary>Sessions whose system software listened to the registry (a started SceRegMgr callback): the registry
    /// of the data folder stays for the next session, its listeners of an ended one do not.</summary>
    [Fact]
    public void EndedSessionsThatWatchedTheRegistryAreCollected()
    {
        var sessions = new List<WeakReference>();
        for (int i = 0; i < Sessions; i++)
        {
            sessions.Add(CreateHarnessWatchingTheRegistry());
        }
        CollectEverything();
        Assert.Equal(0, CountAlive(sessions));
    }

    /// <summary>Sessions whose guest threads ran and ended: the lag ledger (process-wide, read by every timed wait)
    /// lets go of their cores, so none of them stays.</summary>
    [Fact]
    public void EndedSessionsWhoseThreadsRanAreCollected()
    {
        var sessions = new List<WeakReference>();
        for (int i = 0; i < Sessions; i++)
        {
            sessions.Add(CreateHarnessRunningAThread());
        }
        CollectEverything();
        Assert.Equal(0, CountAlive(sessions));
    }

    /// <summary>Sessions that ended after an F8 recording traced their calls: the trace, kept until the next recording,
    /// lets go of their threads and functions at the end, so none of them stays; the calls stay readable (thread and
    /// function names) for a capture still to be written.</summary>
    [Fact]
    public void EndedSessionsAfterACallTraceAreCollected()
    {
        var sessions = new List<WeakReference>();
        HleCallTrace.Begin();
        try
        {
            for (int i = 0; i < Sessions; i++)
            {
                sessions.Add(CreateHarnessRecordingCalls(i));
            }

            HleCallTrace.End();
            CollectEverything();
            Assert.Equal(0, CountAlive(sessions));
            List<(string Thread, HleCallTrace.Call Call)> calls = HleCallTrace.Snapshot();
            for (int i = 0; i < Sessions; i++)
            {
                Assert.Contains(calls, c => c.Thread == "traced-" + i && c.Call.Function.Name == "sceKernelLockLwMutex" && c.Call.Function.Library == "SceLibKernel" && c.Call.Returned);
            }
        }
        finally
        {
            HleCallTrace.End();
            HleCallTrace.Begin(); // drops this test's calls
            HleCallTrace.End();
        }
    }

    /// <summary>The line of ended sessions names the call trace as what holds a session while it points at the
    /// session's threads, and stops naming it once the session ended.</summary>
    [Fact]
    public void TheHeldSessionsLineNamesTheCallTrace()
    {
        HleCallTrace.Begin();
        try
        {
            var harness = new HleHarness(fixture, "lifetime-call-trace-named");
            Emulator session = harness.Emu;
            RecordACall(harness, "traced-named");
            HleCallTrace.End();
            Assert.Contains("HLE call trace", SessionLifetime.HeldBy([session]));
            harness.Dispose();
            Assert.DoesNotContain("HLE call trace", SessionLifetime.HeldBy([session]));
        }
        finally
        {
            HleCallTrace.End();
            HleCallTrace.Begin();
            HleCallTrace.End();
        }
    }

    /// <summary>A guest thread's core is in the lag ledger only while its host thread runs: not when created, yes while
    /// running, no once ended (before WaitForExit returns), and yes again when the thread is started anew
    /// (sceKernelStartThread after its exit).</summary>
    [Fact]
    public void AThreadsCoreIsInTheLagLedgerOnlyWhileItRuns()
    {
        using var harness = new HleHarness(fixture, "lifetime-ledger");
        GuestThread thread = harness.Emu.Kernel.CreateThread("ledger", 0, 0x10000100, 0x10000, 0, 0x70000);
        Assert.False(thread.Core.InLagLedger);

        var seen = new List<bool>();
        thread.HostBody = running =>
        {
            seen.Add(running.Core.InLagLedger);
        };
        for (int run = 0; run < 2; run++)
        {
            Assert.Equal(0, thread.Start(0, 0));
            Assert.True(thread.WaitForExit(120_000), "the thread did not end");
            Assert.False(thread.Core.InLagLedger);
        }

        Assert.Equal([true, true], seen);
    }

    /// <summary>A second Dispose (a host closing twice) does nothing: no second end of the system.</summary>
    [Fact]
    public void DisposingTwiceEndsTheSystemOnce()
    {
        var harness = new HleHarness(fixture, "lifetime-twice");
        int endedBefore = SessionLifetime.EndedCount;
        harness.Emu.Dispose();
        harness.Emu.Dispose();
        harness.Dispose();
        Assert.Equal(endedBefore + 1, SessionLifetime.EndedCount);
    }

    /// <summary>An ended session something still points at is reported as held (the log line at the next session's
    /// start and context.txt of the F8 capture); once nothing does, it is gone from the report.</summary>
    [Fact]
    public void AnEndedSessionStillReferencedIsReportedAsHeld()
    {
        var harness = new HleHarness(fixture, "lifetime-held");
        Emulator kept = harness.Emu;
        harness.Dispose();
        CollectEverything();
        CollectEverything();

        Assert.Contains(kept, SessionLifetime.Held());
        Assert.Contains("still held in memory", SessionLifetime.Line());
        GC.KeepAlive(kept);
    }

    /// <summary>A thread's notified callbacks run through its own process's threadmgr: the shell's and an application's
    /// next to it each have theirs (a process-wide slot pointed at the newest process's, so the shell's callbacks freed
    /// their objects through the application's threadmgr, and an ended session's kept running a new one's).</summary>
    [Fact]
    public void CallbacksRunThroughTheThreadsOwnProcess()
    {
        // the title's segment is fixed at the start of user memory: blocks other tests of the shared memory left there
        for (uint address = SyntheticTitle.Base; address < SyntheticTitle.Base + 0x0010_0000; address += 0x1000)
        {
            if (fixture.Memory.FindBlock(address) is { } leftover)
            {
                fixture.Memory.Free(leftover.Address);
            }
        }

        using var harness = new HleHarness(fixture, "lifetime-processes");
        Emulator shell = harness.Emu;
        Emulator? app = null;
        try
        {
            shell.LoadTitle(SyntheticTitle.Install(harness.Root, "VSTS00001"));
            app = shell.SpawnProcess(SyntheticTitle.Install(harness.Root, "VSTS00002"), "eboot.bin", []);
            GuestThread shellThread = shell.Kernel.CreateThread("shell-thread", 0, 0x10000100, 0x10000, 0, 0x70000);
            GuestThread appThread = app.Kernel.CreateThread("app-thread", 0, 0x10000100, 0x10000, 0, 0x70000);

            Assert.Same(shell.Hle.Modules.OfType<ThreadMgr>().Single(), shellThread.CallbackProcessor!.Target);
            Assert.Same(app.Hle.Modules.OfType<ThreadMgr>().Single(), appThread.CallbackProcessor!.Target);
        }
        finally
        {
            app?.Stop();
            shell.Stop();
        }
    }

    /// <summary>A test system gives back what it allocated (the notification region sceGxmInitialize makes for the test's
    /// own thread, the test's buffers, its threads' stacks) and leaves the memory other tests already held. 500 MB of
    /// leftovers had reached the fixed addresses of later tests.</summary>
    [Fact]
    public void AnEndedHarnessGivesBackTheGuestMemoryItUsed()
    {
        uint shared = fixture.Memory.Alloc(0x1000, "held by another test");
        GuestMemory.W32(shared, 0x1234_5678);
        List<GuestMemory.Block> before = fixture.Memory.Blocks();
        long committed = fixture.Memory.CommittedBytes;
        try
        {
            var harness = new HleHarness(fixture, "lifetime-memory");
            uint parameters = harness.Alloc(0x14);
            GuestMemory.W32(parameters + 4, 2); // displayQueueMaxPendingCount
            GuestMemory.W32(parameters + 12, 4); // display callback data size
            GuestMemory.W32(parameters + 16, 0x20_0000); // parameter buffer size
            Assert.Equal(0, HleHarness.Call(harness.Module<Gxm>(), "sceGxmInitialize", parameters));
            harness.OnGuest(_ =>
            {
            });
            Assert.True(fixture.Memory.CommittedBytes >= committed + (1 << 20));
            harness.Dispose();

            Assert.Equal([], fixture.Memory.Blocks().Except(before).Select(block => $"{block.Name} (0x{block.Size:X}, owner 0x{block.Owner:X})"));
            Assert.Equal(committed, fixture.Memory.CommittedBytes);
            Assert.Equal(0x1234_5678u, GuestMemory.R32(shared));
        }
        finally
        {
            fixture.Memory.Free(shared);
        }
    }

    /// <summary>Two systems at once (an ad hoc match): the one that ends first leaves the other's memory alone.</summary>
    [Fact]
    public void AHarnessThatEndsFirstLeavesTheOthersMemory()
    {
        long committed = fixture.Memory.CommittedBytes;
        using (var staying = new HleHarness(fixture, "lifetime-staying"))
        {
            uint kept;
            using (var ending = new HleHarness(fixture, "lifetime-first"))
            {
                kept = staying.Word(0x1234_5678);
                ending.Alloc(0x1000);
            }

            Assert.NotNull(fixture.Memory.FindBlock(kept));
            Assert.Equal(0x1234_5678u, GuestMemory.R32(kept));
        }

        Assert.Equal(committed, fixture.Memory.CommittedBytes);
    }
}
