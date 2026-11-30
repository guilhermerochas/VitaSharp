using System.Runtime.CompilerServices;
using VitaSharp.Core;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;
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
}
